#!/usr/bin/env bash
# Runs the samples as a reader would: a folder of photos, then the web page with a good photo, a file that is none, and one that is too large.
set -euo pipefail
work=$(mktemp -d)
trap 'kill "${server:-}" 2>/dev/null || true; rm -rf -- "$work"' EXIT
mkdir "$work/photos"
cp src/Kadr/icon.png tests/Kadr.Tests/Avif/plain.avif "$work/photos"
echo "not a photo" > "$work/photos/note.txt"
dotnet run samples/shrink-folder.cs -- "$work/photos" "$work/small" 64 | tee "$work/said"
grep -q "Refused: 1" "$work/said"
test "$(ls "$work/small" | sort | tr '\n' ' ')" = "icon.png.webp plain.avif.webp "

dotnet build samples/PhotoUpload -c Release
cd samples/PhotoUpload
url=http://127.0.0.1:5187
ASPNETCORE_URLS=$url dotnet bin/Release/net11.0/PhotoUpload.dll > "$work/log" 2>&1 & server=$!
curl -s --retry 20 --retry-delay 1 --retry-connrefused -o /dev/null --fail "$url/"
send() { curl -s -o "$work/answer" -w '%{http_code}' -X POST -H 'Content-Type: application/octet-stream' --data-binary @"$1" "$url/photos"; }
test "$(send "$work/photos/icon.png")" = 200
small=$(python3 -c "import json, sys; print(json.load(open(sys.argv[1]))['sizes'][0]['url'])" "$work/answer")
curl -s --fail "$url$small" | head -c 12 | grep -aq WEBP
test "$(send "$work/photos/note.txt")" = 422
head -c 21000000 /dev/zero > "$work/large"
test "$(send "$work/large")" = 413
echo "The samples work."
