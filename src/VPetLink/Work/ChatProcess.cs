using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal abstract class ChatProcess : IDisposable
{
    private readonly object _gate = new();
    private Process? _cli;
    private PetMcp? _mcp;
    private bool _busy, _disposed;

    internal bool IsAlive
    {
        get { lock (_gate) return _cli is { HasExited: false }; }
    }

    internal JsonElement? Usage { get; private set; }
    internal string? ActualModel { get; private protected set; }
    internal ContextUsage? Context { get; private protected set; }

    protected static void AddModel(ProcessStartInfo start, string? model)
    {
        if (string.IsNullOrEmpty(model)) return;
        if (model.Length > 180 || !char.IsAsciiLetterOrDigit(model[0]) ||
            model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':' or '[' or ']')))
            throw new IOException(Loc.Text("请选择有效的模型标识。"));
        start.ArgumentList.Add("--model");
        start.ArgumentList.Add(model);
    }

    protected abstract string Failure { get; }
    protected abstract ProcessStartInfo Configure(string directory, string system, PetMcp mcp);
    protected virtual Task ValidateStartAsync(ProcessStartInfo start, CancellationToken token) => Task.CompletedTask;
    protected abstract Task<string> ExchangeAsync(Process cli, string system, string prompt,
        PetMcp mcp, bool first, CancellationToken token);
    protected abstract void Cleanup();

    internal async Task<string> GenerateAsync(string directory, string system, string prompt, PetMcp mcp,
        CancellationToken token)
    {
        lock (_gate)
        {
            if (_disposed) throw new IOException(Loc.Text("此对话已关闭。"));
            if (_busy) throw new IOException(Loc.Text("请等待本轮回复结束。"));
            _busy = true;
            Usage = null;
            Context = null;
        }
        try
        {
            Process cli;
            ProcessStartInfo? start;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed) throw new IOException(Loc.Text("此对话已关闭。"));
                start = _cli == null ? Configure(directory, system, mcp) : null;
            }
            if (start != null) await ValidateStartAsync(start, token).ConfigureAwait(false);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_disposed) throw new IOException(Loc.Text("此对话已关闭。"));
                if (start != null)
                {
                    _cli = Process.Start(start) ?? throw new IOException(Failure);
                    _mcp = mcp;
                    _cli.StandardInput.NewLine = "\n";
                    _ = DrainErrorsAsync(_cli.StandardError.BaseStream);
                }
                cli = _cli!;
                if (cli.HasExited || _mcp != mcp || (start == null && !mcp.Listed)) throw new IOException(Failure);
            }

            // Windows 的进程管道可能仍在等待同步读取，取消时同时关闭本次会话。
            using var stop = token.Register(Dispose);
            var response = await ExchangeAsync(cli, system, prompt, mcp, start != null, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(response)) throw new IOException(Failure);
            return response;
        }
        catch (Exception e)
        {
            Dispose();
            token.ThrowIfCancellationRequested();
            if (e is Win32Exception or InvalidOperationException or JsonException or EndOfStreamException)
                throw new IOException(Failure);
            throw;
        }
        finally { lock (_gate) _busy = false; }
    }

    protected static ProcessStartInfo StartInfo(string exe, string directory) => new(exe)
    {
        WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
    };

    protected static async Task DrainErrorsAsync(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    protected static async Task SendAsync(Process cli, object request, CancellationToken token)
    {
        await cli.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), token).ConfigureAwait(false);
        await cli.StandardInput.FlushAsync(token).ConfigureAwait(false);
    }

    protected static async Task<JsonElement> ReceiveAsync(Process cli, CancellationToken token)
    {
        while (await cli.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            if (!string.IsNullOrWhiteSpace(line)) return JsonSerializer.Deserialize<JsonElement>(line);
        throw new EndOfStreamException();
    }

    protected static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    protected void RecordUsage(JsonElement result)
    {
        if (result.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            Usage = usage.Clone();
    }

    public void Dispose()
    {
        Process? cli;
        bool busy;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            cli = _cli;
            _cli = null;
            _mcp = null;
            busy = _busy;
        }
        if (cli == null) { Cleanup(); return; }

        // 空闲时用 EOF 正常收尾；中断活动回合时终止本进程树。等待退出不占用桌宠的 UI 线程。
        _ = Task.Run(() =>
        {
            try
            {
                if (!busy)
                {
                    try { cli.StandardInput.Close(); }
                    catch (IOException) { }
                    if (cli.WaitForExit(1500)) return;
                }
                if (!cli.HasExited) cli.Kill(entireProcessTree: true);
                cli.WaitForExit(1500);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or AggregateException) { }
            finally { cli.Dispose(); Cleanup(); }
        });
    }
}
