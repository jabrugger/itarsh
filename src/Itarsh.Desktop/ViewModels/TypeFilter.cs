namespace Itarsh.Desktop.ViewModels;

public sealed record TypeFilter(string Name, IReadOnlyList<string> Extensions)
{
    public static IReadOnlyList<TypeFilter> Default { get; } =
    [
        new("Todos los tipos", []),
        new("PDF", ["pdf"]),
        new("EPUB", ["epub"]),
        new("Documentos", ["docx", "doc", "odt", "txt", "md", "rtf"]),
        new("Imágenes", ["jpg", "jpeg", "png", "gif", "bmp", "webp", "tif", "tiff"]),
        new("Audio", ["mp3", "flac", "wav", "ogg", "m4a", "aac"]),
        new("Video", ["mp4", "mkv", "avi", "mov", "webm", "wmv"])
    ];
}
