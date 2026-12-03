#!/usr/bin/env python3
"""Render look-dev previews of the Falling Star plasma shader without the game.

The shipped shader core (Assets/Shaders/Content/FallingStar/PlasmaCore.glsl) is injected into a
WebGL2 page, which a headless Chromium-family browser renders to PNG files.

    python3 tools/preview/render.py                 # every scenario, one PNG each
    python3 tools/preview/render.py --sheet         # one contact sheet
    python3 tools/preview/render.py --only capsule-side stage-side

Set FALLING_STAR_BROWSER to the browser executable if it is not found.
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
CORE = ROOT / "Assets" / "Shaders" / "Content" / "FallingStar" / "PlasmaCore.glsl"
TEMPLATE = HERE / "preview_template.html"
SCENARIOS = HERE / "scenarios.json"
OUT = ROOT / "artifacts" / "preview"
# Written by `dotnet run --project tools/PreviewData`; optional.
MESHES = OUT / "meshes.json"

BROWSERS = [
    "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
    "/Applications/Chromium.app/Contents/MacOS/Chromium",
    "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    "google-chrome",
    "chromium",
    "chromium-browser",
    "microsoft-edge",
]


def find_browser():
    override = os.environ.get("FALLING_STAR_BROWSER")
    candidates = [override] if override else BROWSERS
    for candidate in candidates:
        if not candidate:
            continue
        if os.path.isabs(candidate) and os.access(candidate, os.X_OK):
            return candidate
        found = shutil.which(candidate)
        if found:
            return found
    sys.exit("No Chromium-family browser found. Set FALLING_STAR_BROWSER.")


def load_scenarios(path):
    data = json.loads(path.read_text())
    defaults = data.get("defaults", {})
    scenarios = []
    for entry in data["scenarios"]:
        merged = json.loads(json.dumps(defaults))
        for key, value in entry.items():
            if isinstance(value, dict) and isinstance(merged.get(key), dict):
                merged[key].update(value)
            else:
                merged[key] = value
        scenarios.append(merged)
    return scenarios, data.get("options", {})


def build_page(scenarios, options):
    core = CORE.read_text()
    if "</script" in core:
        sys.exit("Shader core must not contain a closing script tag.")
    page = TEMPLATE.read_text()
    page = page.replace("/*__PLASMA_CORE__*/", core)
    page = page.replace("/*__SCENARIOS__*/[]", json.dumps(scenarios))
    page = page.replace("/*__OPTIONS__*/{}", json.dumps(options))
    if MESHES.exists():
        page = page.replace("/*__MESHES__*/null", MESHES.read_text())
    return page


def render(browser, scenarios, options, output, workdir):
    cols = options.get("cols", 1)
    width = options.get("tileW", 1280) * cols
    rows = -(-len(scenarios) // cols)
    height = options.get("tileH", 720) * rows
    page_path = workdir / (output.stem + ".html")
    page_path.write_text(build_page(scenarios, options))
    command = [
        browser,
        "--headless=new",
        "--no-first-run",
        "--disable-extensions",
        "--hide-scrollbars",
        "--enable-unsafe-swiftshader",
        f"--user-data-dir={workdir / 'profile'}",
        f"--window-size={width},{height}",
        f"--screenshot={output}",
        "--virtual-time-budget=4000",
        page_path.as_uri(),
    ]
    result = subprocess.run(command, capture_output=True, text=True, timeout=180)
    if not output.exists():
        sys.exit(f"Browser produced no screenshot for {output.name}:\n{result.stderr[-2000:]}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--sheet", action="store_true", help="render every scenario into one contact sheet")
    parser.add_argument("--only", nargs="*", help="scenario names to render")
    parser.add_argument("--cols", type=int, default=3, help="contact sheet columns")
    parser.add_argument("--tile", type=int, nargs=2, metavar=("W", "H"), help="tile size in pixels")
    parser.add_argument("--out", type=Path, default=OUT, help="output directory")
    parser.add_argument("--scenarios", type=Path, default=SCENARIOS, help="scenario file")
    parser.add_argument("--name", default="sheet", help="contact sheet file name (without extension)")
    args = parser.parse_args()

    scenarios, options = load_scenarios(args.scenarios)
    if args.only:
        wanted = set(args.only)
        scenarios = [s for s in scenarios if s["name"] in wanted]
        missing = wanted - {s["name"] for s in scenarios}
        if missing:
            sys.exit(f"Unknown scenarios: {', '.join(sorted(missing))}")
    if not scenarios:
        sys.exit("No scenarios selected.")

    browser = find_browser()
    args.out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="falling-star-preview-") as tmp:
        workdir = Path(tmp)
        if args.sheet:
            sheet_options = dict(options, cols=args.cols)
            sheet_options["tileW"], sheet_options["tileH"] = args.tile or (640, 360)
            output = args.out / f"{args.name}.png"
            render(browser, scenarios, sheet_options, output, workdir)
            print(output)
        else:
            single = dict(options, cols=1)
            if args.tile:
                single["tileW"], single["tileH"] = args.tile
            for scenario in scenarios:
                output = args.out / f"{scenario['name']}.png"
                render(browser, [scenario], single, output, workdir)
                print(output)


if __name__ == "__main__":
    main()
