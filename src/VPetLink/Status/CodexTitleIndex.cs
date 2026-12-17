using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class CodexTitleIndex
{
    private sealed record Snapshot(DateTime Written, long Length, Dictionary<string, string?> Titles);
    private Snapshot? _current;
    private Task<Snapshot?>? _pending;
    private long _nextCheck;
    private bool _missed;

    // 钩子的子代理 ID 为「根会话/子线程」，跳转目标始终是根会话。
    private static string ThreadId(ChildStatus item) => item.Id[(item.Id.LastIndexOf('/') + 1)..];

    internal string? Get(ChildStatus item) => _current?.Titles.GetValueOrDefault(ThreadId(item)) ??
        (item.SessionId == null ? null : _current?.Titles.GetValueOrDefault(item.SessionId));

    internal void Refresh(PetSnapshot pet)
    {
        if (_pending != null)
        {
            if (!_pending.IsCompleted) return;
            // 索引替换时可能短暂不可读，允许下一次轮询重试后再清除旧标题。
            var snapshot = _pending.IsCompletedSuccessfully ? _pending.Result : null;
            if (snapshot != null || _missed) _current = snapshot;
            _missed = snapshot == null;
            _pending = null;
        }
        if (Environment.TickCount64 < _nextCheck) return;
        _nextCheck = Environment.TickCount64 + 2000;
        var ids = pet.Sessions.Concat(pet.Children).Select(ThreadId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var previous = _current;
        _pending = Task.Run(() => Read(ids, previous));
    }

    private static Snapshot? Read(string[] ids, Snapshot? previous)
    {
        try
        {
            string path = Path.Combine(Path.GetDirectoryName(HookSetup.UserFile())!, "session_index.jsonl");
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            if (previous != null && previous.Written == file.LastWriteTimeUtc && previous.Length == file.Length
                && ids.Length == previous.Titles.Count && ids.All(previous.Titles.ContainsKey)) return previous;

            // Codex 以追加方式记录改名。仅保留当前会话和子线程的最后一条记录。
            var titles = ids.ToDictionary(id => id, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
            const int maxBytes = 4 * 1024 * 1024;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[(int)Math.Min(stream.Length, maxBytes)];
            bool tail = stream.Length > maxBytes;
            if (tail) stream.Seek(-maxBytes, SeekOrigin.End);
            stream.ReadExactly(bytes);
            var remaining = bytes.AsMemory();
            if (tail) remaining = remaining[(remaining.Span.IndexOf((byte)'\n') + 1)..];
            while (!remaining.IsEmpty)
            {
                int end = remaining.Span.IndexOf((byte)'\n');
                var line = end < 0 ? remaining : remaining[..end];
                remaining = end < 0 ? default : remaining[(end + 1)..];
                if (line.Length is 0 or > 16384) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var entry = document.RootElement;
                    if (entry.ValueKind == JsonValueKind.Object &&
                        entry.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                        id.GetString() is { } key && titles.ContainsKey(key) &&
                        entry.TryGetProperty("thread_name", out var title) && title.ValueKind == JsonValueKind.String)
                        titles[key] = TaskTitle.Clean(title.GetString());
                }
                catch (JsonException) { }
            }
            return new(file.LastWriteTimeUtc, file.Length, titles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or InvalidOperationException or NotSupportedException) { return null; }
    }
}
