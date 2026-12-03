using System.Buffers.Binary;
using System.IO.Compression;

namespace Applications.StockLosses;

/// <summary>
/// A hand-drawn signature sent as a PNG (the browser canvas's <c>toDataURL("image/png")</c>).
/// The bytes are checked here before anything is saved: a real PNG, a sane size, and enough ink
/// that it isn't an untouched or cleared pad.
/// </summary>
public static class SignatureImage
{
    public const string ContentType = "image/png";

    /// <summary>Decoded PNG bytes; a signature pad drawing is a few KB.</summary>
    public const int MaxBytes = 256 * 1024;

    public const int MaxWidth = 2000;
    public const int MaxHeight = 1000;

    /// <summary>Pixels that must differ from the background before it counts as signed (rules out a stray tap).</summary>
    public const int MinInkPixels = 20;

    private const string DataUrlPrefix = "data:image/png;base64,";
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// The PNG bytes of a signed signature, or an error message that says what is wrong with it.
    /// Accepts a <c>data:image/png;base64,</c> URL or bare base64.
    /// </summary>
    public static (byte[]? Png, string? Error) Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return (null, "A signature is required.");

        var text = value.Trim();
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (!text.StartsWith(DataUrlPrefix, StringComparison.OrdinalIgnoreCase))
                return (null, "The signature must be a PNG image.");
            text = text[DataUrlPrefix.Length..];
        }

        // Base64 is 4/3 of the bytes; refuse anything that can't fit before decoding it.
        if (text.Length > (MaxBytes + 2) / 3 * 4 + 4)
            return (null, "The signature image is too large.");

        byte[] png;
        try
        {
            png = Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return (null, "The signature could not be read. Sign again.");
        }

        if (png.Length > MaxBytes)
            return (null, "The signature image is too large.");

        int ink;
        try
        {
            ink = CountInkPixels(png);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return (null, "The signature could not be read. Sign again.");
        }

        return ink < MinInkPixels
            ? (null, "The signature is blank. Sign in the box before saving.")
            : (png, null);
    }

    /// <summary>
    /// Pixels that visibly differ from the top-left (background) pixel, each composited over white so
    /// a transparent pad and a white-filled pad both read as empty. Throws
    /// <see cref="InvalidDataException"/> for anything that isn't a supported, well-formed PNG.
    /// </summary>
    public static int CountInkPixels(ReadOnlySpan<byte> png)
    {
        if (png.Length < PngMagic.Length + 25 || !png[..PngMagic.Length].SequenceEqual(PngMagic))
            throw new InvalidDataException("Not a PNG.");

        int width = 0, height = 0, channels = 0;
        var sawHeader = false;
        var sawEnd = false;
        using var compressed = new MemoryStream();
        var offset = PngMagic.Length;

        while (offset + 12 <= png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.Slice(offset, 4));
            if (length < 0 || offset + 12L + length > png.Length) throw new InvalidDataException("Truncated chunk.");
            var type = png.Slice(offset + 4, 4);
            var data = png.Slice(offset + 8, length);
            offset += 12 + length;

            if (type.SequenceEqual("IHDR"u8))
            {
                if (sawHeader || length != 13) throw new InvalidDataException("Bad header.");
                sawHeader = true;
                width = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
                var bitDepth = data[8];
                var colorType = data[9];
                var interlace = data[12];
                if (width < 1 || height < 1 || width > MaxWidth || height > MaxHeight)
                    throw new InvalidDataException("Unsupported size.");
                if (bitDepth != 8 || interlace != 0 || data[10] != 0 || data[11] != 0)
                    throw new InvalidDataException("Unsupported encoding.");
                channels = colorType switch
                {
                    0 => 1, // grey
                    2 => 3, // RGB
                    4 => 2, // grey + alpha
                    6 => 4, // RGBA (what a canvas produces)
                    _ => throw new InvalidDataException("Unsupported colour type."),
                };
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (!sawHeader) throw new InvalidDataException("Data before header.");
                compressed.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawEnd = true;
                break;
            }
        }

        if (!sawHeader || !sawEnd || compressed.Length == 0) throw new InvalidDataException("Incomplete PNG.");

        var stride = width * channels;
        var expected = checked((stride + 1) * height);
        var raw = new byte[expected];
        compressed.Position = 0;
        using (var inflate = new ZLibStream(compressed, CompressionMode.Decompress))
        {
            var read = 0;
            while (read < expected)
            {
                var n = inflate.Read(raw, read, expected - read);
                if (n == 0) throw new InvalidDataException("Image data is short.");
                read += n;
            }
        }

        // Undo the per-row filters in place, then compare each pixel with the background.
        var previous = new byte[stride];
        var row = new byte[stride];
        var background = (-1, -1, -1);
        var ink = 0;
        for (var y = 0; y < height; y++)
        {
            var start = y * (stride + 1);
            var filter = raw[start];
            Array.Copy(raw, start + 1, row, 0, stride);
            Unfilter(filter, row, previous, channels);

            for (var x = 0; x < width; x++)
            {
                var pixel = OverWhite(row.AsSpan(x * channels, channels));
                if (background.Item1 < 0) background = pixel;
                if (Math.Abs(pixel.Item1 - background.Item1) > 48 ||
                    Math.Abs(pixel.Item2 - background.Item2) > 48 ||
                    Math.Abs(pixel.Item3 - background.Item3) > 48)
                    ink++;
            }

            (previous, row) = (row, previous);
        }

        return ink;
    }

    private static void Unfilter(byte filter, byte[] row, byte[] previous, int bpp)
    {
        switch (filter)
        {
            case 0:
                return;
            case 1:
                for (var i = bpp; i < row.Length; i++) row[i] += row[i - bpp];
                return;
            case 2:
                for (var i = 0; i < row.Length; i++) row[i] += previous[i];
                return;
            case 3:
                for (var i = 0; i < row.Length; i++)
                    row[i] += (byte)(((i >= bpp ? row[i - bpp] : 0) + previous[i]) / 2);
                return;
            case 4:
                for (var i = 0; i < row.Length; i++)
                {
                    int a = i >= bpp ? row[i - bpp] : 0, b = previous[i], c = i >= bpp ? previous[i - bpp] : 0;
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    row[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                return;
            default:
                throw new InvalidDataException("Unknown row filter.");
        }
    }

    private static (int, int, int) OverWhite(ReadOnlySpan<byte> p)
    {
        int r, g, b, a;
        switch (p.Length)
        {
            case 1: r = g = b = p[0]; a = 255; break;
            case 2: r = g = b = p[0]; a = p[1]; break;
            case 3: r = p[0]; g = p[1]; b = p[2]; a = 255; break;
            default: r = p[0]; g = p[1]; b = p[2]; a = p[3]; break;
        }
        return (Blend(r, a), Blend(g, a), Blend(b, a));
        static int Blend(int c, int a) => (c * a + 255 * (255 - a)) / 255;
    }
}
