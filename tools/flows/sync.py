"""Verify code anchors and rebuild the flow map. Run from any directory."""

import argparse
import json
import os
import re
import subprocess
import sys
from collections import defaultdict
from html import escape
from pathlib import Path

sys.dont_write_bytecode = True

from anchors import inspect_refs
from completeness import compare, inventory, matching_steps, step_spans
from git_base import snapshot, source_paths
from render import FIELDS, render

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
DOCS = ROOT / "docs/flows"
LOCK = HERE / "anchors.json"
MANUAL = ["SYNC.md", "FORMAT.md", "CHECKS.md", "COVERAGE.md", "SEMANTIC.md"]
SOURCES = ["Krokozor/QwenShoggoth", "tnag700/Shoggoth-Connector"]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def dump(obj):
    return json.dumps(obj, ensure_ascii=False, indent=1) + "\n"


def graphs(docs=DOCS):
    return parse_graphs((path, read(path)) for path in (docs / "graph").glob("*.json"))


def parse_graphs(rows):
    """Use one graph contract for both the working tree and read-only Git blobs."""
    groups = defaultdict(list)
    for path, row in rows:
        key = row["flow"]
        require(re.fullmatch("[a-z][a-z0-9-]*", key) and path.name == f"{key}-{row['part']}.json", path)
        groups[key].append(row)
    require(groups, "Нет сценариев")
    for key, parts in groups.items():
        parts.sort(key=lambda x: x["part"])
        first = parts[0]
        nodes = first["nodes"]
        require(list(nodes) == [chr(65 + i) for i in range(len(nodes))], f"{key}: участники A, B, …")
        require(re.fullmatch("[a-z][a-z0-9-]*", first["slug"]), f"{key}: slug")
        for field in [*FIELDS, "title", "group", "lead"]:
            require(first[field].strip(), f"{key}: {field}")
        for i, p in enumerate(parts, 1):
            require(
                p["part"] == i and p["title"] == first["title"] and p["nodes"] == nodes and p["edges"],
                f"{key}: части",
            )
            require(
                i == len(parts) or not ({"notes", "tests", "evidence"} & p.keys()),
                f"{key}: проверки в последней части",
            )
        require(parts[-1]["tests"] and parts[-1]["notes"], f"{key}: нет тестов или условий")
        require(set(first["related"]) <= groups.keys() - {key}, f"{key}: неизвестный соседний сценарий")
    require(len({parts[0]["slug"] for parts in groups.values()}) == len(groups), "Повтор slug")
    return dict(sorted(groups.items(), key=lambda item: (item[1][0]["order"], item[0])))


def references(groups):
    refs = {}
    for key, parts in groups.items():
        for p in parts:
            for edge in p["edges"]:
                name = f"{key}/step/{edge['step']:02}"
                require(name not in refs, f"{name}: повтор шага")
                refs[name] = edge["source"]
        for i, test in enumerate(parts[-1]["tests"], 1):
            refs[f"{key}/test/{i:02}"] = test["source"]
        for i, ref in enumerate(parts[-1].get("evidence", []), 1):
            refs[f"{key}/evidence/{i:02}"] = ref
    return refs


def git_paths(*args):
    raw = subprocess.check_output(["git", "-C", str(ROOT), *args])
    return set(raw.decode("utf8").strip("\0").split("\0")) - {""}


def raw_catalog(root):
    raw = subprocess.check_output(
        ["pwsh", "-NoProfile", "-NonInteractive", "-File", str(HERE / "catalog.ps1"), "-Root", str(root)]
    )
    return json.loads(raw.decode("utf-8-sig"))


def project(groups, catalog):
    """Only methods that intersect a step belong in the published index."""
    spans = step_spans(groups)
    selected = []
    for method in catalog["methods"]:
        steps = matching_steps(spans, method["ref"])
        if steps:
            visible = {**method, "steps": steps}
            del visible["helper"]
            selected.append(visible)
    selected.sort(key=lambda m: (m["name"].casefold(), m["sub"], m["ref"]))
    interfaces = [{k: v for k, v in item.items() if k != "declarations"} for item in catalog["interfaces"]]
    return {**catalog, "methods": selected, "interfaces": interfaces}


def changed_paths(base, *roots):
    paths = git_paths("diff", "--name-only", "--no-renames", "-z", "--end-of-options", base, "--", *roots)
    return paths | git_paths("ls-files", "-z", "--others", "--exclude-standard", "--", *roots)


def check_coverage(args, groups, raw):
    if not (ROOT / ".git").exists() and not (args.base or args.notes or args.event_file):
        print("Без Git проверена только согласованность карты. Для сравнения нужен клон и --base.")
        return []
    require(not args.event_file or args.base, "Для проверки PR нужен --base")
    base = args.base or "HEAD"
    body = ""
    if args.event_file:
        body = read(args.event_file)["pull_request"]["body"] or ""
    elif args.notes:
        body = args.notes.read_text("utf-8-sig")
    require(isinstance(body, str), "Ожидается текст описания PR")
    with snapshot(ROOT, base) as view:
        docs = view / "docs/flows"
        previous = graphs(docs) if (docs / "graph").is_dir() else {}
        changed = changed_paths(base, "src")
        before = inventory(raw_catalog(view) if changed else raw, previous, source_paths(ROOT, base))
    after = inventory(raw, groups, source_paths(ROOT, None))
    report, errors = compare(before, after, body, require_impact=bool(args.event_file and changed))
    print("Сравнение с", base)
    print(*report, sep="\n")
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary and args.event_file:
        text = "\n".join(errors + report)
        with Path(summary).open("a", encoding="utf8") as file:
            file.write("### Покрытие кода сценариями\n\n<pre>" + escape(text[:64000]) + "</pre>\n")
    return errors


def impact(base, groups, catalog):
    """Include added, untracked and removed files, even if they have no known mapping."""
    paths = changed_paths(base, "src", "tests", "tools", "config")
    by_file = defaultdict(set)
    for name, ref in references(groups).items():
        by_file[ref.split(":")[0]].add(name)
    for section, items in catalog.items():
        for item in items:
            for ref in [item["ref"], *(v for _, v in item["links"])]:
                file = ref.split(":")[0]
                by_file[file].add(section + "/" + item["name"])
                if section == "interfaces":
                    for k, parts in groups.items():
                        if item["name"] in parts[0]["interfaces"]:
                            by_file[file].add(k)
    for path in sorted(paths):
        if not path.startswith("tools/flows/"):
            print(path, "→", ", ".join(sorted(by_file[path])) or "нет прямых ссылок, проверить вручную")


def refresh(groups, connector, reviewed, revision):
    refs = references(groups)
    old = read(LOCK)
    saved = old["anchors"]
    # An edited citation is a review decision. Never relocate it back to the old span.
    hashes = {name: v["hash"] for name, v in saved.items() if refs.get(name) == v["source"]}
    current, moves, errors = inspect_refs(ROOT, refs, hashes, connector)
    require(not errors, "\n".join(errors))
    if connector is None:
        require(old["connector"] == revision, "При смене версии укажите --connector")
        print("Shoggoth-Connector: проверены адреса по сохранённой версии, исходники не открывались.")
    else:
        sha = subprocess.check_output(["git", "-C", str(connector), "rev-parse", "HEAD"], text=True).strip()
        require(sha == revision, "Shoggoth-Connector: нужен коммит " + revision)
        # A dirty worktree can have the requested HEAD but different contents.
        for path in sorted({v[1:].split(":")[0] for v in refs.values() if v.startswith("@")}):
            raw = subprocess.check_output(["git", "-C", str(connector), "show", f"{sha}:{path}"])
            require(
                (connector / path).read_text("utf8") == raw.decode("utf8").replace("\r\n", "\n"),
                f"Shoggoth-Connector: {path} отличается от {sha}",
            )
    updated = {}
    for key, ref in refs.items():
        final = moves.get(key, ref)
        updated[key] = {"source": final, "hash": current[key]}
        if key in moves:
            print("Перенос", key, ref, "→", final)
    for key in sorted(saved.keys() | updated.keys()):
        before, after = saved.get(key), updated.get(key)
        if before == after:
            continue
        if connector is None and any(x and x["source"].startswith("@") for x in (before, after)):
            errors.append(f"{key}: укажите --connector для изменения внешней ссылки")
        elif key in moves and before["source"] == refs[key]:
            continue
        elif key.split("/")[0] not in reviewed:
            errors.append(f"{key}: требуется ревью {(after or before)['source']}")
    require(not errors, "\n".join(errors))
    for k, parts in groups.items():
        for p in parts:
            for edge in p["edges"]:
                edge["source"] = updated[f"{k}/step/{edge['step']:02}"]["source"]
        for i, test in enumerate(parts[-1]["tests"], 1):
            test["source"] = updated[f"{k}/test/{i:02}"]["source"]
        for i, _ in enumerate(parts[-1].get("evidence", []), 1):
            parts[-1]["evidence"][i - 1] = updated[f"{k}/evidence/{i:02}"]["source"]
    return {"connector": revision, "anchors": updated}


def api_contract(member, interface):
    name, method = member.split(".")
    matches = [s for s in interface[name]["members"] if re.search(r"\b" + re.escape(method) + r"\(", s)]
    require(len(matches) == 1, f"Проверьте ссылку на метод {member}")
    result, params = matches[0].split(" " + method + "(", 1)
    return f"{member}({params} → {result}"


def assemble(groups, catalog, settings):
    """Adapt named graph records for the standalone viewer."""
    entries = {i["name"]: i for i in catalog["interfaces"]}
    flows = []
    meta = {}
    for k, parts in groups.items():
        first = parts[0]
        missing = set(first["interfaces"]) - entries.keys()
        require(not missing, f"{k}: нет интерфейсов {missing}")
        meta[k] = {**first, "parts": [f"graph/{k}-{p['part']}.json" for p in parts]}
        nodes = first["nodes"]
        actors = [[a["name"], a["type"], a["kind"]] for a in nodes.values()]
        steps = []
        for p in parts:
            for e in p["edges"]:
                require(
                    e["step"] == len(steps) + 1 and e["from"] in nodes and e["to"] in nodes,
                    f"{k}: шаг {e['step']}",
                )
                if "member" in e:
                    e["contract"] = api_contract(e["member"], entries)
                require(
                    e["kind"] in settings["labels"]
                    and all(e[f].strip() for f in ("label", "description", "contract")),
                    f"{k}: поля шага",
                )
                steps.append(
                    [
                        list(nodes).index(e["from"]),
                        list(nodes).index(e["to"]),
                        e["label"],
                        e["contract"],
                        e["description"],
                        e["source"],
                        e["kind"],
                    ]
                )
        last = parts[-1]
        notes = last["notes"] + ["См. " + ref for ref in last.get("evidence", [])]
        tests = [[t["label"], t["source"]] for t in last["tests"]]
        flows.append(
            {
                "id": k,
                "title": first["title"],
                "lead": first["lead"],
                "group": first["group"],
                "actors": actors,
                "steps": steps,
                "notes": notes,
                "tests": tests,
            }
        )
    data = {
        "rev": ["main", settings["connector"]],
        "sources": SOURCES,
        "flows": flows,
        "catalog": catalog,
        "labels": settings["labels"],
        "captions": settings["captions"],
        "intro": settings["intro"],
    }
    files = render(data, meta)
    for k, parts in groups.items():
        for p in parts:
            files[f"graph/{k}-{p['part']}.json"] = dump(p)
    return files


def validate(files):
    pages = {
        **files,
        **{p: (DOCS / p).read_text("utf8") for p in MANUAL},
        "../../QWEN.md": (ROOT / "QWEN.md").read_text("utf8"),
    }
    paths = {(DOCS / k).resolve() for k in pages}
    for path, text in pages.items():
        dest = DOCS / path
        if path == "index.html":
            continue
        lines = text.splitlines()
        require(
            0 < len(text.encode()) <= 8192
            and 0 < len(lines) <= 400
            and all(len(s.encode("utf-16-le")) <= 800 for s in lines),
            f"{path}: превышены лимиты read_file, {len(text.encode())} байт",
        )
        if path.endswith(".md"):
            for link in re.findall(r"\]\(([^)]+)\)", text):
                if link.startswith(("https://", "#")):
                    continue
                target = (dest.parent / link.split("#")[0]).resolve()
                require(target in paths, f"{path}: битая ссылка {link}")


def sync(args):
    groups = graphs()
    if args.command == "impact":
        impact(args.base, groups, project(groups, raw_catalog(ROOT)))
        return
    reviewed = set(getattr(args, "reviewed", []))
    require(reviewed <= groups.keys(), f"Нет сценариев {reviewed - groups.keys()}")
    settings = read(HERE / "settings.json")
    require(re.fullmatch("[0-9a-f]{40}", settings["connector"]), "Ожидается SHA коннектора")
    lock = refresh(groups, args.connector, reviewed, settings["connector"])
    raw = raw_catalog(ROOT)
    errors = check_coverage(args, groups, raw) if args.command == "check" else []
    files = assemble(groups, project(groups, raw), settings)
    validate(files)
    for folder in ("catalog", "details", "flows", "interfaces"):
        for p in (DOCS / folder).glob("*.md"):
            require(
                p.relative_to(DOCS).as_posix() in files,
                f"Устаревший файл {p}, проверьте его и уберите из набора",
            )
    targets = {DOCS / path: text for path, text in files.items()}
    targets[LOCK] = dump(lock)
    changed = []
    for path, text in targets.items():
        require(path.resolve() == path and path.is_relative_to(ROOT), f"Недопустимый путь {path}")
        if not path.exists() or path.read_text("utf8") != text:
            changed.append(path)
    if args.command == "check" and changed:
        errors.append("Нужна пересборка:\n" + "\n".join(p.relative_to(ROOT).as_posix() for p in changed))
    require(not errors, "\n".join(errors))
    for path in changed:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(targets[path], "utf8", newline="\n")
    print(f"Графов {len(groups)}, ссылок {len(lock['anchors'])}, обновлено файлов {len(changed)}.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ["check", "write"]:
        cmd = commands.add_parser(name)
        cmd.add_argument("--connector", type=Path)
        if name == "write":
            cmd.add_argument("--reviewed", action="append", default=[], metavar="ID")
        else:
            cmd.add_argument("--base", help="Ревизия для сравнения покрытия (в клоне по умолчанию HEAD)")
            notes = cmd.add_mutually_exclusive_group()
            notes.add_argument("--notes", type=Path, help="Файл с текстом описания PR")
            notes.add_argument("--event-file", type=Path, help="Событие pull_request из GitHub Actions")
    commands.add_parser("impact").add_argument("--base", default="HEAD")
    args = parser.parse_args()
    try:
        sync(args)
    except (ValueError, KeyError, TypeError, IndexError, OSError, subprocess.CalledProcessError) as error:
        print("Ошибка проверки карты:", error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    sys.exit(main())
