#!/usr/bin/env bash
# Regenerate os-constants/ from the native accessibility metadata.
# Needs: curl, unzip, git, python3 and the .NET 10 SDK.  Run from this directory.
#   WIN32META_VERSION  Microsoft.Windows.SDK.Win32Metadata version (default below)
#   AX_HEADERS         path to HIServices.framework/Headers from a current Xcode SDK
#                      (default: a public SDK mirror, which stops at macOS 11.3)
set -euo pipefail
OUT="$(pwd)/os-constants"
SPEC="$(pwd)/accessibility-vocabulary.yaml"
SPEC_DIR="$(pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$OUT/atspi-xml"
cd "$WORK"

# --- Windows: UI Automation from Win32 metadata ------------------------------
V="${WIN32META_VERSION:-71.0.52-preview}"
curl -fsSL -o meta.nupkg \
  "https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.win32metadata/$V/microsoft.windows.sdk.win32metadata.$V.nupkg"
unzip -q meta.nupkg -d meta
# Read the metadata with System.Reflection.Metadata (tools/winmd-dump), not
# `strings`: the string heap stores some names only as the tail of a longer one.
dotnet build -c Release -o winmd-dump "$SPEC_DIR/tools/winmd-dump" >/dev/null
./winmd-dump/winmd-dump meta/Windows.Win32.winmd Windows.Win32 > winmd.txt
uia() { grep -E "^field Windows\.Win32\.UI\.Accessibility\.[A-Za-z_]+\.UIA_[A-Za-z0-9_]+$1( |\$)" winmd.txt | sed -E "s/^field [^ ]*\.UIA_([A-Za-z0-9_]+)$1( .*)?\$/\1/" | sort -u; }
uia ControlTypeId > "$OUT/uia_control_types.txt"
uia PatternId     > "$OUT/uia_patterns.txt"
uia PropertyId    > "$OUT/uia_properties.txt"
uia EventId       > "$OUT/uia_events.txt"
# Win32 functions the spec names (win32: keys) that the metadata declares.
python3 - "$SPEC" winmd.txt > "$OUT/win32_functions.txt" <<'PY'
import re, sys
spec = open(sys.argv[1]).read()
have = {l.rsplit(".", 1)[-1] for l in open(sys.argv[2]).read().split("\n") if l.startswith("method ") and ".Apis." in l}
want = set()
for m in re.finditer(r"win32:\s*(\[[^\]]*\]|[A-Za-z0-9_]+)", spec):
    want |= set(re.findall(r"[A-Za-z0-9_]+", m.group(1)))
print("\n".join(sorted(want & have)))
PY

# --- Linux: AT-SPI2 D-Bus XML + role/state enums -----------------------------
git clone -q --depth 1 https://github.com/GNOME/at-spi2-core at-spi2-core
cp at-spi2-core/xml/*.xml "$OUT/atspi-xml/"
H=at-spi2-core/atspi/atspi-constants.h
grep -oE '^\s+ATSPI_ROLE_[A-Z0-9_]+'  "$H" | sed -E 's/\s+ATSPI_ROLE_//'  | sort -u \
  | grep -vxE 'LAST_DEFINED|PUSH_BUTTON' > "$OUT/atspi_roles.txt"   # PUSH_BUTTON aliases BUTTON
grep -oE '^\s+ATSPI_STATE_[A-Z0-9_]+' "$H" | sed -E 's/\s+ATSPI_STATE_//' | sort -u \
  | grep -vx 'LAST_DEFINED' > "$OUT/atspi_states.txt"
# Event signals as Interface:Signal (e.g. Object:StateChanged).
python3 - at-spi2-core/xml/Event.xml > "$OUT/atspi_events.txt" <<'PY'
import sys, xml.etree.ElementTree as ET
for iface in ET.parse(sys.argv[1]).getroot().iter("interface"):
    short = iface.get("name").rsplit(".", 1)[-1]
    for sig in iface.iter("signal"):
        print(f"{short}:{sig.get('name')}")
PY
# GetRole returns a number, so the generator needs number -> name too.
python3 - "$H" > "$OUT/atspi_role_numbers.txt" <<'PY'
import re, sys
src = open(sys.argv[1]).read()
body = re.search(r"typedef enum\s*\{([^}]*ATSPI_ROLE_INVALID[^}]*)\}\s*AtspiRole;", src, re.S).group(1)
body = re.sub(r"/\*.*?\*/", "", body, flags=re.S)
n = -1
for tok in (t.strip() for t in body.split(",")):
    if not tok.startswith("ATSPI_ROLE_"):
        continue
    if "=" in tok:
        name, val = (x.strip() for x in tok.split("="))
        if not val.lstrip("-").isdigit():
            continue  # alias such as PUSH_BUTTON = BUTTON
        n = int(val)
    else:
        name, n = tok, n + 1
    if name != "ATSPI_ROLE_LAST_DEFINED":
        print(n, name.removeprefix("ATSPI_ROLE_"))
PY
# State bits arrive as bit indices in two 32-bit words; number -> name.
python3 - "$H" > "$OUT/atspi_state_numbers.txt" <<'PY'
import re, sys
src = open(sys.argv[1]).read()
body = re.search(r"typedef enum\s*\{([^}]*ATSPI_STATE_INVALID[^}]*)\}\s*AtspiStateType;", src, re.S).group(1)
body = re.sub(r"/\*.*?\*/", "", body, flags=re.S)
n = -1
for tok in (t.strip() for t in body.split(",")):
    if not tok.startswith("ATSPI_STATE_"):
        continue
    if "=" in tok:
        name, val = (x.strip() for x in tok.split("="))
        if not val.lstrip("-").isdigit():
            continue
        n = int(val)
    else:
        name, n = tok, n + 1
    if name != "ATSPI_STATE_LAST_DEFINED":
        print(n, name.removeprefix("ATSPI_STATE_"))
PY

# --- macOS: AX constants from HIServices headers -----------------------------
if [[ -z "${AX_HEADERS:-}" ]]; then
  git clone -q --depth 1 --filter=blob:none --sparse https://github.com/phracker/MacOSX-SDKs macsdk
  SDK=$(git -C macsdk ls-tree -d --name-only HEAD | grep -E '^MacOSX[0-9.]+\.sdk$' | sort -V | tail -1)
  AX_HEADERS="$SDK/System/Library/Frameworks/ApplicationServices.framework/Versions/A/Frameworks/HIServices.framework/Versions/A/Headers"
  git -C macsdk sparse-checkout set --no-cone "/$AX_HEADERS/AX*.h"
  AX_HEADERS="macsdk/$AX_HEADERS"
fi
cfstr() { grep -hoE 'CFSTR\("AX[A-Za-z]+"\)' "$@" | sed -E 's/CFSTR\("(.*)"\)/\1/' | sort -u; }
SPLIT=$(grep -n '^/\* Subroles' "$AX_HEADERS/AXRoleConstants.h" | cut -d: -f1)
head -n "$SPLIT" "$AX_HEADERS/AXRoleConstants.h" > roles.h
tail -n +"$SPLIT" "$AX_HEADERS/AXRoleConstants.h" > subroles.h
cfstr roles.h                                  > "$OUT/ax_roles.txt"
cfstr subroles.h                               > "$OUT/ax_subroles.txt"
cfstr "$AX_HEADERS/AXAttributeConstants.h"     > "$OUT/ax_attributes.txt"
cfstr "$AX_HEADERS/AXActionConstants.h"        > "$OUT/ax_actions.txt"
cfstr "$AX_HEADERS/AXNotificationConstants.h"  > "$OUT/ax_notifications.txt"

wc -l "$OUT"/*.txt
