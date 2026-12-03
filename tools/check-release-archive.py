#!/usr/bin/env python3
"""Check the release ZIP written by FallingStar.csproj's ZipModDistribution target against the stage.

The archive must have exactly one root folder, falling-star/, whose files equal the stage byte for byte, and
its SHA-256 sidecar (written by the same target as "HASH  file name") must match. Paths default to the
csproj's ModStageDir and ModArchive.

Usage: python3 tools/check-release-archive.py [--root <repo root>] [--if-present] [<stage dir> <archive>]
"""

from __future__ import annotations

import argparse
import hashlib
import re
import sys
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path, PurePosixPath

DEFAULT_ROOT = Path(__file__).resolve().parents[1]
PROJECT = "FallingStar.csproj"
ARCHIVE_ROOT = "falling-star"


class Reporter:
    def __init__(self) -> None:
        self.passed = 0
        self.failed = 0

    def check(self, ok: bool, description: str, detail: str = "") -> bool:
        if ok:
            self.passed += 1
            print(f"PASS: {description}")
        else:
            self.failed += 1
            print(f"FAIL: {description}" + (f"\n      {detail}" if detail else ""))
        return ok

    def summary(self) -> int:
        print(f"check-release-archive: {self.passed} passed, {self.failed} failed")
        return 1 if self.failed else 0


def local(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def read_project(root: Path) -> tuple[dict[str, str], ET.Element | None]:
    """Return the csproj's unconditional-enough properties (last definition wins) and its ZipModDistribution target."""
    tree = ET.parse(root / PROJECT)
    properties: dict[str, str] = {}
    target = None
    for element in tree.getroot():
        if local(element.tag) == "PropertyGroup":
            for prop in element:
                if prop.text and prop.text.strip():
                    properties[local(prop.tag)] = prop.text.strip()
        elif local(element.tag) == "Target" and element.get("Name") == "ZipModDistribution":
            target = element
    return properties, target


def expand(value: str, root: Path, properties: dict[str, str]) -> str:
    builtins = {"MSBuildProjectDirectory": str(root), "MSBuildThisFileDirectory": str(root) + "/"}
    for _ in range(10):
        expanded = re.sub(r"\$\((\w+)\)", lambda m: builtins.get(m.group(1), properties.get(m.group(1), m.group(0))),
                          value)
        if expanded == value:
            break
        value = expanded
    if "$(" in value:
        raise ValueError(f"cannot expand {value!r}")
    return value


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("stage", nargs="?", type=Path, help="stage directory (default: the csproj's ModStageDir)")
    parser.add_argument("archive", nargs="?", type=Path, help="release ZIP (default: the csproj's ModArchive)")
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help="mod repository root (default: this checkout)")
    parser.add_argument("--if-present", action="store_true",
                        help="exit 0 with a SKIP line when the archive does not exist (zip target disabled)")
    args = parser.parse_args(argv)
    root = args.root.resolve()
    report = Reporter()

    try:
        properties, target = read_project(root)
        stage = args.stage or Path(expand(properties["ModStageDir"], root, properties))
        archive = args.archive or Path(expand(properties["ModArchive"], root, properties))
    except (OSError, ET.ParseError, KeyError, ValueError) as exc:
        print(f"FAIL: cannot read ModStageDir/ModArchive from {root / PROJECT}: {exc}")
        return 1
    stage, archive = stage.resolve(), archive.resolve()
    writes_sidecar = target is not None and any(
        local(task.tag) == "WriteLinesToFile" and (task.get("File") or "").endswith(".sha256") for task in target)
    print(f"Archive checks for {archive}")

    if not archive.is_file():
        if args.if_present:
            print(f"SKIP: {archive.name} not found; the ZipModDistribution target did not run (CreateModZip=false?)")
            return 0
        print(f"FAIL: {archive} not found\n      build with: dotnet build FallingStar.slnx -c Release "
              "(ZipModDistribution runs after staging unless CreateModZip=false)")
        return 1
    if not stage.is_dir():
        print(f"FAIL: stage directory {stage} not found\n      build with: dotnet build FallingStar.slnx -c Release")
        return 1
    report.check(target is not None, f"{PROJECT} defines ZipModDistribution; archive {archive.name}",
                 "target not found; is this the archive the build writes?")

    expected = {f"{ARCHIVE_ROOT}/{path.relative_to(stage).as_posix()}": path for path in sorted(stage.rglob("*"))
                if path.is_file()}
    report.check(bool(expected), f"stage {stage} has {len(expected)} files", "the stage is empty")
    try:
        with zipfile.ZipFile(archive) as package:
            bad = package.testzip()
            report.check(bad is None, f"{archive.name} opens and every entry passes its CRC", f"corrupt entry {bad}")
            infos = package.infolist()
            names = [info.filename for info in infos]
            unsafe = [name for name in names if name.startswith("/") or "\\" in name or ".." in PurePosixPath(name).parts]
            report.check(not unsafe, "no absolute, backslash or '..' entry names", ", ".join(unsafe))
            roots = sorted({name.split("/", 1)[0] for name in names})
            report.check(roots == [ARCHIVE_ROOT] and all("/" in name or info.is_dir() for name, info in zip(names, infos)),
                         f"single root folder {ARCHIVE_ROOT}/", f"top-level entries: {roots}")
            files = [info for info in infos if not info.is_dir()]
            duplicates = sorted({info.filename for info in files if names.count(info.filename) > 1})
            report.check(not duplicates, "no duplicate entries", ", ".join(duplicates))
            listed = {info.filename for info in files}
            missing, extra = sorted(set(expected) - listed), sorted(listed - set(expected))
            report.check(not missing and not extra, f"file list equals the stage ({len(listed)} files)",
                         f"missing from zip {missing}; not in stage {extra}")
            different = sorted(name for name in listed & set(expected)
                               if package.read(name) != expected[name].read_bytes())
            report.check(not different, "every file is byte-identical to the stage",
                         "different: " + ", ".join(different))
    except (OSError, zipfile.BadZipFile) as exc:
        report.check(False, f"{archive.name} is a readable ZIP", str(exc))
        return report.summary()

    sidecar = Path(str(archive) + ".sha256")
    if writes_sidecar or sidecar.exists():
        digest = hashlib.sha256(archive.read_bytes()).hexdigest()
        try:
            fields = sidecar.read_text(encoding="ascii").split()
        except (OSError, UnicodeDecodeError) as exc:
            report.check(False, f"{sidecar.name} readable", str(exc))
            return report.summary()
        report.check(len(fields) == 2 and fields[0].lower() == digest and fields[1] == archive.name,
                     f"{sidecar.name} is 'SHA256  {archive.name}' and matches the archive ({digest[:16]}...)",
                     f"sidecar has {fields}, archive sha256 is {digest}")
    else:
        print("INFO: the zip target writes no .sha256 sidecar; checksum check skipped")
    return report.summary()


if __name__ == "__main__":
    sys.exit(main())
