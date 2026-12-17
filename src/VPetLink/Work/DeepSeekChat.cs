using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace VPet.Plugin.VPetLink;

internal sealed class DeepSeekChat(string directory, Guid window, string? savedId) : IDisposable
{
    private sealed record Exchange(string Model, string Prompt, string Answer);
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web)
        { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _id = $"vpet-{window:N}";
    private readonly string _path = Path.Combine(directory, "deepseek", $"{window:N}.jsonl");
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private NamedPipeServerStream? _pipe;
    private StreamReader? _reader;
    private DeepSeekSetup.Pairing? _connected;
    private bool _busy, _disposed;
    private long _length;
    internal string? SessionId { get; private set; } = savedId;
    internal JsonElement? Usage { get; private set; }
    internal string? ActualModel { get; private set; }
    internal ContextUsage? Context => null;
    internal bool Submitted { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int processId);

    private static bool IsDesktop(NamedPipeServerStream pipe, string expected)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)) return false;
        try
        {
            using var host = Process.GetProcessById(pid);
            return expected.Equals(host.MainModule?.FileName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or ArgumentException) { return false; }
    }

    // 文件名只取本宠窗口编号。首次连接和桌面端重启后按原顺序恢复完整的模型输入与输出。
    private Exchange[] History()
    {
        var file = new FileInfo(_path);
        var folder = Directory.CreateDirectory(file.DirectoryName!);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget != null)
            throw new IOException(Loc.Text("DeepSeek 对话需要独立的本地目录。"));
        if (SessionId == null)
        {
            if (file.Exists) throw new IOException(Loc.Text("DeepSeek 窗口已存在，请新建对话。"));
            return [];
        }
        if (SessionId != _id) throw new IOException(Loc.Text("DeepSeek 对话编号不匹配。"));
        if (!file.Exists || file.Length == 0) throw new ThreadUnavailableException();
        if (file.Length > 3 * 1024 * 1024) throw new IOException(Loc.Text("DeepSeek 对话过长，请新建对话。"));
        _length = file.Length;
        return File.ReadLines(_path).Select(line => JsonSerializer.Deserialize<Exchange>(line, Format)
            ?? throw new IOException(Loc.Text("DeepSeek 对话文件无效。"))).ToArray();
    }

    private async Task<JsonElement> SendAsync(object request, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Format) + "\n");
        await _pipe!.WriteAsync(bytes, token).ConfigureAwait(false);
        var line = await _reader!.ReadLineAsync(token).ConfigureAwait(false);
        if (line == null || line.Length > 1024 * 1024) throw new EndOfStreamException();
        var result = JsonSerializer.Deserialize<JsonElement>(line);
        if (result.TryGetProperty("error", out var failure))
            throw new IOException(failure.GetString() switch
            {
                "account" => Loc.Text("请在 DeepSeek Harness 桌面版登录并将默认模型设为 DeepSeek Account。"),
                "changed" => Loc.Text("DeepSeek 默认模型已变化，请切回原模型或新建对话。"),
                _ => Loc.Text("DeepSeek 未完成回复，请检查桌面端登录、模型和额度。")
            });
        return result;
    }

    private async Task EnsureConnectionAsync(CancellationToken token)
    {
        var pairing = DeepSeekSetup.ReadPairing() ?? throw new IOException(
            Loc.Text("请在「联动」页为 DeepSeek Harness 桌面版启用桌宠对话并重新安装插件。"));
        if (pairing != _connected) Close();
        if (_pipe != null)
        {
            try
            {
                var pong = await SendAsync(new { type = "ping" }, token).ConfigureAwait(false);
                if (pong.GetProperty("ready").GetString() == _id) return;
            }
            catch (IOException) when (!_pipe.IsConnected) { }
            Close();
        }
        var history = History();
        _pipe = new NamedPipeServerStream("VPetLink.DeepSeek.Chat", PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await _pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
        if (!IsDesktop(_pipe, pairing.Desktop)) throw new IOException(Loc.Text("无法确认 DeepSeek 桌面端身份。"));
        _reader = new StreamReader(_pipe, Encoding.UTF8, false, leaveOpen: true);
        var result = await SendAsync(new { type = "open", id = _id, secret = pairing.Secret, history }, token)
            .ConfigureAwait(false);
        if (result.GetProperty("ready").GetString() != _id) throw new IOException(Loc.Text("DeepSeek 桌面端未确认窗口。"));
        _connected = pairing;
    }

    internal async Task<string> GenerateAsync(string prompt, CancellationToken token)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_busy) throw new IOException(Loc.Text("请等待上一条 DeepSeek 消息完成。"));
            _busy = true;
        }
        Submitted = false;
        Usage = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(8));
                try { await EnsureConnectionAsync(connect.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    throw new IOException(Loc.Text("未连接 DeepSeek 桌面端，请检查桌面版已运行且对话插件已启用。"));
                }
            }

            stop.Token.ThrowIfCancellationRequested();
            Submitted = true;
            var result = await SendAsync(new { type = "send", prompt }, stop.Token).ConfigureAwait(false);
            if (result.GetProperty("id").GetString() != _id ||
                result.GetProperty("model").GetString() is not { Length: > 0 } model ||
                result.GetProperty("answer").GetString() is not { Length: > 0 } answer)
                throw new IOException(Loc.Text("DeepSeek 返回了无效的窗口或消息。"));

            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Exchange(model, prompt, answer), Format) + "\n");
            if (new FileInfo(_path).LinkTarget != null || (new DirectoryInfo(Path.GetDirectoryName(_path)!).Attributes &
                FileAttributes.ReparsePoint) != 0) throw new IOException(Loc.Text("DeepSeek 对话路径已变化。"));
            using var stream = new FileStream(_path, _length == 0 ? FileMode.CreateNew : FileMode.Open,
                FileAccess.Write, FileShare.Read);
            if (stream.Seek(0, SeekOrigin.End) != _length) throw new IOException(Loc.Text("DeepSeek 对话记录已变化。"));
            stream.Write(bytes);
            _length += bytes.Length;
            SessionId = _id;
            ActualModel = model;
            if (result.TryGetProperty("usage", out var usage)) Usage = usage;
            return answer;
        }
        catch (Exception e)
        {
            Close();
            stop.Token.ThrowIfCancellationRequested();
            if (e is EndOfStreamException or JsonException or InvalidOperationException)
                throw new IOException(Loc.Text("DeepSeek 对话连接中断，请检查桌面版与对话插件。"));
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _busy = false;
                if (_disposed) { Close(); _stop.Dispose(); }
            }
        }
    }

    private void Close()
    {
        _connected = null;
        _reader?.Dispose();
        _reader = null;
        _pipe?.Dispose();
        _pipe = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // 读写进行中只请求取消，等待持有流的任务负责关闭。
            if (_busy) _stop.Cancel();
            else { Close(); _stop.Dispose(); }
        }
    }
}
