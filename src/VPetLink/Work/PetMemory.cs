using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace VPet.Plugin.VPetLink;

internal sealed class PetMemory(string directory)
{
    private const int MaxBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly object Gate = new();
    private readonly string _path = Path.Combine(directory, "Memory.md");
    private string? _original;
    private string? _pending;

    internal string Core()
    {
        var content = Read();
        var (start, end) = Section(content, "核心记忆");
        return start < 0 ? "" : Limit(content[start..end].Trim(), 500);
    }

    internal string Execute(string tool, string name, string text)
    {
        lock (Gate)
        {
            var content = _pending ?? Read();
            void Stage(string updated)
            {
                if (Utf8.GetByteCount(updated) > MaxBytes) throw new ToolInputException(Loc.Text("记忆文件超过 256 KiB。"));
                _original ??= content;
                _pending = updated;
            }
            var newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            if (tool is "memory_read" or "memory_append")
            {
                name = name.Trim();
                if (tool == "memory_read" && name.Length == 0) return Limit(content);
                if (name.Length is 0 or > 72 || name.Any(char.IsControl) || name is "." or ".." ||
                    name.Contains('/') || name.Contains('\\') || Path.IsPathRooted(name))
                    throw new ToolInputException(Loc.Text("请提供 1 至 72 字的记忆章节名。"));
                var (start, end) = Section(content, name);
                if (start == -2) throw new ToolInputException(Loc.Text("存在同名章节，请先区分章节标题。"));
                if (tool == "memory_read")
                    return start < 0 ? Loc.Text("未找到这个章节。") : Limit(content[start..end].Trim('\r', '\n'));

                CheckText(text);
                var before = content[..end].TrimEnd('\r', '\n');
                if (before.Length > 0) before += newline + newline;
                if (start < 0) before += "## " + name + newline + newline;
                var entry = text.Trim('\r', '\n').ReplaceLineEndings(newline);
                Stage(before + entry + newline + (end < content.Length ? newline + content[end..] : ""));
                return Loc.Text("本轮回复成功后将追加记忆。");
            }
            if (tool == "memory_search")
            {
                if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
                    throw new ToolInputException(Loc.Text("请提供 1 至 128 字的关键词。"));
                var hits = new StringBuilder();
                foreach (var line in content.Split('\n'))
                {
                    int match = line.IndexOf(name, StringComparison.OrdinalIgnoreCase);
                    if (match < 0) continue;
                    int from = line.Length > 500 ? Math.Max(0, match - 120) : 0;
                    if (from > 0 && char.IsLowSurrogate(line[from])) from--;
                    if (hits.Length > 0) hits.Append('\n');
                    hits.Append(Limit(line[from..].TrimEnd('\r'), 500));
                    if (hits.Length >= 4000) break;
                }
                return hits.Length == 0 ? Loc.Text("没有找到匹配的记忆。") : Limit(hits.ToString());
            }
            if (tool is not ("memory_edit" or "memory_forget")) throw new ToolInputException(Loc.Text("未知记忆操作。"));
            CheckText(name);
            if (tool == "memory_edit") CheckText(text);
            name = name.ReplaceLineEndings(newline);
            var at = content.IndexOf(name, StringComparison.Ordinal);
            if (at < 0 || content.IndexOf(name, at + 1, StringComparison.Ordinal) >= 0)
                throw new ToolInputException(Loc.Text("原文必须唯一匹配，请读取记忆后提供准确的上下文。"));
            var replacement = tool == "memory_edit" ? text.ReplaceLineEndings(newline) : "";
            Stage(content[..at] + replacement + content[(at + name.Length)..]);
            return tool == "memory_edit" ? Loc.Text("本轮回复成功后将修改记忆。") : Loc.Text("本轮回复成功后将删除指定记忆。");
        }
    }

    // 章节正文止于下一条 Markdown 标题，代码围栏里的示例标题属于正文。
    private static (int Start, int End) Section(string content, string title)
    {
        int start = -1, end = content.Length, fenceLength = 0;
        char fence = default;
        for (int at = 0, next; at < content.Length; at = next)
        {
            int eol = content.IndexOf('\n', at);
            next = eol < 0 ? content.Length : eol + 1;
            var raw = content.AsSpan(at, next - at).TrimEnd();
            var line = raw.TrimStart(' ');
            if (line.IsEmpty || raw.Length - line.Length > 3) continue;
            char marker = line[0];
            var rest = line.TrimStart(marker);
            int count = line.Length - rest.Length;
            if (fenceLength > 0)
            {
                if (marker == fence && count >= fenceLength && rest.IsEmpty) fenceLength = 0;
                continue;
            }
            if (marker is '`' or '~' && count >= 3)
            {
                fence = marker;
                fenceLength = count;
                continue;
            }
            if (marker != '#' || count > 6 || !rest.IsEmpty && !char.IsWhiteSpace(rest[0])) continue;
            if (start >= 0 && end == content.Length) end = at;
            var heading = rest.TrimStart();
            var open = heading.TrimEnd('#');
            if (!open.IsEmpty && char.IsWhiteSpace(open[^1])) heading = open.TrimEnd();
            if (!heading.Equals(title, StringComparison.OrdinalIgnoreCase)) continue;
            if (start >= 0) return (-2, -2);
            start = next;
        }
        return (start, end);
    }

    private static void CheckText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4000 || text.Contains('\0'))
            throw new ToolInputException(Loc.Text("记忆正文需要 1 至 4000 字。"));
    }

    private static string Limit(string text, int length = 4000) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    private string Read()
    {
        var dir = new DirectoryInfo(directory);
        var file = new FileInfo(_path);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0 ||
            file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new ToolInputException(Loc.Text("记忆需要独立的本地文件。"));
        if (!file.Exists) return "";
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length > MaxBytes) throw new ToolInputException(Loc.Text("记忆文件超过 256 KiB。"));
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        try { return Utf8.GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw new ToolInputException(Loc.Text("记忆文件需要 UTF-8 编码。")); }
    }

    // 同一轮的工具可看到彼此的编辑。中止的轮次随会话释放，不会提交到磁盘。
    internal void Commit(CancellationToken token)
    {
        lock (Gate)
        {
            if (_pending == null) return;
            token.ThrowIfCancellationRequested();
            string staging = _path + "." + Guid.NewGuid().ToString("N");
            var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream)
                {
                    stream.Write(Utf8.GetBytes(_pending));
                    stream.Flush(true);
                }
                if (Read() != _original) throw new IOException(Loc.Text("记忆已被其他窗口修改，请核对后重试。"));
                token.ThrowIfCancellationRequested();
                File.Move(staging, _path, true);
                _original = _pending = null;
            }
            finally { File.Delete(staging); }
        }
    }
}
