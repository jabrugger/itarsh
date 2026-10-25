namespace Itarsh.Desktop.ViewModels;

/// <summary>
/// Agrupa las extensiones en familias para colorear la etiqueta de tipo.
/// Los colores de cada familia los define el tema (Kind*Brush).
/// </summary>
public static class FileKinds
{
    public const string Documento = "Documento";
    public const string Libro = "Libro";
    public const string Imagen = "Imagen";
    public const string Audio = "Audio";
    public const string Video = "Video";
    public const string Otro = "Otro";

    private static readonly Dictionary<string, string> Families = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pdf"] = Documento,
        ["doc"] = Documento,
        ["docx"] = Documento,
        ["odt"] = Documento,
        ["rtf"] = Documento,
        ["txt"] = Documento,
        ["md"] = Documento,
        ["xls"] = Documento,
        ["xlsx"] = Documento,
        ["epub"] = Libro,
        ["mobi"] = Libro,
        ["azw3"] = Libro,
        ["djvu"] = Libro,
        ["cbz"] = Libro,
        ["jpg"] = Imagen,
        ["jpeg"] = Imagen,
        ["png"] = Imagen,
        ["gif"] = Imagen,
        ["webp"] = Imagen,
        ["heic"] = Imagen,
        ["mp3"] = Audio,
        ["flac"] = Audio,
        ["ogg"] = Audio,
        ["m4a"] = Audio,
        ["wav"] = Audio,
        ["mp4"] = Video,
        ["mkv"] = Video,
        ["avi"] = Video,
        ["mov"] = Video
    };

    public static string FamilyOf(string? extension) =>
        !string.IsNullOrEmpty(extension) && Families.TryGetValue(extension, out var family) ? family : Otro;
}
