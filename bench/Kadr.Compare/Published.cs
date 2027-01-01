using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kadr.Compare;

/// <summary>The same small program with each library: how much it adds to what is deployed, and whether NativeAOT can compile it.</summary>
public static class Published
{
    private static readonly Dictionary<string, (string Class, string[] Packages)> Parts = new()
    {
        ["Kadr"] = ("WithKadr", []), ["ImageSharp"] = ("WithImageSharp", ["SixLabors.ImageSharp"]), ["SkiaSharp"] = ("WithSkiaSharp", ["SkiaSharp", "SkiaSharp.NativeAssets.Linux.NoDependencies"]),
        ["Magick.NET"] = ("WithMagick", ["Magick.NET-Q8-AnyCPU"]), ["NetVips"] = ("WithNetVips", ["NetVips", "NetVips.Native"]),
        ["MagicScaler"] = ("WithMagicScaler", ["PhotoSauce.MagicScaler", "PhotoSauce.NativeCodecs.Libjpeg", "PhotoSauce.NativeCodecs.Libpng", "PhotoSauce.NativeCodecs.Libwebp"]),
    };

    /// <summary>This system as packages name it. RuntimeInformation may name the distribution, which they do not know.</summary>
    public static string Here => $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";

    public static string Table(string[] names, string rid, string folder, string photo)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "src", "Kadr", "Kadr.csproj"))) root = root.Parent ?? throw new InvalidOperationException("This part needs the repository.");
        using (var picture = new SkiaSharp.SKBitmap(1200, 900)) using (var file = picture.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 80)) File.WriteAllBytes(photo, file.ToArray());
        var text = new StringBuilder($"{rid}. Sizes are what `dotnet publish` adds to the same program without the library.\n\n| | MB added | of it native | NativeAOT: warnings | The program works | MB in all |\n|---|---|---|---|---|---|\n");
        var nothing = Size(Publish("nothing", false).Folder);
        foreach (var name in names)
        {
            var with = Publish(name, false);
            var native = Directory.GetFiles(with.Folder, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".so") || f.Contains(".so.") || f.EndsWith(".dylib") || (f.EndsWith(".dll") && !Managed(f))).Sum(f => new FileInfo(f).Length);
            var alone = Publish(name, true);
            text.Append($"| {name} | {(Size(with.Folder) - nothing) / 1048576.0:F1} | {native / 1048576.0:F1} | ");
            text.Append(alone.Log is { } log ? $"does not build: {log} | | |\n" : $"{(alone.Warnings.Length == 0 ? "none" : string.Join(", ", alone.Warnings))} | {Works(alone.Folder)} | {Size(alone.Folder) / 1048576.0:F1} |\n");
        }
        return text.ToString();

        (string Folder, string? Log, string[] Warnings) Publish(string name, bool aot)
        {
            var (project, result) = (Path.Combine(folder, name), Path.Combine(folder, name + (aot ? "-native" : "-published")));
            Directory.CreateDirectory(project);
            if (Directory.Exists(result)) Directory.Delete(result, recursive: true);
            var (use, packages) = Parts.TryGetValue(name, out var parts) ? parts : ("", []);
            var source = Path.Combine(root.FullName, "bench", "Kadr.Compare", "Libraries");
            File.WriteAllText(Path.Combine(project, "App.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <DebugType>none</DebugType>
                    <CopyDebugSymbolFilesFromPackages>false</CopyDebugSymbolFilesFromPackages>
                    <StripSymbols>true</StripSymbols>
                    <InvariantGlobalization>true</InvariantGlobalization>
                    <NoWarn>$(NoWarn);NU1901;NU1902;NU1903;NU1904</NoWarn>
                  </PropertyGroup>
                  <ItemGroup>
                    {(use == "" ? "" : $"""<Compile Include="{Path.Combine(source, "ILibrary.cs")};{Path.Combine(source, use + ".cs")}" />""")}
                    {(name == "Kadr" ? $"""<ProjectReference Include="{Path.Combine(root.FullName, "src", "Kadr", "Kadr.csproj")}" />""" : "")}
                    {string.Join("\n    ", packages.Select(p => $"""<PackageReference Include="{p}" />"""))}
                  </ItemGroup>
                </Project>
                """);
            // The generated projects have the versions of this one and nothing else of the folder they are made in.
            File.WriteAllText(Path.Combine(project, "Directory.Build.props"), $"<Project><PropertyGroup><DirectoryPackagesPropsPath>{Path.Combine(root.FullName, "Directory.Packages.props")}</DirectoryPackagesPropsPath></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(project, "Program.cs"), use == "" ? "Console.WriteLine(File.ReadAllBytes(args[0]).Length);"
                : $"File.WriteAllBytes(args[1], new Kadr.Compare.{use}().Make(File.ReadAllBytes(args[0]), 480, Kadr.Compare.Format.WebP, 80));");
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = project };
            foreach (var argument in new[] { "publish", "App.csproj", "-c", "Release", "-r", rid, "-o", result, "--nologo", aot ? "-p:PublishAot=true" : "--self-contained=false", "-p:TrimmerSingleWarn=false" }) start.ArgumentList.Add(argument);
            // NativeAOT links with clang; gcc will do as well.
            if (aot && OperatingSystem.IsLinux() && !(Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(p => File.Exists(Path.Combine(p, "clang")))) start.ArgumentList.Add("-p:CppCompilerAndLinker=gcc");
            using var run = Process.Start(start)!;
            var errors = run.StandardError.ReadToEndAsync();
            var lines = run.StandardOutput.ReadToEnd().Split('\n');
            run.WaitForExit();
            var warnings = lines.Where(l => l.Contains("warning IL")).Distinct().Select(l => l[(l.IndexOf("warning IL") + 8)..].Split(':')[0]).CountBy(w => w).OrderBy(w => w.Key).Select(w => $"{w.Value} × {w.Key}").ToArray();
            var error = run.ExitCode == 0 ? null : lines.FirstOrDefault(l => l.Contains("error"))?.Trim() ?? "?";
            if (error is not null) Console.Error.WriteLine($"{name}{(aot ? ", NativeAOT" : "")}: {error}\n{errors.Result}");
            if (error is not null && !aot) throw new InvalidOperationException($"{name} was not published: {error}");
            return (result, error?.Split(" [")[0], warnings);
        }

        string Works(string published)
        {
            if (rid != Here) return "not tried here";
            var (program, result) = (Path.Combine(published, OperatingSystem.IsWindows() ? "App.exe" : "App"), Path.Combine(folder, "result.webp"));
            File.Delete(result);
            using var run = Process.Start(new ProcessStartInfo(program, [photo, result]) { RedirectStandardError = true })!;
            var errors = run.StandardError.ReadToEnd();
            run.WaitForExit();
            if (errors.Length > 0) Console.Error.WriteLine($"{published}: {errors}");
            return run.ExitCode == 0 && File.Exists(result) && Shown.Of(File.ReadAllBytes(result)) is { Width: 480, Height: 360 } ? "yes" : "no";
        }
    }

    private static long Size(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".pdb") && !f.EndsWith(".dbg") && !f.EndsWith(".xml") && !f.Contains(".dSYM")).Sum(f => new FileInfo(f).Length);

    private static bool Managed(string file)
    {
        try { System.Reflection.AssemblyName.GetAssemblyName(file); return true; }
        catch (BadImageFormatException) { return false; }
    }
}
