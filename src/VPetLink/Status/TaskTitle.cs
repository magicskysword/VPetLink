using System.Text.RegularExpressions;

namespace VPet.Plugin.VPetLink;

internal static class TaskTitle
{
    private static readonly Regex UnsafeText = new(@"[\p{Cc}\u2028-\u202e\u2066-\u2069]+");

    internal static string? Clean(string? text)
    {
        if (text == null) return null;
        if (text.Length > 160) text = text[..(char.IsHighSurrogate(text[159]) ? 159 : 160)];
        var title = UnsafeText.Replace(text, " ").Trim();
        return title.Length > 0 ? title : null;
    }
}
