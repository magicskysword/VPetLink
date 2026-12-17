using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;

namespace VPet.Plugin.VPetLink;

internal static partial class DeepSeekSetup
{
    internal sealed record BridgeInfo(bool Installed, bool Paired, bool Chat, bool Residual,
        string Directory, string Description, bool NeedsUpdate = false);
    internal sealed record Pairing(int Version, string Desktop, string Secret);
    private sealed record StatusKey(int Version, string Profile, string Secret);
    private sealed record Installation(StatusKey Status, Pairing? Chat);

    private static readonly string[] Files = ["package.json", "index.js", "chat.js", "cordis.patch.yml"];
    private static readonly string[] Managed = ["status.json", "chat.json", .. Files];
    private static string Root(bool desktop) =>
        Path.Combine(HookCache.UserRoot, "DeepSeek", desktop ? "desktop" : "web");
    internal static string BackupRoot => Path.Combine(Path.GetDirectoryName(Root(true))!, "backups");
    private static string Legacy => Path.Combine(PetData.LegacyRoot, "deepseek-desktop");
    private static string Receipt(string root) => Path.Combine(root, "installed.json");
    private static string Bridge(string root, string name) => Path.Combine(root, "deepseek", name);
    private static readonly int[] Generations = new int[2];
    internal static int Generation(bool desktop) => Volatile.Read(ref Generations[desktop ? 0 : 1]);
    private static void Invalidate(bool desktop) => Interlocked.Increment(ref Generations[desktop ? 0 : 1]);

    private static void CheckDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.LinkTarget != null || directory.Exists && !PetData.Owned(directory))
            throw new IOException(Loc.Text("DeepSeek 桥接目录需要由当前用户独立管理。"));
    }

    private static string CheckRoot(bool desktop)
    {
        var root = Root(desktop);
        CheckDirectory(Path.GetDirectoryName(Path.GetDirectoryName(root)!)!);
        CheckDirectory(Path.GetDirectoryName(root)!);
        CheckDirectory(root);
        CheckDirectory(Path.Combine(root, "deepseek"));
        return root;
    }

    private static bool Exists(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget != null || file.Exists && !PetData.Owned(file))
            throw new IOException(Loc.Text("DeepSeek 桥接文件归属异常。"));
        return file.Exists;
    }

    private static T? Read<T>(string path) where T : class =>
        Exists(path) && new FileInfo(path).Length <= 8192
            ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) : null;

    private static bool ValidKey(StatusKey? key, bool desktop) =>
        key?.Version == 1 && key.Profile == (desktop ? "desktop" : "web") && key.Secret?.Length == 44 &&
        Convert.TryFromBase64String(key.Secret, stackalloc byte[32], out int size) && size == 32;

    // 旧目录可能被用户复用。只操作已识别的安装回执、配对记录和桥接源文件。
    private static void CheckPackage(string root, bool desktop, bool legacy = false)
    {
        static IOException Conflict(string file) => new(Loc.Format($"无法确认 {file} 属于萝莉链接，请检查同名文件。"));
        var receipt = Receipt(root);
        var installed = legacy ? null : Read<Installation>(receipt);
        var chat = legacy ? Read<Pairing>(receipt) : installed?.Chat;
        if (Exists(receipt) && (legacy ? !ValidChat(chat) : !ValidKey(installed?.Status, desktop) ||
            chat != null && (!desktop || !ValidChat(chat)))) throw Conflict("installed.json");
        foreach (string name in Managed)
        {
            var path = Bridge(root, name);
            if (!Exists(path)) continue;
            if (new FileInfo(path).Length > 1024 * 1024) throw Conflict(name);
            var text = File.ReadAllText(path);
            bool owned = name switch
            {
                "package.json" => JsonSerializer.Deserialize<JsonElement>(text) is { ValueKind: JsonValueKind.Object } pkg &&
                    pkg.TryGetProperty("name", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == "dsh-vpetlink",
                "index.js" => text.Contains("export const name = 'vpetlink'") && text.Contains(@"\\.\pipe\VPetLink.DeepSeek"),
                "chat.js" => text.Contains("export function attachDesktopChat(") && text.Contains(@"\\.\pipe\VPetLink.DeepSeek.Chat"),
                "cordis.patch.yml" => text.ReplaceLineEndings("\n").Trim() == "- insert:\n    - id: vpetlink\n      name: dsh-vpetlink",
                "status.json" => !legacy && Read<StatusKey>(path) is { } key && ValidKey(key, desktop) &&
                    (installed == null || installed.Status == key),
                "chat.json" => desktop && Read<Pairing>(path) is { } saved && ValidChat(saved) &&
                    (!Exists(receipt) || saved == chat),
                _ => false
            };
            if (!owned) throw Conflict(name);
        }
    }

    private static bool ValidChat(Pairing? pairing) =>
        pairing?.Version == 1 && Guid.TryParseExact(pairing.Secret, "N", out _) &&
        !string.IsNullOrEmpty(pairing.Desktop) && Path.IsPathFullyQualified(pairing.Desktop) &&
        !pairing.Desktop.StartsWith(@"\\", StringComparison.Ordinal) &&
        DesktopExe.Equals(Path.GetFileName(pairing.Desktop), StringComparison.OrdinalIgnoreCase);

    private static Pairing? LegacyPairing()
    {
        try
        {
            if (!PetData.LegacyAvailable || !Directory.Exists(Legacy)) return null;
            CheckDirectory(Legacy);
            CheckDirectory(Path.Combine(Legacy, "deepseek"));
            var old = Read<Pairing>(Receipt(Legacy));
            return ValidChat(old) && old == Read<Pairing>(Bridge(Legacy, "chat.json")) ? old : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal static Pairing? ReadPairing()
    {
        try
        {
            var root = CheckRoot(true);
            bool current = Exists(Receipt(root));
            var chat = current ? Read<Installation>(Receipt(root))?.Chat : LegacyPairing();
            if (chat == null || current && (!ValidChat(chat) || chat != Read<Pairing>(Bridge(root, "chat.json")))) return null;
            return File.Exists(chat.Desktop) ? chat : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal static bool ChatInstalled => ReadPairing() != null;

    internal static byte[]? StatusSecret(bool desktop)
    {
        try
        {
            var root = CheckRoot(desktop);
            var key = Read<Installation>(Receipt(root))?.Status;
            if (key == null || !ValidKey(key, desktop) || key != Read<StatusKey>(Bridge(root, "status.json"))) return null;
            return Convert.FromBase64String(key.Secret);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or FormatException) { return null; }
    }

    // 这里只读取本插件的安装结果，DSH 中的实际启用情况仍由连接事件确认。
    internal static BridgeInfo Inspect(bool desktop)
    {
        string root = Root(desktop);
        try
        {
            CheckRoot(desktop);
            CheckPackage(root, desktop);
            bool legacy = desktop && LegacyPairing() != null;
            if (!Exists(Receipt(root)))
            {
                bool residual = Managed.Any(name => Exists(Bridge(root, name)));
                if (legacy) return new(true, false, ChatInstalled, true, residual ? root : Legacy, Loc.Text("旧版对话桥 · 重新安装后可显示标题"));
                return new(false, false, false, residual, root,
                    residual ? Loc.Text("有残留桥接文件，请核对 DSH 插件列表") : Loc.Text("未配对 · 显示标题需在高级连接设置中安装并绑定"));
            }
            var installed = Read<Installation>(Receipt(root));
            bool paired = StatusSecret(desktop) != null && Files.All(name => Exists(Bridge(root, name)));
            bool chat = desktop && ChatInstalled;
            bool incomplete = !paired || (installed?.Chat != null) != chat;
            bool needsUpdate = false;
            string summary = incomplete ? Loc.Text("桥接文件或配对异常，请重新安装") : chat ? Loc.Text("已配对 · 状态与对话") : Loc.Text("已配对 · 仅状态");
            if (paired)
            {
                using var manifest = JsonDocument.Parse(File.ReadAllBytes(Bridge(root, "package.json")));
                if (manifest.RootElement.TryGetProperty("version", out var field) &&
                    field.ValueKind == JsonValueKind.String && Version.TryParse(field.GetString(), out var version))
                {
                    needsUpdate = version < new Version(0, 4, 1);
                    summary += needsUpdate ? Loc.Format($" · {version}，请更新以同步改名") : $" · {version}";
                }
            }
            return new(installed?.Status != null, paired, chat, incomplete || legacy, root,
                legacy ? summary + Loc.Text(" · 含旧版记录") : summary, needsUpdate || incomplete);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new(false, false, false, true, root, Loc.Text("无法读取桥接记录，请检查目录和权限"));
        }
    }

    private static void PrivateDirectory(string root)
    {
        CheckDirectory(root);
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(true, false);
        using var user = WindowsIdentity.GetCurrent();
        access.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).Create(access);
        CheckDirectory(root);
    }

    private static FileStream Acquire(bool desktop)
    {
        PetData.RequireSharedWrite();
        string root = CheckRoot(desktop);
        PrivateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "deepseek"));
        CheckRoot(desktop);
        CheckPackage(root, desktop);
        return new FileStream(Path.Combine(root, ".updating"), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static void ClearLocal(bool desktop)
    {
        using var lease = Acquire(desktop);
        if (!InspectRegistration(desktop).CanClearLocal)
            throw new IOException(Loc.Text("无法确认 DSH 已解除注册，已保留本机桥接。"));
        ClearFiles(desktop);
    }

    internal static bool HasLegacy => LegacyPairing() != null && StatusSecret(true) != null;

    internal static void ClearLegacy()
    {
        using var lease = Acquire(true);
        if (!HasLegacy || !InspectRegistration(true).UsesLocal)
            throw new IOException(Loc.Text("请先确认桌面版已迁移至本机桥接。"));
        Archive(Legacy, true, legacy: true);
    }

    private static void Archive(string root, bool desktop, bool legacy = false)
    {
        CheckPackage(root, desktop, legacy);
        var files = Managed.Select(name => Bridge(root, name)).Append(Receipt(root)).Where(Exists).ToArray();
        if (files.Length == 0) return;
        if (InspectRegistration(!desktop).Kind == RegistrationKind.Unknown)
            throw new IOException(Loc.Text("无法排除另一版 DSH 引用此目录，已保留桥接文件。请检查两版注册后再清理。"));
        PrivateDirectory(BackupRoot);
        string profile = legacy ? "legacy" : desktop ? "desktop" : "web";
        var target = Path.Combine(BackupRoot, $"{profile}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(target, "deepseek"));
        string Backup(string file) => Path.Combine(target, Path.GetRelativePath(root, file));
        int moved = 0;
        try
        {
            foreach (var file in files)
            {
                File.Move(file, Backup(file));
                moved++;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            bool restored = true;
            foreach (var file in files.Take(moved).Reverse())
            {
                try { File.Move(Backup(file), file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { restored = false; }
            }
            throw new IOException(restored ? Loc.Text("桥接文件未能归档，请退出 DeepSeek Harness 后重试。")
                : Loc.Format($"部分桥接文件已归档，请核对备份目录 {target}。"), error);
        }
    }

    private static void ClearFiles(bool desktop)
    {
        try
        {
            if (desktop && LegacyPairing() != null) Archive(Legacy, true, legacy: true);
            Archive(CheckRoot(desktop), desktop);
        }
        finally { Invalidate(desktop); }
    }

    // DSH 会链接本地包目录。相对位置保持不变，只在命令成功后发布新回执。
    private sealed class Stage(bool desktop) : IDisposable
    {
        private readonly string _root = Root(desktop);
        private readonly Dictionary<string, byte[]?> _before = new();
        private Installation? _installation;

        private static void Replace(string path, byte[]? bytes)
        {
            if (bytes == null)
            {
                if (Exists(path)) File.Delete(path);
                return;
            }
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(bytes);
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }

        private void StageFile(string name, byte[]? bytes)
        {
            var path = Bridge(_root, name);
            bool existing = Exists(path);
            if (existing && new FileInfo(path).Length > 1024 * 1024) throw new IOException(Loc.Text("DeepSeek 桥接文件大小异常。"));
            var before = existing ? File.ReadAllBytes(path) : null;
            Replace(path, bytes);
            _before.Add(path, before);
        }

        internal void Prepare(string? exe)
        {
            _ = Exists(Receipt(_root));
            var status = new StatusKey(1, desktop ? "desktop" : "web", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            var chat = exe == null ? null : new Pairing(1, exe, Guid.NewGuid().ToString("N"));
            _installation = new(status, chat);
            foreach (string name in Files) StageFile(name, File.ReadAllBytes(Path.Combine(Package, name)));
            StageFile("status.json", JsonSerializer.SerializeToUtf8Bytes(status));
            StageFile("chat.json", chat == null ? null : JsonSerializer.SerializeToUtf8Bytes(chat));
        }

        internal void Commit()
        {
            CheckRoot(desktop);
            Replace(Receipt(_root), JsonSerializer.SerializeToUtf8Bytes(_installation));
            _before.Clear();
            Invalidate(desktop);
        }

        public void Dispose()
        {
            if (_before.Count == 0) return;
            CheckRoot(desktop);
            Exception? error = null;
            foreach (var (path, contents) in _before)
            {
                try { Replace(path, contents); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { error ??= e; }
            }
            if (error != null) throw new IOException(Loc.Text("桥接文件未能完全恢复，请退出 DeepSeek Harness 后重新安装。"), error);
        }
    }
}
