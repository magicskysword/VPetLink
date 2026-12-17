using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualBasic.FileIO;
using RegistrationKind = VPet.Plugin.VPetLink.DeepSeekSetup.RegistrationKind;

namespace VPet.Plugin.VPetLink;

internal partial class LinkWindow
{
    private int _scan;
    private static Brush IconPlate(AgentKind kind) => kind switch
    {
        AgentKind.OpenCode => Brushes.MidnightBlue,
        AgentKind.ClaudeCode => Brushes.SeaShell,
        AgentKind.DeepSeek => Brushes.AliceBlue,
        _ => Brushes.GhostWhite
    };

    private sealed record ComponentRow(Binding Binding, string Name, string Status, string Usage,
        bool CanRemove, string Location, HookInstall? Hook = null, bool? Desktop = null, bool Residual = false,
        DeepSeekSetup.Registration? Registration = null, bool RepairBridge = false, bool Legacy = false,
        HookReview? Review = null)
    {
        public DrawingImage Icon => AgentIcons.Get(Binding.Agent);
        public Brush IconBackground => IconPlate(Binding.Agent);
        public Brush Tone => Hook is { NeedsRepair: true } or { CanEdit: false } || Residual || Review is { Verified: false }
            ? Brushes.SaddleBrown : Hook != null ? Brushes.Teal : Brushes.SlateGray;
        public Visibility Entries => Binding.Source == SourceKind.Hooks && HookConfiguration.ValidChannel(Binding.Address)
            ? Visibility.Visible : Visibility.Collapsed;
        public Visibility Repair => !PetData.Isolated && (RepairBridge || Hook is { CanEdit: true, NeedsRepair: true }) ? Visibility.Visible : Visibility.Collapsed;
        public string RepairLabel => Registration?.Kind == RegistrationKind.Legacy ? Loc.Text("迁移") : Loc.Text("修复");
        public Visibility Remove => !PetData.Isolated && (Registration?.CanRemove == true || Hook is { CanEdit: true }) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LocalCleanup => !PetData.Isolated && (Legacy || Registration?.CanClearLocal == true && Residual) ? Visibility.Visible : Visibility.Collapsed;
        public string RemoveLabel => Desktop.HasValue ? Loc.Text("用 DSH 卸载") : Loc.Text("移除钩子");
    }

    private sealed record Report(List<ComponentRow> Rows, int Count, bool Installed, bool InUse, bool Legacy);

    private static IEnumerable<Binding> RecentChannels()
    {
        var state = new DirectoryInfo(Path.Combine(HookCache.UserRoot, "state"));
        if (!state.Exists || state.Parent?.LinkTarget != null || state.LinkTarget != null) yield break;
        var cutoff = DateTime.UtcNow - HookState.RecoveryWindow;
        foreach (var file in state.EnumerateFiles("hooks-*.json"))
        {
            if (file.LinkTarget != null || file.LastWriteTimeUtc < cutoff) continue;
            string channel = Path.GetFileNameWithoutExtension(file.Name)["hooks-".Length..];
            if (HookConfiguration.ValidChannel(channel)) yield return new(SourceKind.Hooks, channel);
        }
    }

    private static Report ScanComponents(string slot, Binding[] bindings)
    {
        var usage = BindingUsage.Read(slot, bindings);
        var hooks = HookSetup.Inspect();
        var rows = new List<ComponentRow>();
        void Add(Binding binding, HookInstall? item)
        {
            bool codex = binding.Source == SourceKind.Hooks;
            string name = codex && binding.Address.Length != 0 ? $"Codex · {binding.Address}" : binding.Agent.Name();
            string status = item == null ? Loc.Text("未发现本插件钩子") :
                item.Count == 0 ? item.Status : Loc.Format($"{item.Status}  ·  {item.Count} 个事件");
            var (label, available) = usage.Describe(slot, binding);
            string path = item?.File ?? (codex ? HookSetup.UserFile() : AntigravitySetup.UserFile());
            if (item?.Relay.Length > 0) path += Loc.Text("\n\n转发工具\n") + item.Relay;
            rows.Add(new(binding, name, status, label, available, path, item));
        }

        foreach (var source in new[] { SourceKind.Hooks, SourceKind.Antigravity })
        {
            var found = hooks.Where(h => h.Binding.Source == source).ToList();
            foreach (var hook in found) Add(hook.Binding, hook);
            var saved = usage.ChannelsFor(source, source == SourceKind.Hooks ? RecentChannels() : []).ToArray();
            foreach (var binding in saved)
                if (!found.Any(h => BindingUsage.Matches(h.Binding, binding))) Add(binding, null);
            if (found.Count == 0 && saved.Length == 0)
                Add(new Binding(source, source == SourceKind.Hooks ? "default" : ""), null);
        }

        var dsh = new Binding(SourceKind.DeepSeek, "");
        var (use, canRemove) = usage.Describe(slot, dsh);
        foreach (bool desktop in new[] { true, false })
        {
            var info = DeepSeekSetup.Inspect(desktop);
            var registration = DeepSeekSetup.InspectRegistration(desktop);
            bool legacy = desktop && registration.UsesLocal && DeepSeekSetup.HasLegacy;
            bool residual = registration.CanClearLocal && (info.Installed || info.Residual);
            bool repair = registration.CanInstall && (residual || registration.Kind == RegistrationKind.Legacy ||
                registration.Kind == RegistrationKind.Broken && !registration.UsesLocal ||
                registration.UsesLocal && (!info.Paired || info.NeedsUpdate));
            string status = registration.Description;
            if (registration.UsesLocal) status += " · " + info.Description;
            rows.Add(new(dsh, desktop ? Loc.Text("DeepSeek Harness · 桌面版") : "DeepSeek Harness · Web",
                status, Loc.Text("两版共用绑定  ·  ") + use, canRemove, Loc.Format($"DSH 配置\n{registration.Directory}\n\n桥接记录\n{info.Directory}"),
                Desktop: desktop, Residual: repair || legacy || registration.Kind is RegistrationKind.Unknown or RegistrationKind.Broken,
                Registration: registration, RepairBridge: repair, Legacy: legacy));
        }
        return new(rows, hooks.Sum(h => h.Count), RelayRuntime.Installed,
            hooks.Any(h => !h.CanEdit || h.Relay.Contains(HookSetup.Relay, StringComparison.OrdinalIgnoreCase)),
            PetData.LegacyAvailable && PetData.Owned(new DirectoryInfo(PetData.LegacyWorkspace(slot))));
    }

    private void RefreshMaintenance(object sender, RoutedEventArgs e) => StartScan();

    private async void StartScan(string? notice = null)
    {
        int id = ++_scan;
        int version = ++_reviewVersion;
        RefreshButton.IsEnabled = HookRows.IsEnabled = Retire.IsEnabled = CleanHooks.IsEnabled = false;
        ScanStatus.Text = Loc.Text("正在核对用户级钩子、已保存的绑定与本机安装记录…");
        CleanupNotice.Visibility = notice == null ? Visibility.Collapsed : Visibility.Visible;
        CleanupNotice.Text = notice ?? "";
        try
        {
            var bindings = _saved.Bindings;
            var report = await Task.Run(() => ScanComponents(_slot, bindings));
            if (id != _scan || _lifetime.IsCancellationRequested) return;
            var hooks = report.Rows.Select(r => r.Hook).OfType<HookInstall>().ToArray();
            var reviews = await Task.Run(() => CodexHookCheck.InspectAsync(hooks, _lifetime.Token), _lifetime.Token);
            if (id != _scan || _lifetime.IsCancellationRequested) return;
            for (int i = 0; i < report.Rows.Count; i++)
            {
                var row = report.Rows[i];
                if (row.Binding.Source != SourceKind.Hooks ||
                    !reviews.TryGetValue(row.Binding.Address, out var review)) continue;
                report.Rows[i] = row with { Status = review.Summary, Review = review };
                if (version == _reviewVersion && BindingUsage.Matches(Saved(AgentKind.Codex), row.Binding))
                    CodexRow.SetReview(review);
            }
            HookRows.ItemsSource = report.Rows;
            HookRows.IsEnabled = true;
            CleanHooks.IsEnabled = !PetData.Isolated && report.Rows.Any(r => r.CanRemove && r.Hook is { CanEdit: true });
            string scope = PetData.Isolated ? Loc.Text("测试存档") : Loc.Text("当前用户的桌宠存档");
            ScanStatus.Text = Loc.Format($"共 {report.Count} 个钩子事件  ·  已核对{scope}  ·  {DateTime.Now:HH:mm:ss}");
            RelayStatus.Text = !report.Installed ? Loc.Text("没有安装独立副本") :
                PetData.Isolated ? Loc.Text("已安装独立副本 · 只读") :
                report.InUse ? Loc.Text("存在引用或待核对的配置，暂时保留副本。") : Loc.Text("未发现用户级钩子引用，可移除副本。");
            RelayStatus.ToolTip = HookSetup.Relay;
            Retire.IsEnabled = !PetData.Isolated && report.Installed && !report.InUse;
            Retire.Visibility = Retire.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            DataPath.Text = PetData.Workspace(_slot);
            LegacyData.Visibility = report.Legacy ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (id != _scan || _lifetime.IsCancellationRequested) return;
            HookRows.ItemsSource = null;
            ScanStatus.Text = Loc.Text("未能完成检查，暂时保护关联组件。") + ex.Message;
        }
        finally { if (id == _scan) RefreshButton.IsEnabled = true; }
    }

    private bool CanRemoveNow(Binding binding)
    {
        var usage = BindingUsage.Read(_slot, _saved.Bindings).Describe(_slot, binding);
        if (usage.CanRemove) return true;
        Error.Text = usage.Label;
        StartScan();
        return false;
    }

    private void SetBusy(bool busy, string? message = null)
    {
        if (_installing == busy) return;
        _installing = busy;
        Pages.IsEnabled = SaveButton.IsEnabled = PreviewButton.IsEnabled = !busy;
        if (busy) { FooterHint.Visibility = Visibility.Visible; FooterHint.Text = message; Error.Text = ""; }
        else UpdateFooter();
    }

    private static ComponentRow Selected(object sender) => (ComponentRow)((Button)sender).DataContext;
    private bool Confirm(string title, string detail) => MessageBox.Show(this, detail, title,
        MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private void InspectItem(object sender, RoutedEventArgs e)
    {
        var row = Selected(sender);
        MessageBox.Show(this, $"{row.Review?.Message ?? row.Status}\n{row.Usage}\n\n{row.Location}", row.Name,
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ReviewEntries(object sender, RoutedEventArgs e) => ShowGuide(Selected(sender).Binding, true);

    private async Task Maintain(Func<Task<string>> action)
    {
        if (_installing) return;
        if (_login != null) { Error.Text = Loc.Text("请先完成或取消登录检查。"); return; }
        SetBusy(true, Loc.Text("正在维护，请稍候…"));
        string? notice = null;
        try { notice = await action(); }
        catch (Exception ex) { Error.Text = Loc.Text("维护未完成。") + ex.Message; }
        finally
        {
            SetBusy(false);
            if (IsLoaded) StartScan(notice);
        }
    }

    private async void RepairItem(object sender, RoutedEventArgs e)
    {
        var row = Selected(sender);
        if (row.Desktop is bool desktop) { await ChangeDsh(false, desktop); return; }
        if (row.Hook is not { CanEdit: true } item ||
            !Confirm(Loc.Text("修复 ") + row.Name, Loc.Format($"备份配置并迁移到当前用户的转发器？将先检查运行环境，其他共用此配置的桌宠也会切换。\n\n{row.Location}\n\n目标\n{HookSetup.Relay}"))) return;
        await Maintain(async () =>
        {
            await Task.Run(() => HookSetup.Install(item.File, item.Binding, item));
            return row.Binding.Source == SourceKind.Hooks
                ? Loc.Text("钩子已更新。请在 Codex 的「设置 → 钩子」中确认新命令。")
                : Loc.Text("钩子已更新。请在 Antigravity 中开启新会话。");
        });
    }

    private async void RemoveItem(object sender, RoutedEventArgs e)
    {
        var row = Selected(sender);
        if (row.Desktop is bool desktop) { await ChangeDsh(true, desktop); return; }
        if (row.Hook is not { CanEdit: true } item) return;
        bool own = BindingUsage.Matches(Saved(row.Binding.Agent), row.Binding);
        if (!Confirm(Loc.Text("移除 ") + row.Name, Loc.Format($"确认只移除萝莉链接的 {item.Count} 个钩子事件？配置将先备份。") +
            (own ? Loc.Text("同时解除这只桌宠的对应绑定。") : "") + $"\n\n{row.Usage}\n\n{row.Location}")) return;
        await CleanApproved([item]);
    }

    private async void CleanAllHooks(object sender, RoutedEventArgs e)
    {
        if (PetData.Isolated || HookRows.ItemsSource is not List<ComponentRow> rows) return;
        var hooks = rows.Where(r => r.Hook != null).ToArray();
        var clear = hooks.Where(r => r.CanRemove && r.Hook!.CanEdit).ToArray();
        if (clear.Length == 0) return;
        string list = string.Join("\n", clear.Take(8).Select(r =>
            Loc.Format($"{r.Name} · {r.Hook!.Count} 个事件") +
            (BindingUsage.Matches(Saved(r.Binding.Agent), r.Binding) ? Loc.Text(" · 同时解绑本宠") : "")));
        if (clear.Length > 8) list += Loc.Format($"\n另有 {clear.Length - 8} 组，详见清理列表。");
        int skipped = hooks.Length - clear.Length;
        if (skipped > 0) list += Loc.Format($"\n\n保留 {skipped} 组其他桌宠在用或无法确认的配置。");
        if (Confirm(Loc.Text("一键清理钩子"), Loc.Format($"将备份配置并移除萝莉链接的 {clear.Length} 组用户级钩子，共 {clear.Sum(r => r.Hook!.Count)} 个事件。\n\n{list}\n\n保留共用转发器、DSH 桥接和桌宠数据。")))
            await CleanApproved(clear.Select(r => r.Hook!).ToArray());
    }

    private Task CleanApproved(HookInstall[] approved, string? failedBinding = null) => Maintain(async () =>
    {
        var bindings = _saved.Bindings;
        var result = await Task.Run(() => HookSetup.Remove(_slot, bindings, approved));
        string summary = Loc.Format($"已移除 {result.Removed.Count} 组钩子，共 {result.Removed.Sum(h => h.Count)} 个事件。");
        if (result.Warnings.Count > 0) summary += " " + string.Join(" ", result.Warnings);
        if (_lifetime.IsCancellationRequested) return summary;
        if (failedBinding != null) Error.Text = failedBinding + " " + summary;
        var keep = _saved.Bindings.Where(b => !result.Removed.Any(h => BindingUsage.Matches(b, h.Binding))).ToArray();
        if (keep.Length == _saved.Bindings.Length) return summary;
        if (!SaveSettings(_saved with { Bindings = keep }))
            return summary + Loc.Text(" 存档未能同步，请在联动页解绑。");
        foreach (var row in _rows) row.Refresh(Saved(row.Kind), row.View);
        return summary;
    });

    private async void RetireRelay(object sender, RoutedEventArgs e)
    {
        if (!Confirm(Loc.Text("移除共用转发器"), Loc.Format($"将独立副本移到本机备份目录？若有手动配置的项目级钩子，请先确认没有引用以下路径。\n\n{HookSetup.Relay}"))) return;
        await Maintain(async () => await Task.Run(RelayRuntime.Retire) is { } backup
            ? Loc.Text("转发器已移至 ") + backup : Loc.Text("未发现已安装的独立副本。"));
    }
    private async void RemoveBridgeFiles(object sender, RoutedEventArgs e)
    {
        var row = Selected(sender);
        if (row.Desktop is not bool desktop) return;
        bool legacy = row.Legacy;
        if (!Confirm(Loc.Text("清理 ") + row.Name, (legacy ? Loc.Text("只备份旧版桥接，保留当前版本。") :
            Loc.Text("仅将可确认归属的桥接文件移至本机备份，不会更改 DSH 的插件注册。若仍注册，请优先使用「用 DSH 卸载」。")) +
            Loc.Format($"\n\n备份含私人配对资料，请勿分享。\n{DeepSeekSetup.BackupRoot}"))) return;
        await Maintain(async () =>
        {
            if (!CanRemoveNow(row.Binding)) return Loc.Text("请重新检查占用。");
            await Task.Run(() =>
            {
                if (legacy) DeepSeekSetup.ClearLegacy();
                else
                {
                    var info = DeepSeekSetup.Inspect(desktop);
                    if (!info.Residual && !info.Installed) throw new IOException(Loc.Text("桥接状态已变化，请重新检查。"));
                    DeepSeekSetup.ClearLocal(desktop);
                }
            });
            DshChat.IsChecked = DeepSeekSetup.ChatInstalled;
            UpdateAgentHint();
            return Loc.Text("桥接文件已备份，请勿分享备份中的配对信息。");
        });
    }

    private void PrepareChatCleanup()
    {
        if (!_releaseChat()) throw new IOException(Loc.Text("请先等本宠回复或模型加载结束。"));
    }

    private async void LogoutPet(object sender, RoutedEventArgs e)
    {
        if (!Confirm(Loc.Text("退出本宠 ChatGPT"), Loc.Text("将结束本宠的当前对话窗口，清空草稿，并退出桌宠专用 Codex 的登录。不会退出日常使用的 Codex。"))) return;
        await Maintain(async () =>
        {
            PrepareChatCleanup();
            var proxy = _saved.Work.Proxy;
            var token = _lifetime.Token;
            return await Task.Run(() => CodexChat.LogoutAsync(PetWorkspace.For(_slot).DirectoryPath(), proxy, token));
        });
    }

    private async void ClearChatData(object sender, RoutedEventArgs e)
    {
        if (!Confirm(Loc.Text("清理本宠对话数据"), Loc.Text("将本宠所有主 Agent 的本地问答、记忆、笔记和 DSH 消息记录移至回收站，关闭当前对话并清空草稿。保留人格、登录和各客户端的历史。旧版工作区可单独清理。\n\n") + PetData.Workspace(_slot))) return;
        await Maintain(() =>
        {
            PrepareChatCleanup();
            PetData.RecycleChat(_slot);
            return Task.FromResult(Loc.Text("已清理本宠的本地问答、记忆和笔记。"));
        });
    }

    private async void CleanLegacy(object sender, RoutedEventArgs e)
    {
        string old = PetData.LegacyWorkspace(_slot);
        if (!Confirm(Loc.Text("整理旧版工作区"), Loc.Format($"若新版工作区尚未建立，将先导入旧版问答和记忆。已有新版数据时以新版为准，不合并。\n\n确认将本宠整个旧工作区（含旧版客户端记录）移至回收站？\n{old}"))) return;
        await Maintain(() =>
        {
            PrepareChatCleanup();
            PetData.RecycleLegacy(_slot);
            return Task.FromResult(Loc.Text("旧版工作区已移至回收站。"));
        });
    }
}
