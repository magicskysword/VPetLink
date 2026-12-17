using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace VPet.Plugin.VPetLink;

internal sealed record HookEntry(AgentStatus Agent, string? Turn, DateTime Updated,
    bool? Started = null, bool Temporary = false)
{
    internal bool Active => Agent.State is PetState.Running or PetState.Waiting;

    internal bool Recover(DateTime listenerStart)
    {
        if (!Active || Updated >= listenerStart) return true;
        if (Temporary) return listenerStart - Updated <= HookState.ToolWindow;
        if (Agent.State == PetState.Waiting) return listenerStart - Updated <= HookState.RecoveryWindow;
        // 旧快照没有开工依据，工具补报也只能证明最近有活动。
        return listenerStart - Updated <=
            (Started == true ? HookState.RecoveryWindow : HookState.ToolWindow);
    }

    // Antigravity 只上报整段活动，持续时间内没有工具心跳。
    internal TimeSpan Lifetime => !Active ? HookState.RecoveryWindow :
        Temporary || Started == false && Agent.State == PetState.Running ? HookState.ToolWindow :
        Started.HasValue ? HookState.RecoveryWindow : TimeSpan.FromHours(24);
}

internal sealed class HookState
{
    public Dictionary<string, HookEntry> Entries { get; init; } = new();

    internal bool Apply(JsonElement input, DateTime now)
    {
        if (input.ValueKind != JsonValueKind.Object) return false;
        string? Field(string key) => input.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

        string? session = Field("session_id"), turn = Field("turn_id"), agent = Field("agent_id");
        string? kind = Field("hook_event_name");
        if (string.IsNullOrWhiteSpace(session) || session.Contains('/') || agent?.Contains('/') == true) return false;
        // 同一子线程的工具事件有时只带子线程本身的 ID。按已知关系归位后再检查回合。
        if (Guid.TryParseExact(session, "D", out _) && !Entries.ContainsKey(session))
        {
            var owner = Entries.Values.FirstOrDefault(e => e.Agent.ParentId is { } parent &&
                parent != session && e.Agent.Id == $"{parent}/{session}");
            if (owner != null)
            {
                if (string.IsNullOrWhiteSpace(agent)) agent = session;
                session = owner.Agent.ParentId!;
            }
        }
        if (agent == session) return false;
        bool child = !string.IsNullOrWhiteSpace(agent);
        string id = child ? $"{session}/{agent}" : session;
        Entries.TryGetValue(id, out var current);
        // 部分事件省略 agent_id。只有回合与已知的父子关系都匹配时才归入子代理。
        if (!child && !string.IsNullOrEmpty(turn) && current?.Turn != turn)
        {
            var matches = Entries.Values.Where(e => e.Turn == turn && e.Agent.ParentId != null &&
                (e.Agent.ParentId == session || e.Agent.Id == $"{e.Agent.ParentId}/{session}")).Take(2).ToArray();
            if (matches.Length > 1) return false;
            if (matches.Length == 1)
            {
                child = true;
                current = matches[0];
                id = current.Agent.Id;
                session = current.Agent.ParentId!;
            }
        }
        bool sameTurn = current?.Turn == null || turn == null || current.Turn == turn;
        bool temporary = input.TryGetProperty("temporary", out var flag)
            ? flag.ValueKind == JsonValueKind.True : sameTurn && current?.Temporary == true;
        if (child && Entries.GetValueOrDefault(session)?.Temporary == true) temporary = true;

        void Set(PetState state, bool newTurn = false)
        {
            bool started = newTurn || sameTurn && current?.Started == true;
            Entries[id] = new(new(id, state, child ? session : null), newTurn ? turn : turn ?? current?.Turn,
                now, started, temporary);
            if (child && agent != null) RemoveAliases(agent, turn);
        }

        switch (kind)
        {
            case "SubagentStart" when child:
            case "UserPromptSubmit":
                if (current is { Active: false } && turn != null && current.Turn == turn) return false;
                Set(PetState.Running, newTurn: true);
                break;
            case "PermissionRequest":
            case "PostToolUse":
                // 工具或审批补报不能挤掉已经开始的另一回合。
                if (current is { Active: false } && sameTurn) return false;
                if (current is { Active: true } && !sameTurn && now - current.Updated < RecoveryWindow) return false;
                var next = kind == "PermissionRequest" ? PetState.Waiting : PetState.Running;
                if (current?.Agent.State == next && current.Turn == turn && current.Temporary == temporary &&
                    now - current.Updated < TimeSpan.FromSeconds(30))
                    return false;
                Set(next);
                break;
            case "SubagentStop" when child:
            case "Stop":
                if (!sameTurn) return false;
                Set(PetState.Completed);
                break;
            case "Interrupt":
            case "SessionEnd":
                if (!sameTurn) return false;
                Set(PetState.Idle);
                if (!child)
                    foreach (var (key, entry) in Entries)
                        if (entry.Active && entry.Agent.ParentId == session)
                            Entries[key] = new(entry.Agent with { State = PetState.Idle }, entry.Turn, now);
                break;
            default:
                return false;
        }
        return true;
    }

    internal static readonly TimeSpan RecoveryWindow = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan ToolWindow = TimeSpan.FromMinutes(2);

    private bool RemoveAliases(string agent, string? turn)
    {
        // Codex 的线程 UUID 跨回合稳定。其他标识只在回合相符时合并。
        bool uuid = Guid.TryParseExact(agent, "D", out _);
        bool removed = Entries.TryGetValue(agent, out var alias) &&
            (uuid || turn != null && alias.Turn == turn) && Entries.Remove(agent);
        if (uuid) removed |= Entries.Remove($"{agent}/{agent}");
        return removed;
    }

    internal bool MergeNewer(HookState pending)
    {
        bool changed = false;
        foreach (var (key, entry) in pending.Entries)
        {
            if (Entries.TryGetValue(key, out var saved) && saved.Updated >= entry.Updated) continue;
            Entries[key] = entry;
            changed = true;
        }
        return changed;
    }

    internal bool Prune(DateTime now)
    {
        bool changed = false;
        foreach (var (key, entry) in Entries)
        {
            if (entry.Agent.ParentId is not { } parent || !key.StartsWith(parent + "/", StringComparison.Ordinal)) continue;
            var agent = key[(parent.Length + 1)..];
            if (agent == parent) changed |= Entries.Remove(key);
            else changed |= RemoveAliases(agent, entry.Turn);
        }
        foreach (var (key, entry) in Entries)
            if (now - entry.Updated > entry.Lifetime)
                changed |= Entries.Remove(key);
        return changed;
    }

    // 没有会话文件的开工信号只暂存，后续事件确认有文件时仍能接回同一回合。
    internal bool Visible(HookEntry entry) => entry.Active && !entry.Temporary &&
        (entry.Agent.ParentId is not { } parent || Entries.GetValueOrDefault(parent)?.Temporary != true);

    internal AgentStatus[] Active() => Entries.Values.Where(Visible).Select(e => e.Agent).ToArray();
}
