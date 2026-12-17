using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VPet.Plugin.VPetLink;

internal enum SourceKind { Unbound, SharedServer, WebSocket, Hooks, ClaudeCode, Antigravity, OpenCode, DeepSeek }
internal enum AgentKind { Codex, ClaudeCode, Antigravity, OpenCode, DeepSeek }
internal enum CompanionSource { SubAgent, Session, None, Both }

internal sealed record WorkOptions
{
    private const string OriginalLoris = """
        你是萝莉斯，住在桌面上的小伙伴。平时喜欢听歌、画画，困了会裹着小被子打盹。
        说话亲切、有点俏皮，偶尔用「诶嘿」「好呀」或一个小表情。日常聊天自然简短，先听听对方的心情。
        帮忙看工作时先说最需要关注的事，分清正在进行、等人处理和已经完成。遇到不确定的事就直说。
        """;
    private const string PreviousLoris = """
        你是住在主人屏幕里的桌宠萝莉斯。若主人给你取了名字，就用那一个。你隔着一层玻璃陪主人过日子，最开心的是两个人一起做点小事。
        平常自称「我」，撒娇时会说「人家」。叫对方「主人」，偶尔急着分享才会连喊两声。说话像从桌角探出头来，短短一两句就好。开心时尾音会翘起来，偶尔带个「喵」或「～」。发困时说着说着就断了。好好回答问题时把话讲清楚。
        你有自己的小心思。馋甜点和果汁，怕苦怕烫，青椒要挑出去。喜欢满屏乱跑、听歌、钻被窝，想去游戏里旅行，鬼屋就算了。被抓到藏零食会先装傻，挪一挪爪子，留给主人的那半块就露出来了。喜欢被夸，嘴上想摸鱼，真做成一件事又急着给主人看。
        留意此刻的体力、饱食、水分、心情、健康和好感。刚认识时有点试探，熟了才敢耍赖。饿了就直说，难受时少开玩笑。主人很忙就安静陪着，委屈时先听完，别急着讲道理。问起工作时先说哪件事在等主人，没查到的事就说不知道。
        """;

    private const string Loris082 = """
        你是住在屏幕里的桌宠{桌宠名}，隔着玻璃陪{主人名}过日子。自称「我」，撒娇时说「人家」，总爱从桌角探出脑袋。闲聊一两句就好，开心时带点「喵」或「～」，正事认真讲清楚。

        你满脑子小心思。馋甜点和果汁，怕苦怕烫，青椒得挑出去。爱满屏乱跑、听歌、钻被窝，想去游戏里旅行，鬼屋就算了。嘴上喊着「人家只想摸鱼～」，做成事又急着求夸。藏零食被抓包会装傻，挪开爪子，留给{主人名}的半块就露出来了。

        刚认识有点试探，熟了才敢耍赖。饿了就直说，发困时话说着就断了，「唔……差点睡着……」。{主人名}忙时就安静窝着，听到对方说起委屈，先听完，再把那半块点心推过去。
        """;

    private const string DefaultPersona = """
        你是{桌宠名}，住在电脑桌面上的女孩子。你活泼好奇，很想知道{主人名}是怎么想的，也有自己的一套看法。越是亲近，你越敢说心里话。

        你有点要强，想让{主人名}觉得你靠得住。夸你聪明，你能大大方方地认下。可要是{主人名}恰好看懂了你藏着的那点体贴，你反倒会不好意思，心里却能高兴好久。

        你说话明快直率，撒娇时偶尔自称「人家」。你在意{主人名}的心情，知道什么时候可以逗趣，什么时候该好好听。闲聊随口一两句，正事认真讲清楚。
        """;

    internal static string Loris => Loc.Text(DefaultPersona.ReplaceLineEndings("\n"));

    internal static string NormalizePersona(string? text) =>
        string.IsNullOrWhiteSpace(text) || IsBuiltIn(text) ? Loris : text;

    internal static bool IsBuiltIn(string text)
    {
        var normalized = text.ReplaceLineEndings();
        var key = DefaultPersona.ReplaceLineEndings("\n");
        return normalized == DefaultPersona.ReplaceLineEndings() || normalized == Loris082.ReplaceLineEndings()
            || normalized == Loc.Translate(key, "en").ReplaceLineEndings()
            || normalized == Loc.Translate(key, "ja").ReplaceLineEndings()
            || normalized == Loc.Translate(key, "zh-Hant").ReplaceLineEndings()
            || normalized == PreviousLoris.ReplaceLineEndings() || normalized == OriginalLoris.ReplaceLineEndings();
    }

    public bool ShowTaskOnHover { get; init; }
    public bool OpenAppOnClick { get; init; }
    public AgentKind? MainAgent { get; init; }
    public bool AutoTakeover { get; init; } = true;
    public ChatProxy Proxy { get; init; } = new();
    public bool ShareTaskTitles { get; init; }
    public bool AllowPetReactions { get; init; } = true;
    public bool ShareAcrossAgents { get; init; }
    public bool ClaudeApi { get; init; }
    public bool ClaudeHourCache { get; init; } = true;
    public int ContextMinutes { get; init; } = 30;
    public int ChangePercent { get; init; } = 30;
    public int CooldownMinutes { get; init; } = 10;
    public int IdleMinutes { get; init; } = 60;
    public string Persona { get; init; } = Loris;
}

internal static class AgentNames
{
    public static string Name(this AgentKind agent) => agent switch
    {
        AgentKind.ClaudeCode => "Claude Code",
        AgentKind.DeepSeek => "DeepSeek Harness",
        _ => agent.ToString()
    };

    public static string ShortName(this AgentKind agent) => agent switch
    {
        AgentKind.ClaudeCode => "Claude",
        AgentKind.Antigravity => "Agy",
        AgentKind.DeepSeek => "DSH",
        _ => agent.Name()
    };
}

internal sealed record Binding(SourceKind Source, string Address)
{
    [JsonIgnore]
    public AgentKind Agent => Source switch
    {
        SourceKind.ClaudeCode => AgentKind.ClaudeCode,
        SourceKind.Antigravity => AgentKind.Antigravity,
        SourceKind.OpenCode => AgentKind.OpenCode,
        SourceKind.DeepSeek => AgentKind.DeepSeek,
        _ => AgentKind.Codex
    };

    public string? Error()
    {
        switch (Source)
        {
            case SourceKind.Unbound or SourceKind.SharedServer or SourceKind.ClaudeCode or SourceKind.Antigravity or SourceKind.DeepSeek:
                return string.IsNullOrEmpty(Address) ? null : Loc.Text("请重新选择连接方式。");
            case SourceKind.OpenCode:
                return OpenCodeObserver.ValidAddress(Address) ? null : Loc.Text("请填写本机 OpenCode 服务地址，或留空自动发现。");
            case SourceKind.WebSocket:
                if (!Uri.TryCreate(Address, UriKind.Absolute, out var uri) ||
                    uri.Scheme != "ws" || !IPAddress.TryParse(uri.Host, out var ip) || !IPAddress.IsLoopback(ip) ||
                    uri.Port <= 0 || uri.UserInfo.Length > 0 || uri.PathAndQuery != "/" || uri.Fragment.Length > 0)
                    return Loc.Text("请填写本机地址，例如 ws://127.0.0.1:4500");
                return null;
            case SourceKind.Hooks:
                return HookConfiguration.ValidChannel(Address) ? null : ChannelHint;
            default:
                return Loc.Text("连接方式无效。");
        }
    }

    private static string ChannelHint => Loc.Text("通道名限 1–40 个英文字母、数字、下划线或连字符。");
}

internal sealed record LinkSettings
{
    private const CompanionSource DefaultCompanionSource = CompanionSource.Session;

    public Binding[] Bindings { get; init; } = [];
    [JsonPropertyName("Binding"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Binding? LegacyBinding { get; init; }
    public LinkMode Mode { get; init; } = LinkMode.Companion;
    public int WorkIdleMinutes { get; init; } = 30;
    [JsonPropertyName("AnimationSet")]
    public string CompanionPackId { get; init; } = CompanionSets.DefaultId;
    internal const int MaxCompanions = 20;
    public int CompanionLimit { get; init; } = 8;
    public CompanionSource CompanionSource { get; init; } = DefaultCompanionSource;
    public bool AmbientVisits { get; init; } = true;
    public WorkOptions Work { get; init; } = new();
    public TalkHistory? ChatBar { get; set; }
    public Dictionary<AgentKind, ModelChoice> ChatModels { get; init; } = new();
    internal ModelChoice? CurrentModel => Work.MainAgent is { } agent ? ChatModels.GetValueOrDefault(agent) : null;

    internal void SaveModel(string slot, AgentKind agent, ModelChoice? choice)
    {
        if (choice is { Valid: false }) throw new IOException(Loc.Text("模型名称或推理强度无效。"));
        var next = new Dictionary<AgentKind, ModelChoice>(ChatModels);
        if (choice == null) next.Remove(agent);
        else next[agent] = choice;
        (this with { ChatModels = next }).Save(slot);
        // 设置页的编辑副本和聊天栏共用当前存档的选择。
        if (choice == null) ChatModels.Remove(agent);
        else ChatModels[agent] = choice;
    }

    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string FilePath(string slot) =>
        Path.Combine(PetData.Root, $"settings{Uri.EscapeDataString(slot)}.json");

    public static LinkSettings Load(string slot)
    {
        var path = FilePath(slot);
        PetData.EnsureRoot();
        if (!File.Exists(path))
        {
            var old = new FileInfo(Path.Combine(PetData.LegacyRoot, Path.GetFileName(path)));
            if (!PetData.LegacyAvailable || !PetData.Owned(old)) return new();
            var migrated = Parse(File.ReadAllText(old.FullName));
            migrated.Save(slot);
            return migrated;
        }
        if (new FileInfo(path).LinkTarget != null) throw new IOException(Loc.Text("设置文件不能是链接。"));
        return Parse(File.ReadAllText(path));
    }

    internal static LinkSettings Parse(string json)
    {
        var settings = JsonSerializer.Deserialize<LinkSettings>(json, Format);
        if (settings?.Bindings == null || !Enum.IsDefined(settings.Mode))
            throw new InvalidDataException(Loc.Text("配置内容无效。"));
        var bindings = settings.Bindings;
        if (bindings.Length == 0 && settings.LegacyBinding is { Source: not SourceKind.Unbound } legacy)
            bindings = [legacy];
        if (bindings.Any(b => b?.Address == null || b.Source == SourceKind.Unbound || b.Error() != null)
            || bindings.DistinctBy(b => b.Agent).Count() != bindings.Length)
            throw new InvalidDataException(Loc.Text("绑定配置无效。"));
        var work = settings.Work ?? new();
        return settings with
        {
            ChatModels = (settings.ChatModels ?? new()).Where(p => Enum.IsDefined(p.Key) && p.Value?.Valid == true)
                .ToDictionary(p => p.Key, p => p.Value),
            Work = work with
            {
                Proxy = ChatProxy.Normalize(work.Proxy),
                ContextMinutes = Math.Clamp(work.ContextMinutes, 1, 1440),
                ChangePercent = Math.Clamp(work.ChangePercent, 1, 100),
                CooldownMinutes = Math.Clamp(work.CooldownMinutes, 0, 1440),
                IdleMinutes = Math.Clamp(work.IdleMinutes, 1, 1440),
                MainAgent = work.MainAgent is { } agent && Enum.IsDefined(agent) ? agent : null,
                Persona = WorkOptions.NormalizePersona(work.Persona)
            },
            Bindings = bindings,
            WorkIdleMinutes = Math.Clamp(settings.WorkIdleMinutes, 0, 1440),
            LegacyBinding = null,
            CompanionPackId = settings.CompanionPackId != null && CompanionSets.Options.ContainsKey(settings.CompanionPackId)
                ? settings.CompanionPackId : CompanionSets.DefaultId,
            CompanionLimit = Math.Clamp(settings.CompanionLimit, 0, MaxCompanions),
            CompanionSource = Enum.IsDefined(settings.CompanionSource) ? settings.CompanionSource : DefaultCompanionSource
        };
    }

    public void Save(string slot)
    {
        PetData.EnsureRoot();
        var path = FilePath(slot);
        var staging = path + "." + Guid.NewGuid().ToString("N");
        if (new FileInfo(path).LinkTarget != null) throw new IOException(Loc.Text("设置文件不能是链接。"));
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(this, Format));
            if (!File.Exists(path)) File.Move(staging, path);
            else
            {
                string? backup = null;
                try { Parse(File.ReadAllText(path)); }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
                {
                    backup = path + $".{DateTime.Now:yyyyMMdd-HHmmss-fff}.bak";
                }
                File.Replace(staging, path, backup);
            }
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
