using System;
using System.Linq;
using System.Text.Json;

namespace VPet.Plugin.VPetLink;

internal sealed record ChatModel(string Id, string Name, string[] Efforts, string? DefaultEffort);
internal sealed record ModelChoice(string Id, string Name, string? Effort = null)
{
    internal bool Valid => Id is { Length: > 0 and <= 256 } && !Id.StartsWith('-') &&
        !string.IsNullOrWhiteSpace(Id) && !Id.Any(char.IsControl) &&
        Name is { Length: > 0 and <= 256 } && !Name.Any(char.IsControl) &&
        (Effort == null || Effort is { Length: > 0 and <= 32 } && Effort.All(char.IsAsciiLetterOrDigit));
}

internal sealed record ContextUsage(long Used, long Capacity)
{
    internal int Percent => (int)Math.Clamp(Math.Round(100d * Used / Capacity, MidpointRounding.AwayFromZero), 0, 100);

    internal static ContextUsage? FromCodex(JsonElement? usage)
    {
        // 只看最后一次模型请求，total 会把同一段历史跨请求重复累加。
        if (usage is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("modelContextWindow", out var limit) || limit.ValueKind != JsonValueKind.Number ||
            !limit.TryGetInt64(out var capacity) || capacity <= 0 ||
            !data.TryGetProperty("last", out var last) || last.ValueKind != JsonValueKind.Object ||
            !last.TryGetProperty("totalTokens", out var count) || count.ValueKind != JsonValueKind.Number ||
            !count.TryGetInt64(out var used) || used < 0) return null;
        return new(used, capacity);
    }
}
