using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace VPet.Plugin.VPetLink;

internal sealed class BindingUsage
{
    private readonly Dictionary<string, Binding[]> _slots = new(StringComparer.OrdinalIgnoreCase);
    internal bool Incomplete { get; private set; }
    internal IEnumerable<Binding> ChannelsFor(SourceKind source, IEnumerable<Binding> recent) =>
        _slots.Values.SelectMany(list => list).Concat(recent)
            .Where(b => b.Source == source).DistinctBy(b => b.Address, StringComparer.OrdinalIgnoreCase);

    internal static BindingUsage Read(string current, Binding[] bindings)
    {
        var result = new BindingUsage();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        result._slots[current] = bindings;
        void ReadFolder(string path, bool old)
        {
            if (!Directory.Exists(path)) return;
            if (new DirectoryInfo(path).LinkTarget != null) { result.Incomplete = true; return; }
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("settings*.json"))
            {
                string slot = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(file.Name)["settings".Length..]);
                if (slot.Equals(current, StringComparison.OrdinalIgnoreCase) || !seen.Add(slot)) continue;
                try
                {
                    if (old && !PetData.Owned(file)) continue;
                    if (file.LinkTarget != null || file.Length > 1024 * 1024) { result.Incomplete = true; continue; }
                    result._slots[slot] = LinkSettings.Parse(File.ReadAllText(file.FullName)).Bindings;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                    or JsonException or ArgumentException or NotSupportedException)
                {
                    result.Incomplete = true;
                }
            }
        }
        ReadFolder(PetData.Root, false);
        if (PetData.LegacyAvailable) ReadFolder(PetData.LegacyRoot, true);
        return result;
    }

    internal static bool Matches(Binding? actual, Binding expected) =>
        actual?.Source == expected.Source && actual.Address.Equals(expected.Address, StringComparison.OrdinalIgnoreCase);

    internal (string Label, bool CanRemove) Describe(string current, Binding binding)
    {
        var users = _slots.Where(p => p.Value.Any(b => Matches(b, binding))).Select(p => p.Key).ToArray();
        bool own = users.Contains(current, StringComparer.OrdinalIgnoreCase);
        int listeners = LinkMonitor.Listeners(binding);
        bool other = users.Length > (own ? 1 : 0) || listeners > (own ? 1 : 0);
        string label = users.Length == 0 ? Loc.Text("无存档绑定") : string.Join(Loc.ListSeparator, users.Select(slot =>
            slot.Equals(current, StringComparison.OrdinalIgnoreCase) ? Loc.Text("本宠") :
            slot.Length == 0 ? Loc.Text("主桌宠") : Loc.Text("桌宠 ") + slot.TrimStart('-'))) + Loc.Text(" 已绑定");
        if (listeners > 0) label += Loc.Format($" · {listeners} 只监听");
        if (Incomplete) label += Loc.Text(" · 部分存档不可读，已保护");
        else if (other) label += Loc.Text(" · 需先解绑其他桌宠");
        return (label, !other && !Incomplete);
    }
}
