// Makes a small WebP of every photo in a folder: dotnet run samples/shrink-folder.cs -- PHOTOS RESULTS [WIDTH]
// Elsewhere put this in place of the next two lines: #:package Kadr@0.1.0-*
#:project ../src/Kadr/Kadr.csproj
#:property TargetFrameworks=
using Kadr;

if (args.Length < 2) { Console.Error.WriteLine("Usage: dotnet run samples/shrink-folder.cs -- PHOTOS RESULTS [WIDTH]"); return 1; }
var request = new PhotoRequest { Width = args.Length > 2 ? int.Parse(args[2]) : 1200 };
Directory.CreateDirectory(args[1]);
var (before, after, refused) = (0L, 0L, 0);

// Kadr works on one thread, so several photos at once are the way to use all processors.
Parallel.ForEach(Directory.EnumerateFiles(args[0]), path =>
{
    if (new FileInfo(path).Length > PhotoLimits.Default.MaxBytes) { Console.WriteLine($"{Path.GetFileName(path)}: too large"); Interlocked.Increment(ref refused); return; }
    var file = File.ReadAllBytes(path);
    switch (Photo.Process(file, request))
    {
        case PhotoResult.Done photo:
            File.WriteAllBytes(Path.Combine(args[1], Path.GetFileName(path) + photo.FileExtension), photo.Bytes);
            Interlocked.Add(ref before, file.Length);
            Interlocked.Add(ref after, photo.Bytes.Length);
            break;
        case PhotoResult.Rejected no:
            Console.WriteLine($"{Path.GetFileName(path)}: {no.Message}");
            Interlocked.Increment(ref refused);
            break;
    }
});

Console.WriteLine($"{before / 1e6:0.0} MB became {after / 1e6:0.0} MB. Refused: {refused}.");
return 0;
