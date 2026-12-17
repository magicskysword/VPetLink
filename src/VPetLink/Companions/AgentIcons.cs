using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VPet.Plugin.VPetLink;

internal static class AgentIcons
{
    private static readonly IReadOnlyDictionary<AgentKind, DrawingImage> Icons = new Dictionary<AgentKind, DrawingImage>
    {
        [AgentKind.Codex] = App(AgentKind.Codex),
        [AgentKind.ClaudeCode] = Icon(Brushes.Coral,
            "M9,0 H11 L10.8,6 L14,1 L16,2 L12.5,7.5 L18.5,4.5 L19.5,7 L13,9 L20,9 L20,11 L13,11 L19,14 " +
            "L18,16 L12.5,13 L16,18 L14,19 L11,14 L11,20 H9 L9,14 L6,19 L4,18 L7,12.5 L1.5,16 L.5,14 " +
            "L7,11 H0 V9 L7,9 L1,6 L2,4 L7.5,7 L4,2 L6,1 L9,6 Z"),
        [AgentKind.Antigravity] = App(AgentKind.Antigravity),
        [AgentKind.OpenCode] = Icon(Brushes.Lavender,
            "M2,1 H18 V19 H2 Z M6,5 H14 V15 H6 Z M7.5,6.5 H12.5 V11 H7.5 Z"),
        [AgentKind.DeepSeek] = App(AgentKind.DeepSeek)
    };

    internal static DrawingImage Get(AgentKind agent) => Icons[agent];

    private static DrawingImage App(AgentKind agent)
    {
        using var stream = typeof(AgentIcons).Assembly.GetManifestResourceStream($"VPetLink.AgentIcons.{agent}.png")
            ?? throw new FileNotFoundException(Loc.Format($"找不到 {agent} 图标。"));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        // 官网标志的 276px 画布四边各留有 38px 以上的透明区域。
        if (agent == AgentKind.Antigravity) bitmap.SourceRect = new Int32Rect(36, 36, 204, 204);
        bitmap.DecodePixelWidth = 48;
        bitmap.EndInit();
        var bounds = new Rect(0, 0, 16, 16);
        var group = new DrawingGroup();
        RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.HighQuality);
        if (agent == AgentKind.Codex) group.ClipGeometry = new RectangleGeometry(bounds, 4.5, 4.5);
        group.Children.Add(new ImageDrawing(bitmap, bounds));
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static DrawingImage Icon(Brush brush, string shape)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 21, 20));
            context.DrawGeometry(brush, null, Geometry.Parse(shape));
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
