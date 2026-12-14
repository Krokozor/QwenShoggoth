"""Build views in memory. All edits to the map start in the named JSON parts."""

import json
import re
from html import escape as h
from pathlib import Path

FIELDS = {
    "owner": "Владелец состояния",
    "input": "Вход",
    "output": "Выход",
    "invariant": "Правило",
    "error": "Сбой или отмена",
}


def md(lines):
    return "\n".join(line.rstrip() for line in lines).strip() + "\n"


def compact(obj):
    return json.dumps(obj, ensure_ascii=False, separators=(",", ":"))


def link(label, path):
    return f"[{label}]({path})"


def inline(text):
    return re.sub(r"(projects/<id>/project\.json|\w+<\w+>)", r"`\1`", text)


def heading(g):
    return f"# {g['title']} · `{g['id']}`"


def source(s):
    return "`" + s + "`"


def letter(i):
    return chr(65 + i)


def step_label(step, i, D):
    a, b, title, _, _, _, kind = step
    return f"**{i:02} · {letter(a)} → {letter(b)}** · {D['labels'][kind]} · {title}"


def detail_path(k):
    return f"details/{k}.md"


def role_list(g):
    for i, (name, typ, _) in enumerate(g["actors"]):
        yield f"- **{letter(i)}** {name} · `{typ}`"


def step_table(g, D):
    for i, s in enumerate(g["steps"], 1):
        yield step_label(s, i, D) + "\\"
        yield source(s[3]) + " · " + source(s[5])
        yield ""


def cat_rows(section, item, paths):
    rows = [f"## `{item['name']}`", "", f"`{item['sub']}` · `{item['ref']}`", ""]
    if item.get("results"):
        rows.extend([f"Результаты · `{item['results']}`", ""])
    if item["members"]:
        rows.extend(["```csharp" if section == "methods" else "```", *item["members"], "```", ""])
    if section == "methods":
        rows[:0] = [f'<a name="{item["anchor"]}"></a>', ""]
        rows.extend(f"- [{k} · {step:02}](../{paths[k]})" for k, step in item["steps"])
    rows.extend(f"- {label} · `{ref}`" for label, ref in item["links"])
    return rows + [""]


def mapping(d):
    return "{\n" + ",\n".join("  " + compact(k) + ": " + compact(v) for k, v in d.items()) + "\n }"


BRIEF = {
    "IAgentStore": "Хранит состояние агента, историю, очередь, слои, список дел и вложения. При проверке порядка записи начните с DrainInbox.",
    "IBackgroundJobStore": "Загружает и сохраняет состояние фоновых заданий проекта.",
    "IBackgroundJobType": "Описывает тип фоновой работы и способ исполнения задания.",
    "IBrowserHub": "Управляет вкладками по AgentId, навигацией, действиями на странице и передачей управления человеку.",
    "IEventLog": "Принимает DomainEvent и возвращает записи журнала проекта. Восстановление сигналов внимания использует эти события.",
    "IGitService": "Выполняет команды Git в указанной рабочей копии. Проверяйте результат операции перед изменением состояния карточки.",
    "ILlmClient": "Принимает LlmRequest и CancellationToken. Компонент, который читает поток LlmChunk, должен учитывать сбой во время перечисления.",
    "IProcessRunner": "Запускает процесс с аргументами, рабочей папкой и таймаутом. В самосборке используется для команд сборки и проверки.",
    "IProjectStore": "Загружает проекты и сохраняет их метаданные. Активный контейнер выбирает ProjectRegistry.",
    "IPtyService": "Запускает процесс с псевдотерминалом и связывает операции с владельцем AgentId. Вызовы находятся в `src/Shoggoth.Core/Tools/Shell/PtyTools.cs`.",
    "IShellService": "Выполняет команду через выбранный интерпретатор или запускает отдельный процесс с журналом.",
    "ITaskBoard": "Загружает и сохраняет карточки проекта. Правила смены статуса проверяет KanbanService.",
    "ITaskDescriptionStore": "Хранит версии описания задачи, в том числе результат фоновой переработки.",
    "ITokenCounter": "Запрашивает точное число токенов у сервера. При null вызывающий код использует локальную оценку. Проверка возможности подсчёта находится в `src/Shoggoth.Core/Runtime/AgentCompactionCoordinator.cs`.",
    "ITool": "Содержит описание инструмента. При вызове получает аргументы в JSON и ToolContext, возвращает текст.",
    "IToolRegistry": "Предоставляет определения инструментов и находит обработчик по имени. Проверьте доступность инструмента для конкретного агента.",
}


def render(D, meta):
    files = {}
    flows = {g["id"]: g for g in D["flows"]}
    cat = D["catalog"]
    srcs = dict(zip(D["sources"], D["rev"]))
    paths = {k: "flows/" + meta[k]["slug"] + ".md" for k in flows}
    interfaces = {i["name"]: "interfaces/" + i["name"] + ".md" for i in cat["interfaces"]}
    revs = " · ".join(f"{name.split('/')[-1]} `{sha[:7]}`" for name, sha in srcs.items())
    catalog_titles = {}
    method_pages = {key: [] for key in flows}

    def save(path, text):
        if path in files:
            raise ValueError(f"повторный путь {path}")
        files[path] = text

    def navigation(k):
        return f"[Карта](../INDEX.md) · [Схема](../index.html#{k}) · {revs}"

    def flow_link(k, prefix=""):
        return link(flows[k]["title"], prefix + paths[k])

    def detail_page(g):
        k = g["id"]
        lines = [
            heading(g) + " · Пояснения",
            "",
            navigation(k),
            "",
            link("Участники, контракты и тесты", "../" + paths[k]),
            "",
        ]
        for i, s in enumerate(g["steps"], 1):
            a, b, title, _, desc, ref, _kind = s
            lines.extend(
                [f"## {i:02} · {letter(a)} → {letter(b)} · {title}", "", inline(desc), "", source(ref), ""]
            )
        lines.extend(["## Условия и наблюдения", "", *["- " + v for v in g["notes"]]])
        return md(lines)

    def flow_page(g, parts):
        k = g["id"]
        m = meta[k]
        doc = ["../" + detail_path(k), *["../" + p for p in parts]]
        refs = [
            link("Пояснения и условия", doc[0]),
            *[link("JSON " + str(i), p) for i, p in enumerate(doc[1:], 1)],
        ]
        pages = method_pages[k]
        related = [link(flows[f]["title"], Path(paths[f]).name) for f in m["related"]]
        contracts = [link(n, "../" + interfaces[n]) for n in m["interfaces"]]
        lines = [heading(g), "", navigation(k), "", " · ".join(refs), ""]
        lines.extend([g["lead"], ""])
        lines.extend(f"- **{label}** — {inline(m[f])}" for f, label in FIELDS.items())
        if contracts:
            lines.extend(["", "**Интерфейсы**", "", *["- " + v for v in contracts]])
        lines.extend(
            [
                "",
                "**Рядом**",
                "",
                *["- " + v for v in related],
                "",
                "## Участники",
                "",
                *role_list(g),
                "",
                "## Переходы",
                "",
                "Шаги с условиями обозначают ветви. Пути начинаются в QwenShoggoth, `@` указывает на Shoggoth-Connector.",
                "",
                *step_table(g, D),
                "## Связанные тесты",
                "",
            ]
        )
        for title, ref in g["tests"]:
            lines.append("- " + title + " " + source(ref))
        if pages:
            lines.extend(["", "## Методы C# в диапазонах шагов", ""])
            for steps, name, path in sorted(pages):
                numbers = ", ".join(f"{n:02}" for n in steps)
                lines.append(f"- {numbers} · " + link(name, "../" + path))
        return md(lines)

    def make_flows():
        index = {}
        for k, g in flows.items():
            parts = meta[k]["parts"]
            save(paths[k], flow_page(g, parts))
            save(detail_path(k), detail_page(g))
            index[k] = {
                "doc": paths[k],
                "details": detail_path(k),
                "steps": len(g["steps"]),
                "parts": parts,
                "related": meta[k]["related"],
                "interfaces": meta[k]["interfaces"],
            }
        return index

    def interface_page(item, i):
        name = item["name"]
        lines = [
            f"# {name} · {item['sub']}",
            "",
            f"[Карта](../INDEX.md) · [В браузере](../index.html#catalog/interfaces/{i}) · QwenShoggoth `{D['rev'][0]}`",
            "",
            BRIEF.get(name, ""),
            "",
            f"Объявление в `{item['ref']}`",
            "",
            "## Контракт",
            "",
            "```csharp",
            *item["members"],
            "```",
            "",
            "## Прямые реализации",
            "",
        ]
        lines.extend(f"- `{label}` · `{ref}`" for label, ref in item["links"])
        lines.extend(["", "## Связанные сценарии", ""])
        related = [k for k in flows if name in meta[k]["interfaces"]]
        if related:
            lines.extend("- " + flow_link(k, "../") for k in related)
        else:
            lines.append("Отдельного сценария для этого контракта в срезе нет.")
            lines.append("Общий контекст — " + flow_link("loop", "../") + ".")
        return md(lines)

    def cat_groups():
        for section in ("routes", "pages", "signals", "events", "methods"):
            rows = []
            size = 0
            part_no = 1
            for i, item in enumerate(cat[section], 1):
                if section == "methods":
                    item = {**item, "anchor": f"method-{i}"}
                weight = len(md(cat_rows(section, item, paths)).encode("utf-8")) + 3
                if rows and size + weight > 6750:
                    yield section, f"{section}-{part_no}", f"Часть {part_no}", rows
                    rows = []
                    part_no += 1
                    size = 0
                rows.append(item)
                size += weight
            if rows:
                yield section, f"{section}-{part_no}", f"Часть {part_no}", rows

    def catalog_pages():
        for i, item in enumerate(cat["interfaces"]):
            save(interfaces[item["name"]], interface_page(item, i))
        groups = {}
        for section, key, title, entries in cat_groups():
            path = "catalog/" + key + ".md"
            catalog_titles[path] = f"{entries[0]['name']} … {entries[-1]['name']}"
            groups.setdefault(section, []).append(path)
            lines = [
                f"# {D['captions'][section]} · {title}",
                "",
                f"[Карта](../INDEX.md) · [В браузере](../index.html#catalog/{section}) · QwenShoggoth `{D['rev'][0]}`",
                "",
                D["intro"][section],
                "",
            ]
            for item in entries:
                by_flow = {}
                for flow, step in item.get("steps", []):
                    by_flow.setdefault(flow, []).append(step)
                for flow, steps in by_flow.items():
                    label = f"{item['name']} · {item['ref'].split(':')[-1]}"
                    method_pages[flow].append((steps, label, path + "#" + item["anchor"]))
                lines.extend(cat_rows(section, item, paths))
            save(path, md(lines))
        return groups

    def manifest(index, groups):
        tab = {k: dict(title=flows[k]["title"], **v) for k, v in index.items()}
        keys = {
            "version": "1.1",
            "sources": srcs,
            "entry": "INDEX.md",
            "paths": "Документы указаны от папки graph.json. Пути к коду начинаются в QwenShoggoth, префикс @ обозначает Shoggoth-Connector.",
            "kinds": D["labels"],
            "flows": tab,
            "interfaces": interfaces,
            "catalog": groups,
        }
        return (
            "{\n"
            + ",\n".join(
                " " + compact(k) + ": " + (mapping(v) if isinstance(v, dict) else compact(v))
                for k, v in keys.items()
            )
            + "\n}\n"
        )

    def index_page(groups):
        lines = [
            "# QwenShoggoth · движение данных",
            "",
            revs,
            "",
            "Сначала выберите сценарий. Его карточка содержит границы, владельца состояния, последовательность вызовов, сигнатуры, строки кода и связанные тесты. Подробности и условия ветвления открываются из карточки.",
            "",
            "**Начать с сообщения** · [Чат → агент](flows/agent-turn.md) → [Цикл генерации](flows/agent-loop.md) → [Аренда слота](flows/slot-manager.md) → [Запрос модели](flows/inference.md).",
            "",
            "**Разобрать сбой** · [Смена режима повтора внутри хода](details/retry.md) · [Сигнал после перезапуска](details/attention.md) · [Запись истории и восстановление](details/state.md).",
            "",
            "[Схемы в браузере](index.html) · [Граф JSON](graph.json) · [Формат и чтение](FORMAT.md) · [Тесты по файлам](TESTS.md) · [Проверки](CHECKS.md)\n\n[Инструкция для Qwen](../../QWEN.md) · [Синхронизация с кодом](SYNC.md) · [Покрытие в PR](COVERAGE.md) · [Ревью ботом](SEMANTIC.md)",
            "",
            "Пути в ссылках отсчитываются от открытого файла. В ссылках на код `src/` и `tests/` начинаются в QwenShoggoth. Начальный `@` указывает на корень Shoggoth-Connector.",
            "",
        ]
        group = None
        for i, (k, g) in enumerate(flows.items(), 1):
            if g["group"] != group:
                group = g["group"]
                lines.extend(["", "## " + group, ""])
            lines.append(f"{i}. {flow_link(k)} · `{k}` · {len(g['steps'])} шагов")
        lines.extend(["", "## Интерфейсы C#", ""])
        for a in range(0, len(interfaces), 4):
            lines.append(" · ".join(link(n, interfaces[n]) for n in list(interfaces)[a : a + 4]) + "  ")
        lines.extend(["", "## Другие точки входа", ""])
        for section, files in groups.items():
            lines.append("- **" + D["captions"][section] + "**")
            lines.extend("  - " + link(catalog_titles[p], p) for p in files)
        lines.extend(
            [
                "",
                "## Проверка актуальности",
                "",
                "Запустите `python tools/flows/sync.py check`. Сверьте поведение и проверки в рабочей копии. Ссылки HTML ведут в main и могут расходиться с вашей веткой.",
                "",
            ]
        )
        lines.extend(f"- {repo} · `{sha}`" for repo, sha in srcs.items())
        return md(lines)

    def static_flow(g):
        k = g["id"]
        yield f'<article class="card pad" id="{k}"><h2>{h(g["title"])}</h2>'
        yield f'<p>{h(g["lead"])}</p><p><a href="{paths[k]}">Карточка Markdown</a></p>'
        yield '<div class="facts">'
        for f, label in FIELDS.items():
            yield f"<p><b>{label}</b> — {h(meta[k][f])}</p>"
        yield "</div><ol>"
        for i, (a, b, title, call, desc, ref, kind) in enumerate(g["steps"], 1):
            a, b = g["actors"][a], g["actors"][b]
            yield f'<li data-transition="{k}.{i}"><h3>{h(title)}</h3>'
            yield f"<p>{h(a[0])} ({h(a[1])}) → {h(b[0])} ({h(b[1])}) · {D['labels'][kind]}</p>"
            yield f"<code>{h(call)}</code>"
            yield f"<p>{h(desc)}</p>"
            yield f'<code class="thin">{h(ref)}</code></li>'
        yield "</ol><h3>Условия и наблюдения</h3>"
        for s in g["notes"]:
            yield f"<p>{h(s)}</p>"
        yield "<h3>Связанные тесты</h3>"
        for t, r in g["tests"]:
            yield f"<p>{h(t)} <code>{h(r)}</code></p>"
        yield '<a href="#home">↑ К оглавлению</a></article>'

    def static_content():
        yield '<div id="home" class="plain"><h1>QwenShoggoth · движение данных</h1>'
        yield '<p><a href="INDEX.md">Оглавление Markdown</a> · <a href="graph.json">Граф JSON</a> · <a href="FORMAT.md">Формат данных</a></p>'
        yield f"<p>QwenShoggoth main · Shoggoth-Connector {D['rev'][1][:7]}. Префикс @ указывает на второй репозиторий.</p>"
        yield '<nav aria-label="Сценарии"><ol>'
        for k, g in flows.items():
            yield f'<li><a href="#{k}">{h(g["title"])}</a></li>'
        yield '</ol><a href="#catalog">Справочник кода</a></nav>'
        for g in flows.values():
            yield from static_flow(g)
        yield '<section id="catalog"><h2>Справочник кода</h2>'
        for key, items in cat.items():
            yield f"<h3>{D['captions'][key]}</h3><p>{h(D['intro'][key])}</p>"
            for item in items:
                yield f'<section class="card pad"><h3>{h(item["name"])}</h3>'
                yield f"<p><code>{h(item['sub'])}</code> · <code>{h(item['ref'])}</code></p>"
                if item.get("results"):
                    yield f"<p>{h(item['results'])}</p>"
                for s in item["members"]:
                    yield f'<code class="member">{h(s)}</code>'
                for flow, step in item.get("steps", []):
                    yield f'<a href="#{flow}">{flow} · {step:02}</a>'
                for n, r in item["links"]:
                    yield f"<p>{h(n)} · <code>{h(r)}</code></p>"
                yield "</section>"
        yield '<p><a href="#home">↑ К оглавлению</a></p></section></div>'

    def html_page():
        template = Path(__file__).with_name("template.html").read_text("utf8")
        values = {
            "CONTENT": "\n".join(static_content()),
            "DATA": json.dumps(D, ensure_ascii=False, indent=1).replace("<", r"\u003c"),
            "CONNECTOR": D["rev"][1][:7],
            "nex": mapping({k: meta[k]["related"] for k in flows}),
            "flowDocs": mapping(paths),
        }
        return re.sub(r"%%(\w+)%%", lambda m: values[m[1]], template)

    def test_index():
        lines = [
            "# Где проверяется поведение",
            "",
            "[Карта](INDEX.md) · [Проверки документации](CHECKS.md) · " + revs,
            "",
            "Каждая ссылка справа открывает сценарий с пояснением, что проверяется в указанном диапазоне. Один диапазон может включать несколько тестов.",
            "",
            "## Вопросы для ревью",
            "",
            "- [Сигналы](details/attention.md). Что увидит оператор, если сравнить окончание хода с активным потомком и восстановление из того же журнала? Учитывайте отметку прочтения в браузере.",
            "- [Повторы](details/retry.md). В какой момент должна вступать в силу смена режима? При одинаковой серии сбоев сравните число попыток до и после изменения RetryMode в паузе.",
            "",
            "Это вопросы для сквозной проверки. Решение о желаемом поведении остаётся за мейнтейнером.",
            "",
            "## Диапазоны исходного кода",
            "",
            "Пути начинаются в QwenShoggoth. Символ `@` обозначает Shoggoth-Connector.",
            "",
        ]
        refs = [(r, k) for k, g in flows.items() for _, r in g["tests"]]
        for ref, k in sorted(
            refs, key=lambda t: (t[0].split(":")[0], int(t[0].split(":")[1].split("-")[0]))
        ):
            lines.append(f"- `{ref}` → " + link(k, paths[k]))
        return md(lines)

    groups = catalog_pages()
    index = make_flows()
    save("graph.json", manifest(index, groups))
    save("INDEX.md", index_page(groups))
    save("TESTS.md", test_index())
    save("index.html", html_page())
    return files
