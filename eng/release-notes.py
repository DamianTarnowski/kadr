"""Print exactly one dated changelog entry for the package version or fail."""
from datetime import date
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET


version = ET.parse("Directory.Build.props").findtext("./PropertyGroup/Version")
if not version or sys.argv[1:] != [version]:
    raise SystemExit(f"Expected Kadr version {version!r}")
changes = Path("CHANGELOG.md").read_text(encoding="utf-8-sig")
sections = re.split(r"^## ", changes, flags=re.MULTILINE)[1:]
matching = [section for section in sections if section.startswith(version + " ")]
if len(matching) != 1:
    raise SystemExit(f"Expected one changelog entry for {version}")
heading, _, notes = matching[0].partition("\n")
match = re.fullmatch(re.escape(version) + r" \((\d{4}-\d{2}-\d{2})\)", heading)
if not match or not notes.strip():
    raise SystemExit(f"Missing date or release notes for {version}")
date.fromisoformat(match[1])
print(notes.strip())
