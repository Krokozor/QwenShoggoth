"""Black-box checks on a disposable checkout, with actual code anchors."""

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


class FlowTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        for folder in (
            "tools/flows",
            "docs/flows",
            "src",
            "tests",
            "tools/Shoggoth.Watchdog",
            "tools/Shoggoth.Launcher",
            "tools/Shoggoth.Harness",
        ):
            if (ROOT / folder).exists():
                shutil.copytree(
                    ROOT / folder,
                    self.root / folder,
                    ignore=shutil.ignore_patterns("obj", "bin", "__pycache__", "node_modules"),
                )
        for file in ("QWEN.md", "tools/Convert-ZipToGit.ps1"):
            shutil.copyfile(ROOT / file, self.root / file)
        self.docs = self.root / "docs/flows"
        self.graph = self.docs / "graph/retry-1.json"
        self.client = self.root / "src/Shoggoth.Core/Llm/RetryingLlmClient.cs"

    def run_sync(self, *args, ok=True):
        proc = subprocess.run(
            [sys.executable, "-B", "tools/flows/sync.py", *args],
            cwd=self.root,
            env={
                **os.environ,
                "PYTHONIOENCODING": "cp1251",
                "GITHUB_STEP_SUMMARY": str(self.root / "summary.md"),
            },
            encoding="utf-8",
            capture_output=True,
            check=False,
        )
        self.assertEqual(proc.returncode, 0 if ok else 1, proc.stdout + proc.stderr)
        return proc.stdout + proc.stderr

    def test_method_index_tracks_implementations_across_flows(self):
        manifest = json.loads((self.docs / "graph.json").read_text("utf8"))
        self.assertIn("methods", manifest["catalog"].keys())
        pages = manifest["catalog"]["methods"]
        label = "RetryingLlmClient.StreamAsync"
        entries = [(p, (self.docs / p).read_text("utf8")) for p in pages]
        page, text = next((p, t) for p, t in entries if f"## `{label}`" in t)
        block = text.split(f"## `{label}`")[1].split("\n## ")[0]
        self.assertIn("IAsyncEnumerable<LlmChunk> StreamAsync(", block)
        for key, step in [("retry", "03"), ("inference", "13")]:
            path = manifest["flows"][key]["doc"]
            self.assertIn(f"[{key} · {step}](../{path})", block)
            self.assertIn(f"](../{page}#method-", (self.docs / path).read_text("utf8"))
        html = (self.docs / "index.html").read_text("utf8")
        raw = html.split('<script id="data" type="application/json">')[1].split("</script>")[0]
        methods = json.loads(raw)["catalog"]["methods"]
        method = next(m for m in methods if m["name"] == label)
        self.assertIn(["retry", 3], method["steps"])
        self.assertIn(["inference", 13], method["steps"])
        self.assertIn(
            ["retry", 5], next(m["steps"] for m in methods if m["name"] == "AgentSupervisor.CanRetryTurn")
        )

    def test_method_signature_change_outside_anchored_lines(self):
        path = "src/Shoggoth.Core/Probe.cs"
        owner = self.root / path
        source = """class Probe {
    void Outside() {}
    int Decide()
    {
        return 1;
    }
    int Decide(int n) => n;
    void OutsideAfter() {}
}"""
        owner.write_text(source, "utf8")
        graph = json.loads(self.graph.read_text("utf8"))
        graph["edges"][0]["source"] = path + ":5-7"
        self.graph.write_text(json.dumps(graph, ensure_ascii=False), "utf8")
        self.run_sync("write", "--reviewed", "retry")
        owner.write_text(source.replace("int Decide()", "long Decide()"), "utf8")
        msg = self.run_sync("check", ok=False)
        self.assertIn("catalog/methods-", msg)
        self.run_sync("write")
        self.run_sync("check")
        results = "".join(p.read_text("utf8") for p in (self.docs / "catalog").glob("methods-*.md"))
        self.assertEqual(results.count("## `Probe.Decide`"), 2)
        self.assertIn("long Decide()", results)
        self.assertNotIn("Probe.Outside", results)
        card = (self.docs / "flows/retry-policy.md").read_text("utf8")
        links = re.findall(r"\[(Probe\.Decide[^\]]*)\]\(\.\./([^#]+)#(method-\d+)\)", card)
        self.assertEqual(len(links), 2)
        self.assertEqual(len({name for name, _, _ in links}), 2)
        destinations = set()
        for _, page, anchor in links:
            doc = (self.docs / page).read_text("utf8")
            entry = doc.split(f'<a name="{anchor}"></a>')[1].split("<a name=")[0]
            self.assertIn("Probe.Decide", entry)
            destinations.add(entry)
        self.assertEqual(len(destinations), 2)

    def test_move_without_accepting_behavior(self):
        before = json.loads(self.graph.read_text("utf8"))["edges"][2]["source"]
        file, span = before.split(":")
        start, stop = map(int, span.split("-"))
        self.client.write_bytes(b"// Header\n" + self.client.read_bytes())
        msg = self.run_sync("check", ok=False)
        self.assertIn("retry/step/03", msg)
        self.run_sync("write")
        self.assertEqual(
            f"{file}:{start + 1}-{stop + 1}", json.loads(self.graph.read_text("utf8"))["edges"][2]["source"]
        )
        self.run_sync("check")

    def test_logic_change_without_signature_change(self):
        text = self.client.read_text("utf8").replace("&& !yieldedAny", "&& yieldedAny")
        self.client.write_text(text, "utf8")
        lock = self.root / "tools/flows/anchors.json"
        before = lock.read_bytes()
        msg = self.run_sync("write", ok=False)
        self.assertIn("retry/step/03", msg)
        self.assertEqual(before, lock.read_bytes())
        self.assertIn("inference/step/13", msg)
        remaining = self.run_sync("write", "--reviewed", "retry", ok=False)
        self.assertIn("inference/step/13", remaining)
        self.assertNotIn("retry/step/03", remaining)
        self.assertEqual(before, lock.read_bytes())
        self.run_sync("write", "--reviewed", "retry", "--reviewed", "inference")
        self.assertNotEqual(before, lock.read_bytes())
        self.run_sync("check")

    def test_stale_markdown_and_html(self):
        for name in ("flows/retry-policy.md", "index.html"):
            (self.docs / name).write_text("stale", "utf8")
        msg = self.run_sync("check", ok=False)
        self.assertIn("flows/retry-policy.md", msg)
        self.assertIn("index.html", msg)
        self.run_sync("write")
        self.run_sync("check")

    def test_explicit_correction_is_not_moved_back(self):
        data = json.loads(self.graph.read_text("utf8"))
        edge = data["edges"][2]
        start, stop = map(int, edge["source"].split(":")[1].split("-"))
        edge["source"] = edge["source"].split(":")[0] + f":{start + 1}-{stop + 1}"
        self.graph.write_text(json.dumps(data, ensure_ascii=False, indent=1), "utf8")
        self.run_sync("write", ok=False)
        self.run_sync("write", "--reviewed", "retry")
        self.assertEqual(edge["source"], json.loads(self.graph.read_text("utf8"))["edges"][2]["source"])
        self.run_sync("check")

    def test_generated_method_and_stale_external_reference(self):
        iface = self.client.with_name("ILlmClient.cs")
        iface.write_text(iface.read_text("utf8").replace("LlmRequest request", "LlmRequest prompt"), "utf8")
        self.run_sync("write", "--reviewed", "inference")
        for path in ["interfaces/ILlmClient.md", "flows/agent-loop.md", "flows/inference.md", "index.html"]:
            self.assertIn("StreamAsync(LlmRequest prompt", (self.docs / path).read_text("utf8"))
        self.run_sync("check")
        graph = self.docs / "graph/connector-1.json"
        data = json.loads(graph.read_text("utf8"))
        edge = next(e for e in data["edges"] if e["source"].startswith("@"))
        edge["source"] = "@other.mjs:5"
        graph.write_text(json.dumps(data, ensure_ascii=False, indent=1), "utf8")
        self.assertIn("--connector", self.run_sync("write", "--reviewed", "connector", ok=False))

    def test_manual_links_and_size(self):
        manual = self.docs / "SYNC.md"
        manual.write_text("[Broken](removed.md)\n", "utf8")
        self.assertIn("removed.md", self.run_sync("check", ok=False))
        manual.write_text("x" * 401, "utf8")
        self.assertIn("read_file", self.run_sync("write", ok=False))

    def test_invalid_graph(self):
        data = json.loads(self.graph.read_text("utf8"))
        data["edges"][0]["to"] = "missing"
        self.graph.write_text(json.dumps(data, ensure_ascii=False, indent=1), "utf8")
        self.assertIn("retry", self.run_sync("write", ok=False))

    def test_connector_must_match_pinned_sources(self):
        other = self.root / "other"
        other.mkdir()

        def git(*args):
            return (
                subprocess.check_output(["git", "-c", "core.autocrlf=false", *args], cwd=other)
                .decode()
                .strip()
            )

        git("init", "--quiet")
        settings = self.root / "tools/flows/settings.json"
        config = json.loads(settings.read_text("utf8"))
        lock = json.loads((settings.parent / "anchors.json").read_text("utf8"))
        ids = set()
        for key, entry in lock["anchors"].items():
            ref = entry["source"]
            if ref.startswith("@"):
                path = other / ref[1:].split(":")[0]
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"// line\n" * 1300)
                ids.add(key.split("/")[0])
        git("add", ".")
        git(
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.org",
            "-c",
            "commit.gpgsign=false",
            "commit",
            "-qm",
            "fixture",
        )
        config["connector"] = git("rev-parse", "HEAD")
        settings.write_text(json.dumps(config), "utf8")
        args = ["write", "--connector", str(other)]
        for flow in sorted(ids):
            args.extend(["--reviewed", flow])
        self.run_sync(*args)
        path.write_bytes(b"// changed\n" * 1300)
        git("add", ".")
        self.assertIn(path.name, self.run_sync(*args, ok=False))

    def init_repo(self):
        def git(*args):
            subprocess.run(["git", *args], cwd=self.root, check=True, capture_output=True)

        git("init", "--quiet")
        git("add", "src", "tests")
        git(
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.org",
            "-c",
            "commit.gpgsign=false",
            "commit",
            "-m",
            "base",
        )
        return git

    def test_check_new_committed_and_local_method_with_scoped_exception(self):
        git = self.init_repo()
        path = self.root / "src/Shoggoth.Core/UnmappedPolicy.cs"
        path.write_text("internal class UnmappedPolicy { static bool IsReady(int n) => n == 0; }", "utf8")
        msg = self.run_sync("check", ok=False)
        self.assertIn("UnmappedPolicy.IsReady", msg)
        key = re.search(r"Flow-Exception: ([a-f0-9]{16})", msg)[1]
        git("add", "src")
        git(
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.org",
            "-c",
            "commit.gpgsign=false",
            "commit",
            "-m",
            "committed change",
        )
        notes = f"Flow-Exception: {key} | Приватный предикат, границы данных те же."
        event = self.root / "event.json"
        event.write_text(json.dumps({"pull_request": {"body": notes}}), "utf8")
        args = ["check", "--base", "HEAD^", "--event-file", str(event)]
        self.assertIn("Влияние на документацию", self.run_sync(*args, ok=False))
        body = "## Влияние на документацию\nРазбиение локального условия.\n" + notes
        event.write_text(json.dumps({"pull_request": {"body": body}}), "utf8")
        self.assertIn(f"Исключение {key}", self.run_sync(*args))
        self.assertIn(f"Исключение {key}", (self.root / "summary.md").read_text("utf8"))
        event.write_text(notes, "utf8")
        self.assertIn(
            "устаревший", self.run_sync("check", "--base", "HEAD", "--notes", str(event), ok=False)
        )

    def test_new_route_requires_a_step_even_after_write(self):
        self.init_repo()
        path = self.root / "src/Shoggoth.Core/Probe.cs"
        path.write_text('app.MapGet("/unmapped", () => "ok");', "utf8")
        self.run_sync("write")
        self.assertIn("GET /unmapped", self.run_sync("check", "--base", "HEAD", ok=False))
        graph = json.loads(self.graph.read_text("utf8"))
        graph["edges"][0]["source"] = "src/Shoggoth.Core/Probe.cs:1"
        self.graph.write_text(json.dumps(graph, ensure_ascii=False), "utf8")
        self.run_sync("write", "--reviewed", "retry")
        self.assertIn("Добавлено связей", self.run_sync("check", "--base", "HEAD"))

    def test_impact_covers_new_files(self):
        self.init_repo()
        self.client.write_bytes(b"// Header\n" + self.client.read_bytes())
        (self.root / "src/NoMap.cs").write_text("class NoMap {}", "utf8")
        msg = self.run_sync("impact", "--base", "HEAD")
        self.assertIn("retry", msg)
        self.assertIn("src/NoMap.cs", msg)


if __name__ == "__main__":
    unittest.main()
