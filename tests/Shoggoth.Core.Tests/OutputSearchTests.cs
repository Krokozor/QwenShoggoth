using System.Text.Json;
using Shoggoth.Core.Security;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;

namespace Shoggoth.Core.Tests;

// Зависит от глобального реестра SecretRedactor — в одной коллекции с
// SecretRedactorTests, чтобы тот не стирал токен параллельно (flaky-гонка).
[Collection("SecretRedactor")]
public sealed class OutputSearchTests
{
    [Fact]
    public async Task FindsFirstCauseAndExpandsRepeatedErrorsWithoutCrossingAgents()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileAgentStore(new JsonFileStore(root.FullName));
            var token = Guid.NewGuid().ToString();
            SecretRedactor.Register(token);
            var lines = Enumerable.Range(1, 50000).Select(i => i is 25000 or 49999 ?
                "error CS1001 " + token : $"line {i}");
            var path = store.SaveAttachment("alice", string.Join('\n', lines));
            var name = Path.GetFileName(path);
            var search = new OutputSearch(store);
            Assert.Equal([name], search.Recent("alice"));
            Assert.Null(search.Resolve("bob", path));
            Assert.Null(search.Resolve("bob", name));
            Assert.Null(search.Resolve("alice", "../" + name));
            Assert.Null(search.Resolve("alice", "state.json"));
            Assert.Null(search.Resolve("../alice", name));
            var context = new ToolContext { AgentId = new("alice") };
            var grouped = await search.ExecuteAsync(JsonSerializer.Serialize(new { file = path, query = "ERROR", context = 1 }), context);
            Assert.Contains("24999", grouped);
            Assert.Contains("25000", grouped);
            Assert.Contains("25001", grouped);
            Assert.Contains("×2", grouped);
            Assert.Contains(SecretRedactor.Placeholder, grouped);
            Assert.DoesNotContain(token, grouped);
            var expanded = await search.ExecuteAsync(JsonSerializer.Serialize(new { file = name, query = "error", group = false }), context);
            Assert.True(expanded.IndexOf("25000", StringComparison.Ordinal) < expanded.IndexOf("49999", StringComparison.Ordinal));
            var noisy = await search.ExecuteAsync(JsonSerializer.Serialize(new { file = name, query = "line" }), context);
            Assert.InRange(noisy.Length, 100, 8192);
            Assert.Contains("…", noisy);
        }
        finally { root.Delete(true); }
    }
}
