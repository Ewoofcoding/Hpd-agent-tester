#!/usr/bin/env python3
"""Validate accessibility-vocabulary.yaml against the OS metadata snapshots.

Checks:
  1. Every native token (UIA control type / pattern / property, AT-SPI role /
     state, AX role / subrole / attribute / action) exists in os-constants/.
     A miss is an ERROR, or a WARNING when the entry is marked `verify: true`
     (e.g. AX strings emitted by WebKit that AppKit headers do not declare).
  2. Canonical references (parent_role, child_role, applies_to) name real roles.
  3. No native token is claimed unconditionally by two canonical roles.
  4. Coverage: native roles that no rule claims (they would fall to `unknown`).

Usage: python3 validate_vocabulary.py [--strict]   (--strict: warnings fail too)
Requires: PyYAML.
"""
import sys
from collections import defaultdict
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
CONST = HERE / "os-constants"


def load(name):
    return {line.split()[-1] for line in (CONST / name).read_text().splitlines() if line.strip()}


K = {
    "uia_control": load("uia_control_types.txt"),
    "uia_pattern": load("uia_patterns.txt"),
    "uia_property": load("uia_properties.txt"),
    "atspi_role": load("atspi_roles.txt"),
    "atspi_state": load("atspi_states.txt"),
    "ax_role": load("ax_roles.txt"),
    "ax_subrole": load("ax_subroles.txt"),
    "ax_attr": load("ax_attributes.txt"),
    "ax_action": load("ax_actions.txt"),
}
ATSPI_INTERFACES = {p.stem for p in (CONST / "atspi-xml").glob("*.xml")}


def _atspi_members():
    import xml.etree.ElementTree as ET
    out = set()
    for f in (CONST / "atspi-xml").glob("*.xml"):
        for iface in ET.parse(f).getroot().iter("interface"):
            short = iface.get("name").rsplit(".", 1)[-1]
            for tag in ("method", "property"):
                out |= {f"{short}.{m.get('name')}" for m in iface.iter(tag)}
    return out


K["atspi_member"] = _atspi_members()
K["atspi_event"] = load("atspi_events.txt")
K["uia_event"] = load("uia_events.txt")
K["ax_notification"] = load("ax_notifications.txt")
K["win32"] = load("win32_functions.txt")

spec = yaml.safe_load((HERE / "accessibility-vocabulary.yaml").read_text())
roles = spec["roles"]
errors, warnings = [], []


def check(kind, token, where, soft):
    if token is None or token == "":
        return
    if kind == "atspi_interface":
        ok = token in ATSPI_INTERFACES
    else:
        ok = token in K[kind]
    if not ok:
        (warnings if soft else errors).append(f"{where}: {kind} '{token}' not in OS metadata")


def as_list(v):
    if v is None:
        return []
    return v if isinstance(v, list) else [v]


def check_conditions(os_, conds, where, soft):
    for c in as_list(conds):
        for key, val in c.items():
            if key == "pattern":
                check("uia_pattern", val, where, soft)
            elif key == "property_true":
                check("uia_property", val, where, soft)
            elif key == "property_equals":
                for p in val:
                    check("uia_property", p, where, soft)
            elif key == "state":
                check("atspi_state", val, where, soft)
            elif key == "interface":
                check("atspi_interface", val, where, soft)
            elif key == "subrole":
                for s in as_list(val):
                    check("ax_subrole", s, where, soft)
            elif key in ("attribute_settable",):
                check("ax_attr", val, where, soft)
            elif key == "attribute_equals":
                for a in val:
                    check("ax_attr", a, where, soft)
            elif key == "parent_role":
                if val not in roles:
                    errors.append(f"{where}: parent_role '{val}' is not a canonical role")
            elif key in ("action_name", "xml_role"):
                pass  # toolkit-defined values (Action.GetName, the xml-roles attribute); not in the protocol metadata
            else:
                errors.append(f"{where}: unknown condition '{key}'")


# ---- roles ---------------------------------------------------------------
claims = defaultdict(list)  # (os, native key) -> [(role, conditional)]
for rname, r in roles.items():
    for os_ in ("uia", "atspi", "ax"):
        for i, rule in enumerate(r.get(os_) or []):
            where = f"roles.{rname}.{os_}[{i}]"
            soft = bool(rule.get("verify"))
            conditional = bool(rule.get("when") or rule.get("unless"))
            if os_ == "uia":
                tok = rule.get("control_type")
                check("uia_control", tok, where, soft)
                key = tok
            elif os_ == "atspi":
                tok = rule.get("role")
                check("atspi_role", tok, where, soft)
                key = tok
            else:
                tok = rule.get("role")
                check("ax_role", tok, where, soft)
                subs = as_list(rule.get("subrole"))
                for s in subs:
                    check("ax_subrole", s, where, soft)
                key = f"{tok}/{'|'.join(subs)}" if subs else tok
                conditional = conditional or bool(subs)
            check_conditions(os_, rule.get("when"), where, soft)
            check_conditions(os_, rule.get("unless"), where, soft)
            claims[(os_, key)].append((rname, conditional))

for (os_, key), owners in claims.items():
    plain = [r for r, cond in owners if not cond]
    if len(set(plain)) > 1:
        errors.append(f"{os_} '{key}' claimed unconditionally by {sorted(set(plain))}")

# ---- states --------------------------------------------------------------
for sname, s in spec["states"].items():
    for rn in as_list(s.get("applies_to")):
        if rn not in roles:
            errors.append(f"states.{sname}.applies_to: '{rn}' is not a canonical role")
    for os_ in ("uia", "atspi", "ax"):
        src = s.get(os_)
        if not src:
            continue
        where, soft = f"states.{sname}.{os_}", bool(src.get("verify"))
        check_conditions(os_, [src.get("gate")] if src.get("gate") else [], where, soft)
        if os_ == "uia":
            check_conditions(os_, [{k: v} for k, v in src.items() if k in ("property_true", "property_equals")], where, soft)
        elif os_ == "atspi":
            for st in as_list(src.get("state")) + as_list(src.get("states")) + as_list(src.get("not_states")) + as_list(src.get("any_states")):
                check("atspi_state", st, where, soft)
            for rr in as_list(src.get("role_is")) + as_list(src.get("applies_to_roles")):
                check("atspi_role", rr, where, soft)
        else:
            for a in (src.get("attribute_equals") or {}):
                check("ax_attr", a, where, soft)
            for a in (src.get("or") or {}):
                check("ax_attr", a, where, soft)
            check("ax_attr", src.get("not_settable"), where, soft)
            check("ax_subrole", src.get("subrole"), where, soft)
            for rr in as_list(src.get("applies_to_roles")):
                check("ax_role", rr, where, soft)

# ---- properties ----------------------------------------------------------
for pname, p in spec["properties"].items():
    u, x = p.get("uia") or {}, p.get("ax") or {}
    soft_u, soft_x = bool(u.get("verify")), bool(x.get("verify"))
    check("uia_property", u.get("property"), f"properties.{pname}.uia", soft_u)
    check("uia_pattern", u.get("pattern"), f"properties.{pname}.uia", soft_u)
    for a in as_list(x.get("attribute")) + [t for t in as_list(x.get("also")) if "." not in t]:
        check("ax_attr", a, f"properties.{pname}.ax", soft_x)

# ---- actions -------------------------------------------------------------
for aname, a in spec["actions"].items():
    for os_ in ("uia", "atspi", "ax"):
        block = a.get(os_) or {}
        for i, step in enumerate(block.get("route") or []):
            where = f"actions.{aname}.{os_}.route[{i}]"
            soft = bool(step.get("verify") or block.get("verify"))
            if os_ == "uia":
                check("uia_pattern", step.get("pattern"), where, soft)
            elif os_ == "atspi":
                check("atspi_interface", step.get("interface"), where, soft)
                check("atspi_interface", step.get("parent_interface"), where, soft)
            else:
                check("ax_action", step.get("action"), where, soft)
                for attr in (step.get("set_attribute") or {}):
                    check("ax_attr", attr, where, soft)
                check("ax_attr", step.get("parent_set_attribute"), where, soft)
                check("ax_subrole", step.get("child_subrole"), where, soft)
            cr = step.get("child_role")
            if cr and cr not in roles:
                errors.append(f"{where}: child_role '{cr}' is not a canonical role")

# ---- old properties: AT-SPI members ---------------------------------------
for pname, p in spec["properties"].items():
    a = p.get("atspi") or {}
    for key in ("property", "method"):
        for tok in as_list(a.get(key)):
            check("atspi_member", tok, f"properties.{pname}.atspi", bool(a.get("verify")))
    for tok in as_list(a.get("interface")):
        check("atspi_interface", tok, f"properties.{pname}.atspi", bool(a.get("verify")))

# ---- v0.2 sections: typed keys, walked recursively ------------------------
TYPED = {"uia_pattern": "uia_pattern", "uia_property": "uia_property", "uia_event": "uia_event",
         "win32": "win32", "atspi_state": "atspi_state", "atspi_event": "atspi_event",
         "ax_attr": "ax_attr", "ax_action": "ax_action", "ax_notification": "ax_notification"}
typed_count = defaultdict(int)


def walk(node, where, soft):
    if isinstance(node, dict):
        soft = soft or bool(node.get("verify"))
        for k, v in node.items():
            here = f"{where}.{k}"
            if k in TYPED and not isinstance(v, dict):
                for tok in as_list(v):
                    check(TYPED[k], tok, here, soft)
                    typed_count[TYPED[k]] += 1
            elif k == "atspi" and (isinstance(v, str) or (isinstance(v, list) and all(isinstance(x, str) for x in v))):
                for tok in as_list(v):
                    check("atspi_member", tok, here, soft)
                    typed_count["atspi_member"] += 1
            else:
                walk(v, here, soft)
    elif isinstance(node, list):
        for i, v in enumerate(node):
            walk(v, f"{where}[{i}]", soft)


for section in ("text", "tables", "virtualization", "window_ops", "events"):
    if section in spec:
        walk(spec[section], section, False)
for os_ in ("uia", "atspi", "ax"):
    missing_kinds = [k for k, b in (spec.get("events") or {}).get("kinds", {}).items() if not b.get(os_)]
    if missing_kinds:
        errors.append(f"events.kinds missing an {os_} source: {missing_kinds}")

# ---- coverage ------------------------------------------------------------
claimed = defaultdict(set)
for (os_, key) in claims:
    claimed[os_].add(key.split("/")[0])
claimed_subroles = {s for r in roles.values() for rule in (r.get("ax") or []) for s in as_list(rule.get("subrole"))}
coverage = {
    "uia control types": (K["uia_control"], claimed["uia"]),
    "atspi roles": (K["atspi_role"], claimed["atspi"]),
    "ax roles": (K["ax_role"], claimed["ax"]),
    "ax subroles (unclaimed fall back to their role)": (K["ax_subrole"], claimed_subroles),
}

print(f"canonical: {len(roles)} roles, {len(spec['states'])} states, "
      f"{len(spec['properties'])} properties, {len(spec['actions'])} actions, "
      f"{len(spec.get('text', {}).get('operations', {}))} text ops, "
      f"{len(spec.get('tables', {}).get('properties', {})) + len(spec.get('tables', {}).get('operations', {}))} table items, "
      f"{len(spec.get('window_ops', {}).get('operations', {}))} window ops, "
      f"{len(spec.get('events', {}).get('kinds', {}))} event kinds")
print("typed tokens checked:", dict(sorted(typed_count.items())))
for label, (allv, got) in coverage.items():
    missing = sorted(allv - got)
    print(f"coverage {label}: {len(allv & got)}/{len(allv)} mapped"
          + (f"; unclaimed (-> unknown): {', '.join(missing)}" if missing else ""))
for w in warnings:
    print("WARN ", w)
for e in errors:
    print("ERROR", e)
print(f"\n{len(errors)} error(s), {len(warnings)} warning(s)")
strict = "--strict" in sys.argv
sys.exit(1 if errors or (strict and warnings) else 0)
