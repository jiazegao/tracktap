using System.Runtime.InteropServices;
using System.Windows.Media;
using Drawing = System.Drawing;

namespace TrackTap.App;

public enum IconState
{
    Idle,
    Waiting,
    Recording,
    Busy,
}

/// <summary>The app's icons, drawn at startup so there are no image files: a "record" dot, coloured by state.</summary>
public static partial class AppIcons
{
    private static readonly Dictionary<IconState, Drawing.Icon> TrayIcons = [];

    public static Color ColorOf(IconState state) => state switch
    {
        IconState.Recording => Color.FromRgb(0xE5, 0x39, 0x35),
        IconState.Waiting => Color.FromRgb(0xF5, 0xA6, 0x23),
        IconState.Busy => Color.FromRgb(0x3D, 0x8B, 0xFD),
        _ => Color.FromRgb(0x8A, 0x8A, 0x8A),
    };

    /// <summary>The tray icon for a state (cached; the icons live as long as the app).</summary>
    public static Drawing.Icon Tray(IconState state)
    {
        lock (TrayIcons)
        {
            if (!TrayIcons.TryGetValue(state, out var icon)) TrayIcons[state] = icon = Draw(ColorOf(state));
            return icon;
        }
    }

    /// <summary>The window's icon: the same dot, as a vector image.</summary>
    public static ImageSource Window(IconState state = IconState.Recording)
    {
        var color = ColorOf(state);
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B)), null, new EllipseGeometry(new System.Windows.Point(16, 16), 15, 15)));
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(color), null, new EllipseGeometry(new System.Windows.Point(16, 16), 9.5, 9.5)));
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static Drawing.Icon Draw(Color color)
    {
        using var bitmap = new Drawing.Bitmap(32, 32, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var ring = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 0x2B, 0x2B, 0x2B));
            using var outline = new Drawing.Pen(Drawing.Color.FromArgb(200, 255, 255, 255), 1.5f);
            using var dot = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, color.R, color.G, color.B));
            g.FillEllipse(ring, 1, 1, 30, 30);
            g.DrawEllipse(outline, 1, 1, 30, 30);
            g.FillEllipse(dot, 6.5f, 6.5f, 19, 19);
        }
        IntPtr handle = bitmap.GetHicon();
        try
        {
            using var temporary = Drawing.Icon.FromHandle(handle);
            return (Drawing.Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
