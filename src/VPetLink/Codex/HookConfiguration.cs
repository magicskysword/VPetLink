using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VPet.Plugin.VPetLink;

internal static class HookConfiguration
{
    internal static readonly string[] Events =
    [
        "UserPromptSubmit", "PermissionRequest", "PostToolUse", "Stop",
        "Interrupt", "SubagentStart", "SubagentStop", "SessionEnd"
    ];

    internal static bool ValidChannel(string channel) =>
        channel is { Length: >= 1 and <= 40 } && channel.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static string Command(string relay, string? channel, string? host)
    {
        RequirePath(relay, "VPetLink.Hooks.dll");
        if (channel != null && !ValidChannel(channel)) throw new InvalidDataException(Loc.Text("Hooks 通道名无效。"));
        string executable = "dotnet";
        if (host != null)
        {
            RequirePath(host, "dotnet.exe");
            // 保留盘符和首个目录分隔符，使带空格的可执行路径在 PowerShell 和 cmd 中都能直接调用。
            if (!char.IsAsciiLetter(host[0]) || host[1] != ':')
                throw new InvalidDataException(Loc.Text("转发工具需要本机的 dotnet.exe。"));
            executable = host[..3] + "\"" + host[3..] + "\"";
        }
        return $"{executable} \"{relay}\" " + (channel == null ? "--antigravity" : $"-- \"{channel}\"");
    }

    private static void RequirePath(string path, string name)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(['"', '\r', '\n', '\0', '%', '$', (char)96]) >= 0 ||
            !string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Loc.Format($"当前 {name} 路径无法安全用于钩子命令。"));
    }

    internal sealed record MatchInfo(string Event, string Channel, string Relay, string Command, bool Standard,
        JsonObject Group, JsonObject Handler);

    internal static JsonObject Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json) as JsonObject ?? throw InvalidStructure();

    private const string Name = "VPetLink.Hooks.dll";

    // 只识别转发器生成的独立命令行。额外参数、自定义命令或匹配条件留给用户处理。
    internal static (string Relay, string Channel)? ParseCommand(string command, bool antigravity)
    {
        var args = antigravity ? @"\s+--antigravity" : """(?:\s+(?:--\s+)?(?<q>["']?)(?<channel>[a-zA-Z0-9_-]{1,40})\k<q>)?""";
        var match = Regex.Match(command,
            """^\s*(?:dotnet(?:\.exe)?|[a-z]:\\"(?:[^"\r\n]*?\\)?dotnet\.exe")\s+"(?<path>[^"\r\n]*?VPetLink\.Hooks\.dll)["]""" +
            args + @"\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        if (!match.Success) return null;
        string path = match.Groups["path"].Value;
        if (!Path.IsPathFullyQualified(path) || !Path.GetFileName(path).Equals(Name, StringComparison.OrdinalIgnoreCase))
            return null;
        return (path, match.Groups["channel"].Success ? match.Groups["channel"].Value : "default");
    }

    internal static List<MatchInfo> Scan(JsonObject root)
    {
        var entries = new List<MatchInfo>();
        if (!root.ContainsKey("hooks")) return entries;
        var hooks = root["hooks"] as JsonObject ?? throw InvalidStructure();
        foreach (var (name, node) in hooks)
        {
            var groups = node as JsonArray ?? throw InvalidStructure();
            foreach (var item in groups)
            {
                if (item is not JsonObject group || group["hooks"] is not JsonArray handlers) throw InvalidStructure();
                foreach (var entry in handlers)
                {
                    if (entry is not JsonObject handler) throw InvalidStructure();
                    string command = handler["command"]?.GetValue<string>() ?? "";
                    string? windows = handler["commandWindows"]?.GetValue<string>();
                    if (!command.Contains(Name, StringComparison.OrdinalIgnoreCase) &&
                        windows?.Contains(Name, StringComparison.OrdinalIgnoreCase) != true) continue;
                    var match = ParseCommand(command, false);
                    bool standard = match.HasValue && Events.Contains(name) && group.Count == 1 &&
                        handler.Count == 3 && handler["type"]?.GetValue<string>() == "command" &&
                        handler["timeout"]?.GetValueKind() == JsonValueKind.Number &&
                        handler["timeout"]?.ToString() == "2" && windows == null;
                    entries.Add(new(name, match?.Channel ?? "", match?.Relay ?? "", command, standard, group, handler));
                }
            }
        }
        return entries;
    }

    internal static string Merge(string? existingJson, string relayDll, string channel, out int added) =>
        Edit(Parse(existingJson), relayDll, channel, null, false, null, out added) ?? existingJson ?? "";

    internal static string? Edit(JsonObject root, string relay, string channel, string? host, bool remove,
        Func<string, bool>? owns, out int changed)
    {
        changed = 0;
        if (!ValidChannel(channel)) throw new InvalidDataException(Loc.Text("Hooks 通道名无效。"));
        var target = remove ? "" : Command(relay, channel, host);
        var entries = Scan(root).Where(m => m.Channel.Length == 0 ||
            channel.Equals(m.Channel, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Any(m => !m.Standard || !(owns?.Invoke(m.Relay) ??
            m.Relay.Equals(relay, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException(Loc.Text("存在自定义或其他路径的转发命令，请先核对 hooks.json。"));

        if (!root.ContainsKey("hooks")) root["hooks"] = new JsonObject();
        var hooks = root["hooks"]!.AsObject();
        var found = new HashSet<string>();
        foreach (var entry in entries)
        {
            if (!remove && found.Add(entry.Event))
            {
                if (entry.Command == target) continue;
                entry.Handler["command"] = target;
            }
            else
            {
                var groups = hooks[entry.Event]!.AsArray();
                var handlers = entry.Group["hooks"]!.AsArray();
                handlers.Remove(entry.Handler);
                if (handlers.Count == 0) groups.Remove(entry.Group);
                if (groups.Count == 0) hooks.Remove(entry.Event);
            }
            changed++;
        }
        if (!remove)
        {
            foreach (string name in Events.Except(found))
            {
                if (!hooks.ContainsKey(name)) hooks[name] = new JsonArray();
                var handler = new JsonObject { ["type"] = "command", ["command"] = target, ["timeout"] = 2 };
                hooks[name]!.AsArray().Add(new JsonObject { ["hooks"] = new JsonArray(handler) });
                changed++;
            }
        }
        return changed == 0 ? null : root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static InvalidDataException InvalidStructure() => new(Loc.Text("hooks.json 格式无效，请检查事件分组和处理器。"));
}
