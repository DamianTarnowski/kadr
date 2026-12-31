# Contributing

Thank you for looking into it. Kadr is small on purpose, so the most useful things are, in this order:

1. **A file that goes wrong.** If it breaks the library (an exception, a hang, far too much memory), report it privately as [SECURITY.md](SECURITY.md) says. If the result only looks wrong, open an issue. Issues are public: attach only a photo that everybody may see, or describe how to make one like it.
2. **What you missed** when you replaced another library with Kadr.
3. **A fix.** For anything larger than a few lines please open an issue first, so that no work is done in vain.

## Building

You need the .NET 11 SDK; the tests also run on .NET 10 when its runtime is there.

```
dotnet build Kadr.slnx -c Release
dotnet run --project tests/Kadr.Tests -c Release -f net11.0 --no-build
```

The rules for the code are in [AGENTS.md](AGENTS.md), for people as much as for coding agents. In short: written from specifications and not from other people's code, no `unsafe`, no dependencies, a bound for every loop and buffer, and a measurement for whatever is said to be faster, smaller or better.

A pull request is tested on Linux, Windows and macOS, on x64 and ARM. The package is installed in an empty project, and its public API is compared with the last release.

By contributing you agree that your work is published under the [Apache License 2.0](LICENSE).
