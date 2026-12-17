using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

// 共享服务在管道上使用 WebSocket，本机检查使用独立 App Server 的逐行 JSON。
internal sealed class CodexProxyStream : Stream
{
    private readonly Process _process;
    private readonly Stream _input;
    private readonly Stream _output;
    private int _disposed;

    internal CodexProxyStream() : this(FindCli(false)) { }

    internal static CodexProxyStream OpenInspector(string directory)
    {
        var start = new ProcessStartInfo(FindExecutable()) { WorkingDirectory = directory };
        foreach (var arg in new[] { "app-server", "--listen", "stdio://", "-c", "analytics.enabled=false",
            "-c", "check_for_update_on_startup=false" })
            start.ArgumentList.Add(arg);
        return new(start);
    }

    private CodexProxyStream(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        _process = Process.Start(start) ?? throw new IOException(Loc.Text("无法启动 Codex 代理。"));
        _input = _process.StandardInput.BaseStream;
        _output = _process.StandardOutput.BaseStream;
        _process.BeginErrorReadLine();
    }

    internal void FinishInspection()
    {
        _input.Close();
        // CLI 退出后后台组件仍可能持有 stderr，限时等待进程本身，保留已收到的查询结果。
        _process.WaitForExit(350);
    }

    internal static string FindExecutable() => FindCli(true).FileName;

    private static ProcessStartInfo FindCli(bool executableOnly)
    {
        // Windows 默认也搜索当前目录。只接受 PATH 中的绝对目录或系统注册的商店包。
        string? npm = null;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var path = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                continue;
            var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (dir.Equals(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase) ||
                dir.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
                continue;

            var exe = Path.Combine(dir, "codex.exe");
            if (File.Exists(exe))
                return new ProcessStartInfo(exe, "app-server proxy") { WorkingDirectory = dir };
            var hasCmd = File.Exists(Path.Combine(dir, "codex.cmd"));
            if ((hasCmd || File.Exists(Path.Combine(dir, "codex.ps1"))) && CodexCli.FindNpm(dir) is { } native)
                return new ProcessStartInfo(native, "app-server proxy") { WorkingDirectory = dir };
            if (!executableOnly && npm == null && hasCmd)
                npm = dir;
        }

        if (CodexCli.FindStore() is { } store)
            return new ProcessStartInfo(store, "app-server proxy") { WorkingDirectory = Path.GetDirectoryName(store)! };
        if (npm != null)
            return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                @"/d /q /c .\codex.cmd app-server proxy") { WorkingDirectory = npm };
        if (executableOnly)
            throw new FileNotFoundException(Loc.Text("未找到 Codex CLI。请安装或更新 Codex 桌面版或 npm 的 @openai/codex，再重新启动游戏。"));
        throw new FileNotFoundException(Loc.Text("请将 Codex CLI 加入 PATH，或填写本机 WebSocket 地址。"));
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => _input.Flush();
    public override int Read(byte[] buffer, int offset, int count) => _output.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        => _output.ReadAsync(buffer, token);
    public override void Write(byte[] buffer, int offset, int count)
    {
        _input.Write(buffer, offset, count);
        _input.Flush();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        await _input.WriteAsync(buffer, token).ConfigureAwait(false);
        await _input.FlushAsync(token).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            // 关闭自己的转发进程即可唤醒阻塞在匿名管道上的读取。
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            catch (AggregateException) { }
            try { _input.Dispose(); }
            catch (IOException) { }
            _output.Dispose();
            _process.Dispose();
        }
        base.Dispose(disposing);
    }
}
