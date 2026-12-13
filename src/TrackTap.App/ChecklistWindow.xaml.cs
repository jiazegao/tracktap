using System.Windows;

namespace TrackTap.App;

public partial class ChecklistWindow : Window
{
    private readonly Action? _start;

    /// <param name="start">Called when the user presses "Start recording" (shown before the first recording).</param>
    public ChecklistWindow(ChecklistViewModel model, Action? start = null)
    {
        InitializeComponent();
        Icon = AppIcons.Window();
        _start = start;
        DataContext = model;
        Closed += (_, _) => model.Dispose();
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        Close();
        _start?.Invoke();
    }

    /// <summary>
    /// IsCancel alone only closes a window opened with ShowDialog, and this one is opened with Show. IsCancel stays,
    /// so Esc presses the button.
    /// </summary>
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
