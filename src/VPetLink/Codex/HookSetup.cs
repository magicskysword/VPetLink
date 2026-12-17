using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace VPet.Plugin.VPetLink;

internal sealed record HookInstall(Binding Binding, string File, string Relay, int Count, bool CanEdit,
    bool NeedsRepair, string StatusKey, string? Command = null)
{
    internal string Status => Loc.Text(StatusKey);
}

internal static class HookSetup
{
    internal static string Relay => Path.Combine(HookCache.UserRoot, "relay", "VPetLink.Hooks.dll");
    internal static string BundledRelay => Path.Combine(
        Path.GetDirectoryName(typeof(HookSetup).Assembly.Location)!, "hooks", "VPetLink.Hooks.dll");

    internal static string UserFile()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        if (!Path.IsPathFullyQualified(home))
            throw new InvalidDataException(Loc.Text("请将 CODEX_HOME 设置为绝对路径。"));
        return Path.Combine(home, "hooks.json");
    }

    // 只迁移随本插件安装的命令。独立部署的同名转发器可能仍供其他程序使用。
    internal static bool Owns(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            !path.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Equals(Relay, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(BundledRelay, StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(@"\mod\VPetLink\plugin\hooks\VPetLink.Hooks.dll", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!path.EndsWith(@"\plugin\hooks\VPetLink.Hooks.dll", StringComparison.OrdinalIgnoreCase)) return false;
        var folder = new FileInfo(path).Directory?.Parent?.Parent;
        return folder?.Name.All(char.IsAsciiDigit) == true &&
            folder.Parent?.FullName.EndsWith(@"\workshop\content\1920960", StringComparison.OrdinalIgnoreCase) == true;
    }

    internal static HookInstall Describe(Binding binding, string file, string path, int count, bool editable,
        bool complete, string? command)
    {
        HookInstall Item(bool repair, string status) => new(binding, file, path, count, editable, repair, status, command);
        if (!editable) return Item(false, "自定义配置，需手动核对");
        if (!path.Equals(Relay, StringComparison.OrdinalIgnoreCase))
            return Item(true, path.Contains('\n') ? "存在多条转发路径" :
                File.Exists(path) ? "旧路径，可迁移" : "旧路径已失效");
        if (!RelayRuntime.Current(Relay)) return Item(true, "转发工具缺失或需更新");
        if (!complete) return Item(true, "配置不完整或已停用");
        try
        {
            var channel = binding.Source == SourceKind.Hooks ? binding.Address : null;
            if (HookConfiguration.Command(Relay, channel, RelayRuntime.Resolve()) != command)
                return Item(true, "转发命令需更新");
        }
        catch (Exception e) when (e is IOException or InvalidDataException) { return Item(true, e.Message); }
        return Item(false, "配置完整");
    }

    internal static HookInstall[] Inspect() => InspectFor(null);

    internal static HookInstall[] InspectFor(SourceKind? only)
    {
        var items = new List<HookInstall>();
        void Read(SourceKind source, Func<string> fileFor)
        {
            string file = "";
            try
            {
                file = fileFor();
                string? content = HookFile.Read(file);
                if (content == null) return;
                items.AddRange(DescribeFile(source, file, HookConfiguration.Parse(content)));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or
                ArgumentException or InvalidOperationException or TimeoutException or NotSupportedException)
            {
                items.Add(new(new(source, ""), file, "", 0, false, false, "无法核对配置，请检查文件格式和权限"));
            }
        }
        if (only is null or SourceKind.Hooks) Read(SourceKind.Hooks, UserFile);
        if (only is null or SourceKind.Antigravity) Read(SourceKind.Antigravity, AntigravitySetup.UserFile);
        return items.ToArray();
    }

    private static HookInstall[] DescribeFile(SourceKind source, string file, JsonObject root)
    {
        if (source == SourceKind.Antigravity)
            return AntigravitySetup.Inspect(file, root) is { } item ? [item] : [];
        var entries = HookConfiguration.Scan(root);
        bool ambiguous = entries.Any(m => m.Channel == "");
        return entries.GroupBy(m => m.Channel, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            string path = string.Join(Environment.NewLine, group.Select(m => m.Relay).Distinct(StringComparer.OrdinalIgnoreCase));
            bool complete = group.Count() == HookConfiguration.Events.Length &&
                group.DistinctBy(m => m.Event).Count() == group.Count() && group.DistinctBy(m => m.Command).Count() == 1;
            return Describe(new(source, group.Key), file, path, group.Count(),
                !ambiguous && group.All(m => m.Standard && Owns(m.Relay)), complete, group.First().Command);
        }).ToArray();
    }

    // 只有本次新增的通道才适合在绑定失败后提供快捷清理。
    internal static HookInstall? Install(string file, Binding binding, HookInstall? repair = null) => RelayRuntime.Exclusive(() =>
    {
        if (binding.Source == SourceKind.Hooks && !Directory.Exists(Path.GetDirectoryName(file)))
            throw new DirectoryNotFoundException(Loc.Text("找不到 Codex 用户目录，请先运行一次 Codex 并检查 CODEX_HOME。"));
        HookInstall? created = null;
        HookFile.Update(file, false, existing =>
        {
            var root = HookConfiguration.Parse(existing);
            var before = DescribeFile(binding.Source, file, root).FirstOrDefault(i => BindingUsage.Matches(i.Binding, binding));
            if (repair != null && (!repair.CanEdit || before != repair))
                throw new IOException(Loc.Text("钩子内容已变化或无法自动处理，请重新检查。"));
            var host = RelayRuntime.Check(BundledRelay);
            string? next = binding.Source == SourceKind.Hooks
                ? HookConfiguration.Edit(root, Relay, binding.Address, host, false, Owns, out _)
                : AntigravitySetup.Edit(file, root, host, false);
            RelayRuntime.Install();
            if (before == null && next != null)
                created = DescribeFile(binding.Source, file, root).FirstOrDefault(i => BindingUsage.Matches(i.Binding, binding));
            return next;
        });
        return created;
    });

    internal sealed record CleanupResult(List<HookInstall> Removed, List<string> Warnings);

    internal static CleanupResult Remove(string slot, Binding[] bindings, HookInstall[] approved) => RelayRuntime.Exclusive(() =>
    {
        var result = new CleanupResult([], []);
        // 同一份 hooks.json 一次替换、一次备份。不同客户端分别报告结果。
        foreach (var group in approved.GroupBy(h => h.Binding.Source))
        {
            bool codex = group.Key == SourceKind.Hooks;
            try
            {
                string file = codex ? UserFile() : AntigravitySetup.UserFile();
                var usage = BindingUsage.Read(slot, bindings);
                var targets = group.Distinct().ToArray();
                bool changed = HookFile.Update(file, true, existing =>
                {
                    var root = HookConfiguration.Parse(existing);
                    var current = DescribeFile(group.Key, file, root);
                    if (targets.Any(h => !h.CanEdit || !current.Contains(h) || !usage.Describe(slot, h.Binding).CanRemove))
                        throw new IOException(Loc.Text("配置或占用已变化，请重新检查。"));
                    if (!codex) return AntigravitySetup.Edit(file, root, null, true);
                    string? next = null;
                    foreach (var item in targets)
                        next = HookConfiguration.Edit(root, Relay, item.Binding.Address, null, true, Owns, out _);
                    return next;
                });
                if (!changed) throw new IOException(Loc.Text("未找到已确认的钩子，请重新检查。"));
                result.Removed.AddRange(targets);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                System.Text.Json.JsonException or ArgumentException or InvalidOperationException or TimeoutException or NotSupportedException)
            {
                result.Warnings.Add((codex ? "Codex" : "Antigravity") + Loc.Text(" 未清理。") + ex.Message);
            }
        }
        return result;
    });
}
