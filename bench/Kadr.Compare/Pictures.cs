using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace Kadr.Compare;

/// <summary>The pictures that everything is measured on. The Kodak photos are downloaded, the rest is made from them.</summary>
public static class Pictures
{
    public const string CameraName = "Kadr Compare Camera", MapDatum = "WGS-84";
    public static readonly SKColor PatchInP3 = new(200, 80, 60);

    // The photos were released by Kodak for unrestricted use; the hashes are of the files at this address.
    private const string Address = "https://r0k.us/graphics/kodak/kodak/";
    private static readonly string[] Hashes =
    [
        "a56e27cbf5f843c048b6af1d6e090760e9c92fadba88b7dee0205918a37523bd",
        "4f4b74a79237e311d72cad958237b5f7088d8bce1c82305ebefe1a70e3022dfd",
        "e25ca1ff2f0c0cb5fdfd5f9b0a0bb21ac4c3de3c84a67f35b09a85d3306249db",
        "e3b946107c5d3441c022f678d0c3caf1e224d81b1604ba840a4f88e562de61aa",
        "10349e963c5c813d327852f82c1795fa4148d69fedffc4c589bee458e3ac3d53",
        "363510303b715d4cbc384e1ce227e466b613a09e1b71ae985882bf8e7fbd9b18",
        "b77d3f006f42414bb242222e0482e750c0fb9e5ee8d4bed2f6f11c5605fe54a4",
        "ba23983c76b4832ee0e8af0592664756841a16779acd69f792e268fb6d13d6e7",
        "6a4361c2fc194feb4edaa9f9a4a0620fb9943e460ac7fdf037fb0f6dd6607a7d",
        "9dfb70f5867c29ff9ed6313683f19b3d867849e40fbc0c4c54a4a89df341cf23",
        "7936814b58b5387fce2e4e2488b4ec830dadd95fa9520f358ddb30990b50f2b6",
        "d78c37c2f04f23761ed2367dd77e2db584ddd4c3950833fecf89f199a8126980",
        "bc34a3ce58dea09dce1704c997171602de90cb34d0c8503a988b77f473d39b08",
        "55a94550ff18f3246c4074fd32b77b0c74447c26b6ad274d564d999c0450ba6e",
        "7538cbb80cb9103606c48b806eae57d56c885c7f90b9b3be70a41160f9cbb683",
        "a89c7268ccd4718ba424a99fc4643c572cf692ca6eae887185ceb4e9f11d2e54",
        "37afcc89fbdcb76d9518e04b2fc011027e2f4cd14b3b2f83cefd721641a47c5b",
        "1a9258c365988961d87a0598725b609139c303ad48a5aad6c503c3b1a87849aa",
        "b7450b264b1b0a411390d8931b112c27905a992520fc90569dc4b920aa32bbdc",
        "3b46c71e3b92a563820ba32936be8330c586c41f938efd94be938386aae4328a",
        "ac958597c82073f6bb65129c68f72b651db5b9efd82e11547d07350214bc268b",
        "1cee58eb1f2d9c7ebb254d208a03c783ce6cf2c4d8c2cf45e235dd23b4ce1b29",
        "e3111a2fd4da24af15d6459ef9eacfe54106b38e27b4a21821b75c3f5d2d5baf",
        "1071c68372cc5a01435c2c225a5cf7d4bb803846ec08bb6b3d6721b156d7cb96",
    ];

    public static async Task<string[]> Kodak(string folder)
    {
        var files = new string[Hashes.Length];
        for (var i = 0; i < files.Length; i++) files[i] = await Download($"{Address}kodim{i + 1:00}.png", Hashes[i], folder);
        return files;
    }

    /// <summary>
    /// The photo without the chunk gAMA of its PNG. Beside it stands sRGB, which comes first by the specification of PNG, and five of the libraries do so. MagicScaler goes by gAMA, so it would start
    /// from other colours than those its files are compared with. The pixels are not touched.
    /// </summary>
    public static byte[] Plain(string kodak)
    {
        var file = File.ReadAllBytes(kodak);
        for (int at = 8, size; at + 12 <= file.Length; at += size + 12)
        {
            size = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
            if (file.AsSpan(at + 4, 4).SequenceEqual("gAMA"u8)) return [.. file.AsSpan(0, at), .. file.AsSpan(at + 12 + size)];
        }
        return file;
    }

    /// <summary>The example of libheif. Nothing here can write such a file.</summary>
    public static Task<string> Heic(string folder) =>
        Download("https://raw.githubusercontent.com/strukturag/libheif/b97d0c2b2353c8c132f334729fc75e2d47d3763d/examples/example.heic", "7f8b363e4936c0666a25f64f3a92fda10bd8e5453be4592530b65a55dd98f3f2", folder);

    private static async Task<string> Download(string address, string hash, string folder)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Path.GetFileName(address));
        if (!File.Exists(file))
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Kadr.Compare");
            await File.WriteAllBytesAsync(file, await client.GetByteArrayAsync(address));
        }
        if (Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(file))) != hash) throw new InvalidDataException($"{file} is not the file it should be.");
        return file;
    }

    /// <summary>Twelve megapixels, upright: 32 of the photos in four columns, pixel for pixel, with a few at the edges cut off.</summary>
    public static SKBitmap Sheet(string[] kodak)
    {
        var sheet = new SKBitmap(new SKImageInfo(3024, 4032, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(sheet);
        // Some of the photos stand; those are left out, so that the grid has no holes.
        var lying = kodak.Select(File.ReadAllBytes).Where(f => SKBitmap.DecodeBounds(f) is { Width: 768, Height: 512 }).ToArray();
        for (var i = 0; i < 32; i++)
        {
            using var photo = SKBitmap.Decode(lying[i * 5 % lying.Length]);
            canvas.Save();
            canvas.ClipRect(new SKRect(i % 4 * 756, i / 4 * 504, i % 4 * 756 + 756, i / 4 * 504 + 504));
            canvas.DrawBitmap(photo, i % 4 * 756 - 6, i / 4 * 504 - 4, default(SKSamplingOptions));
            canvas.Restore();
        }
        return sheet;
    }

    /// <summary>The sheet as a phone held upright saves it: lying on its side, with a tag that says how to turn it, the name of the camera and the place.</summary>
    public static byte[] PhonePhoto(SKBitmap upright)
    {
        using var lying = new SKBitmap(new SKImageInfo(upright.Height, upright.Width, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(lying))
        {
            canvas.SetMatrix(new SKMatrix(0, 1, 0, -1, 0, upright.Width, 0, 0, 1));
            canvas.DrawBitmap(upright, 0, 0, default(SKSamplingOptions));
        }
        using var file = lying.Encode(SKEncodedImageFormat.Jpeg, 88);
        return WithExif(file.ToArray(), 6);
    }

    /// <summary>A window of a program at 1920×1080: panels, lines of text, soft shadows and one photo. The letters are drawn here, because fonts differ between systems.</summary>
    public static byte[] Screenshot(string[] kodak)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(1920, 1080, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(246, 247, 249));
        using var paint = new SKPaint { IsAntialias = true };
        paint.Shader = SKShader.CreateLinearGradient(new(0, 0), new(1920, 0), [new(30, 60, 120), new(60, 140, 200)], SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, 1920, 64, paint);
        paint.Shader = null;
        Write(canvas, "ORDERS  CUSTOMERS  REPORTS  SETTINGS", 32, 22, 20, SKColors.White);
        for (var i = 0; i < 11; i++)
        {
            var (x, y) = (24 + i % 4 * 472, 88 + i / 4 * 328);
            paint.ImageFilter = SKImageFilter.CreateDropShadow(0, 3, 6, 6, new SKColor(0, 0, 0, 40));
            paint.Color = SKColors.White;
            canvas.DrawRoundRect(x, y, 448, 304, 10, 10, paint);
            paint.ImageFilter = null;
            for (var line = 0; line < 11; line++)
                Write(canvas, line == 0 ? $"CUSTOMER {i * 137 % 991}" : $"ROW {i * 7 + line}: AMOUNT {i * 137 % 991 + line * 13}.{line}5 FOR ITEM {(char)('A' + i)}{line}", x + 20, y + 20 + line * 25, line == 0 ? 15 : 11,
                    line == 0 ? new(20, 24, 32) : new(90, 96, 110));
        }
        using (var photo = SKBitmap.Decode(kodak[22])) canvas.DrawBitmap(photo, new SKRect(1440, 744, 1888, 1043), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var file = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return file.ToArray();
    }

    /// <summary>A plain colour in Display P3, the profile of every iPhone.</summary>
    public static byte[] DisplayP3()
    {
        using var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var bitmap = new SKBitmap(new SKImageInfo(1200, 900, SKColorType.Rgba8888, SKAlphaType.Opaque, p3));
        var row = new byte[1200 * 4];
        for (var i = 0; i < row.Length; i += 4) (row[i], row[i + 1], row[i + 2], row[i + 3]) = (PatchInP3.Red, PatchInP3.Green, PatchInP3.Blue, 255);
        for (var y = 0; y < 900; y++) System.Runtime.InteropServices.Marshal.Copy(row, 0, bitmap.GetPixels() + y * bitmap.RowBytes, row.Length);
        using var file = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
        return file.ToArray();
    }

    /// <summary>A valid PNG of 400 million white and black pixels in some 50 KB.</summary>
    public static byte[] HugePng()
    {
        const int side = 20_000;
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var row = new byte[1 + side / 8];
            for (var y = 0; y < side; y++) zlib.Write(row);
        }
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, side);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), side);
        header[8] = 1;
        using var file = new MemoryStream();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var number = new byte[4];
        foreach (var (name, data) in new[] { ("IHDR", header), ("IDAT", packed.ToArray()), ("IEND", []) })
        {
            byte[] body = [.. Encoding.ASCII.GetBytes(name), .. data];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            file.Write(number);
            file.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc(body));
            file.Write(number);
        }
        return file.ToArray();

        static uint Crc(byte[] data)
        {
            var crc = ~0u;
            foreach (var one in data)
            {
                crc ^= one;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
            }
            return ~crc;
        }
    }

    /// <summary>A JPEG of less than a kilobyte whose header says 400 million pixels.</summary>
    public static byte[] LyingJpeg()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bitmap.Erase(SKColors.Gray);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 80);
        var file = encoded.ToArray();
        var frame = file.AsSpan().IndexOf([(byte)0xFF, (byte)0xC0]);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 5), 20_000);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(frame + 7), 20_000);
        return file;
    }

    private static byte[] WithExif(byte[] jpeg, ushort orientation)
    {
        // Two tables of twelve bytes an entry, and after each of them what does not fit in its entries.
        var place = Table(8 + 6 + 4 * 12 + Pad(5).Length + Pad(CameraName.Length + 1).Length,
        [
            (1, 2, 2, "N\0\0\0"u8.ToArray()), (2, 5, 3, Degrees(52, 13)), (3, 2, 2, "E\0\0\0"u8.ToArray()), (4, 5, 3, Degrees(21, 0)), (0x12, 2, (uint)MapDatum.Length + 1, Text(MapDatum)),
        ]);
        var first = Table(8,
        [
            (0x10F, 2, 5, Text("Kadr")), (0x110, 2, (uint)CameraName.Length + 1, Text(CameraName)), (0x112, 3, 1, [(byte)(orientation >> 8), (byte)orientation, 0, 0]),
            (0x8825, 4, 1, Number((uint)(8 + 6 + 4 * 12 + Pad(5).Length + Pad(CameraName.Length + 1).Length))),
        ]);
        byte[] exif = [.. "Exif\0\0MM\0*"u8, .. Number(8), .. first, .. place];
        return [0xFF, 0xD8, 0xFF, 0xE1, (byte)(exif.Length + 2 >> 8), (byte)(exif.Length + 2), .. exif, .. jpeg.AsSpan(2)];

        static byte[] Pad(int length) => new byte[length + length % 2];
        static byte[] Text(string text) { var bytes = Pad(text.Length + 1); Encoding.ASCII.GetBytes(text, bytes); return bytes; }
        static byte[] Number(uint value) { var bytes = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(bytes, value); return bytes; }
        static byte[] Degrees(uint degrees, uint minutes) => [.. Number(degrees), .. Number(1), .. Number(minutes), .. Number(1), .. Number(0), .. Number(1)];
        static byte[] Table(int at, (ushort Tag, ushort Type, uint Count, byte[] Value)[] entries)
        {
            var (table, beyond) = (new List<byte>(), new List<byte>());
            table.AddRange([0, (byte)entries.Length]);
            foreach (var (tag, type, count, value) in entries)
            {
                table.AddRange([(byte)(tag >> 8), (byte)tag, 0, (byte)type, .. Number(count)]);
                if (value.Length <= 4) table.AddRange(value);
                else
                {
                    table.AddRange(Number((uint)(at + 6 + entries.Length * 12 + beyond.Count)));
                    beyond.AddRange(value);
                }
            }
            return [.. table, 0, 0, 0, 0, .. beyond];
        }
    }

    /// <summary>Letters as strokes on a grid of 4×6.</summary>
    private static void Write(SKCanvas canvas, string text, float x, float y, float height, SKColor colour)
    {
        using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1.2f, height / 9), StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, Color = colour };
        var step = height / 6;
        foreach (var letter in text)
        {
            if (Letters.TryGetValue(letter, out var strokes))
                foreach (var stroke in strokes.Split(' '))
                    for (var i = 2; i < stroke.Length; i += 2)
                        canvas.DrawLine(x + (stroke[i - 2] - '0') * step, y + (stroke[i - 1] - '0') * step, x + (stroke[i] - '0') * step, y + (stroke[i + 1] - '0') * step, paint);
            x += 5.6f * step;
        }
    }

    private static readonly Dictionary<char, string> Letters = new()
    {
        ['A'] = "062046 1434", ['B'] = "06003041423303 33444536 3606", ['C'] = "4130100105163645", ['D'] = "06003041453606", ['E'] = "40000646 0333", ['F'] = "400006 0333",
        ['G'] = "41301001051636454323", ['H'] = "0006 4046 0343", ['I'] = "1030 2026 1636", ['J'] = "4045361605", ['K'] = "0006 4003 1346", ['L'] = "000646", ['M'] = "0600234046", ['N'] = "06004640",
        ['O'] = "103041453616050110", ['P'] = "06003041423303", ['R'] = "06003041423303 2346", ['S'] = "413010010213334445361605", ['T'] = "0040 2026",
        ['U'] = "000516364540", ['V'] = "002640", ['W'] = "0016233640", ['Y'] = "002340 2326", ['0'] = "103041453616050110 0541", ['1'] = "112026 1636", ['2'] = "01103041420646",
        ['3'] = "0040234345361605", ['4'] = "36300444", ['5'] = "40000222334445361605", ['6'] = "4130100105163645443303", ['7'] = "004016", ['8'] = "103041423313020110 3344453616050413",
        ['9'] = "0516364541301001021343", ['.'] = "2526", [':'] = "2122 2526",
    };
}
