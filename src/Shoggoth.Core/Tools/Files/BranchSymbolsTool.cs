using System.Text.Json.Nodes;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Mcp;

namespace Shoggoth.Core.Tools.Files;

/// <summary>One private agent-lsp process per request. Never switch the root of a shared server.</summary>
public sealed class BranchSymbolsTool(string executable, string? config) : ITool
{
    private readonly Dictionary<(string Agent, string File), string[]> _diagnostics = [];
    private const string Unavailable = "Индекс C# недоступен или ещё не готов. Используйте grep и сборку.";

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.BranchSymbols,
        Description = "C# в собственной рабочей копии. outline — карта файла, references и definition — по строке и столбцу от 1, diagnostics — изменения с прошлого запроса по файлу. Холодный запуск LSP может занять минуту.",
        ParametersJsonSchema = """{"type":"object","properties":{"action":{"enum":["outline","references","definition","diagnostics"]},"path":{"type":"string"},"line":{"type":"integer"},"column":{"type":"integer"}},"required":["action","path"]}"""
    };

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        if (context.WorkDir is null) return ToolPaths.NoWorkDir;
        using var args = ToolArguments.Parse(argumentsJson);
        var path = ToolArguments.GetString(args, "path");
        var root = Path.GetFullPath(context.WorkDir);
        if (string.IsNullOrEmpty(path) || Path.IsPathRooted(path) || path.Contains(':') ||
            !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.Split('/', '\\').Contains(".."))
            return "Error: нужен относительный путь к файлу .cs";
        var file = Path.GetFullPath(path, root);
        if (!File.Exists(file) || HasLink(file, root)) return "Error: путь недоступен в рабочей копии";
        var method = ToolArguments.GetString(args, "action") switch
        {
            "outline" => "list_symbols",
            "references" => "find_references",
            "definition" => "go_to_definition",
            "diagnostics" => "get_diagnostics",
            _ => null
        };
        if (method == null) return "Error: неизвестный action";
        var query = new JsonObject { ["file_path"] = file };
        if (method == "list_symbols") query["format"] = "outline";
        if (method is "find_references" or "go_to_definition")
        {
            var line = ToolArguments.GetInt(args, "line");
            var column = ToolArguments.GetInt(args, "column");
            if (line < 1 || column < 1) return "Error: line и column начинаются с 1";
            query["line"] = line;
            query["column"] = column;
            if (method == "find_references") query["include_declaration"] = false;
        }

        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) return Unavailable;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        try
        {
            var server = new McpServerConfig { Name = "symbols", Command = executable };
            if (!string.IsNullOrWhiteSpace(config)) server.Args.AddRange(["--config", config]);
            await using var client = new McpClient(server, new McpOptions { CallTimeoutSeconds = 45 });
            await client.InitializeAsync(token);
            var ready = await client.CallToolAsync("start_lsp", new JsonObject
            {
                ["language_id"] = "cs", ["root_dir"] = root, ["ready_timeout_seconds"] = 25
            }, token);
            if (!ready.Contains("started successfully", StringComparison.OrdinalIgnoreCase)) return Unavailable + Limit(ready);
            var result = await client.CallToolAsync(method, query, token);
            // The MCP handshake can complete before Roslyn loads the solution.
            for (var attempt = 1; attempt <= 3 && method != "get_diagnostics" &&
                (string.IsNullOrWhiteSpace(result) || result.Contains("## [0]") || result.Contains("symbols=0")); attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), token);
                result = await client.CallToolAsync(method, query.DeepClone().AsObject(), token);
            }
            if (result.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(result))
                return Unavailable + "\n" + Limit(result);
            if (method == "get_diagnostics")
                return Compare(context.AgentId.Value, file, result);
            if (result.Contains("## [0]") || result.Contains("symbols=0") || result.Contains("No references"))
                return Unavailable + "\n" + Limit(result);
            return Limit(result);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable + " " + ex.GetType().Name;
        }
    }

    private static bool HasLink(string file, string root)
    {
        var current = root;
        foreach (var part in Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return true;
        }
        return false;
    }

    private string Compare(string agent, string file, string report)
    {
        // Only compare complete GCF tables. An error message must never erase the last diagnostic set.
        if (!report.Contains("GCF profile=generic") || !report.Contains("## ") || report.Length > 12000)
            return "Сравнение недоступно.\n" + Limit(report);
        var rows = report.Split('\n', StringSplitOptions.TrimEntries).Where(line => line.Contains('|')).ToArray();
        lock (_diagnostics)
        {
            var key = (agent, file);
            _diagnostics.TryGetValue(key, out var previous);
            if (_diagnostics.Count >= 128 && previous == null) _diagnostics.Remove(_diagnostics.Keys.First());
            _diagnostics[key] = rows;
            if (previous == null) return "Исходная диагностика.\n" + report;
            return Limit($"Добавлены\n{string.Join('\n', rows.Except(previous))}\nУстранены\n{string.Join('\n', previous.Except(rows))}\nВсего строк — {rows.Length}");
        }
    }

    private static string Limit(string text) => text.Length <= 12000 ? text : text[..12000] + "\n…";
}
