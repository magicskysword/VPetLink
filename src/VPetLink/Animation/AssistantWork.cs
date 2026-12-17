using System;
using System.Linq;
using System.Windows;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;
using static VPet_Simulator.Core.GraphInfo;
using Work = VPet_Simulator.Core.GraphHelper.Work;
using Finish = VPet_Simulator.Core.WorkTimer.FinishWorkInfo;

namespace VPet.Plugin.VPetLink;

internal sealed class AssistantWork(IMainWindow window) : IDisposable
{
    private readonly Main _main = window.Main;
    private Work? _job;
    private (int Level, int Extra) _rate;
    private IGameSave? _save;
    private DateTime _start;
    private AssistantDisplay? _display;
    private sealed record Pause(IGameSave Owner, long Since, TimeSpan Elapsed, double Earnings)
    {
        internal bool CanResume(IGameSave? save, int idleMinutes, long now) =>
            ReferenceEquals(Owner, save) && idleMinutes > 0 && now - Since < idleMinutes * 60_000L;
    }

    private Pause? _pause;
    private bool _pausing;
    private bool _yielded;
    private long _retryAfter;

    internal string? Notice { get; private set; }

    // 原生 Stop 会保留 NowWork，且另一项工作可以直接覆盖计时器。
    private bool OwnsJob => _job != null && _main.State == Main.WorkingState.Work &&
        ReferenceEquals(_main, window.Main) && ReferenceEquals(_main.Core.Save, _save) &&
        ReferenceEquals(_main.NowWork, _job) && _main.WorkTimer.StartTime == _start;

    internal bool Update(bool requested, int activeSessions, string name, int idleMinutes)
    {
        try
        {
            if (_pause != null && !_pause.CanResume(_main.Core.Save, idleMinutes, Environment.TickCount64))
                _pause = null;
            if (_job != null && !OwnsJob) Detach(true);
            if (_job != null && window.ScheduleTask?.IsOn == true)
            {
                Reset();
                return false;
            }
            if (!requested)
            {
                Reset(idleMinutes > 0);
                return false;
            }
            if (_job != null)
            {
                var rate = RateFor(_save!.Level, activeSessions);
                if (rate != _rate)
                {
                    var next = CreateWork(_job, rate);
                    if (next != null)
                    {
                        // 宿主逐次读取同一工作实例结算，换档时保留计时与累计收入。
                        _job.StrengthFood = next.StrengthFood;
                        _job.StrengthDrink = next.StrengthDrink;
                        _job.LevelLimit = next.LevelLimit;
                        _job.MoneyBase = next.MoneyBase;
                        _rate = rate;
                    }
                }
                if (_job.nametrans != name) _job.nametrans = name;
                _display?.Update(activeSessions, name);
                return true;
            }
            if (_yielded || Environment.TickCount64 < _retryAfter) return false;

            var core = _main.Core;
            if (_main.State != Main.WorkingState.Nomal || window.ScheduleTask?.IsOn == true ||
                core.Save is not { Mode: not IGameSave.ModeType.Ill } save || core.Graph == null ||
                !_main.IsWorking || _main.isPress || _main.PlayingVoice || _main.MsgBar?.Visibility == Visibility.Visible ||
                _main.DisplayType.Type != GraphType.Default ||
                DateTime.Now - _main.LastInteractionTime < TimeSpan.FromSeconds(2)) return false;

            _rate = RateFor(save.Level, activeSessions);
            var work = core.Graph.GraphConfig.Works
                .Where(w => w.Type == Work.WorkType.Work && !string.IsNullOrWhiteSpace(w.Graph) &&
                            w.Time > 0 && (!core.Controller!.EnableFunction || w.LevelLimit <= save.Level))
                .OrderByDescending(w => string.Equals(w.Graph, "workone", StringComparison.OrdinalIgnoreCase))
                .ThenBy(w => w.LevelLimit)
                .Where(w => core.Graph.FindGraph(w.Graph, AnimatType.B_Loop, save.Mode)
                    is { IsReady: true, IsFail: false })
                .Select(template => CreateWork(template, _rate))
                .FirstOrDefault(w => w != null);
            if (work == null)
            {
                Notice = Loc.Text("当前角色没有可用的工作，暂时仅显示状态。");
                _retryAfter = Environment.TickCount64 + 5000;
                return false;
            }

            var timer = _main.WorkTimer;
            _save = save;
            _job = work;
            work.nametrans = name;
            if (!_main.StartWork(work) || !ReferenceEquals(_main.NowWork, work))
            {
                _job = null;
                _save = null;
                _yielded = true;
                Notice = Loc.Text("游戏未能开始工作，暂时仅显示状态。");
                return false;
            }

            _start = timer.StartTime;
            _main.Event_WorkEnd += OnFinished;
            _main.Event_WorkStart += OnReplaced;
            _display = new AssistantDisplay(window, _pause?.Elapsed ?? TimeSpan.Zero, _pause?.Earnings ?? 0);
            _pause = null;
            _display.Attach(activeSessions, name);
            try
            {
                _display.AttachLines();
                Notice = null;
            }
            catch (Exception)
            {
                // 点击台词独立于原生计时和结算。
                Notice = Loc.Text("已开工，专属点击台词暂不可用。");
            }
            return true;
        }
        catch (Exception)
        {
            Reset();
            _yielded = true;
            Notice = Loc.Text("工作联动暂不可用，当前仅显示状态。");
            return false;
        }
    }

    private static (int Level, int Extra) RateFor(int level, int sessions) =>
        (Math.Clamp(level, 0, 4000) / 5 * 5, Math.Clamp(sessions, 1, 3) - 1);

    private static Work? CreateWork(Work template, (int Level, int Extra) rate)
    {
        var work = (Work)template.Clone();
        work.Name = AssistantDisplay.JobName;
        work.nametrans = "Agent";
        // 原生计时器按分钟到期并播报完成，联动工作由最后一个运行中的回合收尾。
        work.Time = int.MaxValue;
        // 以文案的消耗为基准，每五级解锁一档，用游戏的自动优化计算本档收益。
        work.LevelLimit = rate.Level;
        work.StrengthFood = 3.5 + rate.Extra * 0.1;
        work.StrengthDrink = 2.5 + rate.Extra * 0.1;
        work.Feeling = 1;
        work.FinishBonus = 0;
        work.FixOverLoad();
        return double.IsFinite(work.MoneyBase) && work.MoneyBase > 0 && !work.IsOverLoad() ? work : null;
    }

    private void OnFinished(Finish result)
    {
        if (!ReferenceEquals(result.work, _job)) return;
        // Stop 同步回报刚结束的一段。累计量只用于下段显示，不回写游戏计时器。
        if (_pausing && result.Reason == Finish.StopReason.Other && _save != null && _display != null)
            _pause = new(_save, Environment.TickCount64, _display.TotalTime(TimeSpan.FromMinutes(result.spendtime)),
                _display.TotalEarnings(result.count));
        Detach(result.Reason != Finish.StopReason.TimeFinish);
    }

    private void OnReplaced(Work work) => Detach(true);

    private void Detach(bool waitForIdle)
    {
        _main.Event_WorkEnd -= OnFinished;
        _main.Event_WorkStart -= OnReplaced;
        _job = null;
        _save = null;
        _yielded = waitForIdle;
        _display?.Dispose();
        _display = null;
    }

    private void Reset(bool pause = false)
    {
        if (!pause) _pause = null;
        _yielded = false;
        _retryAfter = 0;
        Notice = null;
        if (_job == null) return;
        try
        {
            if (!OwnsJob) { Detach(false); return; }
            // 休息日程只启动倒计时。Stop 同步广播结束事件，不能让日程将它误判为自己的工作被中断。
            var schedule = window.ScheduleTask;
            bool resting = schedule?.IsOn == true;
            if (resting) schedule!.IsOn = false;
            try
            {
                _pausing = pause && !resting;
                if (OwnsJob) _main.WorkTimer.Stop(reason: Finish.StopReason.Other);
            }
            finally
            {
                _pausing = false;
                if (resting && ReferenceEquals(schedule, window.ScheduleTask)) schedule!.IsOn = true;
                if (!OwnsJob) Detach(false);
            }
        }
        catch (Exception)
        {
            Notice = Loc.Text("游戏未能正常结束联动工作，请检查当前工作状态。");
        }
    }

    public void Dispose() => Reset();
}
