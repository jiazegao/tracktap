using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace TrackTap.App;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _model;
    private readonly Action<SettingsViewModel>? _save;

    /// <param name="save">Called with the edited settings when the user presses Save (they are valid then).</param>
    public SettingsWindow(SettingsViewModel model, Action<SettingsViewModel>? save = null)
    {
        InitializeComponent();
        Icon = AppIcons.Window();
        _model = model;
        _save = save;
        DataContext = model;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!_model.CanSave) return;
        _save?.Invoke(_model);
        Close();
    }

    /// <summary>IsCancel alone only closes a window opened with ShowDialog; this one is opened with Show. Esc presses it too.</summary>
    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnBrowseLibrary(object sender, RoutedEventArgs e)
    {
        if (PickFolder("Choose the library folder", _model.LibraryFolder) is { } folder) _model.LibraryFolder = folder;
    }

    private void OnBrowseOneFolder(object sender, RoutedEventArgs e)
    {
        string current = _model.OneFolderPath.Trim().Length > 0 ? _model.OneFolderPath.Trim() : _model.LibraryFolder;
        if (PickFolder("Choose the folder for all songs", current) is { } folder) _model.OneFolderPath = folder;
    }

    private void OnBrowseRecordings(object sender, RoutedEventArgs e)
    {
        if (PickFolder("Choose where recordings are written", _model.RecordingsFolder) is { } folder) _model.RecordingsFolder = folder;
    }

    /// <summary>Opens the README the build copies next to the app; in Notepad if nothing else opens .md files.</summary>
    private void OnReadme(object sender, RoutedEventArgs e)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "README.md");
        if (!File.Exists(path))
        {
            MessageBox.Show(this, $"The README should be at {path}, but it isn't there.", "README", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Process.Start("notepad.exe", $"\"{path}\"");
        }
    }

    private string? PickFolder(string title, string current)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (Directory.Exists(current)) dialog.InitialDirectory = current;
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }
}
