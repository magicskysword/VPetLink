using System;
using System.Windows;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;
using static VPet_Simulator.Core.GraphInfo;

namespace VPet.Plugin.VPetLink;

internal sealed class PetAnimator(IMainWindow window) : IDisposable
{
    private PetState _state;
    private LinkMode _mode;
    private IGraph? _clip;
    private IGraph.TaskControl? _control;
    private int _generation;
    private bool _pending;
    private bool _disposed;
    private long _retryAfter;
    internal bool HasError { get; private set; }

    private bool Sustain => _mode == LinkMode.Assistant && _state == PetState.Running;

    // 宿主可能用同一个动画对象开始真实工作，需要同时核对播放实例。
    private bool OwnsClip => _clip != null && window.Main is { State: Main.WorkingState.Nomal } main &&
        ReferenceEquals(main.DisplayType, _clip.GraphInfo) && ReferenceEquals(_clip.Control, _control);

    private bool CanPlay => window.Main is
        { IsWorking: true, State: Main.WorkingState.Nomal, isPress: false, PlayingVoice: false } main &&
        main.MsgBar?.Visibility != Visibility.Visible && window.Core.Graph != null &&
        window.Core.Save is { Mode: not IGameSave.ModeType.Ill } &&
        DateTime.Now - main.LastInteractionTime >= TimeSpan.FromSeconds(2);

    internal void Update(PetState state, LinkMode mode)
    {
        if (_disposed) return;
        try { UpdateCore(state, mode); }
        catch (Exception) { Fail(); }
    }

    private void UpdateCore(PetState state, LinkMode mode)
    {
        if (_state != state || _mode != mode)
        {
            Release();
            _state = state;
            _mode = mode;
            _pending = state != PetState.Idle;
            _retryAfter = 0;
            HasError = false;
        }

        if (_clip != null)
        {
            if (OwnsClip && CanPlay) return;
            Release();
            _pending = Sustain;
        }
        if (!_pending || Environment.TickCount64 < _retryAfter || !CanPlay ||
            window.Main.DisplayType.Type != GraphType.Default) return;

        _pending = false;
        if (SelectClip() is { } first) Play(first);
        else if (Sustain)
        {
            // 刚切换角色时，动作库中的片段可能仍在加载。
            _pending = true;
            _retryAfter = Environment.TickCount64 + 3000;
        }
    }

    private IGraph? SelectClip()
    {
        var (name, fallback) = _state switch
        {
            PetState.Running => ("workone", GraphType.Work),
            PetState.Waiting => ("think", GraphType.Say),
            PetState.Completed => ("shining", GraphType.Switch_Up),
            PetState.Failed => ("serious", GraphType.Switch_Down),
            _ => throw new InvalidOperationException()
        };
        if (First(name) is { } preferred) return preferred;
        if (window.Core.Graph!.GraphsName.TryGetValue(fallback, out var names))
            foreach (var candidate in names)
                if (First(candidate) is { } clip) return clip;
        return _state == PetState.Running ? First("think") : null;
    }

    private IGraph? First(string name)
    {
        if (Find(name, AnimatType.B_Loop) is { } body)
            return Find(name, AnimatType.A_Start) ?? body;
        return Find(name, AnimatType.Single);
    }

    private IGraph? Find(string name, AnimatType part)
    {
        var clip = window.Core.Graph!.FindGraph(name, part, window.Core.Save!.Mode);
        if (clip is not { IsReady: true, IsFail: false }) return null;
        // 自循环片段不会自然回调，只有持续工作时才由状态变化负责结束它。
        if (clip.IsLoop && !(Sustain && part is AnimatType.B_Loop or AnimatType.Single)) return null;
        return clip;
    }

    private void Play(IGraph clip)
    {
        var generation = ++_generation;
        _clip = clip;
        var main = window.Main;
        // 动画结束回调可能来自后台线程，切回 UI 后还要确认它属于当前这次播放。
        main.Display(clip, () => main.Dispatcher.InvokeAsync(() =>
        {
            try { Advance(generation); }
            catch (Exception) { Fail(); }
        }));
        _control = clip.Control;
    }

    private void Advance(int generation)
    {
        if (generation != _generation || !OwnsClip) return;
        var info = _clip!.GraphInfo;
        if (CanPlay)
        {
            var next = info.Animat switch
            {
                AnimatType.Single when Sustain => Find(info.Name, AnimatType.Single),
                AnimatType.B_Loop when !Sustain => Find(info.Name, AnimatType.C_End),
                AnimatType.A_Start or AnimatType.B_Loop => Find(info.Name, AnimatType.B_Loop)
                    ?? Find(info.Name, AnimatType.C_End),
                _ => null
            };
            if (next != null)
            {
                Play(next);
                return;
            }
        }
        Release();
        _pending = Sustain;
    }

    private void Release()
    {
        ++_generation;
        try
        {
            if (OwnsClip) window.Main.DisplayToNomal();
        }
        catch (Exception) { HasError = true; }
        finally
        {
            _clip = null;
            _control = null;
        }
    }

    private void Fail()
    {
        HasError = true;
        _pending = false;
        Release();
    }

    internal void Reset()
    {
        _state = PetState.Idle;
        _pending = false;
        Release();
    }

    public void Dispose()
    {
        _disposed = true;
        Reset();
    }
}
