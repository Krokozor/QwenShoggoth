"""Verify code anchors and rebuild the flow map. Run from any directory."""

import argparse
from collections import defaultdict
import json
from pathlib import Path
import re
import subprocess
import sys

sys.dont_write_bytecode = True

from anchors import inspect_refs, parse_ref
from render import FIELDS, render

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
DOCS = ROOT / "docs/flows"
LOCK = HERE / "anchors.json"
MANUAL = ["SYNC.md", "FORMAT.md", "CHECKS.md"]
SOURCES = ["Krokozor/QwenShoggoth", "tnag700/Shoggoth-Connector"]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def dump(obj):
    return json.dumps(obj, ensure_ascii=False, indent=1) + "\n"


def graphs():
    """Part one owns metadata. The last part holds tests and observations."""
    groups = defaultdict(list)
    for path in (DOCS / "graph").glob("*.json"):
        row = read(path)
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


def methods_for_steps(groups, methods):
    """Match source spans, not call names. One step can cover several declarations."""
    spans = defaultdict(list)
    for flow, parts in groups.items():
        for part in parts:
            for edge in part["edges"]:
                external, path, start, stop = parse_ref(edge["source"])
                if not external and path.endswith(".cs"):
                    spans[path].append((start, stop, flow, edge["step"]))

    selected = []
    for method in methods:
        path = method["ref"].split(":")[0]
        if path not in spans:
            continue
        _, _, start, stop = parse_ref(method["ref"])
        steps = [[flow, step] for a, b, flow, step in spans[path] if start < b and a < stop]
        if steps:
            selected.append({**method, "steps": steps})
    return sorted(selected, key=lambda m: (m["name"].casefold(), m["sub"], m["ref"]))


def extract(groups):
    raw = subprocess.check_output(
        ["pwsh", "-NoProfile", "-NonInteractive", "-File", str(HERE / "catalog.ps1"), "-Root", str(ROOT)]
    )
    catalog = json.loads(raw.decode("utf-8-sig"))
    catalog["methods"] = methods_for_steps(groups, catalog["methods"])
    return catalog


def impact(base, groups, catalog):
    """Include added, untracked and removed files, even if they have no known mapping."""
    roots = ["src", "tests", "tools", "config"]
    paths = git_paths("diff", "--name-only", "--no-renames", "-z", "--end-of-options", base, "--", *roots)
    paths.update(git_paths("ls-files", "-z", "--others", "--exclude-standard", "--", *roots))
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
            dict(
                id=k,
                title=first["title"],
                lead=first["lead"],
                group=first["group"],
                actors=actors,
                steps=steps,
                notes=notes,
                tests=tests,
            )
        )
    data = dict(
        rev=["main", settings["connector"]],
        sources=SOURCES,
        flows=flows,
        catalog=catalog,
        labels=settings["labels"],
        captions=settings["captions"],
        intro=settings["intro"],
    )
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
        impact(args.base, groups, extract(groups))
        return
    reviewed = set(getattr(args, "reviewed", []))
    require(reviewed <= groups.keys(), f"Нет сценариев {reviewed - groups.keys()}")
    settings = read(HERE / "settings.json")
    require(re.fullmatch("[0-9a-f]{40}", settings["connector"]), "Ожидается SHA коннектора")
    lock = refresh(groups, args.connector, reviewed, settings["connector"])
    files = assemble(groups, extract(groups), settings)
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
        raise ValueError("Нужна пересборка:\n" + "\n".join(p.relative_to(ROOT).as_posix() for p in changed))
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
