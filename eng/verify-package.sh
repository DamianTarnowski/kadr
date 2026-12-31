#!/usr/bin/env bash
# Run from the checkout after packing. Use a private cache, even on a developer machine.
set -euo pipefail
if [[ $# != 1 && ( $# != 2 || ${2-} != --aot ) ]]; then
  echo "Usage: bash eng/verify-package.sh <package-directory> [--aot]" >&2
  exit 2
fi
out=$(realpath "$1")
rm -f -- "$out/SHA256SUMS"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
repo=$PWD
version=$(dotnet msbuild src/Kadr -getProperty:Version)
# A release asks for the date in its first step.
python3 eng/release-notes.py "$version" --draft > "$work/notes.md"
python3 eng/check-package.py "$out" "$version" "$(git rev-parse HEAD)"

cp global.json "$work"
mkdir "$work/feed"
cp "$out/Kadr.$version.nupkg" "$work/feed/"
export NUGET_PACKAGES="$work/packages"
cat > "$work/NuGet.Config" <<'XML'
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./feed" />
    <add key="sdk" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Kadr" /></packageSource>
    <packageSource key="sdk"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
XML
for tfm in net10.0 net11.0; do
  mkdir "$work/$tfm"
  cd "$work/$tfm"
  cp "$repo/eng/PackageSmoke.cs" Program.cs
  cat > Consumer.csproj <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$tfm</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="Kadr" Version="[$version]" /></ItemGroup>
</Project>
XML
  dotnet restore --configfile "$work/NuGet.Config"
  dotnet run -c Release --no-restore -- "$repo/src/Kadr/icon.png" "$repo/tests/Kadr.Tests/Avif/plain.avif"
  # Prove which assembly the consumer loaded, even if a package has this version on a public feed.
  unzip -p "$out/Kadr.$version.nupkg" "lib/$tfm/Kadr.dll" | cmp - "bin/Release/$tfm/Kadr.dll"
  if [[ "${2:-}" == "--aot" ]]; then
    dotnet publish -c Release --use-current-runtime --self-contained \
      -p:PublishAot=true -p:IlcTreatWarningsAsErrors=true -p:RestoreConfigFile="$work/NuGet.Config" -o "$work/native-$tfm"
    "$work/native-$tfm/Consumer" "$repo/src/Kadr/icon.png" "$repo/tests/Kadr.Tests/Avif/plain.avif"
  fi
done
cd "$out"
sha256sum "Kadr.$version.nupkg" "Kadr.$version.snupkg" > SHA256SUMS
