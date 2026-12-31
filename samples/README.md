# Samples

They need the .NET 11 SDK and use the library from this repository.

**[PhotoUpload](PhotoUpload)**: a web page where you choose, drop or paste a photo and get it back in three sizes. It shows what an upload needs besides the resizing: a limit for the size of the request, no more photos at once than there are processors, an answer for a file that is refused, new names for the files and headers for the browser.

```
dotnet run --project samples/PhotoUpload
```

**[shrink-folder.cs](shrink-folder.cs)**: one file, no project. It makes a small WebP of every photo in a folder, on all processors.

```
dotnet run samples/shrink-folder.cs -- photos small 1200
```
