using System.Runtime.CompilerServices;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Roslyn;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Files;
using Shoggoth.Core.Tools.Roslyn;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// ROSLYN.md волна 1, шаг 5: батчевая диагностика в AgentLoop. Проверяет ядро фичи —
/// «знаем, что на конце, а не в середине»: .cs-правки батча проверяются ОДИН раз,
/// ошибки приклеиваются к результату ПОСЛЕДНЕГО .cs-эдитора (не каждого). Интеграционные:
/// гоняют реальный MSBuildWorkspace на временном солюшене.
/// </summary>
public sealed class AgentLoopRoslynDiagnosticsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_loopdiag_" + Guid.NewGuid().ToString("N")[..8]);

    public AgentLoopRoslynDiagnosticsTests() => Directory.CreateDirectory(_root);

    /// <summary>Временный солюшен: Mini.csproj + валидный Class1.cs. RoslynService на нём.</summary>
    private (string Csproj, string Class1, RoslynService Service) CreateSolution()
    {
        var csproj = Path.Combine(_root, "Mini.csproj");
        File.WriteAllText(csproj, """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """);
        var class1 = Path.Combine(_root, "Class1.cs");
        File.WriteAllText(class1, "public class Class1 { }");
        return (csproj, class1, new RoslynService(csproj));
    }

    private AgentLoopRequest BuildRequest(
        ILlmClient llm, RoslynService service, RoslynOptions? roslyn)
    {
        var registry = BuildRegistry();
        return new AgentLoopRequest
        {
            Conversation = [],
            Llm = llm,
            ToolRegistry = registry,
            Tools = registry.Definitions,
            Context = new ToolContext { AgentId = AgentId.New(), WorkDir = _root },
            Roslyn = roslyn,
            RoslynHome = service,
        };
    }

    private static InMemoryToolRegistry BuildRegistry()
    {
        var registry = new InMemoryToolRegistry();
        registry.Register(new WriteFileTool());
        return registry;
    }

    [Fact]
    public async Task BrokenCsEdit_AppendsDiagnosticsToItsResult()
    {
        var (_, class1, service) = CreateSolution();
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("write_file", JsonSerializer.Serialize(new
        {
            path = class1,
            content = "public class Class1 { void M() { Undefined.Method(); } }",
        }));
        client.EnqueueText("готово");

        var request = BuildRequest(client, service, new RoslynOptions { Enabled = true });
        await CollectAsync(request);

        var toolMsg = Assert.Single(request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList());
        Assert.Contains("[roslyn errors]", toolMsg.Content);
        Assert.Contains("CS0103", toolMsg.Content); // Undefined.Method() → CS0103
    }

    [Fact]
    public async Task NonCsEdit_NoDiagnostics()
    {
        var (_, _, service) = CreateSolution();
        var txt = Path.Combine(_root, "note.txt");
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("write_file", JsonSerializer.Serialize(new { path = txt, content = "hello" }));
        client.EnqueueText("готово");

        var request = BuildRequest(client, service, new RoslynOptions { Enabled = true });
        await CollectAsync(request);

        var toolMsg = Assert.Single(request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList());
        Assert.DoesNotContain("[roslyn errors]", toolMsg.Content);
    }

    [Fact]
    public async Task RoslynDisabled_BrokenCsEdit_NoDiagnostics()
    {
        var (_, class1, service) = CreateSolution();
        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("write_file", JsonSerializer.Serialize(new
        {
            path = class1,
            content = "public class Class1 { void M() { Undefined.Method(); } }",
        }));
        client.EnqueueText("готово");

        // Roslyn = null (выключен) — даже при битом .cs диагностика не приклеивается.
        var request = BuildRequest(client, service, roslyn: null);
        await CollectAsync(request);

        var toolMsg = Assert.Single(request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList());
        Assert.DoesNotContain("[roslyn errors]", toolMsg.Content);
    }

    [Fact]
    public async Task CsEditOutsideSolution_NoDiagnostics()
    {
        var (_, class1, service) = CreateSolution();
        // Солюшен ПРЕДВАРИТЕЛЬНО сломан (Class1.cs внутри) — как домашний солюшен
        // с чужими ошибками от параллельных правок. Батч правит .cs ВНЕ солюшена
        // (аналог worktree внешнего проекта, data/workspaces/...): диагностика
        // не запускается (ROSLYN.md «Скоуп: только домашний солюшен») — чужие
        // ошибки солюшена к правке не прилипают. Без скоуп-проверки тест упал бы:
        // правка .cs триггерила бы диагностику и CS0103 из Class1.cs приклеился
        // бы к результату внешней правки.
        File.WriteAllText(class1, "public class Class1 { void M() { Undefined.Method(); } }");
        var outsideRoot = Path.Combine(
            Path.GetTempPath(), "shoggoth_outside_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outsideRoot);
        try
        {
            var outside = Path.Combine(outsideRoot, "Outside.cs");
            var client = new ScriptedLlmClient();
            client.EnqueueToolCall("write_file", JsonSerializer.Serialize(new
            {
                path = outside,
                content = "public class Outside { public int Value => 1; }",
            }));
            client.EnqueueText("готово");

            var request = BuildRequest(client, service, new RoslynOptions { Enabled = true });
            await CollectAsync(request);

            var toolMsg = Assert.Single(request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList());
            Assert.DoesNotContain("[roslyn errors]", toolMsg.Content);
        }
        finally
        {
            try { Directory.Delete(outsideRoot, true); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task MixedBatch_DiagnosticsAttachToInScopeEditor_NotOutside()
    {
        var (_, _, service) = CreateSolution();
        var outsideRoot = Path.Combine(
            Path.GetTempPath(), "shoggoth_outside_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outsideRoot);
        try
        {
            // Батч: [битый .cs ВНУТРИ солюшена, битый .cs СНАРУЖИ (последний)].
            // Диагностика — к ВНУТРЕННЕМУ эдитору (последний in-scope), внешний
            // не должен ни триггерить диагностику, ни получать чужие ошибки.
            var inside = Path.Combine(_root, "Class1.cs");
            var outside = Path.Combine(outsideRoot, "Class2.cs");
            var client = new TwoToolCallLlmClient(
                ("write_file", JsonSerializer.Serialize(new { path = inside, content = "public class Class1 { void M() { Undefined.Method(); } }" })),
                ("write_file", JsonSerializer.Serialize(new { path = outside, content = "public class Class2 { void M() { Undefined.Method(); } }" })));

            var request = BuildRequest(client, service, new RoslynOptions { Enabled = true });
            await CollectAsync(request);

            var toolMsgs = request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList();
            Assert.Equal(2, toolMsgs.Count);
            Assert.Contains("[roslyn errors]", toolMsgs[0].Content);
            Assert.Contains("CS0103", toolMsgs[0].Content);
            Assert.DoesNotContain("[roslyn errors]", toolMsgs[1].Content);
        }
        finally
        {
            try { Directory.Delete(outsideRoot, true); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task TerminalToolAfterCsEdit_FlushesBatch_SkipsDiagnostics()
    {
        var (_, class1, service) = CreateSolution();
        // Батч: [битый .cs, send_message]. Терминальная тулза завершает ход:
        // буферизованные результаты обязаны утечь flush'ом (разговор
        // well-formed — иначе 400 на следующий ход), диагностика пропускается
        // (ROSLYN.md «Диагностика на ходах с терминальной тулзой»).
        var client = new TwoToolCallLlmClient(
            ("write_file", JsonSerializer.Serialize(new { path = class1, content = "public class Class1 { void M() { Undefined.Method(); } }" })),
            ("send_message", JsonSerializer.Serialize(new { to = "human", text = "готово" })));

        var request = BuildRequest(client, service, new RoslynOptions { Enabled = true });
        await CollectAsync(request);

        var toolMsgs = request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolMsgs.Count);
        Assert.DoesNotContain("[roslyn errors]", toolMsgs[0].Content);
        Assert.Contains("(call routed:", toolMsgs[1].Content);
    }

    [Fact]
    public async Task BatchOfTwoCsEdits_DiagnosticsOnce_OnLastEditor()
    {
        var (_, _, service) = CreateSolution();
        var class2 = Path.Combine(_root, "Class2.cs");

        // Один батч = ДВА write_file в одном ответе модели: первый — валидный Class1,
        // второй — битый Class2. Диагностика один раз, приклеивается ко ВТОРОМУ (последнему).
        var client = new TwoToolCallLlmClient(
            ("write_file", JsonSerializer.Serialize(new { path = Path.Combine(_root, "Class1.cs"), content = "public class Class1 { }" })),
            ("write_file", JsonSerializer.Serialize(new { path = class2, content = "public class Class2 { void M() { Undefined.Method(); } }" })));

        var request = BuildRequest(client, service, new RoslynOptions { Enabled = true });
        await CollectAsync(request);

        var toolMsgs = request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolMsgs.Count);
        // Первый эдитор — без диагностики; второй (последний .cs-эдитор) — с ней.
        Assert.DoesNotContain("[roslyn errors]", toolMsgs[0].Content);
        Assert.Contains("[roslyn errors]", toolMsgs[1].Content);
        Assert.Contains("CS0103", toolMsgs[1].Content);
    }

    // ── ROSLYN.md волна 4: диагностика по per-agent треку (RoslynToolTarget) ──

    /// <summary>
    /// Трекаемый внешний проект: агент трекают csharp.json на сторонний солюшен,
    /// правят его .cs — диагностика приходит ИЗ ТРЕКАЕМОГО проекта (ошибки его
    /// солюшена), а не из домашнего. Дом валиден, поэтому CS0103 в результате
    /// может быть только из трека. Если бы трек игнорировался (использовался дом),
    /// правленый файл вне дома → диагностики вообще не было бы → тест упал бы.
    /// </summary>
    [Fact]
    public async Task TrackedProject_DiagnosticsFromTrackedSolution()
    {
        var (_, _, homeService) = CreateSolution(); // дом валиден (Class1.cs чист)

        // Трекаемый солюшен — в ОТДЕЛЬНОМ каталоге (иначе SDK-glob домашнего
        // Mini.csproj подсунул бы его .cs в домашний проект).
        var trackedRoot = Path.Combine(
            Path.GetTempPath(), "shoggoth_tracked_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(trackedRoot);
        try
        {
            var trackedCsproj = Path.Combine(trackedRoot, "Tracked.csproj");
            File.WriteAllText(trackedCsproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
            var trackedClass = Path.Combine(trackedRoot, "TrackedClass.cs");
            File.WriteAllText(trackedClass, "public class TrackedClass { }");

            // Трек агента: csharp.json (в папке данных) → трекаемый csproj.
            var agentDataDir = Path.Combine(_root, "agent-data");
            Directory.CreateDirectory(agentDataDir);
            CSharpTrack.Save(Path.Combine(agentDataDir, CSharpTrack.FileName),
                trackedCsproj, ["Tracked"]);

            var client = new ScriptedLlmClient();
            client.EnqueueToolCall("write_file", JsonSerializer.Serialize(new
            {
                path = trackedClass,
                content = "public class TrackedClass { void M() { Undefined.Method(); } }",
            }));
            client.EnqueueText("готово");

            var registry = BuildRegistry();
            var request = new AgentLoopRequest
            {
                Conversation = [],
                Llm = client,
                ToolRegistry = registry,
                Tools = registry.Definitions,
                Context = new ToolContext
                {
                    AgentId = AgentId.New(),
                    WorkDir = _root,
                    ResolveAgentPath = rel => Path.Combine(agentDataDir, rel),
                },
                Roslyn = new RoslynOptions { Enabled = true },
                RoslynTarget = new RoslynToolTarget(homeService),
            };
            await CollectAsync(request);

            var toolMsg = Assert.Single(request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList());
            Assert.Contains("[roslyn errors]", toolMsg.Content);
            Assert.Contains("CS0103", toolMsg.Content); // Undefined.Method() в трекаемом проекте
        }
        finally
        {
            try { Directory.Delete(trackedRoot, true); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// RoslynTarget прокинут, но трека нет, WorkDir = дом → Resolve отдаёт дом,
    /// диагностика по домашнему солюшену (fallback через трек-резолв, а не только
    /// через RoslynHome). Проверяет, что волна 4 не сломала домашний путь.
    /// </summary>
    [Fact]
    public async Task RoslynTarget_NoTrack_HomeWorkDir_DiagnosticsFromHome()
    {
        var (_, class1, homeService) = CreateSolution();

        var client = new ScriptedLlmClient();
        client.EnqueueToolCall("write_file", JsonSerializer.Serialize(new
        {
            path = class1,
            content = "public class Class1 { void M() { Undefined.Method(); } }",
        }));
        client.EnqueueText("готово");

        var registry = BuildRegistry();
        var request = new AgentLoopRequest
        {
            Conversation = [],
            Llm = client,
            ToolRegistry = registry,
            Tools = registry.Definitions,
            // ResolveAgentPath → пустая папка данных (трека нет) → fallback на дом.
            Context = new ToolContext
            {
                AgentId = AgentId.New(),
                WorkDir = _root,
                ResolveAgentPath = rel => Path.Combine(_root, "no-such-data", rel),
            },
            Roslyn = new RoslynOptions { Enabled = true },
            RoslynTarget = new RoslynToolTarget(homeService),
        };
        await CollectAsync(request);

        var toolMsg = Assert.Single(request.Conversation.Where(m => m.Role == ChatRole.Tool).ToList());
        Assert.Contains("[roslyn errors]", toolMsg.Content);
        Assert.Contains("CS0103", toolMsg.Content);
    }

    private static async Task<List<AgentEvent>> CollectAsync(AgentLoopRequest request)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in new AgentLoop().RunAsync(request))
        {
            events.Add(agentEvent);
        }
        return events;
    }

    /// <summary>
    /// LLM-клиент, отдающий НЕСКОЛЬКО tool-вызовов в одном ответе (батч) — в отличие
    /// от ScriptedLlmClient (один вызов на ответ). Первый ответ — батч, второй — текст.
    /// </summary>
    private sealed class TwoToolCallLlmClient : ILlmClient
    {
        private readonly (string Name, string Args)[] _batch;
        private int _responseIndex;

        public TwoToolCallLlmClient(params (string Name, string Args)[] batch) => _batch = batch;

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_responseIndex++ == 0)
            {
                for (var i = 0; i < _batch.Length; i++)
                {
                    yield return new LlmChunk
                    {
                        Kind = LlmChunkKind.ToolCallStart,
                        ToolCallIndex = i,
                        ToolCallId = $"call_{i}",
                        ToolCallName = _batch[i].Name,
                    };
                    yield return new LlmChunk
                    {
                        Kind = LlmChunkKind.ToolCallArguments,
                        ToolCallIndex = i,
                        ArgumentsDelta = _batch[i].Args,
                    };
                }
                yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "tool_calls" };
            }
            else
            {
                yield return new LlmChunk { Kind = LlmChunkKind.ContentDelta, Text = "готово" };
                yield return new LlmChunk { Kind = LlmChunkKind.Final, FinishReason = "stop" };
            }
            await Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* best effort */ }
    }
}
