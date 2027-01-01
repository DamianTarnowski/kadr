// Kadr beside other libraries for .NET, on the same work. See docs/comparison.md for the results and for what is measured how.
//   dotnet run -c Release --project bench/Kadr.Compare -- [speed] [memory] [quality] [avif] [behaviour] [published] [options]
// Without a command all of them run. Options: --precise (more runs), --libraries Kadr,NetVips, --work TEXT (only work with this in its name), --mode one|default, --out FOLDER,
// --corpus FOLDER (with or for the Kodak photos, otherwise $KADR_CORPUS/kodak or OUT/kodak).
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kadr.Compare;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var makers = new (string Name, Func<ILibrary> Create)[]
{
    ("Kadr", () => new WithKadr()), ("ImageSharp", () => new WithImageSharp()), ("SkiaSharp", () => new WithSkiaSharp()),
    ("Magick.NET", () => new WithMagick()), ("NetVips", () => new WithNetVips()), ("MagicScaler", () => new WithMagicScaler()),
};
if (args is ["child", var kind, var library, ..]) { Child(kind, library, args[3..]); return; }

string Option(string name, string otherwise) => Array.IndexOf(args, "--" + name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : otherwise;
var commands = new[] { "speed", "memory", "quality", "avif", "behaviour", "published" };
var chosen = commands.Where(args.Contains).ToArray() is { Length: > 0 } some ? some : commands;
var output = Path.GetFullPath(Option("out", "artifacts/compare"));
var names = Option("libraries", string.Join(',', makers.Select(m => m.Name))).Split(',').Select(n => makers.Single(m => m.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).Name).ToArray();
var (precise, only, input) = (args.Contains("--precise"), Option("work", ""), Path.Combine(output, "input"));
if (!Work.All.Any(w => w.Name.Contains(only, StringComparison.OrdinalIgnoreCase))) { Console.Error.WriteLine($"No work has \"{only}\" in its name. There is: {string.Join("; ", Work.All.Select(w => w.Name))}."); Environment.ExitCode = 2; return; }
Directory.CreateDirectory(input);

// MagicScaler has no native code for macOS, and another library may not run on some old processor.
var broken = new Dictionary<string, string>();
foreach (var name in names) if (Start(["child", "start", name], 120) is { Error: { } error }) broken[name] = error;
names = [.. names.Where(n => !broken.ContainsKey(n))];

var machine = $"{Machine()}, {Environment.ProcessorCount} threads available, {RuntimeInformation.OSDescription.Trim()}, {RuntimeInformation.FrameworkDescription}, {DateTime.UtcNow:yyyy-MM-dd}";
Write("machine", $"{machine}\n\n{Versions()}{string.Concat(broken.Select(b => $"\n{b.Key} does not run here: {b.Value[..Math.Min(b.Value.Length, 160)]}\n"))}");

if (chosen.Any(c => c != "published"))
{
    var kodak = await Pictures.Kodak(Option("corpus", Environment.GetEnvironmentVariable("KADR_CORPUS") is { Length: > 0 } corpus ? Path.Combine(corpus, "kodak") : Path.Combine(output, "kodak")));
    using var sheet = Pictures.Sheet(kodak);
    File.WriteAllBytes(Path.Combine(input, "photo.jpg"), Pictures.PhonePhoto(sheet));
    File.WriteAllBytes(Path.Combine(input, "screenshot.png"), Pictures.Screenshot(kodak));
    if (chosen.Contains("quality"))
    {
        Write("results", Quality.OfResults(names, makers, sheet.GetPixelSpan().ToArray(), sheet.Width, sheet.Height, input));
        Write("encoders", Quality.OfEncoders(names, makers, kodak, precise));
    }
    if (chosen.Contains("avif"))
    {
        var result = Start(["child", "avif", "nothing", string.Join(',', names), .. kodak], 7200, onOneCore: true);
        if (result.Json?.GetString() is { } table) Write("avif", table);
        else
        {
            Console.Error.WriteLine(result.Error ?? "AVIF benchmark produced no result.");
            Environment.ExitCode = 1;
        }
    }
}
if (chosen.Contains("behaviour")) Write("behaviour", Behaviour.Table(names, input, await Pictures.Heic(input), (name, file, careful) => Start(["child", "behaviour", name, file, careful ? "careful" : "shortest"], 180)));
if (chosen.Contains("memory"))
{
    var rows = Work.All.Where(w => w.Name.Contains(only, StringComparison.OrdinalIgnoreCase)).ToArray();
    var table = new StringBuilder($"| MB | {string.Join(" | ", names)} |\n|---|{string.Concat(names.Select(_ => "---|"))}\n");
    foreach (var work in rows)
        table.Append($"| {work.Name} | {string.Join(" | ", names.Select(n => Start(["child", "memory", n, input, work.Name], 300) is { Json: { } json } ? $"{json.Deserialize<double>():F0}" : "–"))} |\n");
    Write("memory", $"The most memory the whole process took while it made the same result ten times, one after another. A .NET process that only reads the photo from the disk takes {Start(["child", "memory", "nothing", input, rows[0].Name], 60).Json?.Deserialize<double>():F0} MB.\n\n{table}");
}
if (chosen.Contains("speed"))
{
    var results = new List<Speed.Result>();
    // On a machine with other work the libraries take turns, so that a quiet moment does not fall to one of them only.
    for (var round = 0; round < (precise ? 2 : 1); round++)
        foreach (var mode in new[] { "one", "default" }.Where(m => Option("mode", m) == m))
            foreach (var name in names)
            {
                var done = Start(["child", "speed", name, input, mode, precise ? "precise" : "short", only, $"{round + 1}"], 7200, onOneCore: mode == "one");
                if (done.Json is { } json) results.AddRange(json.Deserialize<Speed.Result[]>()!);
                else { Console.Error.WriteLine($"{name}: {done.Error}"); Environment.ExitCode = 1; }
                File.WriteAllText(Path.Combine(output, "speed.json"), JsonSerializer.Serialize(results));
            }
    foreach (var mode in results.GroupBy(r => r.Mode))
        Write($"speed-{mode.Key}", string.Join('\n', new (string Title, Func<Speed.Result[], string> Value)[]
        {
            ("Processor time, ms, the least of all runs", r => $"{r.Min(x => x.Processor):F0}"),
            ("Time on the clock, ms, the median", r => $"{Median([.. r.Select(x => x.Median)]):F0}"),
            ("Allocated by .NET for one result, MB", r => $"{r.Min(x => x.Allocated):F1}"),
        }.Select(t => $"| {t.Title} | {string.Join(" | ", names)} |\n|---|{string.Concat(names.Select(_ => "---|"))}\n" + string.Concat(mode.GroupBy(r => r.Work)
            .Select(w => $"| {w.Key} | {string.Join(" | ", names.Select(n => w.Where(r => r.Library == n).ToArray() is { Length: > 0 } r ? t.Value(r) : "–"))} |\n")))));
}
if (chosen.Contains("published")) Write("published", Published.Table(names, Option("rid", Published.Here), Path.Combine(output, "published"), Path.Combine(input, "small.jpg")));

// Of the medians of all rounds.
static double Median(double[] values)
{
    Array.Sort(values);
    return (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
}

void Write(string name, string text)
{
    File.WriteAllText(Path.Combine(output, name + ".md"), text);
    Console.WriteLine($"\n## {name}\n\n{text}");
}

string Versions()
{
    var used = new[] { typeof(Kadr.Photo), typeof(SixLabors.ImageSharp.Image), typeof(SkiaSharp.SKCodec), typeof(ImageMagick.MagickImage), typeof(NetVips.Image), typeof(PhotoSauce.MagicScaler.MagicImageProcessor), typeof(BenchmarkDotNet.Running.BenchmarkRunner) };
    return string.Join(", ", used.Select(t => $"{t.Assembly.GetName().Name} {FileVersionInfo.GetVersionInfo(t.Assembly.Location).ProductVersion?.Split('+')[0]}")) + "\n";
}

static string Machine() => File.Exists("/proc/cpuinfo") && File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name")) is { } line ? line.Split(": ", 2)[1]
    : OperatingSystem.IsMacOS() ? Read("sysctl", "-n machdep.cpu.brand_string") : OperatingSystem.IsLinux() ? $"{RuntimeInformation.ProcessArchitecture} processor" : Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
static string Read(string program, string arguments) { using var run = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!; return run.StandardOutput.ReadToEnd().Trim(); }

// This program once more. Its last line is the result, or the error.
static Outcome Start(string[] arguments, int seconds, bool onOneCore = false)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true };
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(Work).Assembly.Location);
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    // A library may start threads that no setting turns off. On one core they gain nothing. macOS does not offer this.
    if (onOneCore) start.Environment["KADR_COMPARE_ONE_CORE"] = "1";
    using var process = Process.Start(start)!;
    var lines = process.StandardOutput.ReadToEndAsync();
    if (!process.WaitForExit(TimeSpan.FromSeconds(seconds))) { process.Kill(entireProcessTree: true); return new(null, $"not ready after {seconds} s"); }
    var last = lines.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(l => l.StartsWith("result ") || l.StartsWith("error ")) ?? $"error the process ended with code {process.ExitCode}";
    return last.StartsWith("result ") ? new(JsonDocument.Parse(last[7..]).RootElement, null) : new(null, last[6..].Trim());
}

void Child(string kind, string name, string[] rest)
{
    if (Environment.GetEnvironmentVariable("KADR_COMPARE_ONE_CORE") is { Length: > 0 } && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
    {
        using var self = Process.GetCurrentProcess();
        // The first of the cores this process may use. Threads that .NET has started already would stay where they are, so the work is done in yet another process, which gets the core from this one.
        self.ProcessorAffinity &= -self.ProcessorAffinity;
        var start = new ProcessStartInfo(Environment.ProcessPath!);
        foreach (var argument in Environment.GetCommandLineArgs()[(Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? 0 : 1)..]) start.ArgumentList.Add(argument);
        start.Environment.Remove("KADR_COMPARE_ONE_CORE");
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Environment.ExitCode = process.ExitCode;
        return;
    }
    try
    {
        var library = name == "nothing" ? null! : makers.Single(m => m.Name == name).Create();
        object? result = null;
        switch (kind)
        {
            case "start":
                var picture = (Kadr.PhotoResult.Done)Kadr.Photo.Process(new Kadr.PhotoPixels(new byte[64 * 64 * 4], 64, 64, Kadr.PhotoPixelFormat.Bgra), new Kadr.PhotoRequest { Output = Kadr.PhotoOutput.Png, Background = Kadr.PhotoColor.White });
                library.Make(picture.Bytes, 32, Format.Jpeg, 80);
                break;
            case "speed":
                if (rest[1] == "one") library.OneThread();
                result = Speed.Measure(name, library, rest[0], rest[1], rest[2] == "precise", rest[3], rest[4]).ToArray();
                break;
            case "avif":
                result = Avif.Table(rest[1..], rest[0].Split(','));
                break;
            case "memory":
                var work = Work.All.Single(w => w.Name == rest[1]);
                var file = File.ReadAllBytes(Path.Combine(rest[0], work.Input));
                for (var i = 0; i < 10 && library is not null; i++) work.Run(library, name, file);
                result = Peak();
                break;
            case "behaviour":
                var photo = File.ReadAllBytes(rest[0]);
                var (clock, before) = (Stopwatch.StartNew(), Peak());
                var (made, refused) = ((byte[]?)null, (string?)null);
                try { made = rest[1] == "careful" ? library.Make(photo, 480, Format.Jpeg, 80) : library.Shortest(photo); }
                catch (Exception e) { refused = $"{e.GetType().Name}: {e.Message}"; }
                result = new Behaviour.Result(made, refused, clock.Elapsed.TotalSeconds, Peak() - before);
                break;
        }
        Console.WriteLine($"\nresult {JsonSerializer.Serialize(result)}");
    }
    catch (Exception e)
    {
        while (e is TypeInitializationException or System.Reflection.TargetInvocationException && e.InnerException is { } inner) e = inner;
        Console.WriteLine($"\nerror {(e is NotSupportedException ? "not supported" : $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}")}");
    }
}

// The most memory this process has had, in MB, native included.
static double Peak()
{
    if (File.Exists("/proc/self/status")) return double.Parse(File.ReadLines("/proc/self/status").First(l => l.StartsWith("VmHWM")).Split(':')[1].Replace("kB", "")) / 1024;
    if (OperatingSystem.IsMacOS()) { var usage = new long[18]; _ = Native.Usage(0, usage); return usage[4] / 1048576.0; }
    using var self = Process.GetCurrentProcess();
    return self.PeakWorkingSet64 / 1048576.0;
}

public sealed record Outcome(JsonElement? Json, string? Error);

internal static partial class Native
{
    // struct rusage: two times of 16 bytes, then ru_maxrss, which macOS counts in bytes.
    [DllImport("libc", EntryPoint = "getrusage")] internal static extern int Usage(int who, [Out] long[] usage);
}
