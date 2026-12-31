"""Check both NuGet archives before installing or releasing them."""
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
import zipfile


def require(ok, message):
    if not ok:
        raise SystemExit(message)


folder, version, commit = sys.argv[1:]
frameworks = {"net10.0", "net11.0"}
for suffix, extensions in (("nupkg", ["dll", "xml"]), ("snupkg", ["pdb"])):
    path = Path(folder) / f"Kadr.{version}.{suffix}"
    require(list(path.parent.glob(f"*.{suffix}")) == [path], f"Expected exactly {path}")
    with zipfile.ZipFile(path) as archive:
        require(archive.testzip() is None, f"Corrupt archive {path}")
        names = archive.namelist()
        require(len(names) == len(set(names)), f"Repeated entry in {path}")
        meta = ET.fromstring(archive.read("Kadr.nuspec")).find("{*}metadata")
        require(meta is not None, "Missing package metadata")
        require(meta.findtext("{*}id") == "Kadr" and meta.findtext("{*}version") == version, "Incorrect ID or version")
        repo = meta.find("{*}repository")
        require(repo is not None and repo.get("commit") == commit, f"Incorrect source commit in {path}")
        if suffix == "nupkg":
            require(meta.findtext("{*}license") == "Apache-2.0", "Missing package license")
            require(meta.findtext("{*}readme") == "README.md" and meta.findtext("{*}icon") == "icon.png", "Bad metadata")
        else:
            require(any(t.get("name") == "SymbolsPackage" for t in meta.findall(".//{*}packageType")), "Not a symbol package")
        require({g.get("targetFramework") for g in meta.findall(".//{*}group")} == frameworks, "Unexpected frameworks")
        require(not meta.findall(".//{*}dependency"), "Kadr must have no package dependencies")
        expected = {f"lib/{tfm}/Kadr.{ext}" for tfm in frameworks for ext in extensions}
        require({n for n in names if n.startswith("lib/")} == expected, f"Unexpected target files in {path}")
        require(not any(n.startswith(("runtimes/", "tools/", "build/", "analyzers/")) for n in names), "Unexpected assets")
        for name in expected:
            require(archive.getinfo(name).file_size > 0, f"Empty file {name}")
        if suffix == "nupkg":
            for entry, source in {"README.md": "README.md", "icon.png": "src/Kadr/icon.png", "NOTICE": "NOTICE", "PATENTS": "PATENTS"}.items():
                require(archive.read(entry) == Path(source).read_bytes(), f"Stale {entry}")
        print(f"Checked {path.name} for {commit}")
