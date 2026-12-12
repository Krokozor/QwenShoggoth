// Минимальный MCP stdio-сервер для герметичных тестов McpClient
// (идея QP mcp_test_server.py, но на C# — без внешней зависимости python).
//
// Режимы (--mode):
//   default — initialize/tools/list/tools/call (echo, add, fail);
//   notify  — перед КАЖДЫМ ответом шлёт уведомление (клиент обязан матчить по id);
//   chatty  — 200 строк stderr (~12 КБ > pipe buffer) и висит: handshake timeout,
//             stderr-pump, kill-дерево (урок QP: без pump сервер виснет навсегда);
//   hang    — не отвечает ничего (чистый таймаут handshake);
//   exit    — после tools/list выходит с кодом 3 (событие ProcessExited).
//
// Тулзы: echo(text) → "echo: …"; add(a,b) → "sum: a+b" (ТРЕБУЕТ чисел: если клиент
// стрингифицирует аргументы —GetValue<int> бросит, и тест поймает регрессию);
// fail(message) → isError:true.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var mode = "default";
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--mode")
    {
        mode = args[i + 1];
    }
}

if (mode == "chatty")
{
    for (var i = 0; i < 200; i++)
    {
        Console.Error.WriteLine($"chatty stderr line {i}: {new string('x', 50)}");
    }

    Thread.Sleep(TimeSpan.FromMinutes(10));
    return;
}

if (mode == "hang")
{
    Thread.Sleep(TimeSpan.FromMinutes(10));
    return;
}

var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
{
    AutoFlush = true,
};

while (reader.ReadLine() is { } line)
{
    JsonObject? request;
    try
    {
        request = JsonNode.Parse(line) as JsonObject;
    }
    catch (JsonException)
    {
        continue;
    }

    if (request is null)
    {
        continue;
    }

    var method = request["method"]?.GetValue<string>();
    var id = request["id"];

    if (mode == "notify" && method is not null)
    {
        Write(writer, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/message",
            ["params"] = new JsonObject { ["level"] = "info", ["data"] = "pre-response noise" },
        });
    }

    switch (method)
    {
        case "initialize":
            Write(writer, Response(id, new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = true } },
                ["serverInfo"] = new JsonObject { ["name"] = "shoggoth-mcp-test", ["version"] = "0.1" },
            }));
            break;

        case "notifications/initialized":
            break; // уведомление — без ответа

        case "tools/list":
            Write(writer, Response(id, new JsonObject
            {
                ["tools"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "echo",
                        ["description"] = "Эхо текста",
                        ["inputSchema"] = Schema("text"),
                    },
                    new JsonObject
                    {
                        ["name"] = "add",
                        ["description"] = "Сумма a и b",
                        ["inputSchema"] = Schema("a", "b"),
                    },
                    new JsonObject
                    {
                        ["name"] = "fail",
                        ["description"] = "Всегда падает",
                        ["inputSchema"] = Schema("message"),
                    },
                },
            }));
            if (mode == "exit")
            {
                writer.Flush();
                Environment.Exit(3);
            }

            break;

        case "tools/call":
            if (mode == "structured" && request["params"]?["name"]?.GetValue<string>() == "echo")
            {
                var input = request["params"]?["arguments"] as JsonObject;
                if (input?.ContainsKey("_shoggoth_select") == true)
                {
                    Write(writer, Response(id, TextResult("native argument", isError: true)));
                    break;
                }

                var report = TextResult($"echo: {input?["text"]?.GetValue<string>()}");
                if (input?["text"]?.GetValue<string>() == "only")
                    report["content"] = new JsonArray();
                report["structuredContent"] = JsonNode.Parse("""
                    {"tests":[
                        {"name":"network","ok":false,"log":"n.log","suite":"core"},
                        {"name":"ui","ok":true,"suite":"host"},
                        {"name":"storage","ok":false,"log":"s.log","suite":"core"}
                    ]}
                    """);
                Write(writer, Response(id, report));
                break;
            }
            HandleCall(writer, request, id);
            break;

        default:
            if (method is not null && id is not null)
            {
                Write(writer, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                });
            }

            break;
    }
}

static void HandleCall(StreamWriter writer, JsonObject request, JsonNode? id)
{
    var name = request["params"]?["name"]?.GetValue<string>();
    var arguments = request["params"]?["arguments"] as JsonObject;

    switch (name)
    {
        case "echo":
            Write(writer, Response(id, TextResult(
                $"echo: {arguments?["text"]?.GetValue<string>() ?? ""}")));
            break;

        case "add":
            // Строгий тип: числа. Клиент, стрингифицирующий аргументы, уронит здесь.
            var a = arguments?["a"]?.GetValue<int>() ?? 0;
            var b = arguments?["b"]?.GetValue<int>() ?? 0;
            Write(writer, Response(id, TextResult($"sum: {a + b}")));
            break;

        case "fail":
            Write(writer, Response(id, TextResult(
                $"fail: {arguments?["message"]?.GetValue<string>() ?? ""}", isError: true)));
            break;

        default:
            Write(writer, Response(id, TextResult($"unknown tool: {name}", isError: true)));
            break;
    }
}

static JsonObject Response(JsonNode? id, JsonObject result) => new()
{
    ["jsonrpc"] = "2.0",
    ["id"] = id?.DeepClone(),
    ["result"] = result,
};

static JsonObject TextResult(string text, bool isError = false) => new()
{
    ["content"] = new JsonArray
    {
        new JsonObject { ["type"] = "text", ["text"] = text },
    },
    ["isError"] = isError,
};

static JsonObject Schema(params string[] names)
{
    var properties = new JsonObject();
    foreach (var name in names)
    {
        properties[name] = new JsonObject
        {
            ["type"] = name is "a" or "b" ? "integer" : "string",
        };
    }

    return new JsonObject { ["type"] = "object", ["properties"] = properties };
}

static void Write(StreamWriter writer, JsonObject obj) => writer.WriteLine(obj.ToJsonString());
