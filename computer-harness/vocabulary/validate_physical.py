#!/usr/bin/env python3
"""Validate physical-vocabulary.yaml against os-constants/physical/.

Checks:
  1. Every typed native token exists in the OS metadata snapshots. A miss is an
     ERROR, or a WARNING under a node marked `verify: true` or `private: true`.
  2. Key families expand to tokens that all exist.
  3. Key and modifier names and aliases are unique (no name means two keys).
  4. Routes named in ladders and capture/text tables exist; refusals and policies
     name known effects.
  5. Coverage: how many canonical keys each OS supports.

Usage: python3 validate_physical.py [--strict]
"""
import re
import string
import sys
from collections import defaultdict
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
P = HERE / "os-constants" / "physical"


def load(name):
    # A snapshot line is "NAME" or "NAME VALUE"; validation needs the name.
    return {l.split()[0] for l in (P / name).read_text().splitlines() if l.strip()}


win32_fn = {l.rsplit(".", 1)[-1] for l in load("win32_functions.txt")}
K = {
    "vk": load("win32_virtual_keys.txt"),
    "win32": win32_fn,
    "win32_const": load("win32_constants.txt"),
    "keysym": load("x11_keysyms.txt"),
    "xtest": load("x11_xtest_requests.txt"),
    "evdev": load("linux_evdev_codes.txt"),
    "wayland": load("wayland_requests.txt"),
    "libei": load("libei_requests.txt"),
    "dbus": load("dbus_members.txt"),
    "kvk": load("macos_virtual_keys.txt"),
    "cg": load("macos_cg_functions.txt") | load("macos_cg_constants.txt"),
}
EFFECTS = {"focus_steal", "cursor_move", "clipboard_write"}

spec = yaml.safe_load((HERE / "physical-vocabulary.yaml").read_text())
errors, warnings = [], []
counts = defaultdict(int)


def as_list(v):
    return [] if v is None else v if isinstance(v, list) else [v]


def check(kind, token, where, soft):
    counts[kind] += 1
    if str(token) not in K[kind]:
        (warnings if soft else errors).append(f"{where}: {kind} '{token}' not in OS metadata")


def walk(node, where, soft):
    if isinstance(node, dict):
        soft = soft or bool(node.get("verify")) or bool(node.get("private"))
        for k, v in node.items():
            if k in K and not isinstance(v, dict):
                for tok in as_list(v):
                    if isinstance(tok, str) and "{" in tok:
                        continue  # family template, expanded below
                    check(k, tok, f"{where}.{k}", soft)
            else:
                walk(v, f"{where}.{k}", soft)
    elif isinstance(node, list):
        for i, v in enumerate(node):
            walk(v, f"{where}[{i}]", soft)


walk(spec, "spec", False)


# ---- key families ------------------------------------------------------------
def expand(rng):
    a, b = rng.split("-")
    if a.isdigit():
        return [str(i) for i in range(int(a), int(b) + 1)]
    return list(string.ascii_lowercase[string.ascii_lowercase.index(a): string.ascii_lowercase.index(b) + 1])


family_tokens = {}
for fname, fam in spec["keys"]["families"].items():
    soft = bool(fam.get("verify"))
    for x in expand(fam["range"]):
        token = fam.get("token", "{x}").format(x=x, X=x.upper())
        family_tokens[token] = fname
        for kind in ("vk", "keysym", "evdev", "kvk"):
            if kind in fam:
                check(kind, fam[kind].format(x=x, X=x.upper()), f"keys.families.{fname}[{x}]", soft)

# ---- name uniqueness -----------------------------------------------------------
owner = {}
SKIP = {"families", "windows_rules", "linux_rules", "wayland_rules", "rules"}
for section in ("modifiers", "keys"):
    for name, entry in spec[section].items():
        if name in SKIP or not isinstance(entry, dict):
            continue
        for n in [name] + as_list(entry.get("aliases")):
            n = str(n).lower()
            if n in owner and owner[n] != f"{section}.{name}":
                errors.append(f"name '{n}' used by both {owner[n]} and {section}.{name}")
            owner[n] = f"{section}.{name}"
for token, fam in family_tokens.items():
    if token in owner:
        errors.append(f"family token '{token}' ({fam}) collides with {owner[token]}")

# ---- routes ----------------------------------------------------------------------
routes = {k: v for k, v in spec["routes"].items() if k != "ladders"}
for rid, r in routes.items():
    for e in as_list(r.get("effects")):
        if e not in EFFECTS:
            errors.append(f"routes.{rid}: unknown effect '{e}'")
    if "os" not in r or "kind" not in r:
        errors.append(f"routes.{rid}: needs os and kind")


def route_refs(node, where):
    if isinstance(node, dict):
        for k, v in node.items():
            if k == "note":
                continue
            route_refs(v, f"{where}.{k}")
    elif isinstance(node, list):
        for v in node:
            if isinstance(v, str):
                if v not in routes:
                    errors.append(f"{where}: route '{v}' is not defined")
            else:
                route_refs(v, where)
    elif isinstance(node, str) and where.endswith(("preferred",)):
        if node not in routes:
            errors.append(f"{where}: route '{node}' is not defined")


route_refs(spec["routes"]["ladders"], "routes.ladders")
route_refs(spec["capture"]["per_os"], "capture.per_os")
for os_, t in spec["text"]["per_os"].items():
    for key in ("preferred", "alt"):
        for v in as_list(t.get(key)):
            if v not in routes:
                errors.append(f"text.per_os.{os_}.{key}: route '{v}' is not defined")
for pname, p in spec["policies"].items():
    if isinstance(p, dict):
        for e in as_list(p.get("allows")):
            if e not in EFFECTS:
                errors.append(f"policies.{pname}: unknown effect '{e}'")
used = set()
for blk in spec["routes"]["ladders"].values():
    if isinstance(blk, dict):
        for v in blk.values():
            used |= set(as_list(v))
for blk in spec["capture"]["per_os"].values():
    for k, v in blk.items():
        if k != "note":
            used |= set(as_list(v))
for t in spec["text"]["per_os"].values():
    used |= set(as_list(t.get("preferred"))) | set(as_list(t.get("alt")))
for rid in routes:
    if rid not in used:
        warnings.append(f"routes.{rid}: defined but in no ladder")

# ---- coverage ----------------------------------------------------------------------
os_kind = {"windows": "vk", "linux_x11": "keysym", "linux_wayland": "evdev", "macos": "kvk"}
cov = {o: 0 for o in os_kind}
total = 0
for name, entry in spec["keys"].items():
    if name in SKIP or not isinstance(entry, dict) or entry.get("ambiguous"):
        continue
    total += 1
    for o, kind in os_kind.items():
        cov[o] += kind in entry
for fname, fam in spec["keys"]["families"].items():
    n = len(expand(fam["range"]))
    total += n
    for o, kind in os_kind.items():
        cov[o] += n if kind in fam else 0

routes_by_os = defaultdict(int)
for r in routes.values():
    routes_by_os[r["os"] + ("/" + r["display_server"] if r.get("display_server") else "")] += 1
print(f"physical: {len(spec['modifiers']) - 1} modifiers, {total} keys, {len(routes)} routes "
      f"({', '.join(f'{k} {v}' for k, v in sorted(routes_by_os.items()))}), {len(spec['refusals'])} refusal codes")
print("key coverage: " + ", ".join(f"{o} {c}/{total}" for o, c in cov.items()))
print("tokens checked: " + ", ".join(f"{k} {v}" for k, v in sorted(counts.items())))
for w in warnings:
    print("WARN ", w)
for e in errors:
    print("ERROR", e)
print(f"\n{len(errors)} error(s), {len(warnings)} warning(s)")
sys.exit(1 if errors or ("--strict" in sys.argv and warnings) else 0)
