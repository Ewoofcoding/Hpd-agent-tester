# Accessibility vocabulary (draft)

One platform-neutral vocabulary for the HPD computer harness's accessibility
layer, mapped onto Windows UI Automation, Linux AT-SPI2 and macOS AX. A source
generator reads `accessibility-vocabulary.yaml` and emits each OS's native ↔
canonical mapping, the action routes, the capability matrix and the model-facing
enums. Physical input and screen capture are a separate layer and are not here.

| File | Purpose |
| --- | --- |
| `accessibility-vocabulary.yaml` | The spec: rules, 70 roles, 18 states, 13 properties, 18 semantic actions, plus text, tables, virtualization, window operations and events |
| `validate_vocabulary.py` | Checks every native token against `os-constants/`, coverage, and conflicting claims |
| `extract_os_constants.sh` | Regenerates `os-constants/` from Win32 metadata, at-spi2-core and the AX headers |
| `os-constants/` | Snapshots of the native constant lists (and the at-spi2 D-Bus XML) |

```bash
python3 validate_vocabulary.py            # errors fail; macOS WebKit strings warn
python3 validate_vocabulary.py --strict   # warnings fail too
```

## Status of the draft (v0.2)

v0.2 adds five sections, each seeded from what HCU, agent-desktop and cua-driver
actually do: `text` (11 operations; code-point offsets, select by unique
substring, paged reads), `tables` (14 properties and operations; address by
row/column, never enumerate), `virtualization` (ItemContainer/VirtualizedItem,
MANAGES_DESCENDANTS, bounded hit-testing), `window_ops` (6; Win32/X11 rather
than accessibility on Windows and Linux) and `events` (18 kinds; an event is a
dirty bit, never data).

Width against each OS (the raw binding covers 100%; this is the model-facing part):
UIA patterns 20/32, properties 32/175, events 23/37; AT-SPI members 38/164,
states 22/45, events 27/57; AX attributes 57/151, actions 7/10, notifications 32/41.


- Native coverage: UIA control types 41/41, AT-SPI roles 131/131, AX roles 57/57,
  AX subroles 36/37 (only `AXUnknown` unclaimed). 0 errors.
- 37 warnings, all macOS: WebKit/ARIA-bridged AX strings (`AXLink`, `AXHeading`,
  `AXWebArea`, landmark subroles, `AXRequired`, `AXScrollToVisible`, ...) that
  AppKit's headers do not declare. macOS needs a second source for these, such as
  WebKit's or Chromium's AX role tables. They are marked `verify: true`.
- `os-constants/` macOS lists come from a public SDK mirror that stops at
  macOS 11.3. Regenerate with `AX_HEADERS=` pointing at a current Xcode SDK.
- Seeded from agent-desktop's tables. HPD decisions that differ are marked `hpd:`:
  ARIA names (`textbox`, `spinbutton`, `tree`, `columnheader`, `text`, `meter`),
  `button`+`pressed` for toggle buttons on every OS, separate `menubar`,
  `listitem` and `rowheader`, and `variants` instead of extra roles.
- Mappings marked `verify: true` still need a live-desktop run.
