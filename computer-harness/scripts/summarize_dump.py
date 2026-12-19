#!/usr/bin/env python3
"""Print a Markdown summary of one hpd-a11y-probe dump (for $GITHUB_STEP_SUMMARY)."""
import json
import sys
from collections import Counter
from pathlib import Path

HERE = Path(__file__).resolve().parent
STATE_NUMBERS = HERE.parent / "vocabulary" / "os-constants" / "atspi_state_numbers.txt"


def state_names():
    if not STATE_NUMBERS.exists():
        return {}
    out = {}
    for line in STATE_NUMBERS.read_text().splitlines():
        if line.strip():
            n, name = line.split()
            out[int(n)] = name
    return out


def native_role(node, os_):
    if os_ == "windows":
        return node.get("control_type")
    if os_ == "linux":
        return node.get("role_name") or str(node.get("role"))
    if os_ == "macos":
        sub = node.get("AXSubrole")
        return f"{node.get('AXRole')}/{sub}" if sub else node.get("AXRole")
    return None


def main(path):
    p = Path(path)
    if not p.exists():
        print(f"### Probe: no dump at `{path}` (the probe did not run to completion)")
        return
    d = json.loads(p.read_text())
    os_ = d.get("os")
    print(f"### Probe ({os_}): ok={d.get('ok')}, nodes={d.get('node_count')}, truncated={d.get('truncated')}, {d.get('elapsed_ms')} ms")
    for key in ("error", "fatal", "ax_process_trusted", "a11y_bus", "uia"):
        if key in d:
            print(f"- `{key}`: {json.dumps(d[key])}")
    nodes = [n for w in d.get("windows", []) for n in w.get("nodes", [])]
    if not nodes:
        seen = d.get("applications_seen") or d.get("top_level_seen")
        if seen:
            print(f"- seen: `{json.dumps(seen)[:800]}`")
        return
    roles = Counter(native_role(n, os_) for n in nodes)
    errors = Counter(k for n in nodes for k in (n.get("errors") or {}))
    print(f"- native roles ({len(roles)}): " + ", ".join(f"`{r}` x{c}" for r, c in roles.most_common()))
    if errors:
        print("- read errors: " + ", ".join(f"`{k}` x{c}" for k, c in errors.most_common(15)))
    names = state_names()
    print("\n| depth | native role | name | facts |\n|---|---|---|---|")
    for n in nodes[:80]:
        if os_ == "linux":
            facts = ",".join(names.get(b, str(b)) for b in n.get("state_bits", []))
        elif os_ == "windows":
            facts = ",".join(n.get("patterns", []))
        else:
            facts = ",".join(a for a in ("AXEnabled", "AXFocused", "AXSelected", "AXExpanded") if n.get(a))
        name = (n.get("name") or n.get("AXTitle") or n.get("AXDescription") or "").replace("|", "/")[:40]
        print(f"| {n.get('depth')} | `{native_role(n, os_)}` | {name} | {facts} |")
    if len(nodes) > 80:
        print(f"\n_{len(nodes) - 80} more nodes in the artifact._")


if __name__ == "__main__":
    main(sys.argv[1])
