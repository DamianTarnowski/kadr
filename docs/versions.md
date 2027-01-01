# What a version promises

Kadr follows [semantic versioning](https://semver.org). Before a package goes out, its public API is compared by a program with that of the last release.

## The same in every 1.x

- **Code that compiles and runs with 1.0.** Nothing public is removed or renamed, and no default changes its meaning.
- **What is let in.** A format that is new in some 1.x is read only when an application asks for it with `PhotoLimits.Accepting`, and no limit gets looser by itself.
- **The format of a result.** It is the one that `Output` names, and `Auto` chooses between lossy and lossless WebP, never anything else.
- **What is left out.** No metadata of the original gets into a result.
- **A bad file is a `PhotoResult.Rejected`.** There are two kinds of `PhotoResult` and there will be no third.
- **Fingerprints.** A `PhotoFingerprint` in your database can be compared with one made by a later 1.x. A better kind would be a new property.
- **Numbers of enum values**, so they can be stored. Names are easier to read a year later.

## What may change

- **The bytes of a result.** A later version may write the same photo smaller, sharper or at another `Quality` under `MaxOutputBytes`. Do not expect the same hash from two versions.
- **Which photos are refused.** A file that could not be read may be read later, and a damaged one that got through may be refused.
- **New values of enums**, such as `PhotoRejection`, `PhotoFormat` and `PhotoOutput`, and new properties with a default that keeps what was there. Give a `switch` over an enum a default branch.
- **What a model finds.** `PhotoFit.Smart` and `PhotoDocument` may find a better crop or a sheet that was missed.
- **The text of `Rejected.Message`.** It is for logs. Decide by `Reason`.
- **Versions of .NET.** Kadr is built for those that Microsoft supports. One that is no longer supported may be dropped in a 1.x.

Fixes go into the newest version only, so stay on it.
