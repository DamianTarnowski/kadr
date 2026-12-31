using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace Kadr.Compare;

/// <summary>What becomes of files that uploads really bring: each is given to every library, and the answer is read from the file that comes out.</summary>
public static class Behaviour
{
    public sealed record Result(byte[]? File, string? Refused, double Seconds, double Memory);

    public static string Table(string[] names, string input, string heic, Func<string, string, bool, Outcome> run)
    {
        var photo = File.ReadAllBytes(Path.Combine(input, "photo.jpg"));
        var screenshot = File.ReadAllBytes(Path.Combine(input, "screenshot.png"));
        (string File, byte[] Bytes, (string Question, Func<Result, string> Answer)[] Questions)[] cases =
        [
            ("phone.jpg", photo,
            [
                ("Photo taken with the phone upright", r => Shown.Of(r.File!) is var s && s.Height > s.Width ? s.Origin == SKEncodedOrigin.TopLeft ? "upright" : "upright only by its EXIF tag" : "lies on its side"),
                ("Place where it was taken (GPS)", r => Has(r, Pictures.MapDatum) ? "**stays in the file**" : "removed"),
                ("Camera name", r => Has(r, Pictures.CameraName) ? "stays in the file" : "removed"),
            ]),
            ("p3.jpg", Pictures.DisplayP3(), [("Colours of a Display P3 photo", Colours)]),
            ("photo.heic", File.ReadAllBytes(heic), [("HEIC, as iPhones keep photos", r => r.File is null ? "refused" : "read")]),
            ("half.jpg", photo[..(photo.Length * 6 / 10)], [("JPEG cut off at 60%", Damaged)]),
            ("half.png", screenshot[..(screenshot.Length * 6 / 10)], [("PNG cut off at 60%", Damaged)]),
            ("huge.png", Pictures.HugePng(), [("PNG of 50 KB with 400 million pixels", Cost)]),
            ("lying.jpg", Pictures.LyingJpeg(), [("JPEG of 1 KB that claims 400 million pixels", Cost)]),
        ];
        var text = new StringBuilder();
        foreach (var careful in new[] { false, true })
        {
            text.Append($"| {(careful ? "The code measured here" : "The shortest code")} | {string.Join(" | ", names)} |\n|---|{string.Concat(names.Select(_ => "---|"))}\n");
            foreach (var (file, bytes, questions) in cases)
            {
                var path = Path.Combine(input, file);
                File.WriteAllBytes(path, bytes);
                var outcomes = names.Select(n => run(n, path, careful)).ToArray();
                foreach (var (question, answer) in questions)
                    text.Append($"| {question} | {string.Join(" | ", outcomes.Select(o => o.Json is { } json ? answer(json.Deserialize<Result>()!) : o.Error))} |\n");
                for (var i = 0; i < names.Length; i++)
                    if (outcomes[i].Json?.Deserialize<Result>() is { Refused: { } why }) Console.Error.WriteLine($"{names[i]}, {file}: {why}");
            }
            text.Append('\n');
        }
        return text.ToString();
    }

    private static bool Has(Result result, string text) => result.File.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;

    private static string Colours(Result result)
    {
        var shown = Shown.Of(result.File!);
        var expected = Shown.Of(Pictures.DisplayP3()).Rgba;
        var at = (shown.Height / 2 * shown.Width + shown.Width / 2) * 4;
        var off = Enumerable.Range(0, 3).Max(c => Math.Abs(shown.Rgba[at + c] - expected[c]));
        return (off <= 4 ? "right" : $"**wrong by {off} of 255**") + (shown.HasProfile ? ", profile kept" : off <= 4 ? ", turned into sRGB" : ", profile lost");
    }

    private static string Damaged(Result result) => result.File is null ? "refused" : "**makes a picture with a part missing**";

    private static string Cost(Result result) => $"{(result.File is null ? "refused" : "makes a thumbnail")}, {result.Seconds:F1} s, {result.Memory:F0} MB";
}
