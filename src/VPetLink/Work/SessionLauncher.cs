using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace VPet.Plugin.VPetLink;

internal static class SessionLauncher
{
    public static string? Open(CompanionMember member)
    {
        if (member.Agent is not { } agent) return Loc.Text("这只小小桌宠没有关联任务。");
        if (SessionLink(agent, member.SessionId) is { } link && TryOpen(link)) return null;

        string[] names = agent switch
        {
            AgentKind.Codex => ["Codex", "ChatGPT"],
            AgentKind.ClaudeCode => ["Claude"],
            AgentKind.Antigravity => ["Antigravity", "Antigravity IDE"],
            AgentKind.OpenCode => ["OpenCode", "OpenCode Desktop"],
            AgentKind.DeepSeek => ["DeepSeek Harness"],
            _ => []
        };
        try
        {
            foreach (var name in names)
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    foreach (var process in processes)
                    {
                        nint window;
                        try { window = process.MainWindowHandle; }
                        catch (InvalidOperationException) { continue; }
                        if (window == 0) continue;
                        const int restore = 9;
                        if (IsIconic(window)) ShowWindowAsync(window, restore);
                        return SetForegroundWindow(window) ? null : Loc.Format($"请从任务栏切换到 {agent.Name()}。");
                    }
                    // DSH 关闭到托盘后没有可见窗口，交由桌面版的单实例入口恢复。
                    if (agent == AgentKind.DeepSeek && processes.Length > 0 && TryOpen(new Uri("dsh://open")))
                        return null;
                }
                finally
                {
                    foreach (var process in processes) process.Dispose();
                }
            }
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return Loc.Format($"无法切换到 {agent.Name()}，请检查桌面应用是否正在运行。");
        }
        return Loc.Format($"没有找到 {agent.Name()} 的桌面窗口，请先打开对应应用。");
    }

    private static Uri? SessionLink(AgentKind agent, string? id) => agent switch
    {
        AgentKind.Codex when Guid.TryParseExact(id, "D", out var uuid) && uuid != Guid.Empty =>
            new Uri($"codex://threads/{uuid:D}"),
        AgentKind.OpenCode when id is { Length: > 3 and <= 256 } && id.StartsWith("ses", StringComparison.Ordinal)
            && !id.Contains("..", StringComparison.Ordinal)
            && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') =>
            new Uri($"opencode://session/{id}"),
        _ => null
    };

    private static bool TryOpen(Uri uri)
    {
        // 只查询协议关联是否存在，未安装桌面版时避免弹出系统的应用选择器。
        const uint isProtocol = 0x1000, ignoreUnknown = 0x400, noFixups = 0x100, progId = 20;
        uint length = 0;
        if (AssocQueryString(isProtocol | ignoreUnknown | noFixups, progId,
                uri.Scheme, null, 0, ref length) < 0 || length <= 1) return false;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return false; }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int AssocQueryString(uint flags, uint query, string scheme, string? extra,
        nint output, ref uint length);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
}
