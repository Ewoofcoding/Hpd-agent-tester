# Computer harness conformance

Tests the HPD computer harness accessibility vocabulary against real desktops.

| Path | What |
| --- | --- |
| `vocabulary/` | Copy of the spec, validator and OS constant snapshots. The source of truth is `HPD-AI/HPD-Agent-InternalDocs`, `HPD-AI-Framework/Computer Harness/vocabulary`; refresh with `scripts/sync-vocabulary.sh <that folder>`. |
| `probe/` | `hpd-a11y-probe`: one .NET 10 console app that walks a real app's accessibility tree through the stage-1 generated bindings and writes the raw native facts as JSON. Windows: CsWin32 (`NativeMethods.txt`). Linux: Tmds.DBus.Generator over the at-spi2 XML. macOS: hand-written HIServices P/Invoke (`MacOS/HIServices.cs`). |
| `fixtures/linux/gtk_fixture.py` | GTK 3 window of known controls with stable accessible names. |
| `scripts/` | Headless Linux accessibility session, dump summary, vocabulary sync, macOS TCC grant attempt. |

The workflow `.github/workflows/computer-harness-conformance.yml` runs:

- **vocabulary**: validates the spec and regenerates the OS constants from upstream metadata, reporting drift.
- **ax-headers**: regenerates the macOS AX constants from the runner's Xcode SDK (the committed snapshot comes from a macOS 11.3 mirror) and validates the spec against them.
- **probe-linux / probe-windows / probe-macos**: walk the GTK fixture, Notepad and TextEdit. Report-only until stable; each uploads its dump.

Local Linux run (needs xvfb, dbus-x11, at-spi2-core, python3-gi, gir1.2-gtk-3.0 and the .NET 10 SDK):

```bash
dotnet build probe -c Release
scripts/linux-a11y-session.sh probe/bin/Release/net10.0/hpd-a11y-probe \
  --launch /usr/bin/python3 --arg fixtures/linux/gtk_fixture.py --out dump-linux.json
python3 scripts/summarize_dump.py dump-linux.json
```

Next (step 3): fixtures for Windows and macOS, and a checker that maps each dump
through the vocabulary and compares it with what each fixture control declares.
