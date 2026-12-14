"""Exercise the CLI against an editable source tree without a Git checkout."""

import json
from pathlib import Path
import subprocess
import tempfile
import unittest


SCRIPT = Path(__file__).with_name("catalog.ps1").resolve()


class CatalogTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / "тест проекта"
        self.src = self.root / "src" / "Example"
        self.src.mkdir(parents=True)

    def catalog(self):
        result = subprocess.run(
            ["pwsh", "-NoProfile", "-File", str(SCRIPT), "-Root", str(self.root)],
            capture_output=True,
            timeout=60,
        )
        self.assertEqual(result.returncode, 0, result.stderr.decode("utf-8", "replace"))
        data = json.loads(result.stdout.decode("utf-8"))
        self.assertEqual(set(data), {"interfaces", "routes", "pages", "events", "signals"})
        return data

    def test_api_change_and_new_interface(self):
        api = self.src / "Api.cs"
        source = """app.MapPost("/old", (Input request) => Results.Ok(request));
public record Input(List<Child> Entries);
public record Child(int Value);
public interface ITest { int Size(); }
public class Worker : Base, ITest { public int Size() => 3; }
"""
        api.write_text(source, encoding="utf-8")
        before = self.catalog()
        self.assertEqual(before["interfaces"][0]["links"], [["Worker", "src/Example/Api.cs:5"]])
        self.assertEqual(before["routes"][0]["name"], "POST /old")
        api.write_text(
            source.replace("/old", "/new").replace("int ", "long ")
            + "public interface IExtra { string Title { get; } }",
            encoding="utf-8",
        )
        after = self.catalog()
        self.assertEqual([x["name"] for x in after["interfaces"]], ["IExtra", "ITest"])
        self.assertEqual(after["interfaces"][1]["members"], ["long Size()"])
        (route,) = after["routes"]
        self.assertEqual(route["name"], "POST /new")
        self.assertEqual(route["members"], ["Input(List<Child> Entries)", "Child(long Value)"])
        self.assertEqual(route["links"][1], ["Child", "src/Example/Api.cs:3-3"])
        self.assertEqual(route["results"], "Ok")

    def test_references_and_line_endings(self):
        (self.src / "Domain.cs").write_text(
            'public static class DomainEventTypes { public const string Asked = "decision.asked"; }\n'
            "public record TestEvent(string Text) : AgentEvent;\n",
            encoding="utf-8",
        )
        (self.src / "obj").mkdir()
        (self.src / "obj" / "Noise.cs").write_text("public interface INoise {}", encoding="utf-8")
        page = self.src / "A.razor"
        page.write_text('@page "/тест"\n@inject IClock Clock\n', encoding="utf-8")
        observer = self.src / "Observer.cs"
        source = '// TestEvent\nvar kind = DomainEventTypes.Asked;\nvar msg = new TestEvent("Да");\n'
        observer.write_text(source, encoding="utf-8", newline="\r\n")
        before = self.catalog()
        self.assertEqual(before["interfaces"], [])
        self.assertEqual(before["pages"][0]["members"], ["IClock"])
        self.assertEqual(before["pages"][0]["name"], "/тест")
        self.assertEqual(before["events"][0]["links"], [["Observer.cs · 2", "src/Example/Observer.cs:2"]])
        self.assertEqual(before["signals"][0]["links"], [["Observer.cs · 3", "src/Example/Observer.cs:3"]])
        observer.write_text(source, encoding="utf-8", newline="\n")
        self.assertEqual(self.catalog(), before)
        observer.write_text("", encoding="utf-8")
        self.assertEqual(self.catalog()["signals"][0]["links"], [])

    def test_socket_contract_from_helper_and_anonymous_response(self):
        (self.src / "Host.cs").write_text(
            """
public class Host {
    void Register(WebApplication app) {
        app.Map("/ws/example", (HttpContext http) => {
            http.Response.StatusCode = StatusCodes.Status409Conflict;
            Receive();
        });
        app.MapGet("/summary", () => Results.Json(items.Select(i => new { i.Id, text = i.Value }).ToArray()));
    }
    void Receive() { var value = JsonSerializer.Deserialize<Input>("{}"); }
    private record Input(string Command);
}
""",
            encoding="utf-8",
        )
        socket, summary = self.catalog()["routes"]
        self.assertEqual(socket["name"], "WS /ws/example")
        self.assertEqual(socket["members"], ["Input(string Command)"])
        self.assertEqual(socket["results"], "WebSocket · HTTP 409")
        self.assertEqual(summary["members"], ["{ Id, text }[]"])


if __name__ == "__main__":
    unittest.main()
