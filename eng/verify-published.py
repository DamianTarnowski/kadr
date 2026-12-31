"""Confirm that NuGet serves the package contents built and tested by this run."""
from hashlib import sha256
from http.client import HTTPException
from pathlib import Path
from tempfile import TemporaryFile
from urllib.error import HTTPError
from urllib.request import urlopen
import sys
import time
import zipfile
import zlib


def contents(file):
    # NuGet.org signs archives. Compare their entries, allowing for the signature.
    with zipfile.ZipFile(file) as package:
        names = package.namelist()
        if len(set(names)) != len(names):
            raise SystemExit("Duplicate ZIP entry")
        return {name: sha256(package.read(name)).digest() for name in names if name != ".signature.p7s"}


def verify(path):
    version = path.name.removeprefix("Kadr.").removesuffix(".nupkg").lower()
    url = f"https://api.nuget.org/v3-flatcontainer/kadr/{version}/kadr.{version}.nupkg"
    local = contents(path)
    deadline = time.monotonic() + 540
    while True:
        try:
            with urlopen(url, timeout=15) as response, TemporaryFile() as remote:
                remote.write(response.read(path.stat().st_size + 1024 * 1024))
                if response.read(1):
                    raise SystemExit(f"Unexpectedly large download for {path.name}")
                expected = response.headers.get("Content-Length")
                if expected is not None and remote.tell() != int(expected):
                    raise OSError("Truncated NuGet response")
                if contents(remote) != local:
                    raise SystemExit(f"NuGet contents differ from {path.name}")
            print(f"Verified {len(local)} files in {path.name} on NuGet.org")
            return
        except HTTPError as exc:
            if exc.code not in (404, 408, 429) and exc.code < 500:
                raise
        except (HTTPException, OSError, zipfile.BadZipFile, zlib.error):
            pass
        if time.monotonic() >= deadline:
            raise SystemExit(f"Unable to confirm {path.name} on NuGet.org within nine minutes")
        time.sleep(15)


if __name__ == "__main__":
    verify(Path(sys.argv[1]))
