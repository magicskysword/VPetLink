using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VPet.Plugin.VPetLink;

internal static class AntigravitySetup
{
    private const string Group = "vpetlink";
    private static readonly Binding Binding = new(SourceKind.Antigravity, "");

    internal static string UserFile() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config", "hooks.json");

    private static JsonObject Definition(string command)
    {
        JsonObject Handler() => new() { ["type"] = "command", ["command"] = command, ["timeout"] = 2 };
        JsonObject Question() => new() { ["matcher"] = "ask_question", ["hooks"] = new JsonArray(Handler()) };
        return new JsonObject
        {
            ["PreInvocation"] = new JsonArray(Handler()),
            ["PreToolUse"] = new JsonArray(Question()),
            ["PostToolUse"] = new JsonArray(Question()),
            ["Stop"] = new JsonArray(Handler())
        };
    }

    internal static HookInstall? Inspect(string file, JsonObject root)
    {
        if (!root.TryGetPropertyValue(Group, out var previous)) return null;
        var group = previous?.DeepClone() as JsonObject;
        string? command = group?["PreInvocation"] is JsonArray { Count: > 0 } handlers &&
            handlers[0] is JsonObject entry ? entry["command"]?.GetValue<string>() : null;
        string path = command == null ? "" : HookConfiguration.ParseCommand(command, true)?.Relay ?? "";
        bool enabled = group?["enabled"]?.GetValue<bool>() ?? true;
        group?.Remove("enabled");
        bool editable = command != null && HookSetup.Owns(path) && JsonNode.DeepEquals(group, Definition(command));
        return HookSetup.Describe(Binding, file, path, editable ? 4 : 0, editable, enabled, command);
    }

    internal static string Check()
    {
        string file = UserFile();
        var item = Inspect(file, HookConfiguration.Parse(HookFile.Read(file)));
        if (item == null) return Loc.Text("未找到 vpetlink 分组。请在连接设置中配置 Antigravity。");
        if (!item.CanEdit || item.NeedsRepair) return item.Status + Loc.Text("，请检查 Antigravity 钩子配置。");
        RelayRuntime.Check(HookSetup.Relay);
        return Loc.Text("转发工具自检通过，钩子配置完整。请等待一次实际任务来验证连接。");
    }

    internal static string? Edit(string file, JsonObject root, string? host, bool remove)
    {
        if (Inspect(file, root) is { CanEdit: false })
            throw new InvalidDataException(Loc.Text("Antigravity 中已有自定义 vpetlink 分组，请先核对 hooks.json。"));
        if (remove)
        {
            if (!root.Remove(Group)) return null;
        }
        else
        {
            var group = Definition(HookConfiguration.Command(HookSetup.Relay, null, host));
            if (JsonNode.DeepEquals(root[Group], group)) return null;
            root[Group] = group;
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
