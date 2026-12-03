#!/usr/bin/env python3
"""Run the game's aero mesher without the game and take its output through the mod's mesh path.

Compiles tools/AeroHost/Program.cs together with the mod's game-free core and its aero mesh extraction
(src/Runtime/AeroMeshExtractor.cs) against the game DLLs, then runs it: vehicle shape sets go through
KSA.Aero's real mesher, the result goes through the code the mod runs in flight, the outcome is checked and
each mesh is exported to artifacts/aero/ in the format of the game's `dumpaero` command, where
tools/PreviewData and tools/PreviewScenarios pick it up for rendering.

    python3 tools/aero_host.py                  # the built-in stand-in vehicles
    python3 tools/aero_host.py --dumps DIR      # plus every *.shapes.json the game's dumpaero wrote into DIR

The game DLL directory comes from $KSA_DLL_DIR, else the sibling ../ksa-game-assemblies/current/dll.
No game process, window or GPU is involved. Nothing here proves in-game behaviour.
"""
import argparse
import os
import platform
import struct
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WORK = ROOT / "artifacts" / "checks" / "AeroHost"
SOURCES = ["tools/AeroHost/**/*.cs", "src/Core/**/*.cs", "src/Runtime/AeroMeshExtractor.cs", "tests/shared/**/*.cs"]
IMAGE_FILE_MACHINE_I386 = 0x014C
IMAGE_FILE_32BIT_MACHINE = 0x0100
COMIMAGE_FLAGS_ILONLY = 0x1


def cli_header(data):
    """(COFF header offset, file offset of the CLI header) of a managed PE image, else None."""
    if data[:2] != b"MZ":
        return None
    coff = struct.unpack_from("<I", data, 0x3C)[0] + 4
    if data[coff - 4:coff] != b"PE\0\0":
        return None
    sections, optional_size = struct.unpack_from("<H", data, coff + 2)[0], struct.unpack_from("<H", data, coff + 16)[0]
    optional = coff + 20
    pe32_plus = struct.unpack_from("<H", data, optional)[0] == 0x20B
    rva = struct.unpack_from("<I", data, optional + (112 if pe32_plus else 96) + 14 * 8)[0]
    if rva == 0:
        return None
    for index in range(sections):
        size, address, raw_size, raw = struct.unpack_from("<IIII", data, optional + optional_size + index * 40 + 8)
        if address <= rva < address + max(size, raw_size):
            return coff, raw + rva - address
    return None


def loadable(dll):
    """The path to reference for a game DLL, or None for a native library.

    KSA.dll is IL-only but marked x64. On another architecture the runtime refuses to load it, so a copy with
    architecture-neutral header flags goes under artifacts/ (ignored, never shipped). Its metadata and IL are
    byte-identical to the game's; the game's own file is not touched.
    """
    data = bytearray(dll.read_bytes())
    header = cli_header(data)
    if header is None:
        return None
    coff, cli = header
    machine = struct.unpack_from("<H", data, coff)[0]
    if machine == IMAGE_FILE_MACHINE_I386 or platform.machine().lower() in ("x86_64", "amd64"):
        return dll
    if struct.unpack_from("<I", data, cli + 16)[0] != COMIMAGE_FLAGS_ILONLY:
        sys.exit(f"{dll.name} is architecture-specific and not plain IL: this check needs an x64 machine.")
    struct.pack_into("<H", data, coff, IMAGE_FILE_MACHINE_I386)
    struct.pack_into("<H", data, coff + 18, struct.unpack_from("<H", data, coff + 18)[0] | IMAGE_FILE_32BIT_MACHINE)
    copy = WORK / "host-il" / dll.name
    copy.parent.mkdir(parents=True, exist_ok=True)
    if not copy.exists() or copy.read_bytes() != bytes(data):
        copy.write_bytes(data)
    return copy


def write_project(host):
    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    properties = ET.SubElement(project, "PropertyGroup")
    for key, value in {
        "OutputType": "Exe",
        "AssemblyName": "FallingStar.AeroHost",
        "RootNamespace": "FallingStar.AeroHost",
        "EnableDefaultCompileItems": "false",
        "IsPackable": "false",
        "ResolveAssemblyWarnOrErrorOnTargetArchitectureMismatch": "None",
    }.items():
        ET.SubElement(properties, key).text = value
    items = ET.SubElement(project, "ItemGroup")
    for pattern in SOURCES:
        ET.SubElement(items, "Compile", Include=str(ROOT / pattern))
    for dll in sorted(host.glob("*.dll")):
        if dll.stem.startswith(("System.", "Microsoft.")) or dll.stem in ("mscorlib", "netstandard"):
            continue
        path = loadable(dll)
        if path is None:
            continue
        reference = ET.SubElement(items, "Reference", Include=dll.stem)
        ET.SubElement(reference, "HintPath").text = str(path)
        ET.SubElement(reference, "Private").text = "true"
    WORK.mkdir(parents=True, exist_ok=True)
    path = WORK / "AeroHost.csproj"
    text = ET.tostring(project, encoding="unicode")
    if not path.exists() or path.read_text() != text:
        path.write_text(text)
    return path


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", type=Path, default=ROOT / "artifacts" / "aero", help="directory for the exported meshes")
    parser.add_argument("--dumps", type=Path, help="directory of *.shapes.json files written by the game's dumpaero command")
    args = parser.parse_args()

    host = Path(os.environ.get("KSA_DLL_DIR") or ROOT.parent / "ksa-game-assemblies" / "current" / "dll").resolve()
    if not (host / "KSA.dll").is_file():
        sys.exit(f"No KSA.dll in {host}: set KSA_DLL_DIR to the game's DLL directory.")
    project = write_project(host)
    command = ["dotnet", "run", "--project", str(project), "-c", "Release", "--", str(args.out.resolve())]
    if args.dumps:
        command.append(str(args.dumps.resolve()))
    return subprocess.run(command, cwd=ROOT).returncode


if __name__ == "__main__":
    sys.exit(main())
