using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace VPet.Plugin.VPetLink;

internal sealed record CompanionMember(string Id, int Number, PetState State,
    AgentKind? Agent = null, string? SessionId = null, string? Title = null)
{
    public bool IsSubAgent { get; init; }
}

internal enum PreviewKind { Full, Run, HighFive, Music, Crowd, SkipRope, Volley, Tug, Train, Pyramid }

internal enum CompanionCue { None, Music, MusicPeak, Sleep, Pat }

// 两层共用以浮窗左上角为原点的 DIP 坐标。后层仅在主宠窗口内可见。
internal sealed record CompanionStage(Canvas Front, Canvas Back, Rect Bounds, Rect Pet, Rect WorkPanel)
{
    public int Limit { get; init; } = LinkSettings.MaxCompanions;
    public PreviewKind? Preview { get; init; }
    public CompanionCue Cue { get; init; }
    public DpiScale Dpi { get; init; } = new(1, 1);
    public Rect MenuArea { get; init; } = Rect.Empty;
    public Rect ChatArea { get; init; } = Rect.Empty;
    public CompanionInteraction? Interaction { get; init; }
}

internal interface ICompanionPack : IDisposable
{
    TimeSpan Interval { get; }

    int MinimumStageWidth(int count, double petWidth, bool desk) => 0;

    // 移动时随 WPF 合成刷新，静止时按 Interval 唤醒。
    bool IsMoving => IsFollowing;

    // 成员清空后，只有仍在播放离场动作的包才需要后续帧。
    bool IsExiting => false;

    // 屏幕像素锚点。追赶期间即使主窗口已经停下，宿主也会继续更新位置。
    bool IsFollowing => false;
    Point Follow(Point target, TimeSpan elapsed) => target;

    // elapsed 只累计当前实例可见的时间，状态或可用空间变化也会触发更新。
    void Update(CompanionStage stage, IReadOnlyList<CompanionMember> members, TimeSpan elapsed);
}

internal static class CompanionSets
{
    internal const string DefaultId = "little-loris";

    private sealed record Set(string Name, Func<ICompanionPack> Create);

    private static readonly Dictionary<string, Set> Sets = new()
    {
        [DefaultId] = new("小小萝莉斯", () => new LittleLorisPack()),
        ["status"] = new("状态标记", () => new StatusMarkerPack())
    };

    internal static IReadOnlyDictionary<string, string> Options =>
        Sets.ToDictionary(pair => pair.Key, pair => Loc.Text(pair.Value.Name));

    internal static ICompanionPack Create(string id) => Sets.GetValueOrDefault(id, Sets[DefaultId]).Create();
}
