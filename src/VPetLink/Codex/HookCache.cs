using System;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;

namespace VPet.Plugin.VPetLink;

// 管道按 Windows 用户与通道共享，快照也使用同一作用域。
internal sealed class HookCache
{
    private readonly string _path;
    private readonly string _legacy;
    private readonly string _mutex;

    internal static string UserRoot
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            if (!Path.IsPathFullyQualified(home)) throw new IOException(Loc.Text("无法找到当前用户的本地数据目录。"));
            return Path.Combine(home, "VPetLink");
        }
    }

    private HookCache(string game, string channel)
    {
        using var user = OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent() : null;
        string scope = OperatingSystem.IsWindows() ? user!.User!.Value : Environment.UserName;
        _path = Path.Combine(UserRoot, "state", $"hooks-{channel.ToLowerInvariant()}.json");
        _legacy = Path.Combine(game, "ModData", "VPetLink", $"hooks-{scope}-{channel}.json");
        _mutex = @"Local\VPetLink.Codex.State." + scope + "." + channel.ToUpperInvariant();
    }

    internal static HookCache? ForRelay(string relay, string channel)
    {
        if (!HookConfiguration.ValidChannel(channel)) return null;
        var plugin = new FileInfo(relay).Directory?.Parent;
        var mods = plugin?.Parent?.Parent;
        string? game = plugin?.Name.Equals("plugin", StringComparison.OrdinalIgnoreCase) == true &&
            mods?.Name.Equals("mod", StringComparison.OrdinalIgnoreCase) == true ? mods.Parent?.FullName : null;
        return new(game ?? AppContext.BaseDirectory, channel);
    }

    internal (DateTime Current, DateTime Legacy) LastWrite =>
        (File.GetLastWriteTimeUtc(_path), File.GetLastWriteTimeUtc(_legacy));

    internal HookState Read()
    {
        var state = ReadFile(_path);
        // 升级后旧钩子可能仍在写游戏目录。每条记录仅采纳较新的状态，保留手动清理的结果。
        if (File.GetLastWriteTimeUtc(_legacy) >= DateTime.UtcNow - HookState.RecoveryWindow)
            state.MergeNewer(ReadFile(_legacy));
        return state;
    }

    private static HookState ReadFile(string path)
    {
        if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return new();
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 1024 * 1024 &&
                JsonSerializer.Deserialize<HookState>(stream) is { Entries: not null } state &&
                state.Entries.All(p => p.Value?.Agent != null && p.Key == p.Value.Agent.Id))
            {
                // 旧 Codex 快照没有开工标记，只能按最后一次工具事件恢复。
                foreach (var (key, entry) in state.Entries)
                    if (!entry.Started.HasValue) state.Entries[key] = entry with { Started = false };
                return state;
            }
        }
        catch (JsonException) { }
        return new();
    }

    internal bool TryUpdate(JsonElement? input, HookState? pending = null)
        => WithLock((state, now) =>
        {
            bool changed = pending != null && state.MergeNewer(pending);
            changed |= state.Prune(now);
            if (input.HasValue) changed |= state.Apply(input.Value, now);
            return changed;
        });

    internal bool TryDismiss(HookEntry expected)
    {
        bool dismissed = false;
        bool written = WithLock((state, now) =>
        {
            // 从列表选中到按下按钮之间，原会话可能已继续工作或进入下一回合。
            if (!expected.Active || !state.Entries.TryGetValue(expected.Agent.Id, out var current) ||
                current != expected) return false;
            state.Entries[expected.Agent.Id] = current with
            {
                Agent = current.Agent with { State = PetState.Idle }, Updated = now
            };
            dismissed = true;
            return true;
        });
        return written && dismissed;
    }

    private bool WithLock(Func<HookState, DateTime, bool> update)
    {
        try
        {
            // 不同会话的 Hook 进程可能同时读改写一条通道。
            using var mutex = new Mutex(false, _mutex);
            try { if (!mutex.WaitOne(200)) return false; }
            catch (AbandonedMutexException) { }
            try
            {
                var state = Read();
                if (!update(state, DateTime.UtcNow)) return true;

                if (Directory.CreateDirectory(UserRoot).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
                string staging = Path.Combine(Path.GetDirectoryName(_path)!, Path.GetRandomFileName());
                try
                {
                    File.WriteAllBytes(staging, JsonSerializer.SerializeToUtf8Bytes(state));
                    File.Move(staging, _path, true);
                }
                finally { File.Delete(staging); }
                return true;
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }
}
