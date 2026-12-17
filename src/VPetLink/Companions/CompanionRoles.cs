using System.Windows;
using System.Windows.Media;

namespace VPet.Plugin.VPetLink;

internal static class CompanionRoles
{
    internal static DrawingImage Branch { get; } = Draw();

    private static DrawingImage Draw()
    {
        var fill = new SolidColorBrush(Color.FromRgb(128, 68, 203));
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawEllipse(fill, new Pen(Brushes.White, 1), new Point(8, 8), 7.5, 7.5);
            dc.DrawGeometry(null, new Pen(Brushes.White, 1.5),
                Geometry.Parse("M8,12 V9 C8,7 4.75,8 4.75,5 M8,9 C8,7 11.25,8 11.25,5"));
            dc.DrawEllipse(Brushes.White, null, new Point(4.75, 5), 1.65, 1.65);
            dc.DrawEllipse(Brushes.White, null, new Point(11.25, 5), 1.65, 1.65);
            dc.DrawEllipse(Brushes.White, null, new Point(8, 11.5), 1.65, 1.65);
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
