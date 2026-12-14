"""Compare source declarations and their graph membership, independently of generated files."""

import re
from collections import defaultdict
from dataclasses import dataclass
from hashlib import sha256

from anchors import parse_ref


def step_spans(groups, *, unnamed_only=False):
    spans = defaultdict(list)
    for flow, parts in groups.items():
        for part in parts:
            for edge in part["edges"]:
                if unnamed_only and "member" in edge:
                    continue
                external, path, start, stop = parse_ref(edge["source"])
                if not external:
                    spans[path].append((start, stop, flow, edge["step"]))
    return spans


def matching_steps(spans, ref):
    external, path, start, stop = parse_ref(ref)
    if external:
        return []
    return [[flow, step] for a, b, flow, step in spans.get(path, ()) if start < b and a < stop]


@dataclass(frozen=True)
class Entry:
    ref: str
    flows: frozenset[str]
    optional: bool = False


def _interface_entries(item, path, groups, spans):
    name = item["name"]
    flows = {k for k, parts in groups.items() if name in parts[0]["interfaces"]}
    yield ("interfaces", path, name), Entry(item["ref"], frozenset(flows))
    for member, decl in zip(item["members"], item["declarations"], strict=True):
        ref = decl["ref"]
        target = f"{name}.{decl['name']}"
        linked = {k for k, _ in matching_steps(spans, ref)}
        for key, parts in groups.items():
            if any(edge.get("member") == target for part in parts for edge in part["edges"]):
                linked.add(key)
        yield ("members", path, f"{name} · {member}"), Entry(ref, frozenset(linked))


def _declaration(kind, item, path, spans):
    ref, name = item["ref"], item["name"]
    refs = [ref]
    if kind in ("events", "signals"):
        refs.extend(source for _, source in item["links"])
    flows = frozenset(k for source in refs for k, _ in matching_steps(spans, source))
    if kind == "methods":
        name = f"{item['sub']}.{name} · {item['members'][0]}"
    return (kind, path, name), Entry(ref, flows, item.get("helper", False))


def inventory(catalog, groups, paths):
    """Key by declaration, never by line or step number. Keep unmapped methods here."""
    spans = step_spans(groups)
    # A range citing one named member must not cover an adjacent declaration.
    member_spans = step_spans(groups, unnamed_only=True)
    entries = {}
    files = {p for p in paths if p.lower().endswith((".cs", ".razor", ".js", ".mjs", ".ts", ".tsx"))}
    for kind, items in catalog.items():
        for item in items:
            path = item["ref"].split(":")[0]
            files.discard(path)
            if kind == "interfaces":
                entries.update(_interface_entries(item, path, groups, member_spans))
            else:
                key, entry = _declaration(kind, item, path, spans)
                entries[key] = entry
    for path in files:
        entries["files", path, ""] = Entry(path, frozenset(k for _, _, k, _ in spans.get(path, ())), True)
    return entries


def _notes(body, require_impact):
    text = re.sub(r"<!--.*?-->", "", body.replace("\r\n", "\n"), flags=re.DOTALL)
    notes, errors = set(), []
    if require_impact:
        heading = re.search(r"^##[ \t]+Влияние на документацию[ \t]*$", text, re.MULTILINE | re.IGNORECASE)
        section = (
            re.split(r"^#{1,2}\s", text[heading.end() :], maxsplit=1, flags=re.MULTILINE)[0]
            if heading
            else ""
        )
        if not any(
            len(line.strip()) >= 12 and not line.strip().startswith("Flow-Exception:")
            for line in section.splitlines()
        ):
            errors.append("Заполните «## Влияние на документацию» в описании PR.")
    for line in text.splitlines():
        if not line.strip().startswith("Flow-Exception:"):
            continue
        match = re.fullmatch(r"Flow-Exception: ([a-f0-9]{16}) \| (.+)", line.strip())
        if not match or len(match[2].strip()) < 12:
            errors.append("Flow-Exception: нужен один точный ID и обоснование после | (от 12 символов).")
        elif match[1] in notes:
            errors.append(f"Повтор Flow-Exception: {match[1]}")
        else:
            notes.add(match[1])
    return notes, errors


def _summary(after, added, lost, historical):
    counts = defaultdict(list)
    for (kind, _, _), entry in after.items():
        counts[kind].append(bool(entry.flows))
    ratios = ", ".join(f"{kind} {sum(values)}/{len(values)}" for kind, values in sorted(counts.items()))
    lines = [f"Связаны со сценариями: {ratios}", f"Сохранилось исторических пробелов {historical}."]
    for name, changes in (("Добавлено связей", added), ("Потеряно связей", lost)):
        lines.append(f"{name}: {len(changes)}")
        lines.extend(changes[:15])
        if len(changes) > 15:
            lines.append(f"… ещё {len(changes) - 15}")
    return lines


def compare(before, after, body="", require_impact=False):
    """Report partial losses. A surviving declaration cannot lose its last documented flow."""
    notes, errors = _notes(body, require_impact)
    added, lost, waived = [], [], []
    existing_paths = {path for _, path, _ in before}
    historical = 0
    empty = Entry("", frozenset())
    for key in sorted(before.keys() | after.keys()):
        old, new = before.get(key, empty), after.get(key, empty)
        kind, path, name = key
        label = f"{kind} {name} ({new.ref or old.ref})"
        added.extend(f"+ {flow} → {label}" for flow in sorted(new.flows - old.flows))
        lost.extend(f"- {flow} → {label}" for flow in sorted(old.flows - new.flows))
        if key not in after or new.flows:
            continue
        if old.flows:
            errors.append(f"Утрачена последняя связь: {label}")
        elif key in before:
            historical += 1
        elif kind == "files" and path in existing_paths:
            # Removing the last catalogued declaration does not add a file.
            continue
        else:
            hint = ""
            if new.optional:
                code = sha256("\0".join(key).encode()).hexdigest()[:16]
                if code in notes:
                    notes.remove(code)
                    waived.append(f"Исключение {code} → {label}")
                    continue
                hint = f" Для вспомогательного кода: Flow-Exception: {code} | обоснование"
            errors.append(f"Нет связи со сценарием: {label}.{hint}")
    errors.extend(f"Лишний или устаревший Flow-Exception: {code}" for code in sorted(notes))
    return _summary(after, added, lost, historical) + waived, errors
