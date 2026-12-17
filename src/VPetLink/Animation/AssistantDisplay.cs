using System;
using System.Windows;
using System.Windows.Controls;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;

namespace VPet.Plugin.VPetLink;

internal sealed class AssistantDisplay(IMainWindow window, TimeSpan previousTime, double previousEarnings) : IDisposable
{
    internal const string JobName = "VPetLink.Assistant";
    private string _titleText = "";

    private readonly Main _main = window.Main;
    private readonly WorkTimer _timer = window.Main.WorkTimer;
    private readonly int _originalPage = window.Main.WorkTimer.DisplayType;
    private Action? _removeLines;
    private Button? _switch;
    private UIElement? _stop;
    private UIElement? _progress;
    private Visibility _stopVisibility;
    private Visibility _progressVisibility;
    private TextBlock? _title, _number, _unit;
    private int _sessions;

    internal TimeSpan TotalTime(TimeSpan current) => previousTime + (current > TimeSpan.Zero ? current : TimeSpan.Zero);
    internal double TotalEarnings(double current) => previousEarnings + current;

    internal void AttachLines()
    {
        // 指定 Working 后，游戏按工作状态和工作名筛选点击台词。
        static ClickText Line(string text) => new(text) { Working = JobName };
        ClickText[] lines =
        [
            Line(Loc.Text("嘘，任务还在跑呢～")),
            Line(Loc.Text("我帮你盯着进度，你先歇一会儿吧！")),
            Line(Loc.Text("收到摸摸啦，继续干活～"))
        ];
        var pool = window.ClickTexts;
        pool.AddRange(lines);
        _removeLines = () =>
        {
            foreach (var line in lines) pool.Remove(line);
        };
    }

    internal void Attach(int sessions, string name)
    {
        _sessions = sessions;
        _titleText = name + Loc.Text("中……");
        _timer.DisplayType = 0;
        _timer.DisplayUI();
        _title = _timer.FindName("tNow") as TextBlock;
        _number = _timer.FindName("tNumber") as TextBlock;
        _unit = _timer.FindName("tNumberUnit") as TextBlock;
        _stop = _timer.FindName("btnStop") as UIElement;
        _progress = _timer.FindName("PBLeft") as UIElement;
        _switch = _timer.FindName("btnSwitch") as Button;
        if (_stop != null)
        {
            _stopVisibility = _stop.Visibility;
            _stop.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        }
        if (_progress != null)
        {
            _progressVisibility = _progress.Visibility;
            _progress.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        }
        // 原生计时器在切页和时钟更新时都会重写数字与单位。
        if (_switch != null) _switch.Click += OnSwitch;
        _main.TimeUIHandle += Render;
        Render(_main);
    }

    internal void Update(int sessions, string name)
    {
        if (_sessions == sessions && _titleText == name + Loc.Text("中……")) return;
        _sessions = sessions;
        _titleText = name + Loc.Text("中……");
        Render(_main);
    }

    private void OnSwitch(object sender, RoutedEventArgs args) => Render(_main);

    private void Render(Main main)
    {
        if (main.State != Main.WorkingState.Work || main.NowWork?.Name != JobName) return;
        switch (_timer.DisplayType)
        {
            case 0:
                if (_title != null && _title.Text != _titleText) _title.Text = _titleText;
                if (previousTime > TimeSpan.Zero) _timer.ShowTimeSpan(TotalTime(DateTime.Now - _timer.StartTime));
                break;
            case 1:
                if (_title != null) _title.Text = Loc.Text("活跃会话");
                if (_number != null) _number.Text = _sessions.ToString();
                if (_unit != null) _unit.Text = Loc.Text("个");
                break;
            case 2:
                if (_number != null) _number.Text = TotalEarnings(_timer.GetCount).ToString("F2");
                break;
        }
    }

    public void Dispose()
    {
        _main.TimeUIHandle -= Render;
        if (_switch != null) _switch.Click -= OnSwitch;
        _removeLines?.Invoke();
        _removeLines = null;
        _stop?.SetCurrentValue(UIElement.VisibilityProperty, _stopVisibility);
        _progress?.SetCurrentValue(UIElement.VisibilityProperty, _progressVisibility);
        _timer.DisplayType = _originalPage;
    }
}
