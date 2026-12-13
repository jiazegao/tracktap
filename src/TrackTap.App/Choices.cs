using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrackTap.App;

/// <summary>One app in the main window's "Record" list.</summary>
public sealed class AppChoice(string fileName, string name, string detail, ImageSource? icon) : ObservableObject
{
    private string _name = name;
    private string _detail = detail;
    private ImageSource? _icon = icon;

    /// <summary>The executable's file name, which is what the choice is saved as.</summary>
    public string FileName { get; } = fileName;

    public string Name { get => _name; set => Set(ref _name, value); }

    /// <summary>"playing", "quiet" or "not running", after the file name.</summary>
    public string Detail { get => _detail; set => Set(ref _detail, value); }

    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }
}

/// <summary>One entry in the main window's "Track names" list.</summary>
/// <param name="value">"auto", "none", or a media session's app ID: what the choice is saved as.</param>
public sealed class TrackNameChoice(string value, string label) : ObservableObject
{
    private string _label = label;

    public string Value { get; } = value;

    public string Label { get => _label; set => Set(ref _label, value); }
}

/// <summary>Executables' own icons for the app list, read once per file.</summary>
internal static class ExeIcons
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The icon of an executable, or null if it has none that can be read. Call on the UI thread.</summary>
    public static ImageSource? For(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (Cache.TryGetValue(path, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is not null)
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                image = source;
            }
        }
        catch (Exception)
        {
            // Not readable (a protected folder, or the file has gone): the app is listed without an icon.
        }
        Cache[path] = image;
        return image;
    }
}
