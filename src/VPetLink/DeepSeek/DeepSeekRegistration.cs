using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace VPet.Plugin.VPetLink;

internal static partial class DeepSeekSetup
{
    internal enum RegistrationKind { Missing, Current, Legacy, Broken, Unknown }

    internal sealed record Registration(RegistrationKind Kind, string Description, string Directory,
        bool CanDetach = false, bool UsesLocal = false)
    {
        internal bool Enabled => Kind is RegistrationKind.Current or RegistrationKind.Legacy;
        internal bool CanInstall => Kind != RegistrationKind.Unknown;
        internal bool CanRemove => Kind is RegistrationKind.Current or RegistrationKind.Legacy or RegistrationKind.Broken;
        internal bool CanClearLocal => Kind == RegistrationKind.Missing;
    }

    private const string BridgeName = "dsh-vpetlink";

    private static string ProfileHome()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        string? home = Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrWhiteSpace(home)) home = Path.Combine(user, ".dsh");
        else if (home == "~") home = user;
        else if (home.StartsWith("~/") || home.StartsWith(@"~\")) home = Path.Join(user, home[2..]);
        // 相对 DSH_HOME 取决于启动目录，游戏、桌面版和 Web 版可能分别解析到不同位置。
        return LocalPath(home);
    }

    private static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new IOException();
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    // Exists 遇到拒绝访问也会返回 false，不能据此推断另一个客户端已经卸载。
    private static FileAttributes? AttributesOf(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool Present(string path, bool folder = false)
    {
        if (AttributesOf(path) is not { } attrs) return false;
        if (attrs.HasFlag(FileAttributes.ReparsePoint) || attrs.HasFlag(FileAttributes.Directory) != folder)
            throw new IOException();
        return true;
    }

    private static JsonElement? Manifest(string directory)
    {
        var path = Path.Combine(directory, "package.json");
        if (!Present(path)) return null;
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 1024 * 1024) throw new IOException();
        return JsonSerializer.Deserialize<JsonElement>(stream);
    }

    private static bool LocalFiles(string root) =>
        Present(root, true) && (Present(Receipt(root)) ||
            Present(Path.Combine(root, "deepseek"), true) && Managed.Any(name => Present(Bridge(root, name))));

    private static bool LegacyTarget(string path, bool desktop)
    {
        if (path.Equals(Package, StringComparison.OrdinalIgnoreCase) ||
            desktop && path.Equals(Path.Combine(Legacy, "deepseek"), StringComparison.OrdinalIgnoreCase)) return true;
        // 从本地版迁到工坊版后，旧目录可能已经被删除。
        if (path.EndsWith(@"\mod\VPetLink\plugin\deepseek", StringComparison.OrdinalIgnoreCase)) return true;
        if (!path.EndsWith(@"\plugin\deepseek", StringComparison.OrdinalIgnoreCase)) return false;
        var mod = new DirectoryInfo(path).Parent?.Parent;
        return mod?.Parent != null && ulong.TryParse(mod.Name, out _) &&
            mod.Parent.FullName.EndsWith(@"\workshop\content\1920960", StringComparison.OrdinalIgnoreCase);
    }

    internal static Registration InspectRegistration(bool desktop)
    {
        string profile = "";
        try
        {
            var home = ProfileHome();
            var profiles = Path.Combine(home, "profiles");
            profile = Path.Combine(profiles, desktop ? "desktop" : "web");
            var modules = Path.Combine(profile, "node_modules");
            var entry = Path.Combine(modules, BridgeName);
            foreach (string folder in new[] { home, profiles, profile, modules }) Present(folder, true);
            var manifest = Manifest(profile);
            string? source = null;
            bool enabled = false;
            if (manifest is { } package)
            {
                foreach (string group in new[] { "devDependencies", "optionalDependencies", "peerDependencies" })
                    if (package.TryGetProperty(group, out var other) && other.TryGetProperty(BridgeName, out _))
                        throw new IOException();
                if (package.TryGetProperty("dependencies", out var deps) && deps.TryGetProperty(BridgeName, out var spec))
                    source = spec.GetString() ?? throw new IOException();
                enabled = package.TryGetProperty("dsh", out var dsh) && dsh.TryGetProperty("profile", out var config) &&
                    config.TryGetProperty("bundles", out var bundles) && bundles.EnumerateArray().Any(b => b.GetString() == BridgeName);
            }
            var attributes = AttributesOf(entry);
            if (source == null)
            {
                if (enabled || attributes != null) throw new IOException();
                bool residual = LocalFiles(Root(desktop)) || desktop && LocalFiles(Legacy);
                return new(RegistrationKind.Missing, residual ? Loc.Text("未注册 · 存在本机残留") : Loc.Text("未注册"), profile, !residual);
            }

            // pnpm 将 link: 记录相对于 profile 保存，符号链接则相对于 node_modules 解析。
            if (!source.StartsWith("link:", StringComparison.Ordinal) && !source.StartsWith("file:", StringComparison.Ordinal))
                throw new IOException();
            string target = LocalPath(Path.GetFullPath(source[5..], profile));
            bool current = target.Equals(Path.Combine(Root(desktop), "deepseek"), StringComparison.OrdinalIgnoreCase);
            if (!current && !LegacyTarget(target, desktop)) throw new IOException();
            if (attributes != null)
            {
                var link = new DirectoryInfo(entry).LinkTarget;
                if (link == null || !target.Equals(LocalPath(Path.GetFullPath(link, modules)), StringComparison.OrdinalIgnoreCase))
                    throw new IOException();
            }
            var installed = Present(target, true) ? Manifest(target) : null;
            if (installed is { } pkg && !(pkg.TryGetProperty("name", out var name) && name.GetString() == BridgeName &&
                pkg.TryGetProperty("main", out var main) && main.GetString() == "./index.js" &&
                pkg.TryGetProperty("dsh", out var meta) && meta.TryGetProperty("bundle", out var bundle) &&
                bundle.TryGetProperty("patch", out var patch) && patch.GetString() == "./cordis.patch.yml"))
                throw new IOException();
            if (attributes == null || installed == null || !Present(Path.Combine(target, "index.js")) ||
                !Present(Path.Combine(target, "cordis.patch.yml")))
                return new(RegistrationKind.Broken, Loc.Text("注册仍在 · 桥接缺失，请重新安装"), profile);
            if (!enabled) return new(RegistrationKind.Broken, Loc.Text("已注册但未启用 · 请在 DSH 启用"), profile, UsesLocal: current);
            return current ? new(RegistrationKind.Current, Loc.Text("已注册"), profile, UsesLocal: true)
                : new(RegistrationKind.Legacy, Loc.Text("旧版直连 · 重新安装可迁移"), profile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            return new(RegistrationKind.Unknown, Loc.Text("无法确认注册归属 · 请核对 DSH 配置和插件路径"), profile);
        }
    }
}
