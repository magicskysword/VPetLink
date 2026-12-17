using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using VPet_Simulator.Windows.Interface;

namespace VPet.Plugin.VPetLink;

internal sealed record TalkTarget(string Mode, string? Name = null, string? Assembly = null, string? Type = null)
{
    internal bool Matches(TalkTarget other) => Mode == other.Mode && Name == other.Name;
}

internal sealed record TalkHistory(TalkTarget? Original, bool Paused = false);

internal sealed class TalkMount(IMainWindow host, PetTalk talk, Action<TalkHistory?> persist)
{
    // Windows 版只在具体宿主上公开了切换索引和装卸控件的方法。
    private readonly FieldInfo? _index = host.GetType().GetField("TalkAPIIndex");
    private readonly FieldInfo? _box = host.GetType().GetField("TalkBox");
    private readonly MethodInfo? _remove = host.GetType().GetMethod("RemoveTalkBox", Type.EmptyTypes);
    private readonly MethodInfo? _load = host.GetType().GetMethod("LoadTalkDIY", Type.EmptyTypes);
    private Grid Grid => host.Main.ToolBar.MainGrid;
    private ITalkAPI? Current => _index?.GetValue(host) is int i && i >= 0 && i < host.TalkAPI.Count
        ? host.TalkAPI[i] : null;

    private TalkHistory? _history;
    private TalkTarget? _last;
    private UIElement? _previousBox;
    private ITalkAPI? _previousApi;
    private bool _enabled;
    private bool _automatic;
    private bool _tookOver;
    private bool _selected;
    private string? _notice;

    internal bool Attached => talk.Parent == Grid;
    internal bool Paused => _automatic && _history?.Paused == true;
    internal string? Notice => _notice ?? (Paused ? Loc.Text("已暂停 · 使用游戏选择") : null);

    private TalkTarget Selection()
    {
        var chat = host.Set["CGPT"];
        var mode = chat.GetString("type", "");
        if (mode != "DIY") return new(mode == "LB" ? "LB" : "OFF");
        var name = chat.GetString("DIY", "");
        var api = Current;
        if (api == null || api.APIName != name) return new("DIY", name);
        var type = api.GetType();
        return new("DIY", name, type.Assembly.GetName().Name, type.FullName);
    }

    private bool IsOurs(TalkTarget target) => target.Mode == "DIY" && target.Name == talk.APIName;

    private void Remember(TalkHistory? value)
    {
        if (_history == value) return;
        _history = value;
        persist(value);
    }

    internal void Configure(WorkOptions work, TalkHistory? history)
    {
        bool first = _last == null;
        if (first) _history = history;
        else ObserveChoice(work.MainAgent != null);
        bool enabled = work.MainAgent != null;
        bool automatic = enabled && work.AutoTakeover;
        bool activate = automatic && !_automatic;
        bool closing = _enabled && !enabled;
        _enabled = enabled;
        _automatic = automatic;
        if (_index == null || _box == null || _load == null || _remove == null || !host.TalkAPI.Contains(talk))
        {
            _notice = enabled ? Loc.Text("请在游戏设置中手动选择接口") : null;
            return;
        }

        var choice = Selection();
        _last = choice;
        _selected = IsOurs(choice) && Current == talk && Attached;
        if (!automatic && (_tookOver || closing && _selected))
        {
            Release(choice);
            return;
        }
        if ((!automatic || _selected) && _history?.Paused == true) Remember(null);
        if (!activate || _selected) return;

        // 宿主先按自身存档挂载。上次接管后玩家改过选择时，保持新选择，直到明确恢复。
        if (first && (Paused || _history?.Original is { } old && !old.Matches(choice)))
        {
            Remember(new(null, true));
            return;
        }
        TakeOver(choice);
    }

    internal void Resume()
    {
        if (Paused) TakeOver(Selection());
    }

    private void TakeOver(TalkTarget choice)
    {
        if (IsOurs(choice) && Attached && Current == talk)
        {
            _selected = true;
            Remember(_history?.Paused == true ? null : _history);
            return;
        }
        _notice = null;
        _last = choice;
        var previous = _history?.Original;
        var original = previous != null && previous.Matches(choice) && previous.Type != null ? previous : choice;
        _previousBox = _box!.GetValue(host) as UIElement;
        // 重启后宿主只按名称取首项，同名时该实例未必是上次的选择。
        _previousApi = previous == null && choice.Mode == "DIY" && Current is { } api &&
            api.APIName == choice.Name && api != talk && Grid.Children.Contains(api.This) ? api : null;
        try
        {
            _remove!.Invoke(host, null);
            _index!.SetValue(host, host.TalkAPI.IndexOf(talk));
            _load!.Invoke(host, null);
            if (!Attached) throw new InvalidOperationException(Loc.Text("无法挂载桌宠对话。"));
            _tookOver = true;
            Remember(new(original));
        }
        catch
        {
            _tookOver = false;
            Restore(original);
            throw;
        }
    }

    internal void Observe() => ObserveChoice(false);

    private void ObserveChoice(bool activating)
    {
        if (_last == null || !_enabled && !activating) return;
        var choice = Selection();
        bool selected = IsOurs(choice) && Current == talk && Attached;
        if (selected && !_selected)
        {
            // 原生下拉框先切换索引，再移除新索引的控件，之前的接口有时还在工具栏上。
            var previous = _tookOver ? _history?.Original : _last;
            if (previous != null && !IsOurs(previous))
            {
                if (Resolve(previous) is { } api) Grid.Children.Remove(api.This);
                Remember(new(previous));
            }
            _tookOver = false;
            _notice = null;
        }
        else if (!selected && (_selected || _tookOver &&
                 (!Attached || Current != talk || !_last.Matches(choice))))
        {
            // 用户已改选其他接口，只撤下自己的控件，避免按新索引误卸载。
            // 从原生聊天切回 DIY 时，单选框可能仍沿用临时索引。
            if (Current == talk && Attached && choice.Mode == "DIY" && !IsOurs(choice))
                Restore(choice);
            else
            {
                Grid.Children.Remove(talk);
                if (Current == talk) _index!.SetValue(host, -1);
            }
            _previousApi = null;
            _previousBox = null;
            _tookOver = false;
            _notice = null;
            Remember(_automatic ? new(null, true) : null);
        }
        _selected = selected;
        _last = choice;
    }

    private ITalkAPI? Resolve(TalkTarget target)
    {
        if (target.Mode != "DIY" || string.IsNullOrEmpty(target.Name) || IsOurs(target)) return null;
        bool Matches(ITalkAPI api) => api != talk && api.APIName == target.Name &&
            (target.Type == null || api.GetType().FullName == target.Type &&
                api.GetType().Assembly.GetName().Name == target.Assembly);
        if (_previousApi != null && host.TalkAPI.Contains(_previousApi) && Matches(_previousApi)) return _previousApi;
        var candidates = host.TalkAPI.Where(Matches).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private void Release(TalkTarget choice)
    {
        _notice = null;
        var restored = Restore(_history?.Original);
        // 只有玩家在游戏里明确选了本接口，关闭时才需要同步宿主选择。
        if (IsOurs(choice) && IsOurs(Selection()))
        {
            var chat = host.Set["CGPT"];
            chat.SetString("DIY", restored.Name ?? "");
            chat.SetString("type", restored.Mode);
        }
        _last = restored;
        _previousApi = null;
        _previousBox = null;
        _selected = _tookOver = false;
        Remember(null);
    }

    private TalkTarget Restore(TalkTarget? original)
    {
        Grid.Children.Remove(talk);
        _index!.SetValue(host, -1);
        if (original?.Mode == "OFF") return original;
        if (original != null && Resolve(original) is { } api)
        {
            _index.SetValue(host, host.TalkAPI.IndexOf(api));
            try
            {
                _load!.Invoke(host, null);
                if (Grid.Children.Contains(api.This)) return original;
            }
            catch (TargetInvocationException) { }
            _index.SetValue(host, -1);
        }

        var selector = original?.Mode == "LB" ? _previousBox : null;
        if (selector == null)
        {
            var type = host.GetType().Assembly.GetType("VPet_Simulator.Windows.TalkSelect", true)!;
            selector = (UIElement)Activator.CreateInstance(type, host)!;
        }
        _box!.SetValue(host, selector);
        if (!Grid.Children.Contains(selector)) Grid.Children.Add(selector);
        if (original?.Mode != "LB") _notice = Loc.Text("原接口不可用，请在游戏设置中重选");
        return new("LB");
    }
}
