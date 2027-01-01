using System.Diagnostics;
using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kadr;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("browser")]

/// <summary>What the page may ask for. It runs in a worker, so that the page does not stand still meanwhile.</summary>
internal static partial class Program
{
    private static byte[] _file = [], _result = [];

    [JSExport]
    internal static int MaxBytes() => PhotoLimits.Default.MaxBytes;

    private static void Main() { }

    /// <summary>Takes the photo over and tells what is known about it without decoding it.</summary>
    [JSExport]
    internal static string Open(byte[] file)
    {
        (_file, _result) = (file, []);
        var info = Photo.Inspect(file);
        return JsonSerializer.Serialize(info is null ? new Known() : new Known
        {
            Format = info.Format.ToString(), Width = info.Width, Height = info.Height, Taken = info.Taken?.ToString("yyyy-MM-dd HH:mm"),
            Latitude = info.Location?.Latitude, Longitude = info.Location?.Longitude
        }, Texts.Default.Known);
    }

    [JSExport]
    internal static string Make(string output, int side, int quality, bool document, bool smart)
    {
        var request = new PhotoRequest
        {
            Width = side, Height = side, Quality = quality, Output = Enum.Parse<PhotoOutput>(output),
            Fit = smart ? PhotoFit.Smart : PhotoFit.Inside,
            Document = document ? new() { Upright = true } : null
        };
        var clock = Stopwatch.StartNew();
        var result = Photo.Process(_file, request);
        var made = new Made { Milliseconds = clock.Elapsed.TotalMilliseconds };
        if (result is PhotoResult.Done photo)
        {
            _result = photo.Bytes;
            made = made with { Width = photo.Width, Height = photo.Height, Bytes = photo.Bytes.Length, Type = photo.ContentType, Extension = photo.FileExtension, Sheet = photo.Sheet is not null };
        }
        else if (result is PhotoResult.Rejected no) made = made with { Refused = no.Message };
        return JsonSerializer.Serialize(made, Texts.Default.Made);
    }

    /// <summary>The file that <see cref="Make"/> made last.</summary>
    [JSExport]
    internal static byte[] Result() => _result;
}

internal sealed record Known
{
    public string? Format { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string? Taken { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
}

internal sealed record Made
{
    public double Milliseconds { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Bytes { get; init; }
    public string? Type { get; init; }
    public string? Extension { get; init; }
    public bool Sheet { get; init; }
    public string? Refused { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Known)), JsonSerializable(typeof(Made))]
internal sealed partial class Texts : JsonSerializerContext;
