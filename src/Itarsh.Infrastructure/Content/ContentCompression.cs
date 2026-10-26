using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace Itarsh.Infrastructure.Content;

/// <summary>
/// Compresión y división en bloques. Los tamaños de bloque se expresan en
/// bytes UTF-8; los cortes se mueven hacia atrás hasta el comienzo de un
/// carácter para no partir secuencias.
/// </summary>
public static class ContentCompression
{
    private static long _inflateCalls;

    public static long InflateCalls => Interlocked.Read(ref _inflateCalls);

    public static byte[] Compress(string text) => CompressZlib(Encoding.UTF8.GetBytes(text));

    public static string Decompress(byte[] compressed) => Decode(DecompressZlib(compressed));

    /// <summary>Descompresión contada para reconstrucciones propias (D1).</summary>
    public static string DecompressCounted(byte[] compressed)
    {
        Interlocked.Increment(ref _inflateCalls);
        return Decompress(compressed);
    }

    public static byte[] CompressZlib(byte[] utf8) => CompressZlib(utf8, CompressionLevel.SmallestSize);

    public static byte[] CompressZlib(byte[] utf8, CompressionLevel level)
    {
        using var output = new MemoryStream();

        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            zlib.Write(utf8, 0, utf8.Length);
        }

        return output.ToArray();
    }

    public static byte[] DecompressZlib(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>Descompresión usada por la función escalar de SQLite (D2).</summary>
    public static string InflateText(byte[] compressed)
    {
        Interlocked.Increment(ref _inflateCalls);
        return Encoding.UTF8.GetString(DecompressZlib(compressed));
    }

    public static string InflateTextBrotli(byte[] compressed)
    {
        Interlocked.Increment(ref _inflateCalls);
        return Encoding.UTF8.GetString(DecompressBrotli(compressed));
    }

    public static string Decode(byte[] utf8) => Encoding.UTF8.GetString(utf8);

    public static byte[] CompressBrotli(byte[] utf8, int quality)
    {
        using var output = new MemoryStream();
        using (var stream = new BrotliStream(
            output,
            new BrotliCompressionOptions { Quality = quality },
            leaveOpen: true))
        {
            stream.Write(utf8, 0, utf8.Length);
        }

        return output.ToArray();
    }

    public static byte[] DecompressBrotli(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        brotli.CopyTo(output);
        return output.ToArray();
    }

    public static string DecompressBrotliText(byte[] compressed) =>
        Encoding.UTF8.GetString(DecompressBrotli(compressed));

    /// <summary>
    /// Comprueba que el contenido Brotli coincide con los bytes esperados sin
    /// materializar una segunda copia completa del texto. El búfer es fijo y
    /// la comparación se hace bloque a bloque.
    /// </summary>
    public static bool VerifyBrotli(byte[] compressed, byte[] expected)
    {
        using var input = new MemoryStream(compressed);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        var buffer = new byte[64 * 1024];
        var offset = 0;

        while (true)
        {
            var read = brotli.Read(buffer, 0, buffer.Length);

            if (read == 0)
            {
                break;
            }

            if (offset + read > expected.Length
                || !expected.AsSpan(offset, read).SequenceEqual(buffer.AsSpan(0, read)))
            {
                return false;
            }

            offset += read;
        }

        return offset == expected.Length;
    }

    /// <summary>
    /// Divide bytes UTF-8 en bloques que terminan en un límite de carácter.
    /// Un byte de continuación tiene la forma 10xxxxxx.
    /// </summary>
    public static IReadOnlyList<byte[]> SplitBlocks(byte[] utf8, int blockBytes)
    {
        if (blockBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(blockBytes));
        }

        if (utf8.Length <= blockBytes)
        {
            return new[] { utf8 };
        }

        var blocks = new List<byte[]>((utf8.Length / blockBytes) + 1);
        var offset = 0;

        while (offset < utf8.Length)
        {
            var end = Math.Min(utf8.Length, offset + blockBytes);

            if (end < utf8.Length)
            {
                var cut = end;

                while (cut > offset && (utf8[cut] & 0xC0) == 0x80)
                {
                    cut--;
                }

                if (cut > offset)
                {
                    end = cut;
                }
            }

            var block = new byte[end - offset];
            Buffer.BlockCopy(utf8, offset, block, 0, block.Length);
            blocks.Add(block);
            offset = end;
        }

        return blocks;
    }

    /// <summary>
    /// Comprueba que cada bloque empieza en un carácter válido y que la
    /// concatenación descomprimida es idéntica al original.
    /// </summary>
    public static void VerifyBlocks(byte[] original, IReadOnlyList<byte[]> blocks)
    {
        var total = blocks.Sum(block => block.Length);

        if (total != original.Length)
        {
            throw new InvalidOperationException("Los bloques no cubren el texto completo.");
        }

        var offset = 0;

        foreach (var block in blocks)
        {
            if (block.Length > 0 && (block[0] & 0xC0) == 0x80)
            {
                throw new InvalidOperationException("Un bloque empieza en un byte de continuación UTF-8.");
            }

            if (!original.AsSpan(offset, block.Length).SequenceEqual(block))
            {
                throw new InvalidOperationException("Un bloque no coincide con el texto original.");
            }

            offset += block.Length;
        }
    }

    public static long Measure(Action action)
    {
        var stopwatch = Stopwatch.StartNew();
        action();
        stopwatch.Stop();
        return stopwatch.ElapsedTicks;
    }

    public static string FormatBytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024 / 1024:N2} GiB"
        : bytes >= 1024L * 1024
            ? $"{bytes / 1024.0 / 1024:N1} MiB"
            : bytes >= 1024
                ? $"{bytes / 1024.0:N1} KiB"
                : $"{bytes} B";

    public static string FormatDecimal(long bytes) => bytes >= 1_000_000_000
        ? $"{bytes / 1_000_000_000.0:N2} GB"
        : bytes >= 1_000_000
            ? $"{bytes / 1_000_000.0:N1} MB"
            : bytes >= 1_000
                ? $"{bytes / 1_000.0:N1} KB"
                : $"{bytes} B";
}
