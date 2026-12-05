#!/usr/bin/env python3
"""Compile, validate and reflect the sky-fawkes shaders, and compare their ABI with the C# side.

KSA compiles mod shaders at boot with shaderc (RenderCore/ShaderModuleUtils.cs): target environment Vulkan 1.4,
SPIR-V 1.6, `RAY_QUERIES_SUPPORTED` defined when the device supports ray queries, stage taken from the file
extension. Includes go through ShaderC.Callbacks.Resolve (Brutal.ShaderCApi/ShaderC.cs), which opens
Path.Combine(directory of the including file, include name) and nothing else: there is no search path. glslc
without -I resolves quoted includes the same way, so no -I is passed here. ShaderReference then records each
resolved include by the part of its full path that starts at "Content" (ShaderReloader.GetModPath), which is
why shared GLSL lives under Assets/Shaders/Content/SkyFawkes/.

Checks (one PASS/FAIL line each): the shader manifest, the include rule, glslc + spirv-val for both macro
variants, the push-constant block of every stage against src/Core/Gpu/PlasmaPush.cs, the sheath, spark and streamer
vertex inputs against src/Core/Geometry/PlasmaVertex.cs, the stage interfaces, and the constants shared between
PlasmaCore.glsl / PlasmaSparks.glsl / PlasmaStreamers.glsl and C#. SPIR-V and reflection JSON go to artifacts/spv/.

Usage: python3 tools/check_shaders.py [--root <repo root>]
Needs glslc, spirv-val and spirv-cross from the Vulkan SDK ($VULKAN_SDK/bin, PATH or ~/VulkanSDK/*/<os>/bin).
"""

from __future__ import annotations

import argparse
import ast
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path, PurePosixPath

DEFAULT_ROOT = Path(__file__).resolve().parents[1]
SHADER_MANIFEST = "Assets/sky-fawkes.xml"
SHADER_DIR = "Assets/Shaders"
INCLUDE_DIR = "Assets/Shaders/Content/SkyFawkes"
INCLUDE_PREFIX = "Content/SkyFawkes/"
CORE_GLSL = "Assets/Shaders/Content/SkyFawkes/PlasmaCore.glsl"
SPARKS_GLSL = "Assets/Shaders/Content/SkyFawkes/PlasmaSparks.glsl"
STREAMERS_GLSL = "Assets/Shaders/Content/SkyFawkes/PlasmaStreamers.glsl"
PUSH_CS = "src/Core/Gpu/PlasmaPush.cs"
VERTEX_CS = "src/Core/Geometry/PlasmaVertex.cs"
PUSH_BUILDER_CS = "src/Core/Gpu/PlasmaPushBuilder.cs"
FLOW_FRAME_CS = "src/Core/Geometry/FlowFrame.cs"
STREAMER_ROOTS_CS = "src/Core/Geometry/StreamerRoots.cs"

SHEATH_VERT = "Plasma.vert"
WAKE_VERT = "PlasmaWake.vert"
PLASMA_FRAG = "Plasma.frag"
SPARK_VERT = "PlasmaSparks.vert"
SPARK_FRAG = "PlasmaSparks.frag"
STREAMER_VERT = "PlasmaStreamers.vert"
STREAMER_FRAG = "PlasmaStreamers.frag"
# The draws with their own pair of stages, bound to the sheath's vertex stream at instance rate.
INSTANCED_PAIRS = ((SPARK_VERT, SPARK_FRAG), (STREAMER_VERT, STREAMER_FRAG))
REQUIRED_STAGES = (SHEATH_VERT, WAKE_VERT, PLASMA_FRAG, SPARK_VERT, SPARK_FRAG, STREAMER_VERT, STREAMER_FRAG)

VARIANTS = (("default", []), ("RAY_QUERIES_SUPPORTED", ["-DRAY_QUERIES_SUPPORTED"]))
PUSH_SIZE = 128
EXPECTED_PUSH = (("mat4", 0), ("vec4", 64), ("vec4", 80), ("vec4", 96), ("uvec4", 112))
EXPECTED_SHEATH_INPUTS = ((0, "vec3"), (1, "vec3"), (2, "vec4"), (3, "vec4"))
VERTEX_SIZE = 32
INCLUDE_EXTENSION = re.compile(r"^[ \t]*#[ \t]*extension[ \t]+GL_GOOGLE_include_directive[ \t]*:[ \t]*require[ \t]*$",
                               re.MULTILINE)
INCLUDE_DIRECTIVE = re.compile(r"^[ \t]*#[ \t]*include\b[ \t]*(.*?)[ \t]*$", re.MULTILINE)
STRING_START = re.compile(r'([@$]{0,4})"')
DESCRIPTOR_KEYS = ("ubos", "ssbos", "textures", "separate_images", "separate_samplers", "images",
                   "acceleration_structures", "subpass_inputs")

# GLSL type -> (scalar kind, component count, columns). Matrices are column-major: columns * matrix_stride bytes.
GLSL_TYPES = {
    "float": ("f", 1, 0), "vec2": ("f", 2, 0), "vec3": ("f", 3, 0), "vec4": ("f", 4, 0),
    "int": ("i", 1, 0), "ivec2": ("i", 2, 0), "ivec3": ("i", 3, 0), "ivec4": ("i", 4, 0),
    "uint": ("u", 1, 0), "uvec2": ("u", 2, 0), "uvec3": ("u", 3, 0), "uvec4": ("u", 4, 0),
    "mat2": ("f", 4, 2), "mat3": ("f", 9, 3), "mat4": ("f", 16, 4),
}

# C# field type -> (size, natural alignment, scalar kind, components).
CS_TYPES = {
    "Matrix4x4": (64, 4, "f", 16), "Vector4": (16, 4, "f", 4), "Vector3": (12, 4, "f", 3),
    "Vector2": (8, 4, "f", 2), "float": (4, 4, "f", 1), "Single": (4, 4, "f", 1),
    "uint": (4, 4, "u", 1), "UInt32": (4, 4, "u", 1), "int": (4, 4, "i", 1), "Int32": (4, 4, "i", 1),
    "byte": (1, 1, "b", 1), "Byte": (1, 1, "b", 1),
}
FLOAT_VECTORS = {1: "float", 2: "vec2", 3: "vec3", 4: "vec4"}


class CheckError(Exception):
    """A check could not be evaluated; the message says why."""


class Reporter:
    def __init__(self, name: str):
        self.name = name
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

    def fail(self, description: str, detail: str = "") -> bool:
        return self.check(False, description, detail)

    def summary(self) -> int:
        print(f"{self.name}: {self.passed} passed, {self.failed} failed")
        return 1 if self.failed else 0


# ---------------------------------------------------------------------------------------------------------------
# Source scanning helpers (also used by validate.py)
# ---------------------------------------------------------------------------------------------------------------

def strip_c_comments(text: str) -> str:
    """Remove // and /* */ comments from GLSL, keeping newlines and quoted strings (include names)."""
    out: list[str] = []
    i, n = 0, len(text)
    while i < n:
        c = text[i]
        if c == "/" and i + 1 < n and text[i + 1] == "/":
            while i < n and text[i] != "\n":
                i += 1
        elif c == "/" and i + 1 < n and text[i + 1] == "*":
            end = text.find("*/", i + 2)
            end = n if end < 0 else end + 2
            out.append("\n" * text.count("\n", i, end) or " ")
            i = end
        elif c == '"':
            end = text.find('"', i + 1)
            newline = text.find("\n", i + 1)
            if end < 0 or (0 <= newline < end):
                end = newline - 1 if newline >= 0 else n - 1
            out.append(text[i:end + 1])
            i = end + 1
        else:
            out.append(c)
            i += 1
    return "".join(out)


def strip_csharp(text: str) -> str:
    """Remove comments and the contents of string and char literals from C# source, keeping newlines.

    String literals become "" so the remaining text is only code. Handles regular, verbatim (@"..."),
    interpolated ($"...", treated as opaque) and raw (three or more quotes) strings and char literals.
    """
    out: list[str] = []
    i, n = 0, len(text)
    while i < n:
        c = text[i]
        nxt = text[i + 1] if i + 1 < n else ""
        if c == "/" and nxt == "/":
            while i < n and text[i] != "\n":
                i += 1
            continue
        if c == "/" and nxt == "*":
            end = text.find("*/", i + 2)
            end = n if end < 0 else end + 2
            out.append("\n" * text.count("\n", i, end) or " ")
            i = end
            continue
        literal = STRING_START.match(text, i) if c in '@$"' else None
        if literal and c != '"' and i > 0 and (text[i - 1].isalnum() or text[i - 1] == "_"):
            literal = None  # '@' or '$' after an identifier character cannot start a literal
        if literal:
            verbatim = "@" in literal.group(1)
            j = literal.end() - 1  # first quote
            quotes = 0
            while j + quotes < n and text[j + quotes] == '"':
                quotes += 1
            if quotes >= 3:  # raw string literal: closes with the same number of quotes
                end = text.find('"' * quotes, j + quotes)
                end = n if end < 0 else end + quotes
            elif quotes == 2 and not verbatim:  # empty string ""
                end = j + 2
            else:
                k = j + 1
                while k < n:
                    if verbatim and text[k] == '"':
                        if k + 1 < n and text[k + 1] == '"':
                            k += 2
                            continue
                        break
                    if not verbatim and text[k] == "\\":
                        k += 2
                        continue
                    if not verbatim and text[k] in '"\n':
                        break
                    k += 1
                end = k + 1
            out.append('""' + "\n" * text.count("\n", i, end))
            i = end
            continue
        if c == "'":
            k = i + 1
            while k < n and text[k] not in "'\n":
                k += 2 if text[k] == "\\" else 1
            out.append("''")
            i = k + 1
            continue
        out.append(c)
        i += 1
    return "".join(out)


def evaluate_int(expression: str, constants: dict[str, int] | None = None) -> int:
    """Evaluate a C#/GLSL integer constant expression made of literals (decimal or hex, with or without a u/l
    suffix), + - * / ( ) and known names."""
    expression = re.sub(r"\b(0[xX][0-9A-Fa-f]+|\d+)[uUlL]+\b", r"\1", expression.strip())
    try:
        tree = ast.parse(expression, mode="eval")
    except SyntaxError as exc:
        raise CheckError(f"cannot evaluate integer expression {expression!r}") from exc

    def walk(node: ast.AST) -> int:
        if isinstance(node, ast.Expression):
            return walk(node.body)
        if isinstance(node, ast.Constant) and isinstance(node.value, int) and not isinstance(node.value, bool):
            return node.value
        if isinstance(node, ast.Name) and constants is not None and node.id in constants:
            return constants[node.id]
        if isinstance(node, ast.UnaryOp) and isinstance(node.op, (ast.USub, ast.UAdd)):
            value = walk(node.operand)
            return -value if isinstance(node.op, ast.USub) else value
        if isinstance(node, ast.BinOp) and isinstance(node.op, (ast.Add, ast.Sub, ast.Mult, ast.Div, ast.FloorDiv)):
            left, right = walk(node.left), walk(node.right)
            if isinstance(node.op, ast.Add):
                return left + right
            if isinstance(node.op, ast.Sub):
                return left - right
            if isinstance(node.op, ast.Mult):
                return left * right
            if right == 0:
                raise CheckError(f"division by zero in {expression!r}")
            return int(left / right)  # C# and GLSL integer division truncates toward zero
        raise CheckError(f"unsupported integer expression {expression!r}")

    return walk(tree)


def float32(value: float) -> float:
    return struct.unpack("<f", struct.pack("<f", value))[0]


def parse_float_list(raw: str, context: str) -> tuple[float, ...]:
    values = []
    for item in raw.split(","):
        item = item.strip()
        match = re.fullmatch(r"([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)[fFdDmM]?", item)
        if not match:
            raise CheckError(f"{context}: cannot read float literal {item!r}")
        values.append(float32(float(match.group(1))))
    return tuple(values)


# ---------------------------------------------------------------------------------------------------------------
# C# struct layout
# ---------------------------------------------------------------------------------------------------------------

class CsField:
    def __init__(self, name: str, type_name: str, offset: int):
        self.name = name
        self.type_name = type_name
        self.size, self.align, self.kind, self.components = CS_TYPES[type_name]
        self.offset = offset

    @property
    def end(self) -> int:
        return self.offset + self.size

    def __repr__(self) -> str:
        return f"{self.name}({self.type_name})@{self.offset}"


class CsStruct:
    def __init__(self, name: str, fields: list[CsField], constants: dict[str, int], layout: str,
                 pack: int, declared_size: int | None, size: int, constant_order: list[str]):
        self.name = name
        self.fields = fields
        self.constants = constants
        self.layout = layout
        self.pack = pack
        self.declared_size = declared_size
        self.size = size
        self.constant_order = constant_order


def _matching_brace(text: str, start: int) -> int:
    depth = 0
    for index in range(start, len(text)):
        if text[index] == "{":
            depth += 1
        elif text[index] == "}":
            depth -= 1
            if depth == 0:
                return index
    raise CheckError("unbalanced braces")


def _members(body: str) -> list[str]:
    """Split a type body into top-level members (ending with ';' or with a closing block)."""
    members, current, depth = [], [], 0
    for char in body:
        current.append(char)
        if char == "{":
            depth += 1
        elif char == "}":
            depth -= 1
            if depth == 0:
                members.append("".join(current).strip())
                current = []
        elif char == ";" and depth == 0:
            members.append("".join(current).strip())
            current = []
    tail = "".join(current).strip()
    if tail:
        members.append(tail)
    return [member for member in members if member]


def parse_cs_struct(path: Path, name: str) -> CsStruct:
    if not path.is_file():
        raise CheckError(f"{path} not found")
    text = strip_csharp(path.read_text(encoding="utf-8"))
    match = re.search(r"\bstruct\s+" + re.escape(name) + r"\b", text)
    if not match:
        raise CheckError(f"{path.name}: no struct {name}")
    boundary = max(text.rfind(c, 0, match.start()) for c in ";{}")
    preamble = text[boundary + 1:match.start()]
    open_brace = text.find("{", match.end())
    if open_brace < 0:
        raise CheckError(f"{path.name}: struct {name} has no body")
    body = text[open_brace + 1:_matching_brace(text, open_brace)]

    constants: dict[str, int] = {}
    constant_order: list[str] = []
    declarations: list[tuple[str, str]] = []
    for member in _members(body):
        member = re.sub(r"^\s*(\[[^\]]*\]\s*)+", "", member).strip().rstrip(";").strip()
        if re.search(r"\{\s*(get|set|init)\b", member):
            raise CheckError(f"{path.name}: {name} has an auto-property ({member.split('{')[0].strip()}); "
                             "properties add hidden fields, use plain fields")
        constant = re.match(r"^(?:(?:public|internal|private|protected|new)\s+)*const\s+(?:int|uint)\s+(\w+)\s*=\s*(.+)$",
                            member, re.DOTALL)
        if constant:
            constants[constant.group(1)] = evaluate_int(constant.group(2), constants)
            constant_order.append(constant.group(1))
            continue
        if re.search(r"\bstatic\b|\bconst\b|\(|=>|\{", member):
            continue  # static members, methods, constructors, expression-bodied members
        field = re.match(r"^((?:(?:public|internal|private|protected|readonly|volatile|new)\s+)*)"
                         r"([A-Za-z_][\w.]*)\s+([A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)*)\s*(=.*)?$", member, re.DOTALL)
        if not field:
            raise CheckError(f"{path.name}: cannot read member of {name}: {member!r}")
        if "fixed" in field.group(1):
            raise CheckError(f"{path.name}: fixed buffers are not supported in {name}")
        type_name = field.group(2).split(".")[-1]
        for field_name in re.split(r"\s*,\s*", field.group(3).strip()):
            declarations.append((field_name, type_name))

    layout_match = re.search(r"StructLayout\s*\(([^)]*)\)", preamble)
    layout_args = layout_match.group(1) if layout_match else ""
    if "LayoutKind.Explicit" in layout_args:
        raise CheckError(f"{path.name}: {name} uses LayoutKind.Explicit; this checker expects Sequential")
    layout = "Sequential" if (not layout_match or "LayoutKind.Sequential" in layout_args) else layout_args
    pack_match = re.search(r"\bPack\s*=\s*([^,)]+)", layout_args)
    pack = evaluate_int(pack_match.group(1), constants) if pack_match else 0
    size_match = re.search(r"\bSize\s*=\s*([^,)]+)", layout_args)
    declared_size = evaluate_int(size_match.group(1), constants) if size_match else None

    fields: list[CsField] = []
    offset, max_align = 0, 1
    for field_name, type_name in declarations:
        if type_name not in CS_TYPES:
            raise CheckError(f"{path.name}: {name}.{field_name} has type {type_name}, which this checker does not "
                             f"know (known: {', '.join(sorted(CS_TYPES))})")
        align = CS_TYPES[type_name][1]
        if pack:
            align = min(align, pack)
        offset = (offset + align - 1) // align * align
        fields.append(CsField(field_name, type_name, offset))
        offset += CS_TYPES[type_name][0]
        max_align = max(max_align, align)
    size = (offset + max_align - 1) // max_align * max_align
    if declared_size is not None:
        size = max(size, declared_size)
    return CsStruct(name, fields, constants, layout, pack, declared_size, size, constant_order)


def cs_const(path: Path, class_name: str, constant: str) -> int:
    if not path.is_file():
        raise CheckError(f"{path} not found")
    text = strip_csharp(path.read_text(encoding="utf-8"))
    match = re.search(r"\b(?:class|struct)\s+" + re.escape(class_name) + r"\b", text)
    if not match:
        raise CheckError(f"{path.name}: no type {class_name}")
    open_brace = text.find("{", match.end())
    body = text[open_brace + 1:_matching_brace(text, open_brace)]
    constants: dict[str, int] = {}
    for name, expression in re.findall(r"\bconst\s+(?:int|uint)\s+(\w+)\s*=\s*([^;]+);", body):
        constants[name] = evaluate_int(expression, constants)
    if constant not in constants:
        raise CheckError(f"{path.name}: {class_name}.{constant} is not an integer constant")
    return constants[constant]


def cs_vector3(path: Path, class_name: str, member: str) -> tuple[float, ...]:
    if not path.is_file():
        raise CheckError(f"{path} not found")
    text = strip_csharp(path.read_text(encoding="utf-8"))
    match = re.search(r"\b" + re.escape(member) + r"\s*(?:=>|=)\s*new\s*(?:(?:System\.Numerics\.)?Vector3)?\s*\(([^()]*)\)",
                      text)
    if not match:
        raise CheckError(f"{path.name}: cannot find {class_name}.{member} as 'new Vector3(x, y, z)'")
    values = parse_float_list(match.group(1), f"{class_name}.{member}")
    if len(values) != 3:
        raise CheckError(f"{class_name}.{member} has {len(values)} components")
    return values


# ---------------------------------------------------------------------------------------------------------------
# GLSL helpers
# ---------------------------------------------------------------------------------------------------------------

def glsl_constants(path: Path) -> tuple[dict[str, int], dict[str, tuple[float, ...]], dict[str, str]]:
    if not path.is_file():
        raise CheckError(f"{path} not found")
    text = strip_c_comments(path.read_text(encoding="utf-8"))
    ints: dict[str, int] = {}
    expressions: dict[str, str] = {}
    for name, expression in re.findall(r"\bconst\s+(?:int|uint)\s+(\w+)\s*=\s*([^;]+);", text):
        expressions[name] = expression.strip()
        ints[name] = evaluate_int(expression, ints)
    vectors: dict[str, tuple[float, ...]] = {}
    for name, raw in re.findall(r"\bconst\s+vec[234]\s+(\w+)\s*=\s*vec[234]\s*\(([^()]*)\)\s*;", text):
        vectors[name] = parse_float_list(raw, name)
    return ints, vectors, expressions


def glsl_member_size(member: dict) -> int:
    kind = GLSL_TYPES.get(member.get("type", ""))
    if kind is None:
        raise CheckError(f"unsupported push-constant member type {member.get('type')!r}")
    _, components, columns = kind
    size = columns * int(member.get("matrix_stride", 16)) if columns else components * 4
    for count in member.get("array", []):
        size = int(member.get("array_stride", size)) * int(count)
    return size


def describe_members(members: list[dict]) -> str:
    parts = []
    for member in members:
        text = f"{member.get('type')}@{member.get('offset')}"
        if member.get("array"):
            text += f"[{','.join(str(a) for a in member['array'])}]"
        if member.get("row_major"):
            text += " row_major"
        parts.append(text)
    return " ".join(parts)


# ---------------------------------------------------------------------------------------------------------------
# Tools
# ---------------------------------------------------------------------------------------------------------------

def find_tool(name: str) -> Path | None:
    executable = name + (".exe" if os.name == "nt" else "")
    candidates: list[Path] = []
    sdk = os.environ.get("VULKAN_SDK")
    if sdk:
        candidates += [Path(sdk) / folder / executable for folder in ("bin", "Bin")]
    located = shutil.which(executable)
    if located:
        candidates.append(Path(located))
    home_sdk = Path.home() / "VulkanSDK"
    if home_sdk.is_dir():
        for pattern in (f"*/macOS/bin/{executable}", f"*/x86_64/bin/{executable}", f"*/Bin/{executable}",
                        f"*/bin/{executable}"):
            candidates += sorted(home_sdk.glob(pattern), reverse=True)
    return next((path for path in candidates if path.is_file() and os.access(path, os.X_OK)), None)


def run(command: list[str], cwd: Path) -> tuple[int, str]:
    try:
        result = subprocess.run(command, cwd=str(cwd), stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                text=True, timeout=120, check=False)
    except (OSError, subprocess.TimeoutExpired) as exc:
        return 1, str(exc)
    return result.returncode, result.stdout.strip()


def indent(text: str) -> str:
    return "\n      ".join(text.splitlines()[:40])


# ---------------------------------------------------------------------------------------------------------------
# Checks
# ---------------------------------------------------------------------------------------------------------------

def check_manifest(root: Path, report: Reporter) -> list[Path]:
    manifest = root / SHADER_MANIFEST
    try:
        tree = ET.parse(manifest)
    except (OSError, ET.ParseError) as exc:
        report.fail(f"{SHADER_MANIFEST} parses", str(exc))
        return []
    shaders = [element for element in tree.iter() if element.tag == "Shader"]
    report.check(bool(shaders), f"{SHADER_MANIFEST} declares shaders", "no <Shader> elements")
    ids = [element.get("Id") for element in shaders]
    report.check(all(ids) and len(set(ids)) == len(ids), f"{SHADER_MANIFEST}: shader Ids are present and unique",
                 f"Ids: {ids}")
    paths: list[Path] = []
    for element in shaders:
        raw = element.get("Path") or ""
        posix = PurePosixPath(raw)
        target = (root / raw).resolve() if raw else root
        description = f"<Shader Id={element.get('Id')!r} Path={raw!r}>"
        if not raw or "\\" in raw or posix.is_absolute() or ".." in posix.parts:
            report.fail(f"{description}: path is relative and uses forward slashes", "fix the Path attribute")
            continue
        if not target.is_relative_to(root.resolve()) or not target.is_file():
            report.fail(f"{description}: file exists", f"missing {raw}")
            continue
        if posix.suffix not in (".vert", ".frag"):
            report.fail(f"{description}: extension is .vert or .frag",
                        "KSA picks the stage from the extension (ShaderModuleUtils.ShaderStageFromFileExtension)")
            continue
        report.check(True, f"{description}: exists, stage {posix.suffix[1:]}")
        paths.append(root / raw)
    names = {path.name for path in paths}
    for required in REQUIRED_STAGES:
        if required not in names:
            report.fail(f"{SHADER_MANIFEST} declares {SHADER_DIR}/{required}",
                        f"the renderer needs all {len(REQUIRED_STAGES)} stages")
    return paths


def check_includes(root: Path, entries: list[Path], report: Reporter) -> None:
    include_root = (root / INCLUDE_DIR).resolve()
    library = sorted((root / INCLUDE_DIR).glob("*.glsl")) if include_root.is_dir() else []
    report.check(bool(library), f"shared GLSL lives in {INCLUDE_DIR}/", "no .glsl files found there")
    for path in entries + library:
        relative = path.relative_to(root).as_posix()
        try:
            text = strip_c_comments(path.read_text(encoding="utf-8"))
        except (OSError, UnicodeDecodeError) as exc:
            report.fail(f"{relative}: readable", str(exc))
            continue
        problems = []
        includes = INCLUDE_DIRECTIVE.findall(text)
        for argument in includes:
            quoted = re.fullmatch(r'"([^"]+)"', argument)
            if not quoted:
                problems.append(f"#include {argument}: use a quoted name (KSA resolves every include relative "
                                "to the including file; <...> has no search path)")
                continue
            name = quoted.group(1)
            parts = PurePosixPath(name).parts
            if "\\" in name or PurePosixPath(name).is_absolute() or re.match(r"^[A-Za-z]:", name) \
                    or any(part in (".", "..") for part in parts):
                problems.append(f'#include "{name}": must be a plain relative path with forward slashes')
                continue
            target = (path.parent / name).resolve()
            if path.parent.resolve() == (root / SHADER_DIR).resolve() and not (
                    name.startswith(INCLUDE_PREFIX) and len(parts) == 3):
                problems.append(f'#include "{name}": entry shaders must include "{INCLUDE_PREFIX}<file>"')
                continue
            if target.parent != include_root:
                problems.append(f'#include "{name}": resolves (relative to {relative}, as KSA does) to '
                                f"{target}, outside {INCLUDE_DIR}/")
                continue
            if not target.is_file():
                problems.append(f'#include "{name}": {target.relative_to(root.resolve()).as_posix()} does not exist')
        if includes:
            extension = INCLUDE_EXTENSION.search(text)
            first_include = INCLUDE_DIRECTIVE.search(text)
            if not extension:
                problems.append("has #include but no '#extension GL_GOOGLE_include_directive : require'")
            elif first_include and extension.start() > first_include.start():
                problems.append("'#extension GL_GOOGLE_include_directive : require' comes after the first #include")
        summary = f"{len(includes)} include(s), resolved like KSA relative to the including file, all land in " \
            f"{INCLUDE_DIR}/" if includes else "no includes"
        report.check(not problems, f"{relative}: include rule ({summary})", "\n      ".join(problems))


def compile_all(root: Path, entries: list[Path], out: Path, tools: dict[str, Path],
                report: Reporter) -> dict[tuple[str, str], dict]:
    reflections: dict[tuple[str, str], dict] = {}
    for path in entries:
        relative = path.relative_to(root).as_posix()
        for variant, defines in VARIANTS:
            suffix = "" if variant == "default" else ".rq"
            spv = out / f"{path.name}{suffix}.spv"
            for stale in (spv, spv.with_suffix(".json")):
                if stale.exists():
                    stale.unlink()
            code, output = run([str(tools["glslc"]), "--target-env=vulkan1.4", "--target-spv=spv1.6", "-Werror",
                                *defines, "-o", str(spv), str(path.resolve())], cwd=out)
            if not report.check(code == 0 and spv.is_file(), f"{relative} [{variant}]: glslc (Vulkan 1.4, "
                                f"SPIR-V 1.6, -Werror, no include path)", indent(output)):
                continue
            code, output = run([str(tools["spirv-val"]), "--target-env", "vulkan1.4", str(spv)], cwd=out)
            if not report.check(code == 0, f"{relative} [{variant}]: spirv-val --target-env vulkan1.4",
                                indent(output)):
                continue
            code, output = run([str(tools["spirv-cross"]), str(spv), "--reflect"], cwd=out)
            try:
                if code != 0:
                    raise ValueError(output)
                reflection = json.loads(output)
            except ValueError as exc:
                report.fail(f"{relative} [{variant}]: spirv-cross --reflect", indent(str(exc)))
                continue
            spv.with_suffix(".json").write_text(json.dumps(reflection, indent=2) + "\n", encoding="utf-8")
            reflections[(path.name, variant)] = reflection
    return reflections


def push_block(reflection: dict) -> tuple[list[dict], str]:
    blocks = reflection.get("push_constants", [])
    if len(blocks) != 1:
        raise CheckError(f"expected exactly one push-constant block, found {len(blocks)}")
    type_id = blocks[0].get("type")
    block_type = reflection.get("types", {}).get(type_id)
    if not block_type:
        raise CheckError(f"push-constant block type {type_id!r} missing from reflection")
    return block_type.get("members", []), block_type.get("name", "?")


def check_push_constants(reflections: dict[tuple[str, str], dict], entries: list[Path],
                         push: CsStruct | None, report: Reporter) -> None:
    layouts: dict[str, tuple] = {}
    reference_members: list[dict] | None = None  # compared with C#; the expected layout if any stage has it
    reference_ok = False
    for path in entries:
        stage = path.name
        problems = []
        for variant, _ in VARIANTS:
            reflection = reflections.get((stage, variant))
            if reflection is None:
                problems.append(f"[{variant}] not compiled")
                continue
            try:
                members, block_name = push_block(reflection)
                size = max((int(m["offset"]) + glsl_member_size(m) for m in members), default=0)
            except (CheckError, KeyError, ValueError, TypeError) as exc:
                problems.append(f"[{variant}] {exc}")
                continue
            actual = tuple((m.get("type"), m.get("offset")) for m in members)
            shape_ok = actual == EXPECTED_PUSH and size == PUSH_SIZE and all(
                not m.get("array") and not m.get("row_major") and
                (m.get("type") != "mat4" or m.get("matrix_stride") == 16) for m in members)
            if not shape_ok:
                problems.append(f"[{variant}] block {block_name}: {describe_members(members)}, size {size}; expected "
                                + " ".join(f"{t}@{o}" for t, o in EXPECTED_PUSH)
                                + f" (column-major, matrix stride 16), size {PUSH_SIZE}")
            layouts[f"{stage} [{variant}]"] = (block_name, tuple(
                (m.get("name"), m.get("type"), m.get("offset"), m.get("matrix_stride"), tuple(m.get("array", [])),
                 bool(m.get("row_major"))) for m in members))
            if reference_members is None or (shape_ok and not reference_ok):
                reference_members, reference_ok = members, shape_ok
        report.check(not problems, f"{stage}: one push-constant block, {PUSH_SIZE} bytes, "
                     + " ".join(f"{t}@{o}" for t, o in EXPECTED_PUSH) + " (both variants)",
                     "\n      ".join(problems))
    distinct = set(layouts.values())
    report.check(len(layouts) == len(entries) * len(VARIANTS) and len(distinct) == 1,
                 "push-constant block (name, members, types, offsets) is identical in every stage and variant",
                 "\n      ".join(f"{key}: {value}" for key, value in layouts.items()))

    if push is None:
        return
    problems = []
    if push.layout != "Sequential":
        problems.append(f"StructLayout is {push.layout}, expected LayoutKind.Sequential")
    byte_size = push.constants.get("ByteSize")
    field_bytes = push.fields[-1].end if push.fields else 0
    if byte_size != PUSH_SIZE:
        problems.append(f"ByteSize = {byte_size}, expected {PUSH_SIZE}")
    if push.declared_size != byte_size:
        problems.append(f"[StructLayout(Size = ...)] is {push.declared_size}, expected ByteSize ({byte_size})")
    if field_bytes != PUSH_SIZE or push.size != PUSH_SIZE:
        problems.append(f"fields end at byte {field_bytes} (struct size {push.size}), expected {PUSH_SIZE}")
    report.check(not problems, f"C# PlasmaPush ({PUSH_CS}): Sequential, ByteSize = Size = {PUSH_SIZE}, fields fill "
                 f"{PUSH_SIZE} bytes", "\n      ".join(problems))

    if reference_members is None:
        report.fail("C# PlasmaPush fields match the GLSL block member by member", "no stage was reflected")
        return
    covered: set[str] = set()
    for member in reference_members:
        if member.get("type") not in GLSL_TYPES:
            report.fail(f"GLSL {member.get('type')} {member.get('name')} has a C# counterpart", "unsupported GLSL type")
            continue
        start, size = int(member["offset"]), glsl_member_size(member)
        kind, components, _ = GLSL_TYPES[member["type"]]
        fields = [f for f in push.fields if start <= f.offset < start + size]
        covered.update(f.name for f in fields)
        contiguous = all(a.end == b.offset for a, b in zip(fields, fields[1:]))
        ok = bool(fields) and fields[0].offset == start and fields[-1].end == start + size and contiguous \
            and all(f.kind == kind for f in fields) and sum(f.components for f in fields) == components
        description = f"GLSL {member['type']} {member.get('name')} @{start} == C# " + (
            ", ".join(f"{f.type_name} {f.name}" for f in fields) or "nothing") + (f" @{fields[0].offset}" if fields else "")
        report.check(ok, description, f"C# fields over bytes {start}..{start + size - 1}: {fields or 'none'}; expected "
                     f"{components} {'float' if kind == 'f' else 'uint' if kind == 'u' else 'int'} component(s)")
    leftover = [f for f in push.fields if f.name not in covered]
    if leftover:
        report.fail("every C# PlasmaPush field lies inside a GLSL block member", f"outside the block: {leftover}")


def cs_vertex_attributes(vertex: CsStruct) -> list[tuple[int, str, str]]:
    """Group C# fields into vertex attributes: VectorN -> vecN (SFLOAT), four bytes -> vec4 (UNORM)."""
    attributes: list[tuple[int, str, str]] = []
    pending: list[CsField] = []
    for field in vertex.fields:
        if field.kind == "b":
            pending.append(field)
            if len(pending) == 4:
                attributes.append((pending[0].offset, "vec4", "R8G8B8A8_UNORM " + "/".join(f.name for f in pending)))
                pending = []
            continue
        if pending:
            raise CheckError(f"{len(pending)} byte field(s) before {field.name} do not form a 4-byte attribute")
        if field.kind != "f" or field.components not in FLOAT_VECTORS:
            raise CheckError(f"{field.name} ({field.type_name}) is not a float vector attribute")
        attributes.append((field.offset, FLOAT_VECTORS[field.components], f"R32G32B32_SFLOAT {field.name}"
                           if field.components == 3 else f"{field.type_name} {field.name}"))
    if pending:
        raise CheckError(f"{len(pending)} trailing byte field(s) do not form a 4-byte attribute")
    return attributes


def interface(reflection: dict, key: str) -> list[tuple[int, str, tuple]]:
    return sorted((int(item.get("location", -1)), item.get("type"), tuple(item.get("array", [])))
                  for item in reflection.get(key, []))


def show(items: list[tuple[int, str, tuple]]) -> str:
    return "[" + ", ".join(f"loc{location} {glsl_type}" + (f"[{','.join(map(str, array))}]" if array else "")
                           for location, glsl_type, array in items) + "]"


def check_interfaces(reflections: dict[tuple[str, str], dict], vertex: CsStruct | None, report: Reporter) -> None:
    def each_variant(stage: str, test) -> list[str]:
        problems = []
        for variant, _ in VARIANTS:
            reflection = reflections.get((stage, variant))
            if reflection is None:
                problems.append(f"[{variant}] not compiled")
                continue
            problem = test(reflection)
            if problem:
                problems.append(f"[{variant}] {problem}")
        return problems

    expected = [(location, glsl_type, ()) for location, glsl_type in EXPECTED_SHEATH_INPUTS]
    problems = each_variant(SHEATH_VERT, lambda r: None if interface(r, "inputs") == expected
                            else f"inputs {show(interface(r, 'inputs'))}")
    report.check(not problems, f"{SHEATH_VERT}: vertex inputs are locations 0..3 = "
                 + ", ".join(t for _, t in EXPECTED_SHEATH_INPUTS) + " (both variants)", "\n      ".join(problems))
    # The spark and streamer draws bind the same PlasmaVertex stream, at instance rate: one emitter or root vertex
    # per instance.
    for instanced_vert, _ in INSTANCED_PAIRS:
        problems = each_variant(instanced_vert, lambda r: None if interface(r, "inputs") == expected
                                else f"inputs {show(interface(r, 'inputs'))}")
        report.check(not problems, f"{instanced_vert}: vertex inputs are the sheath's, locations 0..3 = "
                     + ", ".join(t for _, t in EXPECTED_SHEATH_INPUTS) + " (both variants)", "\n      ".join(problems))

    if vertex is not None:
        problems = []
        try:
            attributes = cs_vertex_attributes(vertex)
        except CheckError as exc:
            attributes = []
            problems.append(str(exc))
        size_constant = vertex.constants.get("SizeInBytes")
        if vertex.size != VERTEX_SIZE or size_constant != VERTEX_SIZE:
            problems.append(f"struct size {vertex.size}, SizeInBytes {size_constant}; expected {VERTEX_SIZE}")
        if attributes and [(i, t) for i, (_, t, _) in enumerate(attributes)] != list(EXPECTED_SHEATH_INPUTS):
            problems.append("C# fields give " + ", ".join(f"loc{i} {t}" for i, (_, t, _) in enumerate(attributes))
                            + "; expected " + ", ".join(f"loc{i} {t}" for i, t in EXPECTED_SHEATH_INPUTS))
        offsets = [vertex.constants[name] for name in vertex.constant_order if name.endswith("Offset")]
        if offsets and offsets != [offset for offset, _, _ in attributes]:
            problems.append(f"*Offset constants {offsets} differ from the field offsets "
                            f"{[offset for offset, _, _ in attributes]}")
        report.check(not problems, f"C# PlasmaVertex ({VERTEX_CS}) is {VERTEX_SIZE} bytes, its *Offset constants "
                     f"match its fields, and the fields give {SHEATH_VERT}'s inputs: "
                     + "; ".join(f"loc{i} {t} @{o} ({what})" for i, (o, t, what) in enumerate(attributes)),
                     "\n      ".join(problems))

    problems = each_variant(WAKE_VERT, lambda r: None if not r.get("inputs") else f"inputs {show(interface(r, 'inputs'))}")
    report.check(not problems, f"{WAKE_VERT}: no vertex inputs (lattice generated from gl_VertexIndex)",
                 "\n      ".join(problems))

    fragment_inputs = {variant: interface(reflections[(PLASMA_FRAG, variant)], "inputs")
                       for variant, _ in VARIANTS if (PLASMA_FRAG, variant) in reflections}
    for stage in (SHEATH_VERT, WAKE_VERT):
        problems = each_variant(stage, lambda r: (
            "Plasma.frag not compiled" if not fragment_inputs else
            None if all(interface(r, "outputs") == inputs for inputs in fragment_inputs.values())
            else f"outputs {show(interface(r, 'outputs'))} vs {PLASMA_FRAG} inputs {show(next(iter(fragment_inputs.values())))}"))
        shown = next(iter(fragment_inputs.values()), [])
        report.check(not problems and bool(shown), f"{stage} outputs == {PLASMA_FRAG} inputs by location and type: "
                     + ", ".join(f"loc{location} {glsl_type}" for location, glsl_type, _ in shown),
                     "\n      ".join(problems))

    for pair_vert, pair_frag in INSTANCED_PAIRS:
        pair_inputs = {variant: interface(reflections[(pair_frag, variant)], "inputs")
                       for variant, _ in VARIANTS if (pair_frag, variant) in reflections}
        problems = each_variant(pair_vert, lambda r, pair_frag=pair_frag, pair_inputs=pair_inputs: (
            f"{pair_frag} not compiled" if not pair_inputs else
            None if all(interface(r, "outputs") == inputs for inputs in pair_inputs.values())
            else f"outputs {show(interface(r, 'outputs'))} vs {pair_frag} inputs {show(next(iter(pair_inputs.values())))}"))
        shown = next(iter(pair_inputs.values()), [])
        report.check(not problems and bool(shown), f"{pair_vert} outputs == {pair_frag} inputs by location and type: "
                     + ", ".join(f"loc{location} {glsl_type}" for location, glsl_type, _ in shown),
                     "\n      ".join(problems))

    for stage in (PLASMA_FRAG, SPARK_FRAG, STREAMER_FRAG):
        problems = each_variant(stage, lambda r: None if interface(r, "outputs") == [(0, "vec4", ())]
                                else f"outputs {show(interface(r, 'outputs'))}")
        report.check(not problems, f"{stage}: one colour output, location 0 vec4 (both variants)",
                     "\n      ".join(problems))


def check_no_descriptors(reflections: dict[tuple[str, str], dict], report: Reporter) -> None:
    used = [f"{stage} [{variant}]: {key} {[item.get('name') for item in reflection[key]]}"
            for (stage, variant), reflection in sorted(reflections.items())
            for key in DESCRIPTOR_KEYS if reflection.get(key)]
    report.check(bool(reflections) and not used, "no stage uses descriptor-set resources (the pipeline layout has "
                 "only the push-constant range)", "\n      ".join(used) or "nothing was reflected")


def check_constants(root: Path, report: Reporter) -> None:
    try:
        ints, vectors, expressions = glsl_constants(root / CORE_GLSL)
    except (CheckError, OSError, UnicodeDecodeError) as exc:
        report.fail(f"{CORE_GLSL}: constants readable", str(exc))
        return
    try:
        segments, rings = ints["SF_WAKE_SEGMENTS"], ints["SF_WAKE_RINGS"]
        glsl_count = segments * rings * 6
        cs_count = cs_const(root / PUSH_BUILDER_CS, "PlasmaPushBuilder", "WakeVertexCount")
        problems = [] if glsl_count == cs_count else [f"GLSL {segments} * {rings} * 6 = {glsl_count}, C# {cs_count}"]
        if "SF_WAKE_VERTEX_COUNT" in ints and ints["SF_WAKE_VERTEX_COUNT"] != glsl_count:
            problems.append(f"SF_WAKE_VERTEX_COUNT = {expressions['SF_WAKE_VERTEX_COUNT']} = "
                            f"{ints['SF_WAKE_VERTEX_COUNT']}, not SF_WAKE_SEGMENTS * SF_WAKE_RINGS * 6")
        report.check(not problems, f"SF_WAKE_SEGMENTS * SF_WAKE_RINGS * 6 = {segments} * {rings} * 6 = {glsl_count} "
                     f"== PlasmaPushBuilder.WakeVertexCount ({cs_count})", "\n      ".join(problems))
        # The wake draw is indexed: the vertex stage is handed a lattice point, the C# side builds the index buffer.
        glsl_points = segments * (rings + 1)
        cs_points = cs_const(root / PUSH_BUILDER_CS, "PlasmaPushBuilder", "WakePointCount")
        problems = [] if glsl_points == cs_points else [f"GLSL {segments} * ({rings} + 1) = {glsl_points}, C# {cs_points}"]
        if ints.get("SF_WAKE_POINT_COUNT") != glsl_points:
            problems.append(f"SF_WAKE_POINT_COUNT = {expressions.get('SF_WAKE_POINT_COUNT')} = "
                            f"{ints.get('SF_WAKE_POINT_COUNT')}, not SF_WAKE_SEGMENTS * (SF_WAKE_RINGS + 1)")
        for cs_name, glsl_value in (("WakeSegments", segments), ("WakeRings", rings)):
            cs_value = cs_const(root / PUSH_BUILDER_CS, "PlasmaPushBuilder", cs_name)
            if cs_value != glsl_value:
                problems.append(f"PlasmaPushBuilder.{cs_name} = {cs_value}, GLSL {glsl_value}")
        report.check(not problems, f"SF_WAKE_POINT_COUNT = {segments} * ({rings} + 1) = {glsl_points} "
                     f"== PlasmaPushBuilder.WakePointCount ({cs_points}); WakeSegments and WakeRings agree",
                     "\n      ".join(problems))
    except KeyError as exc:
        report.fail(f"{CORE_GLSL} defines SF_WAKE_SEGMENTS and SF_WAKE_RINGS", f"missing {exc}")
    except (CheckError, OSError, UnicodeDecodeError) as exc:
        report.fail("wake vertex count agrees between GLSL and C#", str(exc))
    for glsl_name, cs_name in (("SF_FRAME_A", "ReferenceA"), ("SF_FRAME_B", "ReferenceB")):
        try:
            glsl_value = vectors[glsl_name]
            cs_value = cs_vector3(root / FLOW_FRAME_CS, "FlowFrame", cs_name)
            shown = "(" + ", ".join(f"{value:.7g}" for value in glsl_value) + ")"
            report.check(glsl_value == cs_value, f"{glsl_name} {shown} == FlowFrame.{cs_name} (as float32)",
                         f"C# has ({', '.join(f'{value:.7g}' for value in cs_value)}): the CPU and GPU flow frames "
                         "would disagree")
        except KeyError:
            report.fail(f"{CORE_GLSL} defines {glsl_name} as 'const vec3 {glsl_name} = vec3(...)'")
        except (CheckError, OSError, UnicodeDecodeError) as exc:
            report.fail(f"{glsl_name} agrees with FlowFrame.{cs_name}", str(exc))
    try:
        spark_ints, _, _ = glsl_constants(root / SPARKS_GLSL)
        glsl_count = spark_ints["SF_SPARK_VERTEX_COUNT"]
        cs_count = cs_const(root / PUSH_BUILDER_CS, "PlasmaPushBuilder", "SparkVertexCount")
        quads = spark_ints["SF_SPARK_QUADS"]
        report.check(glsl_count == cs_count == 6 * quads, f"SF_SPARK_VERTEX_COUNT ({glsl_count}) == PlasmaPushBuilder."
                     f"SparkVertexCount ({cs_count}) == 6 * SF_SPARK_QUADS ({quads} quads of two triangles)",
                     "the spark vertex stage builds its quads from gl_VertexIndex, six vertices each")
    except KeyError:
        report.fail(f"{SPARKS_GLSL} defines 'const int SF_SPARK_VERTEX_COUNT'")
    except (CheckError, OSError, UnicodeDecodeError) as exc:
        report.fail("spark vertex count agrees between GLSL and C#", str(exc))
    try:
        streamer_ints, _, _ = glsl_constants(root / STREAMERS_GLSL)
        glsl_count = streamer_ints["SF_STREAMER_VERTEX_COUNT"]
        cs_count = cs_const(root / PUSH_BUILDER_CS, "PlasmaPushBuilder", "StreamerVertexCount")
        segments = streamer_ints["SF_STREAMER_SEGMENTS"]
        report.check(glsl_count == cs_count == 6 * segments, f"SF_STREAMER_VERTEX_COUNT ({glsl_count}) == "
                     f"PlasmaPushBuilder.StreamerVertexCount ({cs_count}) == 6 * SF_STREAMER_SEGMENTS ({segments} quads "
                     "of two triangles)",
                     "the streamer vertex stage builds its ribbon from gl_VertexIndex, six vertices per quad")
    except KeyError:
        report.fail(f"{STREAMERS_GLSL} defines 'const int SF_STREAMER_VERTEX_COUNT' and 'SF_STREAMER_SEGMENTS'")
    except (CheckError, OSError, UnicodeDecodeError) as exc:
        report.fail("streamer vertex count agrees between GLSL and C#", str(exc))
    # Which surfaces shed at all: the bake decides which roots lie on a wall with the same two cosines.
    try:
        glsl_text = strip_c_comments((root / STREAMERS_GLSL).read_text(encoding="utf-8"))
        cs_text = strip_csharp((root / STREAMER_ROOTS_CS).read_text(encoding="utf-8"))
        for glsl_name, cs_name in (("SF_STREAMER_FACE_MIN", "WallFrom"), ("SF_STREAMER_FACE_FULL", "WallFull")):
            glsl_match = re.search(rf"\bconst\s+float\s+{glsl_name}\s*=\s*([-+0-9.eE]+)\s*;", glsl_text)
            cs_match = re.search(rf"\bconst\s+float\s+{cs_name}\s*=\s*([-+0-9.eE]+)f\s*;", cs_text)
            if glsl_match is None or cs_match is None:
                report.fail(f"{glsl_name} ({STREAMERS_GLSL}) and StreamerRoots.{cs_name} are plain float constants")
                continue
            glsl_value, cs_value = float32(float(glsl_match.group(1))), float32(float(cs_match.group(1)))
            report.check(glsl_value == cs_value, f"{glsl_name} ({glsl_value:.7g}) == StreamerRoots.{cs_name} ({cs_value:.7g})",
                         "the bake would call a surface a wall that the streamer stage treats differently")
    except (OSError, UnicodeDecodeError) as exc:
        report.fail("the streamers' facing limits agree between GLSL and C#", str(exc))


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help="mod repository root (default: this checkout)")
    args = parser.parse_args(argv)
    root = args.root.resolve()
    report = Reporter("check_shaders")
    print(f"Shader checks for {root}")

    entries = check_manifest(root, report)
    check_includes(root, entries, report)

    push = vertex = None
    try:
        push = parse_cs_struct(root / PUSH_CS, "PlasmaPush")
    except (CheckError, OSError, UnicodeDecodeError) as exc:
        report.fail(f"C# PlasmaPush readable from {PUSH_CS}", str(exc))
    try:
        vertex = parse_cs_struct(root / VERTEX_CS, "PlasmaVertex")
    except (CheckError, OSError, UnicodeDecodeError) as exc:
        report.fail(f"C# PlasmaVertex readable from {VERTEX_CS}", str(exc))

    tools = {name: find_tool(name) for name in ("glslc", "spirv-val", "spirv-cross")}
    missing = [name for name, path in tools.items() if path is None]
    if missing:
        report.fail("Vulkan SDK tools found", f"missing {', '.join(missing)}: install the Vulkan SDK and set "
                    "VULKAN_SDK (or put its bin directory on PATH); compilation and reflection checks skipped")
    elif entries:
        report.check(True, "Vulkan SDK tools: " + ", ".join(str(path) for path in tools.values()))
        out = root / "artifacts" / "spv"
        try:
            out.mkdir(parents=True, exist_ok=True)
        except OSError as exc:
            report.fail(f"create {out}", str(exc))
            return report.summary()
        reflections = compile_all(root, entries, out, tools, report)  # type: ignore[arg-type]
        missing_stages = [f"{path.name} [{variant}]" for path in entries for variant, _ in VARIANTS
                          if (path.name, variant) not in reflections]
        if missing_stages:
            report.fail("push-constant, vertex-input, interface and descriptor checks",
                        "skipped: not compiled and reflected: " + ", ".join(missing_stages))
        else:
            check_push_constants(reflections, entries, push, report)
            check_interfaces(reflections, vertex, report)
            check_no_descriptors(reflections, report)
    check_constants(root, report)
    return report.summary()


if __name__ == "__main__":
    sys.exit(main())
