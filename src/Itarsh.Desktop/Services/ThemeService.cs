using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Itarsh.Desktop.Services;

public enum ThemePreference
{
    /// <summary>Sigue el modo claro u oscuro de Windows.</summary>
    Sistema,
    Dia,
    Noche
}

/// <summary>
/// Aplica el tema elegido cambiando los diccionarios de colores y la base
/// Fluent, sin reiniciar. Con alto contraste activo en Windows se usan los
/// colores del sistema, sea cual sea la preferencia.
/// </summary>
public sealed class ThemeService : IDisposable
{
    // Posiciones en App.xaml: base Fluent, colores del tema y estilos.
    private const int FluentIndex = 0;
    private const int ColorsIndex = 1;

    private const string FluentUri = "pack://application:,,,/PresentationFramework.Fluent;component/Themes/";
    private const string ColorsUri = "pack://application:,,,/Themes/";

    private readonly Application _application;
    private readonly string _settingsPath;
    private string? _appliedTheme;

    public ThemeService(Application application, string settingsPath)
    {
        _application = application;
        _settingsPath = settingsPath;
        Preference = LoadPreference(settingsPath);

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParameterChanged;

        // Toda ventana nueva (diálogos incluidos) toma la barra de título del tema.
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => ApplyTitleBar((Window)sender)));
    }

    public ThemePreference Preference { get; private set; }

    /// <summary>Tema efectivo: "Dia", "Noche" o "AltoContraste".</summary>
    public string AppliedTheme => _appliedTheme ?? ResolveTheme();

    public event EventHandler? ThemeChanged;

    public void Apply()
    {
        var theme = ResolveTheme();

        if (theme == _appliedTheme)
        {
            return;
        }

        var dictionaries = _application.Resources.MergedDictionaries;
        dictionaries[FluentIndex] = new ResourceDictionary { Source = new Uri(FluentUri + FluentFile(theme)) };
        dictionaries[ColorsIndex] = new ResourceDictionary { Source = new Uri($"{ColorsUri}Colores.{theme}.xaml") };
        _appliedTheme = theme;

        foreach (Window window in _application.Windows)
        {
            ApplyTitleBar(window);
        }

        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPreference(ThemePreference preference)
    {
        Preference = preference;
        SavePreference();
        Apply();
    }

    /// <summary>
    /// Ajusta la barra de título al tema. Los colores personalizados sólo
    /// tienen efecto en Windows 11; en Windows 10 queda la barra del sistema.
    /// </summary>
    public void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;

        if (handle == IntPtr.Zero)
        {
            return;
        }

        var (dark, caption, text) = AppliedTheme switch
        {
            "Noche" => (1, 0x00141820, 0x00D6E6F1),
            "AltoContraste" => (0, DefaultColor, DefaultColor),
            _ => (0, 0x00E8F1F7, 0x00202A3B)
        };

        _ = DwmSetWindowAttribute(handle, ImmersiveDarkModeAttribute, ref dark, sizeof(int));
        _ = DwmSetWindowAttribute(handle, CaptionColorAttribute, ref caption, sizeof(int));
        _ = DwmSetWindowAttribute(handle, CaptionTextColorAttribute, ref text, sizeof(int));
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParameterChanged;
    }

    private string ResolveTheme()
    {
        if (SystemParameters.HighContrast)
        {
            return "AltoContraste";
        }

        return Preference switch
        {
            ThemePreference.Dia => "Dia",
            ThemePreference.Noche => "Noche",
            _ => WindowsUsesDarkApps() ? "Noche" : "Dia"
        };
    }

    private static string FluentFile(string theme) => theme switch
    {
        "Noche" => "Fluent.Dark.xaml",
        "AltoContraste" => "Fluent.HC.xaml",
        _ => "Fluent.Light.xaml"
    };

    private static bool WindowsUsesDarkApps()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // El cambio de claro/oscuro en Windows llega como categoría General.
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            _application.Dispatcher.BeginInvoke(Apply);
        }
    }

    private void OnSystemParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            _application.Dispatcher.BeginInvoke(Apply);
        }
    }

    private static ThemePreference LoadPreference(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
                if (settings is not null && Enum.TryParse<ThemePreference>(settings.Theme, out var preference))
                {
                    return preference;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Una preferencia ilegible no impide abrir la aplicación.
        }

        return ThemePreference.Sistema;
    }

    private void SavePreference()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(new Settings { Theme = Preference.ToString() }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Si no se puede guardar, el tema igual se aplica en esta sesión.
        }
    }

    private sealed class Settings
    {
        public string? Theme { get; set; }
    }

    private const int ImmersiveDarkModeAttribute = 20;
    private const int CaptionColorAttribute = 35;
    private const int CaptionTextColorAttribute = 36;
    private const int DefaultColor = unchecked((int)0xFFFFFFFF);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
