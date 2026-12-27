using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Point = System.Windows.Point;

namespace Nexo.Desktop.Controls;

/// <summary>Shared, frozen surfaces. No per-card backdrop captures or blur passes.</summary>
internal static class GlassPalette
{
    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static LinearGradientBrush Surface(string start, string middle, string end, double angle = 62)
    {
        var brush = new LinearGradientBrush(Parse(start), Parse(end), angle);
        brush.GradientStops.Add(new GradientStop(Parse(middle), .52));
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush Glow(string color, double x, double y)
    {
        var tint = Parse(color);
        var glow = new RadialGradientBrush(tint, Color.FromArgb(0, tint.R, tint.G, tint.B))
        {
            Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = .65, RadiusY = .78
        };
        glow.Freeze();
        return glow;
    }

    private static DrawingBrush Backdrop(bool dark)
    {
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            var area = new Rect(0, 0, 1, 1);
            context.DrawRectangle(dark ? Surface("#172439", "#1C2533", "#222032")
                : Surface("#DDEBFF", "#EDF2F9", "#EEE7FF"), null, area);
            context.DrawRectangle(Glow(dark ? "#66325960" : "#ADACEEE1", .04, .85), null, area);
            context.DrawRectangle(Glow(dark ? "#524C4479" : "#96D2CAFF", .92, .04), null, area);
        }
        var brush = new DrawingBrush(drawing);
        brush.Freeze();
        return brush;
    }

    internal static void Apply(ResourceDictionary resources, bool dark)
    {
        resources["NexoWindowBgBrush"] = Backdrop(dark);
        resources["NexoHeaderBgBrush"] = dark ? Surface("#90232E41", "#70141F2E", "#80182935")
            : Surface("#BAFFFFFF", "#80F7FBFF", "#73E9F9FF");
        resources["NexoPaneBgBrush"] = dark ? Surface("#EE212C39", "#EA202939", "#ED202736")
            : Surface("#FAFFFFFF", "#EBF5F9FF", "#F5EFF5FF");
        resources["NexoCardBrush"] = dark ? Surface("#CC364357", "#A3293545", "#B432354B")
            : Surface("#DFFFFFFF", "#98FFFFFF", "#B6F7FAFF");
        resources["NexoCardSecondaryBrush"] = dark ? Surface("#AA29354C", "#82313B4D", "#822B3346")
            : Surface("#B4FFFFFF", "#77F8FCFF", "#8FE8F3FF");
        resources["NexoDialogBrush"] = dark ? Surface("#FE333F52", "#FB243143", "#FC2B2C41")
            : Surface("#FEFFFFFF", "#FBF2F9FF", "#FCF2F0FF");
        resources["NexoControlFillBrush"] = dark ? Surface("#B3495668", "#8A3B475B", "#91405064", 90)
            : Surface("#F4FFFFFF", "#BEFFFFFF", "#CBEFF6FF", 90);
        resources["NexoControlHoverBrush"] = dark ? Surface("#D1516178", "#C64B586C", "#B748566B")
            : Surface("#FFFFFF", "#F4FAFF", "#F2FFFFFF");
        resources["NexoBorderBrush"] = dark ? Surface("#48FFFFFF", "#19D3EDFF", "#2BADC4E3")
            : Surface("#FFFFFFFF", "#418DA8C6", "#73FFFFFF");
        resources["NexoBorderStrongBrush"] = dark ? Surface("#75FFFFFF", "#3CAECBE8", "#55CADDEF")
            : Surface("#7797A9C3", "#508197B0", "#739CA5C0");
        var shadow = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 5, Direction = 270,
            Color = Parse("#101A35"), Opacity = dark ? .42 : .22 };
        shadow.Freeze();
        resources["NexoDialogShadow"] = shadow;
    }
}
