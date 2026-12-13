using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;

namespace TrackTap.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Icon = AppIcons.Window();
    }

    private void OnSongDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel model && SongList.SelectedItem is SongItem item && model.PlayCommand.CanExecute(item))
            model.PlayCommand.Execute(item);
    }

    /// <summary>The Delete key does what the menu's Delete does.</summary>
    private void OnSongKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || DataContext is not MainViewModel model || SongList.SelectedItem is not SongItem item) return;
        e.Handled = true;
        if (model.DeleteCommand.CanExecute(item)) model.DeleteCommand.Execute(item);
    }
}

/// <summary>Visible when the bound count is 0: the empty list's hint.</summary>
public sealed class ZeroToVisibleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
