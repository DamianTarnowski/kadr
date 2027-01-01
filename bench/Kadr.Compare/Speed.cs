using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;

namespace Kadr.Compare;

/// <summary>What is made in one run of a benchmark.</summary>
public sealed record Work(string Name, string Input, int[] Sides, Format Format)
{
    public static readonly Work[] All =
    [
        new("Photo 12 Mpx to WebP, 480 px", "photo.jpg", [480], Format.WebP),
        new("Photo 12 Mpx to JPEG, 480 px", "photo.jpg", [480], Format.Jpeg),
        new("Photo 12 Mpx to WebP, 1920 px", "photo.jpg", [1920], Format.WebP),
        new("Photo 12 Mpx to JPEG, 1920 px", "photo.jpg", [1920], Format.Jpeg),
        new("Photo 12 Mpx to WebP, 1920, 960 and 320 px", "photo.jpg", [1920, 960, 320], Format.WebP),
        new("Screenshot 1920x1080, PNG to lossless WebP", "screenshot.png", [0], Format.WebPLossless),
        new("Photo 12 Mpx to AVIF, 480 px", "photo.jpg", [480], Format.Avif),
    ];

    public override string ToString() => Name;

    public byte[][] Run(ILibrary library, string name, byte[] input)
    {
        var quality = Quality(name);
        return Sides.Length > 1 ? library.MakeMany(input, Sides, quality) : [library.Make(input, Sides[0], Format, quality)];
    }

    /// <summary>
    /// 80 for JPEG and WebP, where the numbers mean nearly the same everywhere, and the 75 of libwebp for the effort of a lossless one. In AVIF they mean something else in every
    /// program, so there it is the one with which the result is as near to the original as that of Kadr at 80, by SSIM on the Kodak photos (the table "quality" prints).
    /// </summary>
    private int Quality(string name) => Format switch
    {
        Format.WebPLossless => 75,
        Format.Avif => name switch { "NetVips" => 61, "Magick.NET" => 62, _ => 80 },
        _ => 80,
    };
}

/// <summary>One library in one process, so that they do not share memory, threads or what .NET has learnt about the code.</summary>
public class Speed
{
    private static string _name = "";
    private static ILibrary _library = null!;
    private static string _folder = "";
    private static int _warm;
    private static readonly Dictionary<Work, List<double>> Processor = [];
    private byte[] _input = [];

    [ParamsSource(nameof(Possible))]
    public Work Work { get; set; } = null!;

    public static IEnumerable<Work> Possible => Work.All.Where(w => Processor.ContainsKey(w));

    [GlobalSetup]
    public void Load()
    {
        _input = File.ReadAllBytes(Path.Combine(_folder, Work.Input));
        // .NET compiles a method for good after thirty calls, and some are called once for a photo. With ten runs the libraries in C# were measured before that: some became up to three times as fast later.
        for (var i = 0; i < _warm; i++) { Work.Run(_library, _name, _input); if (i % 5 == 4) Thread.Sleep(150); }
    }

    [Benchmark]
    public byte[][] Make()
    {
        var before = Environment.CpuUsage.TotalTime;
        var result = Work.Run(_library, _name, _input);
        Processor[Work].Add((Environment.CpuUsage.TotalTime - before).TotalMilliseconds);
        return result;
    }

    public static IEnumerable<Result> Measure(string name, ILibrary library, string folder, string mode, bool precise, string only, string round)
    {
        (_name, _library, _folder, _warm) = (name, library, folder, precise ? 60 : 40);
        foreach (var work in Work.All.Where(w => w.Name.Contains(only, StringComparison.OrdinalIgnoreCase)))
            try { work.Run(library, name, File.ReadAllBytes(Path.Combine(folder, work.Input))); Processor[work] = []; }
            catch (NotSupportedException) { }
        // Every run takes tens of milliseconds or more, for which BenchmarkDotNet advises this strategy: one call an iteration, and nothing to subtract.
        var job = Job.Default.WithStrategy(RunStrategy.Monitoring).WithWarmupCount(2).WithIterationCount(precise ? 20 : 12).WithToolchain(InProcessEmitToolchain.DontLogOutput);
        var config = ManualConfig.CreateEmpty().AddJob(job).AddDiagnoser(MemoryDiagnoser.Default).AddLogger(new TextLogger(Console.Error)).AddColumnProvider(BenchmarkDotNet.Columns.DefaultColumnProviders.Instance)
            .WithSummaryStyle(BenchmarkDotNet.Reports.SummaryStyle.Default.WithMaxParameterColumnWidth(60))
            .WithArtifactsPath(Path.Combine(folder, "..", "benchmarkdotnet", $"{name}-{mode}-{round}")).AddExporter(BenchmarkDotNet.Exporters.Json.JsonExporter.Full);
        foreach (var report in BenchmarkRunner.Run<Speed>(config).Reports)
        {
            var work = (Work)report.BenchmarkCase.Parameters["Work"];
            yield return new(name, work.Name, mode, Processor[work].Min(), report.ResultStatistics!.Min / 1e6, report.ResultStatistics.Median / 1e6, (report.GcStats.GetBytesAllocatedPerOperation(report.BenchmarkCase) ?? 0) / 1048576.0);
        }
    }

    public sealed record Result(string Library, string Work, string Mode, double Processor, double Fastest, double Median, double Allocated);
}
