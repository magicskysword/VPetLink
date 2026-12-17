using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal static class RelayRuntime
{
    private static readonly string[] Parts = ["deps.json", "runtimeconfig.json", "dll"];
    private static volatile string? _verified;
    private static IEnumerable<string> Files(string relay) => Parts.Select(part => Path.ChangeExtension(relay, part));

    internal static bool Installed => Files(HookSetup.Relay).Any(File.Exists);

    internal static bool Current(string relay)
    {
        try
        {
            if (!Files(relay).All(File.Exists)) return false;
            var installed = AssemblyName.GetAssemblyName(relay);
            var source = AssemblyName.GetAssemblyName(HookSetup.BundledRelay);
            return installed.Name == source.Name && installed.Version is { } version &&
                version.Major == source.Version?.Major && version.Minor == source.Version.Minor &&
                version >= source.Version;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IEnumerable<string> Candidates()
    {
        string?[] roots =
        [
            Path.GetDirectoryName(_verified),
            Environment.GetEnvironmentVariable("DOTNET_ROOT_" + RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()),
            Environment.Is64BitProcess ? null : Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)"),
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"),
            .. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        ];
        return roots.Select(p => p?.Trim().Trim('"')).Where(p => p is { Length: >= 3 } &&
                char.IsAsciiLetter(p[0]) && p[1] == ':' && Path.IsPathFullyQualified(p))
            .Select(p => Path.GetFullPath(Path.Combine(p!, "dotnet.exe")))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists);
    }

    internal static string Resolve()
    {
        RequireBundle(HookSetup.BundledRelay);
        return Candidates().FirstOrDefault() ?? throw new IOException(Loc.Text("未找到 dotnet.exe，请检查本机的 .NET 8 或更新运行时。"));
    }

    private static void RequireBundle(string relay)
    {
        if (!Files(relay).All(File.Exists)) throw new IOException(Loc.Text("转发工具不完整，请检查萝莉链接的安装或修复钩子。"));
    }

    internal static string Check(string relay) => CheckAsync(relay, CancellationToken.None).GetAwaiter().GetResult();

    internal static async Task<string> CheckAsync(string relay, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireBundle(relay);
        var version = AssemblyName.GetAssemblyName(relay).Version;
        bool found = false;
        foreach (var host in Candidates())
        {
            token.ThrowIfCancellationRequested();
            found = true;
            var start = new ProcessStartInfo(host)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(relay)!,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                ArgumentList = { relay, "--self-test" }
            };
            try
            {
                using var child = Process.Start(start);
                if (child == null) continue;
                child.StandardInput.Close();
                var output = child.StandardOutput.ReadToEndAsync();
                var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
                try
                {
                    // 子进程退出后输出管道仍可能被占用，读取也要受同一个超时限制。
                    await Task.WhenAll(child.WaitForExitAsync(), output, errors)
                        .WaitAsync(TimeSpan.FromMilliseconds(3500), token).ConfigureAwait(false);
                    if (child.ExitCode == 0 && output.Result.Trim() == "VPetLink.Hooks " + version)
                        return _verified = host;
                }
                finally
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                }
            }
            catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException or TimeoutException) { }
        }
        token.ThrowIfCancellationRequested();
        if (!found) throw new IOException(Loc.Text("未找到 dotnet.exe，请检查本机的 .NET 8 或更新运行时。"));
        throw new IOException(Loc.Text("转发工具启动自检失败，请检查 .NET 8 或更新运行时和插件文件。"));
    }

    // 配置与共用副本要一起处理，避免另一只桌宠刚写入配置就被移走组件。
    internal static T Exclusive<T>(Func<T> action)
    {
        PetData.RequireSharedWrite();
        using var mutex = new Mutex(false, @"Local\VPetLink.Hooks.Maintenance");
        try { if (!mutex.WaitOne(6000)) throw new IOException(Loc.Text("其他桌宠正在维护钩子，请稍后重试。")); }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    private static void EnsureDirectory(string path)
    {
        if (Directory.CreateDirectory(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(Loc.Text("联动工具目录不能是链接。"));
    }

    private static string BackupFolder()
    {
        EnsureDirectory(HookCache.UserRoot);
        string path = Path.Combine(HookCache.UserRoot, $"relay-backup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        EnsureDirectory(path);
        return path;
    }

    internal static bool Install()
    {
        PetData.RequireSharedWrite();
        string target = HookSetup.Relay;
        EnsureDirectory(HookCache.UserRoot);
        EnsureDirectory(Path.GetDirectoryName(target)!);
        if (Current(target))
        {
            try { Check(target); return false; }
            catch (IOException) { }
        }

        string? backup = Installed ? BackupFolder() : null;
        var updated = new Stack<(string File, string? Previous)>();
        try
        {
            foreach (var source in Files(HookSetup.BundledRelay))
            {
                string file = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileName(source));
                string staging = file + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(source, staging);
                    string? previous = null;
                    if (File.Exists(file))
                    {
                        previous = Path.Combine(backup!, Path.GetFileName(file));
                        File.Replace(staging, file, previous);
                    }
                    else File.Move(staging, file);
                    updated.Push((file, previous));
                }
                finally { if (File.Exists(staging)) File.Delete(staging); }
            }
            Check(target);
            return true;
        }
        catch
        {
            foreach (var (file, previous) in updated)
                if (previous == null) File.Delete(file);
                else File.Move(previous, file, true);
            throw;
        }
    }

    internal static string? Retire() => Exclusive<string?>(() =>
    {
        if (!Installed) return null;
        if (HookSetup.Inspect().Any(h => !h.CanEdit || h.Relay.Contains(HookSetup.Relay, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(Loc.Text("仍有钩子引用此副本或无法确认配置，请先检查并清理关联。"));
        EnsureDirectory(HookCache.UserRoot);
        EnsureDirectory(Path.GetDirectoryName(HookSetup.Relay)!);
        string backup = BackupFolder();
        var moved = new Stack<string>();
        try
        {
            foreach (string file in Files(HookSetup.Relay).Where(File.Exists))
            {
                File.Move(file, Path.Combine(backup, Path.GetFileName(file)));
                moved.Push(file);
            }
        }
        catch
        {
            foreach (string file in moved) File.Move(Path.Combine(backup, Path.GetFileName(file)), file);
            throw;
        }
        return backup;
    });
}
