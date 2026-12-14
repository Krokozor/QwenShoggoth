"""Contract of the graph coverage gate, independently of Roslyn and Git."""

import re
import unittest

from completeness import compare, inventory


def graph(*names, source="src/A.cs:10-15", interfaces=()):
    return {key: [{"interfaces": interfaces, "edges": [{"source": source, "step": 1}]}] for key in names}


def method(ref="src/A.cs:4-6", signature="private void Go()"):
    return {
        "name": "A.Go",
        "helper": not signature.startswith("public"),
        "sub": "Core",
        "ref": ref,
        "members": [signature],
        "links": [],
    }


def methods(*rows, flows=None):
    return inventory({"methods": rows}, flows or {}, {"src/A.cs"})


def token(failures):
    return re.search(r"Flow-Exception: ([a-f0-9]{16})", "\n".join(failures))[1]


class CoverageTests(unittest.TestCase):
    def test_baseline_does_not_hide_unmapped_overload_in_same_file(self):
        old = methods(method())
        report, errors = compare(old, methods(method("src/A.cs:12-13"), flows=graph("x")))
        self.assertFalse(errors)
        self.assertIn("A.Go", "\n".join(report))
        report, errors = compare(
            old, methods(method("src/A.cs:31-33"), method(signature="private void Go(int a)"))
        )
        self.assertEqual(len(errors), 1)
        self.assertIn("Go(int a)", errors[0])
        self.assertIn("исторических пробелов 1", "\n".join(report))

    def test_lost_last_flow_is_blocking_and_step_numbers_are_not_identity(self):
        base = methods(method("src/A.cs:6-10"), flows=graph("retry", "llm"))
        changed = graph("llm")
        changed["llm"][0]["edges"][0]["step"] = 5
        report, errors = compare(base, methods(method("src/A.cs:15-19"), flows=changed))
        self.assertFalse(errors)
        self.assertIn("retry", "\n".join(report))
        _, errors = compare(base, methods(method(), flows=graph("llm")))
        self.assertIn("A.Go", errors[0])
        self.assertNotIn("Flow-Exception", errors[0])
        self.assertFalse(compare(base, {})[1])

    def test_scope_and_expiry_of_exception(self):
        new = methods(method())
        key = token(compare({}, new)[1])
        note = f"Flow-Exception: {key} | Форматирование строки внутри существующего шага"
        self.assertFalse(compare({}, new, note)[1])
        self.assertTrue(compare(new, new, note)[1])
        for bad in (
            note + "\n" + note,
            note.replace(key, "*"),
            note.split("|")[0],
            note.split("|")[0] + "| x",
        ):
            self.assertTrue(compare({}, new, bad)[1])
        _, errors = compare({}, methods(method(), method(signature="private void Go(int a)")), note)
        self.assertEqual(len(errors), 1)
        self.assertIn("Go(int a)", errors[0])
        self.assertNotIn("Flow-Exception", compare({}, methods(method(signature="public void Go()")))[1][0])

    def test_boundaries_and_new_files_without_a_method(self):
        for kind in ("routes", "pages", "interfaces", "signals", "events"):
            item = {"name": "Other", "ref": "src/A.cs:3", "links": [], "members": [], "declarations": []}

            def view(flows, kind=kind, item=item):
                return inventory({kind: [item]}, flows, {"src/A.cs"})

            _, errors = compare({}, view(graph("x")))
            self.assertEqual(len(errors), 1, kind)
            self.assertNotIn("Flow-Exception", errors[0])
            direct = compare({}, view(graph("x", source="src/A.cs:3")))[1]
            self.assertEqual(bool(direct), kind == "interfaces")
            if kind == "interfaces":
                self.assertFalse(compare({}, view(graph("x", interfaces=["Other"])))[1])
            if kind in ("events", "signals"):
                item["links"] = [["used", "src/A.cs:12"]]
                self.assertFalse(compare({}, view(graph("x")))[1])
        rows = inventory({}, {}, {"src/New.js", "src/Types.cs", "src/x.png"})
        self.assertEqual(len(compare({}, rows)[1]), 2)
        self.assertFalse(compare({}, inventory({}, graph("x"), {"src/A.cs"}))[1])

    def test_removing_last_method_does_not_create_new_file(self):
        self.assertFalse(compare(methods(method()), inventory({}, {}, {"src/A.cs"}))[1])

    def test_member_requires_own_step_even_on_documented_interface(self):
        flows = graph("llm", interfaces=["IA"])

        def view(members):
            entry = {
                "ref": "src/Api.cs:1-5",
                "name": "IA",
                "members": members,
                "declarations": [
                    {"name": sig.split("(")[0].split()[-1], "ref": f"src/Api.cs:{i}"}
                    for i, sig in enumerate(members, 2)
                ],
            }
            return inventory({"interfaces": [entry]}, flows, {"src/Api.cs"})

        old = view(["int A()"])
        members = ["int A()", "int Reset()"]
        self.assertIn("Reset()", compare(old, view(members))[1][0])
        step = flows["llm"][0]["edges"][0]
        step["source"] = "src/Api.cs:1-5"
        step["member"] = "IA.A"
        self.assertIn("Reset()", compare(old, view(members))[1][0])
        step["member"] = "IA.Reset"
        self.assertFalse(compare(old, view(members))[1])
        del step["member"]
        step["source"] = "src/Api.cs:3"
        self.assertFalse(compare(old, view(members))[1])

    def test_new_interface_member_and_pr_heading(self):
        def view(members):
            entry = {
                "ref": "src/Api.cs:1-3",
                "name": "IA",
                "members": members,
                "declarations": [{"name": "", "ref": "src/Api.cs:2"} for _ in members],
            }
            return inventory({"interfaces": [entry]}, {}, {"src/Api.cs"})

        old = view(["int A()"])
        _, errors = compare(old, view(["int A()", "int B()"]))
        self.assertIn("int B()", "\n".join(errors))
        heading = "## Влияние на документацию\n"
        for text in ("", heading + "<!-- подсказка -->", heading + "\n## Тесты\nпрошли тесты"):
            self.assertTrue(compare({}, {}, text, require_impact=True)[1])
        self.assertFalse(
            compare({}, {}, heading + "Исправлено описание retry, шаг 2.", require_impact=True)[1]
        )
