#!/usr/bin/env python3
"""Validate the falling-star repository (--source, the default) and the staged mod folder (--stage).

--source checks mod.toml, the csproj version and assembly name, the asset XML path references, that src/Core
stays free of game and loader references, and that no compiled binary (the game's DLLs above all, which are not
ours to distribute) is tracked or about to be.
--stage [DIR] checks the folder written by `dotnet build FallingStar.slnx -c Release`
(default artifacts/stage/falling-star): the exact package allowlist, one managed DLL, and Assets/ mirroring the
source byte for byte.

Usage: python3 tools/validate.py [--source] [--stage [DIR]] [--root <repo root>]
"""

from __future__ import annotations

import argparse
import ast
import json
import re
import struct
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path, PurePosixPath

from check_shaders import Reporter, strip_csharp

DEFAULT_ROOT = Path(__file__).resolve().parents[1]
MOD_ID = "falling-star"
ENTRY_ASSEMBLY = "FallingStar"
PROJECT = "FallingStar.csproj"
STAGE_DIR = "artifacts/stage/falling-star"
BUILD_OUTPUT = "bin/Release/net10.0"
ROOT_STAGE_FILES = {"FallingStar.dll", "FallingStar.deps.json", "mod.toml", "LICENSE"}
# The asset types BuildModDistribution in FallingStar.csproj copies into the stage.
STAGED_ASSET_EXTENSIONS = {".xml", ".vert", ".frag", ".glsl", ".png"}
BINARY_SUFFIXES = (".pdb", ".dll", ".so", ".dylib", ".exe")
# Checked at the stage root, where XML documentation files and copied host assemblies would land.
FORBIDDEN_IN_STAGE = re.compile(r"\.(pdb|xml|so|dylib|exe)$|^(KSA|Brutal\..*|StarMap.*|0Harmony|Planet\..*)\.dll$",
                                re.IGNORECASE)
CORE_FORBIDDEN = ("KSA", "Brutal", "StarMap", "HarmonyLib")
CORE_USING = re.compile(r"^[ \t]*(?:global[ \t]+)?using[ \t]+(?:static[ \t]+)?(?:\w+[ \t]*=[ \t]*)?(?:global::)?"
                        r"(" + "|".join(CORE_FORBIDDEN) + r")\b", re.MULTILINE)
CORE_QUALIFIED = re.compile(r"(?<![\w.])(?:global::)?(" + "|".join(CORE_FORBIDDEN) + r")\s*\.\s*[A-Za-z_]")
SEMVER = re.compile(r"\A(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\Z")


class ValidationError(Exception):
    pass


def parse_simple_toml(contents: str) -> dict:
    """Read the scalar and string-list TOML subset used by mod.toml."""
    result: dict = {}
    current = result
    for number, raw in enumerate(contents.splitlines(), 1):
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("[") and line.endswith("]"):
            section = line[1:-1].strip()
            if not section or "." in section or section.startswith("["):
                raise ValueError(f"unsupported section on line {number}")
            current = result.setdefault(section, {})
            continue
        if "=" not in line:
            raise ValueError(f"expected key = value on line {number}")
        key, value = (piece.strip() for piece in line.split("=", 1))
        if not re.fullmatch(r"[A-Za-z0-9_-]+", key):
            raise ValueError(f"invalid key on line {number}")
        if value.startswith(('"', "'", "[")):
            current[key] = ast.literal_eval(value)
        elif value.lower() in ("true", "false"):
            current[key] = value.lower() == "true"
        else:
            current[key] = value
    return result


def relative_file(root: Path, raw: str, context: str) -> Path:
    posix = PurePosixPath(raw)
    if not raw or "\\" in raw or posix.is_absolute() or re.match(r"^[A-Za-z]:", raw) or ".." in posix.parts:
        raise ValidationError(f"{context}: expected a relative path with forward slashes, got {raw!r}")
    target = (root / raw).resolve()
    if not target.is_relative_to(root.resolve()):
        raise ValidationError(f"{context}: {raw!r} escapes the mod folder")
    if not target.is_file():
        raise ValidationError(f"{context}: {raw} does not exist")
    return target


def read_manifest(root: Path) -> dict:
    path = root / "mod.toml"
    try:
        return parse_simple_toml(path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, ValueError, SyntaxError) as exc:
        raise ValidationError(f"cannot read {path}: {exc}") from exc


def project_property(root: Path, name: str) -> list[str]:
    path = root / PROJECT
    try:
        tree = ET.parse(path)
    except (OSError, ET.ParseError) as exc:
        raise ValidationError(f"cannot parse {path}: {exc}") from exc
    return [node.text.strip() for node in tree.iter() if node.tag.rsplit("}", 1)[-1] == name and node.text]


def check_manifest_and_project(root: Path, report: Reporter) -> dict | None:
    try:
        manifest = read_manifest(root)
    except ValidationError as exc:
        report.fail("mod.toml parses", str(exc))
        return None
    report.check(manifest.get("name") == MOD_ID, f"mod.toml name == {MOD_ID!r} (the mod id is the folder name)",
                 f"found {manifest.get('name')!r}")
    version = manifest.get("version")
    report.check(isinstance(version, str) and bool(SEMVER.fullmatch(version)), f"mod.toml version {version!r} is x.y.z",
                 "use a semantic version")
    starmap = manifest.get("StarMap")
    entry = starmap.get("EntryAssembly") if isinstance(starmap, dict) else None
    report.check(entry == ENTRY_ASSEMBLY, f"mod.toml [StarMap] EntryAssembly == {ENTRY_ASSEMBLY!r}", f"found {entry!r}")
    assets = manifest.get("assets")
    if not isinstance(assets, list) or not assets or not all(isinstance(item, str) for item in assets):
        report.fail("mod.toml assets is a non-empty list of paths", f"found {assets!r}")
    else:
        problems = []
        for item in assets:
            try:
                relative_file(root, item, "mod.toml assets")
            except ValidationError as exc:
                problems.append(str(exc))
        if len(set(assets)) != len(assets):
            problems.append("duplicate entries")
        report.check(not problems, f"mod.toml assets exist: {', '.join(assets)}", "\n      ".join(problems))

    try:
        versions = project_property(root, "Version")
        names = project_property(root, "AssemblyName")
    except ValidationError as exc:
        report.fail(f"{PROJECT} parses", str(exc))
        return manifest
    report.check(len(versions) == 1 and versions[0] == version,
                 f"{PROJECT} <Version> {versions[0] if len(versions) == 1 else versions} == mod.toml version {version!r}",
                 "the build refuses to stage a mismatched pair; bump both together")
    report.check(names == [ENTRY_ASSEMBLY], f"{PROJECT} <AssemblyName> == EntryAssembly {ENTRY_ASSEMBLY!r}",
                 f"found {names}; StarMap loads <mod folder>/<EntryAssembly>.dll")
    return manifest


def check_asset_xml(root: Path, manifest: dict | None, label: str, report: Reporter) -> None:
    assets = manifest.get("assets") if manifest else None
    if not isinstance(assets, list):
        return
    for item in assets:
        if not isinstance(item, str) or not (root / item).is_file():
            continue
        try:
            tree = ET.parse(root / item)
        except (OSError, ET.ParseError) as exc:
            report.fail(f"{label} {item} parses", str(exc))
            continue
        problems, count = [], 0
        for element in tree.iter():
            raw = element.get("Path")
            if raw is None:
                continue
            count += 1
            try:
                relative_file(root, raw, f"<{element.tag} Id={element.get('Id')!r}>")
            except ValidationError as exc:
                problems.append(str(exc))
                continue
            if element.tag == "Shader" and PurePosixPath(raw).suffix not in (".vert", ".frag"):
                problems.append(f"<Shader Path={raw!r}>: KSA takes the stage from the extension; use .vert or .frag")
        report.check(not problems and count > 0, f"{label} {item}: all {count} Path attributes resolve to files",
                     "\n      ".join(problems) or "no Path attributes found")


def check_core_purity(root: Path, report: Reporter) -> None:
    core = root / "src" / "Core"
    files = sorted(core.rglob("*.cs")) if core.is_dir() else []
    problems = []
    for path in files:
        try:
            text = strip_csharp(path.read_text(encoding="utf-8"))
        except (OSError, UnicodeDecodeError) as exc:
            problems.append(f"{path.relative_to(root)}: unreadable: {exc}")
            continue
        for pattern, what in ((CORE_USING, "using"), (CORE_QUALIFIED, "qualified use of")):
            for match in pattern.finditer(text):
                line = text.count("\n", 0, match.start()) + 1
                problems.append(f"{path.relative_to(root).as_posix()}:{line}: {what} {match.group(1)}")
    report.check(bool(files) and not problems, f"src/Core: {len(files)} files reference none of "
                 + ", ".join(CORE_FORBIDDEN) + " (the check project links them without the game)",
                 "\n      ".join(problems) or "no files under src/Core")


def committable_files(root: Path) -> list[str] | None:
    """Every file git tracks or would add (untracked and not ignored), or None outside a git checkout."""
    try:
        listing = subprocess.run(["git", "-C", str(root), "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                                 capture_output=True, check=True).stdout
    except (OSError, subprocess.CalledProcessError):
        return None
    return sorted(name for name in listing.decode("utf-8", "replace").split("\0") if name)


def check_no_binaries(root: Path, report: Reporter) -> None:
    """The game's assemblies are proprietary and the loader's are someone else's: the build reads them from where
    they are installed, and none is ever copied into the repository. Nothing else compiled belongs in it either."""
    names = committable_files(root)
    if names is None:
        report.check(True, "no compiled binary in the repository: not a git checkout, nothing to list")
        return
    found = []
    for name in names:
        path = root / name
        if name.lower().endswith(BINARY_SUFFIXES):
            found.append(name)
        elif path.is_file():
            with path.open("rb") as stream:
                if stream.read(2) == b"MZ":
                    found.append(f"{name} (a PE image under another name)")
    report.check(not found, f"no compiled binary among the {len(names)} files git tracks or would add "
                 f"({', '.join(BINARY_SUFFIXES)}, or a PE image): the game's DLLs are never copied in",
                 "\n      ".join(found))


def validate_source(root: Path, report: Reporter) -> None:
    manifest = check_manifest_and_project(root, report)
    check_asset_xml(root, manifest, "source", report)
    check_core_purity(root, report)
    check_no_binaries(root, report)


def is_managed_pe(data: bytes) -> bool:
    """True for a PE image with a CLI (COR20) header."""
    try:
        if data[:2] != b"MZ":
            return False
        pe = struct.unpack_from("<I", data, 0x3C)[0]
        if data[pe:pe + 4] != b"PE\0\0":
            return False
        optional = pe + 24
        magic = struct.unpack_from("<H", data, optional)[0]
        directories = optional + (96 if magic == 0x10B else 112)
        count = struct.unpack_from("<I", data, directories - 4)[0]
        if count <= 14:
            return False
        rva, size = struct.unpack_from("<II", data, directories + 14 * 8)
        return rva != 0 and size != 0
    except struct.error:
        return False


def source_assets(root: Path) -> dict[str, Path]:
    assets = root / "Assets"
    return {path.relative_to(root).as_posix(): path for path in sorted(assets.rglob("*"))
            if path.is_file() and path.suffix.lower() in STAGED_ASSET_EXTENSIONS} if assets.is_dir() else {}


def validate_stage(root: Path, stage: Path, report: Reporter) -> None:
    if not stage.is_dir():
        report.fail(f"stage directory {stage} exists",
                    "build first: dotnet build FallingStar.slnx -c Release (Release builds stage the mod folder)")
        return
    report.check(stage.name == MOD_ID, f"stage folder is named {MOD_ID!r} (the folder name is the mod id)",
                 f"found {stage.name!r}")
    entries = sorted(stage.rglob("*"))
    links = [path.relative_to(stage).as_posix() for path in entries if path.is_symlink()]
    report.check(not links, "stage contains no symlinks", ", ".join(links))

    root_files = {path.name for path in stage.iterdir() if path.is_file()}
    root_dirs = {path.name for path in stage.iterdir() if path.is_dir()}
    problems = []
    if root_files != ROOT_STAGE_FILES:
        missing, extra = sorted(ROOT_STAGE_FILES - root_files), sorted(root_files - ROOT_STAGE_FILES)
        problems.append(f"missing {missing}, not on the allowlist {extra}")
    if root_dirs != {"Assets"}:
        problems.append(f"top-level directories {sorted(root_dirs)}, expected ['Assets']")
    report.check(not problems, "stage top level is exactly " + ", ".join(sorted(ROOT_STAGE_FILES)) + " and Assets/",
                 "\n      ".join(problems))

    files = [path for path in entries if path.is_file()]
    dlls = sorted(path.relative_to(stage).as_posix() for path in files if path.suffix.lower() == ".dll")
    report.check(dlls == [f"{ENTRY_ASSEMBLY}.dll"], f"exactly one DLL in the stage: {ENTRY_ASSEMBLY}.dll",
                 f"found {dlls}; the host supplies KSA, Brutal, StarMap.API and 0Harmony")
    forbidden = []
    for path in files:
        relative = path.relative_to(stage).as_posix()
        binary = path.suffix.lower() in BINARY_SUFFIXES and relative != f"{ENTRY_ASSEMBLY}.dll"
        if binary or ("/" not in relative and FORBIDDEN_IN_STAGE.search(path.name)):
            forbidden.append(relative)
    report.check(not forbidden, "no pdb, XML doc, native library, game or loader DLL in the stage", ", ".join(forbidden))

    dll = stage / f"{ENTRY_ASSEMBLY}.dll"
    if dll.is_file():
        data = dll.read_bytes()
        report.check(is_managed_pe(data), f"{dll.name} is a managed PE image ({len(data)} bytes)",
                     "not a .NET assembly")
        built = root / BUILD_OUTPUT / dll.name
        if built.is_file():
            report.check(built.read_bytes() == data, f"{dll.name} is the current build output ({BUILD_OUTPUT})",
                         "the stage is stale; rebuild in Release")

    deps = stage / f"{ENTRY_ASSEMBLY}.deps.json"
    if deps.is_file():
        try:
            document = json.loads(deps.read_text(encoding="utf-8"))
            libraries = document.get("libraries", {})
            others = sorted(name for name in libraries if not name.startswith(f"{ENTRY_ASSEMBLY}/"))
            runtime = [f"{target}: {name} {sorted(info.get('runtime', {}))}"
                       for target, items in document.get("targets", {}).items()
                       for name, info in items.items()
                       if not name.startswith(f"{ENTRY_ASSEMBLY}/") and info.get("runtime")]
            report.check(not others and not runtime, f"{deps.name} lists only {ENTRY_ASSEMBLY} (no package runtime "
                         "assemblies for StarMap's resolver to look for)", f"libraries {others}; runtime {runtime}")
        except (OSError, UnicodeDecodeError, ValueError, AttributeError) as exc:
            report.fail(f"{deps.name} is valid JSON", str(exc))

    for name in ("mod.toml", "LICENSE"):
        staged, source = stage / name, root / name
        if staged.is_file():
            report.check(source.is_file() and staged.read_bytes() == source.read_bytes(),
                         f"staged {name} is byte-identical to the source", "rebuild in Release")

    expected = source_assets(root)
    actual = {path.relative_to(stage).as_posix(): path for path in files
              if path.relative_to(stage).as_posix().startswith("Assets/")}
    missing, extra = sorted(set(expected) - set(actual)), sorted(set(actual) - set(expected))
    different = sorted(name for name in set(expected) & set(actual) if expected[name].read_bytes() != actual[name].read_bytes())
    report.check(bool(expected) and not (missing or extra or different),
                 f"stage Assets/ mirrors the {len(expected)} source assets ("
                 + ", ".join(sorted({Path(name).suffix for name in expected})) + ") byte for byte",
                 "\n      ".join(filter(None, [f"missing {missing}" if missing else "", f"extra {extra}" if extra else "",
                                              f"different {different}" if different else ""])) or "no source assets")
    try:
        manifest = read_manifest(stage)
    except ValidationError as exc:
        report.fail("staged mod.toml parses", str(exc))
        return
    check_asset_xml(stage, manifest, "stage", report)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--source", action="store_true", help="check the repository (default when --stage is absent)")
    parser.add_argument("--stage", nargs="?", const="", default=None, metavar="DIR",
                        help=f"check the staged mod folder (default {STAGE_DIR})")
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help="mod repository root (default: this checkout)")
    args = parser.parse_args(argv)
    root = args.root.resolve()
    if not (root / PROJECT).is_file():
        print(f"FAIL: {root} is not the falling-star repository (no {PROJECT})")
        return 1
    report = Reporter("validate")
    if args.source or args.stage is None:
        print(f"Source checks for {root}")
        validate_source(root, report)
    if args.stage is not None:
        stage = (Path(args.stage) if args.stage else root / STAGE_DIR).resolve()
        print(f"Stage checks for {stage}")
        validate_stage(root, stage, report)
    return report.summary()


if __name__ == "__main__":
    sys.exit(main())
