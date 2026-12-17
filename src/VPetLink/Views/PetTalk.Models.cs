using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace VPet.Plugin.VPetLink;

internal partial class PetTalk
{
    private ContextMenu? _picker;
    private CancellationTokenSource? _loading;

    private static string EffortLabel(string? value) => value switch
    {
        null or "" => "",
        "xhigh" => "XHigh",
        _ => char.ToUpperInvariant(value[0]) + value[1..]
    };

    private void DisplayModel(bool busy)
    {
        var agent = _options?.Work.MainAgent;
        var choice = _options?.CurrentModel;
        var name = choice?.Name ?? _chat?.ActualModel ?? Loc.Text("默认模型");
        var effort = EffortLabel(choice?.Effort ?? _chat?.ActualEffort);
        ModelName.Text = effort == "" ? name : $"{name}  {effort}";
        bool selectable = agent is not (null or AgentKind.DeepSeek);
        ModelArrow.Visibility = selectable ? Visibility.Visible : Visibility.Collapsed;
        ModelButton.IsEnabled = !busy && selectable;
        ToolTipService.SetShowOnDisabled(ModelButton, true);
        ModelButton.ToolTip = selectable ? ModelName.Text + Loc.Text(" · 点击选择模型") : Loc.Text("由 DeepSeek Harness 桌面版选择模型");

        var usage = _chat?.Context;
        string tip;
        if (usage is { Capacity: > 0, Used: >= 0 })
        {
            double fraction = Math.Min(1, (double)usage.Used / usage.Capacity);
            double length = 20 * Math.PI / UsageRing.StrokeThickness;
            UsageRing.StrokeDashArray = new DoubleCollection { length * fraction, length };
            UsageRing.Stroke = usage.Percent >= 90 ? Brushes.DarkOrange : ModelName.Foreground;
            UsageRing.Visibility = usage.Used > 0 ? Visibility.Visible : Visibility.Hidden;
            UsageText.Text = $"{usage.Percent}%";
            tip = Loc.Format($"上下文窗口\n已用 {usage.Percent}%（剩余 {100 - usage.Percent}%）\n已用 {usage.Used:N0} 标记，共 {usage.Capacity:N0} 标记");
        }
        else
        {
            UsageRing.Visibility = Visibility.Hidden;
            UsageText.Text = "—";
            tip = Loc.Text("客户端尚未提供当前上下文用量或窗口大小。");
        }
        UsagePanel.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetHelpText(UsagePanel, tip);
    }

    private void CloseModels()
    {
        _loading?.Cancel();
        if (_picker != null) _picker.IsOpen = false;
    }

    private void SelectModel(AgentKind agent, ModelChoice? choice)
    {
        if (_turn != null || _options?.Work.MainAgent != agent) return;
        CloseModels();
        if (_options.CurrentModel == choice) return;
        try
        {
            bool openCodeWindow = agent == AgentKind.OpenCode &&
                (choice == null || _options.CurrentModel == null ||
                 OpenCodeChat.Provider(choice.Id) != OpenCodeChat.Provider(_options.CurrentModel.Id));
            _options.SaveModel(_slot, agent, choice);
            bool restart = agent is AgentKind.ClaudeCode or AgentKind.Antigravity || openCodeWindow;
            if (restart)
            {
                _newWindow ??= true;
                _chat?.NewWindow(_newWindow.Value);
            }
            else _chat?.ClearModelUsage();
            ShowState();
            Status.Text = openCodeWindow
                ? _options.Work.ShareAcrossAgents ? Loc.Text("下次换窗，已开启跨服务商共享") : Loc.Text("下次换窗，仅使用该服务商的记录")
                : restart ? Loc.Text("下次发送时换窗，接上最近一组问答") : Loc.Text("下条消息使用所选模型");
            Draft.Focus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = Loc.Text("无法保存模型选择，请检查存档目录。");
        }
    }

    private async void ChooseModel(object sender, RoutedEventArgs args)
    {
        if (_turn != null || _options?.Work.MainAgent is not { } agent) return;
        CloseModels();
        var options = _options;
        var slot = _slot;
        var selected = options.CurrentModel;
        var menu = _picker = new ContextMenu
        {
            PlacementTarget = ModelButton, Placement = PlacementMode.Top,
            MaxHeight = Math.Min(SystemParameters.WorkArea.Height * .75, 500)
        };
        menu.Closed += (_, _) =>
        {
            if (_picker != menu) return;
            _picker = null;
            _loading?.Cancel();
        };

        MenuItem Option(string text, ModelChoice? choice)
        {
            var item = new MenuItem { Header = text, IsChecked = choice?.Id == selected?.Id && choice?.Effort == selected?.Effort };
            item.Click += (_, _) => SelectModel(agent, choice);
            return item;
        }

        menu.Items.Add(Option(Loc.Text("跟随默认模型"), null));
        menu.Items.Add(new Separator());
        if (agent == AgentKind.Antigravity)
        {
            var field = new TextBox { Text = selected?.Id ?? "", MinWidth = 200, MaxLength = 180, Padding = new Thickness(5) };
            menu.Items.Add(new MenuItem { Header = Loc.Text("输入 agy models 中的模型 ID"), IsEnabled = false });
            menu.Items.Add(new MenuItem { Header = field, StaysOpenOnClick = true });
            void Confirm()
            {
                var id = field.Text.Trim();
                if (id.Length > 0 && char.IsAsciiLetterOrDigit(id[0]) &&
                    id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '[' or ']'))
                    SelectModel(agent, new(id, id));
                else Status.Text = Loc.Text("请检查模型 ID。");
            }
            var apply = new MenuItem { Header = Loc.Text("使用此模型") };
            apply.Click += (_, _) => Confirm();
            field.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Confirm(); } };
            menu.Items.Add(apply);
            menu.IsOpen = true;
            field.Focus();
            return;
        }

        var progress = new MenuItem { Header = Loc.Text("正在读取模型…"), IsEnabled = false };
        menu.Items.Add(progress);
        menu.IsOpen = true;
        using var load = _loading = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var models = await Task.Run(() => agent switch
            {
                AgentKind.Codex => CodexChat.ListModelsAsync(PetWorkspace.For(slot).DirectoryPath(), options.Work.Proxy, load.Token),
                AgentKind.ClaudeCode => ClaudeChat.ListModelsAsync(PetWorkspace.For(slot).DirectoryPath(), options.Work.ClaudeApi,
                    options.Work.Proxy, load.Token),
                AgentKind.OpenCode when options.Bindings.FirstOrDefault(b => b.Agent == agent) is { } binding =>
                    OpenCodeChat.ListModelsAsync(binding.Address, load.Token),
                _ => throw new IOException(Loc.Text("请先在联动页绑定此 Agent。"))
            }, load.Token);
            if (_picker != menu || load.IsCancellationRequested) return;
            if (models.Length == 0) { progress.Header = Loc.Text("客户端未提供可选模型"); return; }
            menu.Items.Remove(progress);
            foreach (var model in models)
            {
                var choice = new ModelChoice(model.Id, model.Name);
                if (!choice.Valid) continue;
                if (model.Efforts.Length == 0) { menu.Items.Add(Option(model.Name, choice)); continue; }
                var row = new MenuItem { Header = model.Name, IsChecked = model.Id == selected?.Id };
                row.Items.Add(Option(model.DefaultEffort == null ? Loc.Text("默认推理强度") : Loc.Format($"默认 · {EffortLabel(model.DefaultEffort)}"), choice));
                foreach (var level in model.Efforts)
                    row.Items.Add(Option(EffortLabel(level), choice with { Effort = level }));
                menu.Items.Add(row);
            }
        }
        catch (Exception e)
        {
            if (_picker != menu) return;
            progress.Header = Loc.Text("未能读取模型");
            Status.Text = e is IOException ? e.Message : Loc.Text("无法读取模型，请检查客户端连接和登录。");
        }
        finally { if (_loading == load) _loading = null; }
    }
}
