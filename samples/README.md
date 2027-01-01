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

**[Browser](Browser)**: a page that runs the library inside the browser, as WebAssembly. Nothing is uploaded. [It is online](https://damiantarnowski.github.io/kadr/) for everyone to try. It shows what the file said about you, such as the place where the photo was taken, and what is left of it. It needs one more part of the SDK, and compiling everything ahead of time takes some minutes.

```
dotnet workload install wasm-tools
dotnet publish samples/Browser -c Release -o page
```

`page/wwwroot` can then be served by any web server. The browser loads 3 MB. On one thread of a laptop the photo of an invoice (7 megapixels) becomes a straight page in WebP in 2.8 s and in AVIF in 3.5 s. Outside the browser .NET takes 0.3 and 0.9 s for them, and the files are the same to the byte.

The compiler for WebAssembly leaves out methods marked `AggressiveOptimization`, as those with loops over pixels are in the package, and they would run interpreted, which takes twice as long. The project builds the library without that mark. The package has it, so in Blazor WebAssembly Kadr is slower than here.
