using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Itarsh.Desktop.Converters;

/// <summary>
/// Color de la etiqueta de tipo según la familia del archivo. Con
/// <see cref="Soft"/> devuelve el mismo tono, translúcido, para el fondo.
/// </summary>
public sealed class KindBrushConverter : IValueConverter
{
    private static readonly Color Documento = Color.FromRgb(0xB5, 0x56, 0x2F);
    private static readonly Color Libro = Color.FromRgb(0xB9, 0x7A, 0x12);
    private static readonly Color Imagen = Color.FromRgb(0x5E, 0x7D, 0x4A);
    private static readonly Color Audio = Color.FromRgb(0x7B, 0x55, 0x8C);
    private static readonly Color Video = Color.FromRgb(0x3F, 0x6E, 0x8C);
    private static readonly Color Otro = Color.FromRgb(0x8A, 0x73, 0x60);

    private static readonly Dictionary<string, Color> Families = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PDF"] = Documento,
        ["DOC"] = Documento,
        ["DOCX"] = Documento,
        ["ODT"] = Documento,
        ["RTF"] = Documento,
        ["TXT"] = Documento,
        ["MD"] = Documento,
        ["XLS"] = Documento,
        ["XLSX"] = Documento,
        ["EPUB"] = Libro,
        ["MOBI"] = Libro,
        ["AZW3"] = Libro,
        ["DJVU"] = Libro,
        ["CBZ"] = Libro,
        ["JPG"] = Imagen,
        ["JPEG"] = Imagen,
        ["PNG"] = Imagen,
        ["GIF"] = Imagen,
        ["WEBP"] = Imagen,
        ["HEIC"] = Imagen,
        ["MP3"] = Audio,
        ["FLAC"] = Audio,
        ["OGG"] = Audio,
        ["M4A"] = Audio,
        ["WAV"] = Audio,
        ["MP4"] = Video,
        ["MKV"] = Video,
        ["AVI"] = Video,
        ["MOV"] = Video
    };

    private readonly Dictionary<Color, SolidColorBrush> _cache = new();

    public bool Soft { get; init; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var color = value is string kind && Families.TryGetValue(kind, out var found) ? found : Otro;

        if (!_cache.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush(Soft ? Color.FromArgb(0x24, color.R, color.G, color.B) : color);
            brush.Freeze();
            _cache[color] = brush;
        }

        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
