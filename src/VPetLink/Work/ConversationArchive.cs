using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VPet.Plugin.VPetLink;

internal sealed record ChatPair(DateTimeOffset Time, string User, string Assistant);
internal sealed record WindowInfo(Guid Id, AgentKind Agent, bool Shared, DateTimeOffset Started,
    DateTimeOffset Updated, int Count, string Title, string? Provider = null, bool DefaultModel = false);
internal sealed record SavedThread(string Id, string Profile, PetContext? Context, PersonaNames? Names = null);

internal sealed class ConversationArchive
{
    private sealed record Index(List<WindowInfo> Windows, SavedThread? Resume);
    private readonly string _directory;
    private readonly string _index;
    private readonly AgentKind _agent;
    private readonly string? _provider;
    private readonly bool _share;
    private readonly string _profile;
    private readonly List<WindowInfo> _windows;
    private static readonly JsonSerializerOptions Format = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal PetMemory Memory { get; }
    internal string DataDirectory { get; }
    internal WindowInfo Window { get; private set; }
    internal SavedThread? Thread { get; private set; }
    internal PersonaNames? Names { get; private set; }
    internal ChatPair? Previous { get; private set; }

    internal ConversationArchive(string root, LinkSettings settings, bool resume, bool inherit, string? openCodeModel = null)
    {
        _agent = settings.Work.MainAgent!.Value;
        _provider = _agent != AgentKind.OpenCode ? null :
            OpenCodeChat.Provider(openCodeModel ?? throw new IOException(Loc.Text("请选择 OpenCode 模型。")));
        bool followDefault = _agent == AgentKind.OpenCode && settings.CurrentModel == null;
        _share = settings.Work.ShareAcrossAgents;
        _directory = Folder(root, "conversations");
        _index = Path.Combine(_directory, "index.json");
        var saved = SafeFile(_index) ? JsonSerializer.Deserialize<Index>(File.ReadAllText(_index))
            ?? throw new IOException(Loc.Text("无法读取对话索引。")) : new Index([], null);
        _windows = saved.Windows;
        string Profile(Binding[] bindings) => JsonSerializer.Serialize(new
        {
            settings.Work.Persona, settings.Work.ShareTaskTitles, settings.Work.AllowPetReactions,
            settings.Work.ShareAcrossAgents, Bindings = bindings, tools = 2
        });
        _profile = Profile(PetConversation.ChatBinding(settings) is { } binding ? [binding] : []);
        var providers = Folder(root, "providers");
        string PrivateDirectory(AgentKind kind, string? provider)
        {
            var parent = Folder(providers, kind.ToString());
            if (kind != AgentKind.OpenCode || provider == null) return parent;
            // 服务商名区分大小写，编码成单个 Windows 目录名。
            var bytes = Encoding.UTF8.GetBytes(provider);
            if (bytes.Length is 0 or > 100) throw new IOException(Loc.Text("OpenCode 提供方名称过长或为空。"));
            return Folder(parent, Convert.ToHexString(bytes));
        }
        if (_share && !SafeFile(Path.Combine(root, "Memory.md")))
        {
            // 首次共享从最近使用的私人记忆起步，保留独立副本供关闭共享后使用。
            foreach (var (kind, provider) in _windows.Select(w => (w.Agent, w.Provider)).Distinct().Where(k => Enum.IsDefined(k.Agent)))
            {
                var source = Path.Combine(PrivateDirectory(kind, provider), "Memory.md");
                if (!SafeFile(source)) continue;
                if (new FileInfo(source).Length > 256 * 1024) throw new IOException(Loc.Text("记忆文件过大。"));
                File.Copy(source, Path.Combine(root, "Memory.md"));
                break;
            }
        }
        DataDirectory = _share ? root : PrivateDirectory(_agent, _provider);
        Memory = new(DataDirectory);
        if (resume && _windows.FirstOrDefault() is { } last &&
            last.Agent == _agent && last.Provider == _provider && last.DefaultModel == followDefault &&
            last.Shared == _share && saved.Resume is { } thread &&
            (thread.Profile == _profile || thread.Profile == Profile(settings.Bindings)) &&
            (_agent == AgentKind.Codex || _agent is AgentKind.OpenCode or AgentKind.DeepSeek &&
                DateTimeOffset.Now - last.Updated < TimeSpan.FromMinutes(settings.Work.IdleMinutes)))
        {
            Window = last;
            Thread = thread;
            Names = thread.Names;
        }
        else
        {
            var now = DateTimeOffset.Now;
            Window = new(Guid.NewGuid(), _agent, _share, now, now, 0, "", _provider, followDefault);
            if (inherit && Visible().FirstOrDefault() is { } prior && Pairs(prior).LastOrDefault() is { } pair)
                Previous = new(pair.Time, Shorten(pair.User, 1000), Shorten(pair.Assistant, 1000));
        }
    }

    private static string Folder(string root, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, name));
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException(Loc.Text("对话目录无效。"));
        return folder.FullName;
    }

    private static bool SafeFile(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget != null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(Loc.Text("对话文件无效。"));
        return file.Exists;
    }

    // 问答正文独立存放。工具只能选择索引中对当前主 Agent 可见的窗口。
    private IEnumerable<WindowInfo> Visible() =>
        _windows.Where(w => _share || !w.Shared && w.Agent == _agent && w.Provider == _provider);
    private string FileFor(WindowInfo w) => Path.Combine(_directory, $"{w.Id:N}.jsonl");

    private IEnumerable<ChatPair> Pairs(WindowInfo w)
    {
        var path = FileFor(w);
        if (!SafeFile(path)) yield break;
        foreach (var line in File.ReadLines(path).Take(w.Count))
            if (JsonSerializer.Deserialize<ChatPair>(line) is { } pair) yield return pair;
    }

    private void SaveIndex(SavedThread? thread)
    {
        var temp = Path.Combine(_directory, Path.GetRandomFileName());
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, new Index(_windows, thread), Format);
            File.Move(temp, _index, true);
        }
        finally { File.Delete(temp); }
    }

    // 发出新回合前撤销磁盘上的恢复点，成功写入问答后再发布，避免恢复到中断的回合。
    internal void SuspendResume()
    {
        if (SafeFile(_index)) SaveIndex(null);
    }

    internal void RestoreResume()
    {
        if (Thread != null) SaveIndex(Thread);
    }

    internal void Save(ChatPair pair, string? threadId, PetContext? context, PersonaNames? names)
    {
        var path = FileFor(Window);
        SafeFile(path);
        var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(pair, Format) + "\n");
        using var output = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        var end = output.Seek(0, SeekOrigin.End);
        try
        {
            output.Write(data);
            output.Flush();
            if (Window.Count != 0) _windows.RemoveAt(0);
            Window = Window with
            {
                Updated = pair.Time, Count = Window.Count + 1,
                Title = Window.Count == 0 ? Shorten(pair.User.ReplaceLineEndings(" "), 42) : Window.Title
            };
            _windows.Insert(0, Window);
            Names = names;
            Thread = threadId == null ? null : new(threadId, _profile, context, names);
            SaveIndex(Thread);
        }
        catch
        {
            output.SetLength(end);
            throw;
        }
    }

    internal static string Shorten(string value, int max)
    {
        if (value.Length <= max) return value;
        var tail = (max - 1) / 2;
        int cut = max - 1 - tail;
        if (char.IsHighSurrogate(value[cut - 1])) cut--;
        if (char.IsLowSurrogate(value[^tail])) tail--;
        return value[..cut] + "…" + value[^tail..];
    }

    internal static object Info(WindowInfo w) => new { id = w.Id, agent = w.Agent.Name(), w.Provider, w.Started, w.Updated, w.Count, w.Title };

    internal object Query(string action, string name, string text)
    {
        static int Number(string s) => string.IsNullOrEmpty(s) ? 1 :
            int.TryParse(s, out int i) && i is > 0 and <= 1000000 ? i : throw new ToolInputException(Loc.Text("需要正整数。"));
        static DateOnly? Day(string s) => string.IsNullOrEmpty(s) ? null :
            DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date : throw new ToolInputException(Loc.Text("请按 YYYY-MM-DD 提供日期。"));
        static object Pair(WindowInfo w, int n, ChatPair pair) => new
        {
            id = w.Id, turn = n, pair.Time, user = Shorten(pair.User, 1000), assistant = Shorten(pair.Assistant, 1000)
        };
        var windows = Visible();
        if (action == "window_list")
        {
            var day = Day(name);
            return windows.Where(w => day == null || DateOnly.FromDateTime(w.Started.Date) <= day &&
                    DateOnly.FromDateTime(w.Updated.Date) >= day)
                .Skip((Number(text) - 1) * 10).Take(10).Select(Info).ToArray();
        }
        if (action == "window_read")
        {
            if (!Guid.TryParse(name, out var id) || windows.FirstOrDefault(w => w.Id == id) is not { } w)
                throw new ToolInputException(Loc.Text("找不到这个窗口。"));
            int start = Number(text);
            return Pairs(w).Skip(start - 1).Take(3).Select((pair, i) => Pair(w, i + start, pair)).ToArray();
        }
        if (action == "window_recent")
            return windows.SelectMany(w => Pairs(w).Select((p, i) => (p, i)).TakeLast(3).Reverse()
                .Select(t => Pair(w, t.i + 1, t.p))).Take(3).ToArray();
        if (action != "window_search" || string.IsNullOrWhiteSpace(name)) throw new ToolInputException(Loc.Text("请提供关键词。"));

        var filter = Day(text);
        var results = new List<object>();
        foreach (var w in windows)
        {
            var hits = Pairs(w).Select((pair, index) => (pair, index)).Where(t =>
                (filter == null || DateOnly.FromDateTime(t.pair.Time.Date) == filter) &&
                (t.pair.User.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                 t.pair.Assistant.Contains(name, StringComparison.OrdinalIgnoreCase)));
            foreach (var (pair, index) in hits.TakeLast(5).Reverse())
            {
                string body = pair.User.Contains(name, StringComparison.OrdinalIgnoreCase) ? pair.User : pair.Assistant;
                int pos = Math.Max(0, body.IndexOf(name, StringComparison.OrdinalIgnoreCase) - 80);
                if (char.IsLowSurrogate(body[pos])) pos--;
                results.Add(new { id = w.Id, turn = index + 1, pair.Time, snippet = Shorten(body[pos..], 480) });
                if (results.Count == 5) return results;
            }
        }
        return results;
    }
}
