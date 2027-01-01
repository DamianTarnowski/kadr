# Security

Kadr reads files from strangers, so a file that breaks it is a security bug. Please [report it privately](https://github.com/DamianTarnowski/kadr/security/advisories/new), not in a public issue. If you can, attach the file.

These count:

- an exception from `Photo.Process` or `PhotoHeader` caused by the content of a file,
- a hang, or time and memory out of proportion to `PhotoLimits`,
- anything from the original other than its pixels in the result: location, a thumbnail, comments, a profile,
- pixels in the result that did not come from the file.

The report stays between us until a version with the fix is on nuget.org. Then an advisory is published here, with your name if you want it there, so that `dotnet list package --vulnerable` and Dependabot warn those who use an older version. If nobody answers within 14 days, open an issue that says only that you sent a report.

Fixes go into the newest version only. Within 1.x an update does not break your code, as [docs/versions.md](docs/versions.md) says.

How the library defends itself, and how that is tested, is in [docs/hostile-files.md](docs/hostile-files.md).
