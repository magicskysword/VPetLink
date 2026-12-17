using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace VPet.Plugin.VPetLink;

internal enum PetState { Idle, Running, Waiting, Failed, Completed }
internal enum LinkMode { Companion, Assistant }

internal sealed record AgentStatus(string Id, PetState State, string? ParentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RootTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null);

// Agents 是当前活跃集合，Results 只包含刚收到的结束事件。
internal sealed record HarnessFrame(IReadOnlyList<AgentStatus> Agents, IReadOnlyList<AgentStatus> Results,
    bool Restored = false);
