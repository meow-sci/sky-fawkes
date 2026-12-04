#!/usr/bin/env bash
# Every headless check, in order, stopping at the first failure. None of this runs the game: a green run says the
# build, shaders, package and hook signatures are consistent and that the mesh path copes with what the game's aero
# mesher produces, not that the effect works or looks right in KSA. For that, run the game through the harness:
# harness/docs/HARNESS.md.
#
# The game DLL directory comes from $KSA_DLL_DIR, else the sibling ../ksa-game-assemblies/current/dll.
# Usage: tools/check_all.sh
set -euo pipefail

ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
PYTHON="${PYTHON:-python3}"

fail() { echo "check_all: FAILED at: $*" >&2; exit 1; }

if [[ -z "${KSA_DLL_DIR:-}" ]]; then
  if [[ -f "$ROOT/../ksa-game-assemblies/current/dll/KSA.dll" ]]; then
    KSA_DLL_DIR="$(cd -- "$ROOT/../ksa-game-assemblies/current/dll" && pwd)"
  else
    fail "locating the game DLLs: set KSA_DLL_DIR to the KSA 2026.11.25.5949 dll directory (no sibling ../ksa-game-assemblies checkout)"
  fi
fi
[[ -f "$KSA_DLL_DIR/KSA.dll" ]] || fail "locating the game DLLs: $KSA_DLL_DIR/KSA.dll does not exist"
export KSA_DLL_DIR
command -v dotnet >/dev/null || fail "locating dotnet: install the .NET 10 SDK"
command -v "$PYTHON" >/dev/null || fail "locating $PYTHON: install Python 3 or set PYTHON"
echo "check_all: repository $ROOT"
echo "check_all: game DLLs $KSA_DLL_DIR"

step() {
  local name="$1"; shift
  echo
  echo "== $name"
  "$@" || fail "$name"
}

step "core checks" dotnet run --project tests/core/SkyFawkes.CoreChecks.csproj -c Release
step "build (Release: stage and zip)" dotnet build SkyFawkes.slnx -c Release
step "shaders" "$PYTHON" tools/check_shaders.py
step "source validation" "$PYTHON" tools/validate.py --source
step "stage validation" "$PYTHON" tools/validate.py --stage
step "release archive" "$PYTHON" tools/check-release-archive.py --if-present
step "release policy (versions, publishing and retention, offline)" "$PYTHON" tools/check-release-policy.py
step "host contract" dotnet run --file tools/inspect_host.cs -- \
  "$KSA_DLL_DIR/KSA.dll" artifacts/stage/sky-fawkes/SkyFawkes.dll --project SkyFawkes.csproj
step "aero mesh host (the game's mesher, no game process)" "$PYTHON" tools/aero_host.py

# The in-game test harness (harness/): it builds on its own, and its checks run the bridge's core and the
# controller without the game. Running the game itself is `harness/ksa-agent`, not part of this script.
step "harness build (bridge mod and controller)" dotnet build harness/KsaAgent.slnx -c Release
step "harness checks" dotnet run --project harness/tests/Checks/KsaAgent.Checks.csproj -c Release

# The scenarios are run in the game; here each one is only read and checked for mistakes that would otherwise
# show up a minute into a run (an unknown key, a reference to a result no earlier step saves).
check_scenarios() {
  local file
  for file in tests/game/scenarios/*.json; do
    dotnet harness/artifacts/bin/ksa-agent.dll --quiet run "$file" --check >/dev/null \
      || { dotnet harness/artifacts/bin/ksa-agent.dll --quiet run "$file" --check; return 1; }
    echo "ok  $file"
  done
}
step "game scenarios (format only, not run)" check_scenarios

echo
echo "check_all: all checks passed. Nothing here proves in-game behaviour."
