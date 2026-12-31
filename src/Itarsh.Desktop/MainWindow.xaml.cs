using System.Windows;
using System.Windows.Controls;
using Itarsh.Desktop.Services;

namespace Itarsh.Desktop;

public partial class MainWindow : Window
{
    private readonly ThemeService _themes;

    public MainWindow(ThemeService themes)
    {
        _themes = themes;
        InitializeComponent();

        _themes.ThemeChanged += OnThemeChanged;
        UpdateThemeMenu();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _themes.ApplyTitleBar(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _themes.ThemeChanged -= OnThemeChanged;
        (DataContext as IDisposable)?.Dispose();
        base.OnClosed(e);
    }

    private void OnAboutButtonClick(object sender, RoutedEventArgs e) =>
        new AcercaDeWindow { Owner = this }.ShowDialog();

    private void OnThemeButtonClick(object sender, RoutedEventArgs e)
    {
        ThemeMenu.PlacementTarget = ThemeButton;
        ThemeMenu.IsOpen = true;
    }

    private void OnThemeItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<ThemePreference>(tag, out var preference))
        {
            _themes.SetPreference(preference);
            UpdateThemeMenu();
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e) => UpdateThemeMenu();

    private void UpdateThemeMenu()
    {
        foreach (var item in ThemeMenu.Items.OfType<MenuItem>())
        {
            item.IsChecked = item.Tag is string tag && tag == _themes.Preference.ToString();
        }

        // Luna en el tema oscuro, sol en el claro.
        ThemeGlyph.Text = _themes.AppliedTheme == "Noche" ? "" : "";
    }
}
