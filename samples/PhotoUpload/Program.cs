// Takes a photo from the browser and keeps three sizes of it. The file that was sent is neither stored nor served, only what Kadr made of it.
using System.Diagnostics;
using Kadr;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);

// A photo keeps one processor busy, so no more at once than there are processors. A few may wait, the others are told to come back.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status503ServiceUnavailable;
    options.AddConcurrencyLimiter("photos", limiter => (limiter.PermitLimit, limiter.QueueLimit) = (Environment.ProcessorCount, 20));
});

var app = builder.Build();
var folder = Directory.CreateDirectory(Path.Combine(app.Environment.ContentRootPath, "photos")).FullName;

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(folder),
    RequestPath = "/photos",
    OnPrepareResponse = context =>
    {
        // A name is used only once, so what is behind it never changes.
        context.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        context.Context.Response.Headers.XContentTypeOptions = "nosniff";
    }
});
app.UseRateLimiter();

const int MostBytes = 20 * 1024 * 1024;
var limits = new PhotoLimits { MaxBytes = MostBytes };
(string Name, PhotoRequest Request)[] sizes =
[
    ("small", new() { Width = 240, Height = 240, Fit = PhotoFit.Smart }),
    ("medium", new() { Width = 800, Height = 800 }),
    ("large", new() { Width = 1920, Height = 1920, MaxOutputBytes = 400_000 })
];

// The body is the file itself. What the browser calls it does not matter: Kadr looks at what is in it.
app.MapPost("/photos", async (HttpRequest http, bool? document, CancellationToken cancellationToken) =>
{
    if (http.ContentLength > MostBytes) return Results.Problem("At most 20 MB.", statusCode: StatusCodes.Status413PayloadTooLarge, title: "TooLarge");

    var requests = sizes.Select(size => document == true ? size.Request with { Fit = PhotoFit.Inside, Document = new() { Upright = true } } : size.Request);
    var clock = Stopwatch.StartNew();
    var results = await Photo.ProcessManyAsync(http.Body, requests, limits, cancellationToken);
    var time = clock.ElapsedMilliseconds;

    // A bad file is not an exception. The message is for programmers; tell your users in their own words, by the reason.
    if (results.OfType<PhotoResult.Rejected>().FirstOrDefault() is { } refused)
        return Results.Problem(refused.Message, statusCode: StatusCodes.Status422UnprocessableEntity, title: refused.Reason.ToString());

    var id = Guid.NewGuid().ToString("N");
    var photos = results.Cast<PhotoResult.Done>().Zip(sizes, (photo, size) => (Photo: photo, File: $"{id}-{size.Name}{photo.FileExtension}")).ToArray();
    foreach (var (photo, file) in photos) await File.WriteAllBytesAsync(Path.Combine(folder, file), photo.Bytes, cancellationToken);

    return Results.Ok(new
    {
        Milliseconds = time,
        Source = new { Format = photos[0].Photo.Source.Format.ToString(), photos[0].Photo.Source.Width, photos[0].Photo.Source.Height },
        Sizes = photos.Select(one => new { Url = "/photos/" + one.File, one.Photo.Width, one.Photo.Height, Bytes = one.Photo.Bytes.Length, Colour = one.Photo.AverageColor.ToString() })
    });
}).RequireRateLimiting("photos").WithMetadata(new RequestSizeLimitAttribute(MostBytes));

app.Run();
