using System.Text.Json;
using VPet.Plugin.VPetLink;

namespace VPetLink.Hooks;

internal static class AntigravityRelay
{
    internal static byte[]? Packet(JsonElement input, string? kind)
    {
        static string? Read(JsonElement element, string key) =>
            element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

        string? id = Read(input, "conversationId");
        if (string.IsNullOrWhiteSpace(id)) return null;
        string? root = Read(input, "rootConversationId");
        string? parent = string.IsNullOrWhiteSpace(root) || root == id ? null : root;
        string? callId = null;
        PetState state;
        switch (kind)
        {
            case "PreInvocation":
                state = PetState.Running;
                break;
            case "PreToolUse" or "PostToolUse":
                if (!input.TryGetProperty("toolCall", out var tool) || Read(tool, "name") != "ask_question")
                    return null;
                callId = Read(tool, "id");
                if (string.IsNullOrWhiteSpace(callId)) return null;
                state = kind == "PreToolUse" ? PetState.Waiting : PetState.Running;
                break;
            case "Stop":
                // 模型循环停止时，后台任务仍可能在运行。
                state = input.TryGetProperty("fullyIdle", out var idle) && idle.ValueKind == JsonValueKind.False
                    ? PetState.Running : Read(input, "terminationReason") switch
                    {
                        "ERROR" or "MAX_INVOCATIONS" or "MAX_FORCED_INVOCATIONS" or "MAX_TOKEN_BUDGET_EXCEEDED" => PetState.Failed,
                        "NO_TOOL_CALL" or "TERMINAL_STEP_TYPE" or "INJECTED_RESPONSE" => PetState.Completed,
                        _ => PetState.Idle
                    };
                break;
            default:
                return null;
        }
        return JsonSerializer.SerializeToUtf8Bytes(new HookEntry(new(id, state, parent), callId, DateTime.UtcNow));
    }
}
