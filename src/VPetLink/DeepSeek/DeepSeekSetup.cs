using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace VPet.Plugin.VPetLink;

internal static partial class DeepSeekSetup
{
    private const string DesktopCommand = @"resources\runtime\cli\bin\dsh.cmd";
    private const string DesktopExe = "DeepSeek Harness.exe";
    private const string DesktopEntry = @"resources\app.asar\dsh\node_modules\@deepseek-ai\dsh-desktop-host\lib\cli.js";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\1bf39983-50d0-5fe0-9ef4-cece76f67c5e";

    internal static string Package => Path.Combine(
        Path.GetDirectoryName(typeof(DeepSeekSetup).Assembly.Location)!, "deepseek");

    internal static string? FindCommand(bool desktop)
    {
        if (desktop)
        {
            // Windows 安装器允许自定义目录，桌面版和 npm 版可以共存。
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using var key = hive.OpenSubKey(UninstallKey);
                    if (key?.GetValue("DisplayName") is "DeepSeek Harness" &&
                        key.GetValue("InstallLocation") is string folder &&
                        DesktopLauncher(Path.Combine(folder, DesktopExe)) is { } command) return command;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
            }
        }
        foreach (var item in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string folder = item.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder)) continue;
            string path = Path.Combine(folder, "dsh.cmd");
            if (IsCommand(path, desktop)) return path;
        }
        if (!desktop) return null;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string folder in new[] { Path.Combine(home, "Programs"), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            if (DesktopLauncher(Path.Combine(folder, "DeepSeek Harness", DesktopExe)) is { } command) return command;
        }
        return null;
    }

    private static string? DesktopLauncher(string exe)
    {
        if (!Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(exe), DesktopExe, StringComparison.OrdinalIgnoreCase) || !File.Exists(exe)) return null;
        string root = Path.GetDirectoryName(exe)!;
        string command = Path.Combine(root, DesktopCommand);
        if (IsCommand(command, true)) return command;

        // 部分 Windows 安装包只有 ASAR 中的桌面 CLI 和配套的 pnpm。
        if (!File.Exists(Path.Combine(root, @"resources\app.asar")) ||
            !File.Exists(Path.Combine(root, @"resources\runtime\primary-runtime\dependencies\pnpm\bin\pnpm.mjs")) ||
            FileVersionInfo.GetVersionInfo(exe).ProductName != "DeepSeek Harness") return null;
        return exe;
    }

    private static bool IsCommand(string path, bool desktop)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(path), "dsh.cmd", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16384) return false;
            string shim = File.ReadAllText(path).Replace('/', '\\');
            if (path.EndsWith(@"\" + DesktopCommand, StringComparison.OrdinalIgnoreCase))
            {
                string root = path[..^DesktopCommand.Length];
                return desktop && File.Exists(Path.Combine(root, DesktopExe)) && File.Exists(Path.Combine(root, @"resources\app.asar")) &&
                    shim.Contains(@"@deepseek-ai\dsh-desktop-host\lib\cli.js", StringComparison.OrdinalIgnoreCase);
            }
            return !desktop && shim.Contains(@"@deepseek-ai\dsh\lib\bin.js", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static async Task UpdateAsync(string commandPath, bool desktop, bool remove, CancellationToken token = default,
        bool chat = false)
    {
        token.ThrowIfCancellationRequested();
        PetData.RequireSharedWrite();
        if (!Path.IsPathFullyQualified(commandPath)) throw new InvalidDataException(Loc.Text("请选择 DeepSeek Harness 的安装路径。"));
        string path = Path.GetFullPath(commandPath);
        if (desktop && string.Equals(Path.GetFileName(path), DesktopExe, StringComparison.OrdinalIgnoreCase))
            path = DesktopLauncher(path) ?? throw new InvalidDataException(Loc.Text("找不到桌面版的插件管理工具，请检查 DeepSeek Harness 安装是否完整。"));
        bool bundled = desktop && string.Equals(Path.GetFileName(path), DesktopExe, StringComparison.OrdinalIgnoreCase);
        if (!bundled && !IsCommand(path, desktop))
            throw new InvalidDataException(desktop ? Loc.Text("请选择桌面版 DeepSeek Harness.exe 或随附的 dsh.cmd。") : Loc.Text("请选择 DeepSeek Harness 的 dsh.cmd。"));
        if (!remove)
            foreach (string file in Files)
                if (!File.Exists(Path.Combine(Package, file))) throw new FileNotFoundException(Loc.Text("缺少 DeepSeek Harness 桥接文件，请重新安装萝莉链接。"));

        string profile = desktop ? "desktop" : "web";
        string action = remove ? "remove" : "add";
        string package = remove ? "dsh-vpetlink" : "./deepseek";
        using var lease = Acquire(desktop);
        var registration = InspectRegistration(desktop);
        if (remove ? !registration.CanRemove : !registration.CanInstall)
            throw new IOException(registration.Description + Loc.Text("。请刷新清理页后重试。"));
        string directory = Root(desktop);
        var start = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        };
        if (bundled)
        {
            start.FileName = path;
            start.Environment["ELECTRON_RUN_AS_NODE"] = "1";
            start.Environment["DSH_DESKTOP_NODE_EXECUTABLE"] = path;
            start.ArgumentList.Add("--expose-internals");
            start.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(path)!, DesktopEntry));
            foreach (string argument in new[] { "plugin", "--profile", profile, action, package })
                start.ArgumentList.Add(argument);
        }
        else
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Arguments = $"/d /v:off /s /c \"\"%VPET_DSH_CLI%\" plugin --profile {profile} {action} {package}\"";
            start.Environment["VPET_DSH_CLI"] = path;
        }
        if (remove)
        {
            await RunAsync(start, desktop, token).ConfigureAwait(false);
            if (!InspectRegistration(desktop).CanClearLocal)
                throw new IOException(Loc.Text("未能确认 DSH 已解除注册，已保留桥接和绑定。请检查对应客户端的插件列表。"));
            ClearFiles(desktop);
            return;
        }

        string? exe = desktop && chat ? bundled ? path : Path.Combine(path[..^DesktopCommand.Length], DesktopExe) : null;
        using var stage = new Stage(desktop);
        stage.Prepare(exe);
        await RunAsync(start, desktop, token).ConfigureAwait(false);
        var updated = InspectRegistration(desktop);
        if (!updated.UsesLocal)
            throw new IOException(Loc.Text("DSH 尚未指向本机桥接。请核对客户端配置和 DSH_HOME。") + updated.Description);
        stage.Commit();
    }

    private static async Task RunAsync(ProcessStartInfo start, bool desktop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new IOException(Loc.Text("无法启动 DeepSeek Harness 命令。"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            token.ThrowIfCancellationRequested();
            throw new IOException(Loc.Text("DeepSeek Harness 命令已超时，请检查客户端的插件列表后再试。"));
        }
        if (child.ExitCode != 0)
            throw new IOException(desktop
                ? Loc.Format($"DeepSeek Harness 命令失败（{child.ExitCode}）。请确认桌面端已初始化且已从托盘退出。")
                : Loc.Format($"DeepSeek Harness 命令失败（{child.ExitCode}）。请检查 Web 配置和 pnpm 是否可用。"));
    }
}
