using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace VPet.Plugin.VPetLink;

internal sealed class LocalPreview(PreviewKind kind, LinkSettings selection)
{
    private readonly Stopwatch _clock = new();
    public PreviewKind Kind => kind;
    public LinkMode Mode => selection.Mode;
    public bool ShowsDesk => Mode == LinkMode.Assistant && kind is PreviewKind.Full or PreviewKind.Run or PreviewKind.HighFive;
    public CompanionCue Cue => kind != PreviewKind.Music ? CompanionCue.None :
        _clock.ElapsedMilliseconds < 5400 ? CompanionCue.Music : CompanionCue.MusicPeak;
    public string PackId => kind is PreviewKind.Full or PreviewKind.Crowd ? selection.CompanionPackId : CompanionSets.DefaultId;
    public int Count => kind switch
    {
        PreviewKind.Crowd => selection.CompanionLimit,
        PreviewKind.Full => 3,
        _ => Math.Max(2, GroupSize(kind))
    };

    internal static int GroupSize(PreviewKind? kind) => kind switch
    {
        PreviewKind.SkipRope or PreviewKind.Volley or PreviewKind.Pyramid => 3,
        PreviewKind.Tug or PreviewKind.Train => 4,
        _ => 0
    };

    public void SetVisible(bool visible)
    {
        if (visible) _clock.Start();
        else _clock.Stop();
    }

    public PetSnapshot? Read() => kind == PreviewKind.Crowd
        ? Visitors(Count, _clock.ElapsedMilliseconds, 16000, 18000)
        : Sample(kind, _clock.ElapsedMilliseconds);

    private static PetSnapshot? Visitors(int count, long elapsed, int leave, int end)
    {
        if (elapsed >= end) return null;
        var visitors = new List<ChildStatus>(count);
        if (elapsed < leave)
            for (int i = 0; i < count; i++) visitors.Add(new($"preview/{i}", PetState.Idle));
        return new(PetState.Idle, 0, 0, visitors);
    }

    internal static PetSnapshot? Sample(PreviewKind kind, long elapsed)
    {
        int count = GroupSize(kind);
        if (count > 0) return Visitors(count, elapsed, 12000, 14200);

        // 子任务只供显示，真实的工作时长及结算仍由宿主负责。
        bool full = kind == PreviewKind.Full;
        long leave = kind switch
        {
            PreviewKind.Full => 14000,
            PreviewKind.Run => 5800,
            PreviewKind.Music => 9600,
            _ => 7200
        };
        if (elapsed >= leave + (full ? 5200 : 2200)) return null;
        PetState state = kind == PreviewKind.Music ? PetState.Idle : !full ? PetState.Running : elapsed switch
        {
            < 4000 => PetState.Running,
            < 7000 => PetState.Waiting,
            < 10000 => PetState.Completed,
            < 14000 => PetState.Failed,
            < 17000 => PetState.Running,
            _ => PetState.Completed
        };
        var children = new List<ChildStatus>(3);
        if (elapsed < leave + (full ? 3000 : 0)) children.Add(new("1", PetState.Running));
        if (elapsed < leave + (full ? 1500 : 0)) children.Add(new("2", PetState.Running));
        if (full && elapsed < leave) children.Add(new("3", state));
        return new(state, 0, 0, children);
    }
}
