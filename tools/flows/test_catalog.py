"""Exercise the CLI against an editable source tree without a Git checkout."""

import json
import subprocess
import tempfile
import unittest
from pathlib import Path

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
            check=False,
            timeout=60,
        )
        self.assertEqual(result.returncode, 0, result.stderr.decode("utf-8", "replace"))
        data = json.loads(result.stdout.decode("utf-8"))
        self.assertEqual(set(data), {"interfaces", "routes", "pages", "events", "signals", "methods"})
        return data

    def test_method_declarations_and_spans(self):
        path = self.src / "Sample.cs"
        source = """namespace Example /* hidden */ . Services;
interface IReader { string Read(); }
class Outer {
    class Nested : IReader {
        [Obsolete("metadata")]
        private string Read(
            /* hidden */ string key = "a  // b", // comment
            int limit = 5)
        {
            string Local() => "body";
            return Local();
        }
        private string Read(int id) => "other body";
        string IReader /* comment */ . Read() => Read(0);
    }
}
"""
        path.write_text(source, encoding="utf-8", newline="\r\n")
        methods = self.catalog()["methods"]
        self.assertEqual(len(methods), 3)
        first, second, explicit = methods
        self.assertEqual(
            first,
            {
                "name": "Outer.Nested.Read",
                "helper": True,
                "sub": "Example.Services",
                "ref": "src/Example/Sample.cs:5-12",
                "members": ['private string Read(string key = "a  // b", int limit = 5)'],
                "links": [],
            },
        )
        self.assertEqual(second["name"], first["name"])
        self.assertEqual(second["members"], ["private string Read(int id)"])
        self.assertEqual(second["ref"], "src/Example/Sample.cs:13-13")
        self.assertFalse(explicit["helper"])
        self.assertEqual(explicit["name"], "Outer.Nested.IReader.Read")
        self.assertEqual(explicit["members"], ["string IReader.Read()"])
        path.write_text(source, encoding="utf-8", newline="\n")
        self.assertEqual(self.catalog()["methods"], methods)

    def test_implementation_signature_changes_and_no_namespace(self):
        file = self.src / "Worker.cs"
        source = "class Worker { public T Fetch<T>(T value) where T : class => value; }"
        file.write_text(source, encoding="utf-8")
        (method,) = self.catalog()["methods"]
        self.assertEqual(method["sub"], "Example")
        self.assertEqual(method["members"], ["public T Fetch<T>(T value) where T : class"])
        file.write_text(source.replace("(T value)", "(T value, int count)"), encoding="utf-8")
        (changed,) = self.catalog()["methods"]
        self.assertEqual(changed["members"], ["public T Fetch<T>(T value, int count) where T : class"])

    def test_helper_visibility_and_interface_member_sources(self):
        (self.src / "Api.cs").write_text(
            "public interface IApi {\n void Start() {}\n void Stop();\n void Stop<T>(T item);\n}\n"
            'class Worker { private void Format(string s = "public") {} protected void Work() {} }',
            encoding="utf-8",
        )
        data = self.catalog()
        self.assertEqual([m["helper"] for m in data["methods"]], [False, True, False])
        self.assertEqual(
            data["interfaces"][0]["declarations"],
            [
                {"name": "Start", "ref": "src/Example/Api.cs:2-2"},
                {"name": "Stop", "ref": "src/Example/Api.cs:3-3"},
                {"name": "", "ref": "src/Example/Api.cs:4-4"},
            ],
        )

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
