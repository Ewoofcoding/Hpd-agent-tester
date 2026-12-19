#!/usr/bin/env bash
# Regenerate os-constants/physical/ from the native input and capture metadata.
# Needs: curl, unzip, git, python3, and the .NET 10 SDK (tools/winmd-dump).
# Run from this directory.
#   WIN32META_VERSION  Microsoft.Windows.SDK.Win32Metadata version (default below)
#   MAC_SDK            path to a macOS SDK (.sdk); default: public mirror (macOS 11.3)
set -euo pipefail
HERE="$(pwd)"
OUT="$HERE/os-constants/physical"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$OUT"
cd "$WORK"

clone()  { git clone -q --depth 1 "$1" "$2"; }
sparse() { local url=$1 dir=$2; shift 2; git clone -q --depth 1 --filter=blob:none --sparse "$url" "$dir"; git -C "$dir" sparse-checkout set --no-cone "$@"; }

# --- Windows: Win32 metadata through System.Reflection.Metadata ---------------
V="${WIN32META_VERSION:-71.0.52-preview}"
curl -fsSL -o meta.nupkg \
  "https://api.nuget.org/v3-flatcontainer/microsoft.windows.sdk.win32metadata/$V/microsoft.windows.sdk.win32metadata.$V.nupkg"
unzip -q meta.nupkg -d meta
dotnet build -c Release -o winmd-dump "$HERE/tools/winmd-dump" >/dev/null
./winmd-dump/winmd-dump meta/Windows.Win32.winmd Windows.Win32 > winmd.txt
# Name and value per line: the generator emits numeric key codes.
grep -E '^field Windows\.Win32\.UI\.Input\.KeyboardAndMouse\.VIRTUAL_KEY\.VK_' winmd.txt \
  | sed -E 's/^field [^ ]*\.(VK_[A-Z0-9_]+) (.*)$/\1 \2/' | sort -u > "$OUT/win32_virtual_keys.txt"
# Functions of the namespaces the physical layer uses, as Namespace.Function.
NS='UI\.Input\.KeyboardAndMouse|UI\.Input\.Pointer|UI\.Controls|UI\.WindowsAndMessaging|Graphics\.Gdi|UI\.HiDpi|Graphics\.Dwm|Graphics\.Dxgi|Graphics\.Direct3D11|System\.WinRT\.Direct3D11|Storage\.Xps|Security|System\.Threading'
grep -E "^method Windows\.Win32\.($NS)\.Apis\.[A-Za-z0-9_]+$" winmd.txt \
  | sed -E 's/^method Windows\.Win32\.(.*)\.Apis\.([A-Za-z0-9_]+)$/\1.\2/' | sort -u > "$OUT/win32_functions.txt"
# Loose constants of those namespaces plus the members of the flag enums the spec names.
ENUMS='MOUSE_EVENT_FLAGS|KEYBD_EVENT_FLAGS|INPUT_TYPE|POINTER_FLAGS|POINTER_INPUT_TYPE|DWMWINDOWATTRIBUTE|SHOW_WINDOW_CMD|SET_WINDOW_POS_FLAGS|TOKEN_INFORMATION_CLASS|ROP_CODE|SYSTEM_PARAMETERS_INFO_ACTION|SYSTEM_METRICS_INDEX|DPI_AWARENESS'
{ grep -E "^field Windows\.Win32\.($NS)\.Apis\.[A-Za-z0-9_]+( |$)" winmd.txt
  grep -E "^field Windows\.Win32\.[A-Za-z.]+\.($ENUMS)\.[A-Za-z0-9_]+( |$)" winmd.txt
} | sed -E 's/^field [^ ]*\.([A-Za-z0-9_]+)( (.*))?$/\1 \3/; s/ +$//' | sort -u > "$OUT/win32_constants.txt"
grep -E '^type Windows\.Win32\.System\.WinRT\.(Graphics\.Capture|Direct3D11)\.' winmd.txt \
  | sed -E 's/^type Windows\.Win32\.([^ ]+) .*/\1/' | sort -u > "$OUT/win32_winrt_interop_types.txt"

# --- Linux X11: XTest requests (xcb-proto) and keysyms (xorgproto) ------------
clone https://gitlab.freedesktop.org/xorg/proto/xcbproto.git xcbproto
clone https://gitlab.freedesktop.org/xorg/proto/xorgproto.git xorgproto
grep -oE '<request name="[A-Za-z]+"' xcbproto/src/xtest.xml | sed -E 's/.*"(.*)"/XTest.\1/' | sort -u > "$OUT/x11_xtest_requests.txt"
grep -hoE '^#define (XF86)?XK_[A-Za-z0-9_]+ +[^ /]+' xorgproto/include/X11/keysymdef.h xorgproto/include/X11/XF86keysym.h \
  | sed -E 's/^#define ([^ ]+) +([^ ]+)$/\1 \2/' | sort -u > "$OUT/x11_keysyms.txt"

# --- Linux evdev codes (kernel uapi): used by Wayland virtual keyboards and libei --
EVDEV="${EVDEV_HEADER:-/usr/include/linux/input-event-codes.h}"
if [[ ! -f "$EVDEV" ]]; then
  curl -fsSL -o input-event-codes.h https://raw.githubusercontent.com/torvalds/linux/master/include/uapi/linux/input-event-codes.h
  EVDEV=input-event-codes.h
fi
grep -oE '^#define (KEY|BTN)_[A-Z0-9_]+[[:space:]]+[^[:space:]/]+' "$EVDEV" | sed -E 's/^#define ([^[:space:]]+)[[:space:]]+(.*)$/\1 \2/' | sort -u > "$OUT/linux_evdev_codes.txt"

# --- Linux Wayland: protocol XML, as interface.request -------------------------
clone https://gitlab.freedesktop.org/wayland/wayland-protocols.git wayland-protocols
clone https://gitlab.freedesktop.org/wlroots/wlr-protocols.git wlr-protocols
sparse https://gitlab.freedesktop.org/wlroots/wlroots.git wlroots "/protocol/*.xml"
sparse https://gitlab.freedesktop.org/libinput/libei.git libei "/proto/*"
python3 - "$OUT/wayland_requests.txt" \
  wlroots/protocol/virtual-keyboard-unstable-v1.xml \
  wlr-protocols/unstable/wlr-virtual-pointer-unstable-v1.xml \
  wlr-protocols/unstable/wlr-screencopy-unstable-v1.xml \
  wlr-protocols/unstable/wlr-foreign-toplevel-management-unstable-v1.xml \
  wayland-protocols/staging/ext-image-capture-source/ext-image-capture-source-v1.xml \
  wayland-protocols/staging/ext-image-copy-capture/ext-image-copy-capture-v1.xml \
  wayland-protocols/staging/ext-foreign-toplevel-list/ext-foreign-toplevel-list-v1.xml \
  wayland-protocols/staging/pointer-warp/pointer-warp-v1.xml \
  wayland-protocols/staging/fractional-scale/fractional-scale-v1.xml \
  wayland-protocols/stable/viewporter/viewporter.xml <<'PY'
import sys, xml.etree.ElementTree as ET
out = set()
for f in sys.argv[2:]:
    for iface in ET.parse(f).getroot().iter("interface"):
        name = iface.get("name")
        out.add(name)
        for tag in ("request", "event"):
            out |= {f"{name}.{r.get('name')}" for r in iface.iter(tag)}
open(sys.argv[1], "w").write("\n".join(sorted(out)) + "\n")
PY
python3 - "$OUT/libei_requests.txt" libei/proto/protocol.xml <<'PY'
import sys, xml.etree.ElementTree as ET
out = set()
for iface in ET.parse(sys.argv[2]).getroot().iter("interface"):
    name = iface.get("name")
    out.add(name)
    for tag in ("request", "event"):
        out |= {f"{name}.{r.get('name')}" for r in iface.iter(tag)}
open(sys.argv[1], "w").write("\n".join(sorted(out)) + "\n")
PY

# --- Linux D-Bus: portal, Mutter, KWin, as Interface.Member --------------------
clone https://github.com/flatpak/xdg-desktop-portal.git xdg-desktop-portal
sparse https://gitlab.gnome.org/GNOME/mutter.git mutter "/data/dbus-interfaces/*RemoteDesktop*" "/data/dbus-interfaces/*ScreenCast*"
sparse https://invent.kde.org/plasma/kwin.git kwin "/src/plugins/screenshot/*.xml"
python3 - "$OUT/dbus_members.txt" \
  xdg-desktop-portal/data/org.freedesktop.portal.RemoteDesktop.xml \
  xdg-desktop-portal/data/org.freedesktop.portal.ScreenCast.xml \
  xdg-desktop-portal/data/org.freedesktop.portal.Screenshot.xml \
  xdg-desktop-portal/data/org.freedesktop.portal.InputCapture.xml \
  mutter/data/dbus-interfaces/org.gnome.Mutter.RemoteDesktop.xml \
  mutter/data/dbus-interfaces/org.gnome.Mutter.ScreenCast.xml \
  kwin/src/plugins/screenshot/org.kde.KWin.ScreenShot2.xml <<'PY'
import sys, xml.etree.ElementTree as ET
out = set()
for f in sys.argv[2:]:
    for iface in ET.parse(f).getroot().iter("interface"):
        name = iface.get("name")
        out.add(name)
        for tag in ("method", "property", "signal"):
            out |= {f"{name}.{m.get('name')}" for m in iface.iter(tag)}
open(sys.argv[1], "w").write("\n".join(sorted(out)) + "\n")
PY

# --- macOS: CoreGraphics events/capture and HIToolbox key codes ---------------
if [[ -z "${MAC_SDK:-}" ]]; then
  sparse https://github.com/phracker/MacOSX-SDKs macsdk "/MacOSX11.3.sdk/System/Library/Frameworks/CoreGraphics.framework/Versions/A/Headers/*.h" "/MacOSX11.3.sdk/System/Library/Frameworks/Carbon.framework/Versions/A/Frameworks/HIToolbox.framework/Versions/A/Headers/Events.h"
  MAC_SDK="macsdk/MacOSX11.3.sdk"
fi
CG=$(find "$MAC_SDK/System/Library/Frameworks/CoreGraphics.framework" -type d -name Headers | head -1)
EV=$(find "$MAC_SDK/System/Library/Frameworks/Carbon.framework" -name Events.h -path '*HIToolbox*' | head -1)
grep -hoE '\bCG(Event|Window|Display|Preflight|Request|Warp|AssociateMouse|GetActiveDisplayList|GetOnlineDisplayList|MainDisplayID)[A-Za-z0-9]*[ ]*\(' "$CG"/CGEvent*.h "$CG"/CGWindow.h "$CG"/CGDisplay*.h "$CG"/CGDirectDisplay.h "$CG"/CGRemoteOperation.h \
  | tr -d ' (' | sort -u > "$OUT/macos_cg_functions.txt"
grep -hoE '\bkCG(MouseEvent|KeyboardEvent|ScrollWheelEvent|EventFlagMask|EventSourceState|ScrollEventUnit|HIDEventTap|SessionEventTap|AnnotatedSessionEventTap|EventLeftMouse|EventRightMouse|EventOtherMouse|EventMouseMoved|EventKey|EventScrollWheel|EventFlagsChanged|MouseButton)[A-Za-z0-9]*' "$CG"/CGEventTypes.h \
  | sort -u > "$OUT/macos_cg_constants.txt"
grep -oE '^[[:space:]]+kVK_[A-Za-z0-9_]+[[:space:]]*=[[:space:]]*0x[0-9A-Fa-f]+' "$EV" | sed -E 's/^[[:space:]]+(kVK_[A-Za-z0-9_]+)[[:space:]]*=[[:space:]]*(0x[0-9A-Fa-f]+)$/\1 \2/' | sort -u > "$OUT/macos_virtual_keys.txt"

wc -l "$OUT"/*.txt
