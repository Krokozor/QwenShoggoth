using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Security;
using Shoggoth.Core.Storage;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// SecretRedactor (TOOL_EXPANSION волна S, порт QP): цензура зарегистрированных
/// credentials в персистентном транскриpte (history/inbox/attachments) и остальных
/// границах персиста (payload событий, LastReport state.json, слои компакции —
/// аудит: политика «секреты не персистятся» распространяется на все тексты).
/// Глобальное состояние — ClearForTests в Dispose.
/// </summary>
// Чистит глобальный реестр SecretRedactor в конструкторе/Dispose, поэтому
// вынесен в отдельную коллекцию вместе с зависимыми от него тестами
// (GatewayClientTests, OutputSearchTests): параллельный запуск стирал бы
// их секреты и ронял проверки флаки-гонкой.
[Collection("SecretRedactor")]
public class SecretRedactorTests : IDisposable
{
    private const string Secret = "sk-test-1234567890abcdef";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_redact_" + Guid.NewGuid().ToString("N")[..8]);

    public SecretRedactorTests()
    {
        SecretRedactor.ClearForTests();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SecretRedactor.ClearForTests();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private FileAgentStore CreateStore() => new(new JsonFileStore(_root));

    [Fact]
    public void Register_AndRedact_Raw()
    {
        SecretRedactor.Register(Secret);

        var result = SecretRedactor.Redact($"token: {Secret} end");

        Assert.Equal("token: <redacted> end", result);
    }

    [Fact]
    public void Redact_JsonEscapedVariant_MatchesDefaultEncoder()
    {
        // Секрет с кавычкой: в JSONL (дефолтный JavaScriptEncoder — те же опции,
        // что у JsonFileStore.CompactOptions) кавычки экранируются как \u0022.
        // Escaped-вариант редактора (JsonSerializer.Serialize) совпадает с этим
        // форматом — именно он попадает в history/inbox при сериализации.
        var secret = "pass\"word123456";
        SecretRedactor.Register(secret);

        var jsonLine = System.Text.Json.JsonSerializer.Serialize(
            new { content = $"token {secret} here" });
        var result = SecretRedactor.Redact(jsonLine);

        Assert.DoesNotContain("word123456", result);
        Assert.Contains(SecretRedactor.Placeholder, result);
    }

    [Fact]
    public void Store_History_QuotedSecret_RedactedRoundTrip()
    {
        // End-to-end: секрет с кавычкой → SaveHistory (сериализация \u0022 →
        // цензура escaped-варианта) → LoadHistory → плейсхолдер, секрета нет.
        var secret = "pass\"word123456";
        SecretRedactor.Register(secret);
        var store = CreateStore();

        store.SaveHistory("agent1",
        [
            new ChatMessage { Id = 1, Role = ChatRole.User, Content = $"token {secret} here" },
        ]);
        var loaded = store.LoadHistory("agent1");

        Assert.Single(loaded);
        Assert.DoesNotContain(secret, loaded[0].Content);
        Assert.Contains(SecretRedactor.Placeholder, loaded[0].Content);
    }

    [Fact]
    public void ShortSecret_Ignored()
    {
        // < 8 символов — ложные срабатывания по всему тексту, не регистрируем.
        SecretRedactor.Register("short");

        var result = SecretRedactor.Redact("the short one here");

        Assert.Equal("the short one here", result);
    }

    [Fact]
    public void LongestSecret_ReplacedFirst()
    {
        // Длиннее — раньше: короткий не должен ломать длинный подстрокой.
        SecretRedactor.Register("abcdef12");
        SecretRedactor.Register("abcdef12345678");

        var result = SecretRedactor.Redact("value: abcdef12345678");

        Assert.Equal("value: <redacted>", result);
    }

    [Fact]
    public void DuplicateRegister_NoSideEffects()
    {
        SecretRedactor.Register(Secret);
        SecretRedactor.Register(Secret);

        Assert.Equal("<redacted>", SecretRedactor.Redact(Secret));
    }

    [Fact]
    public void NoSecrets_TextUnchanged()
    {
        // Реестр пуст (Dispose предыдущего теста) — текст проходит как есть.
        Assert.Equal(Secret, SecretRedactor.Redact(Secret));
    }

    [Fact]
    public void Store_Attachment_Redacted()
    {
        SecretRedactor.Register(Secret);
        var store = CreateStore();

        var path = store.SaveAttachment("agent1", $"key = {Secret}");

        Assert.DoesNotContain(Secret, File.ReadAllText(path));
        Assert.Contains(SecretRedactor.Placeholder, File.ReadAllText(path));
    }

    [Fact]
    public void Store_History_Redacted()
    {
        SecretRedactor.Register(Secret);
        var store = CreateStore();
        var messages = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.User, Content = $"секрет: {Secret}" },
        };

        store.SaveHistory("agent1", messages);
        var loaded = store.LoadHistory("agent1");

        Assert.Single(loaded);
        Assert.DoesNotContain(Secret, loaded[0].Content);
        Assert.Contains(SecretRedactor.Placeholder, loaded[0].Content);
    }

    [Fact]
    public void Store_AppendHistory_Redacted()
    {
        SecretRedactor.Register(Secret);
        var store = CreateStore();

        store.AppendHistory("agent1",
        [
            new ChatMessage { Id = 1, Role = ChatRole.Assistant, Content = $"отчёт с {Secret}" },
        ]);
        var loaded = store.LoadHistory("agent1");

        Assert.Single(loaded);
        Assert.DoesNotContain(Secret, loaded[0].Content);
    }

    [Fact]
    public void Store_Inbox_Redacted()
    {
        SecretRedactor.Register(Secret);
        var store = CreateStore();

        store.SaveInbox("agent1",
        [
            new InboxMessage($"ключ {Secret}", "human", DateTimeOffset.UtcNow),
        ]);
        var loaded = store.LoadInbox("agent1");

        Assert.Single(loaded);
        Assert.DoesNotContain(Secret, loaded[0].Text);
    }

    [Fact]
    public void Store_NoSecrets_RoundTripUnchanged()
    {
        // Без зарегистрированных секретов транскрипт проходит байт-в-байт.
        var store = CreateStore();
        var messages = new List<ChatMessage>
        {
            new() { Id = 1, Role = ChatRole.User, Content = Secret },
        };

        store.SaveHistory("agent1", messages);
        var loaded = store.LoadHistory("agent1");

        Assert.Equal(Secret, loaded[0].Content);
    }

    // ── Аудит: цензура расширена на остальные персистентные границы ─────────
    // (payload событий, LastReport в state.json, слои компакции — те же тексты,
    // что и в транскрипте; политика «секреты не персистятся» распространяется
    // на все из них, а не только на history/inbox/attachments).

    [Fact]
    public void EventLog_PayloadText_Redacted()
    {
        SecretRedactor.Register(Secret);
        var log = new FileEventLog(new JsonFileStore(_root));

        log.Append(new DomainEvent
        {
            Type = "message.enqueued",
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(
                new { to = "agent1", text = $"ключ {Secret}" }),
            Actor = "human",
        });

        // Постоянный писатель журнала держит файл открытым — диспоз перед чтением
        // (читатели рантайма открывают с совместимым FileShare, тут же raw-чтение).
        log.Dispose();
        var line = File.ReadAllText(Path.Combine(_root, "board", "events.jsonl"));
        Assert.DoesNotContain(Secret, line);
        Assert.Contains(SecretRedactor.Placeholder, line);
    }

    [Fact]
    public void Store_State_LastReport_Redacted_DiskOnly()
    {
        SecretRedactor.Register(Secret);
        var store = CreateStore();
        var record = new AgentStateRecord
        {
            Id = "agent1",
            Name = "Агент",
            ProfileId = "worker",
            LastReport = $"отчёт с {Secret}",
        };

        store.SaveState(record);
        var loaded = store.LoadState("agent1");

        Assert.NotNull(loaded);
        Assert.DoesNotContain(Secret, loaded!.LastReport!);
        Assert.Contains(SecretRedactor.Placeholder, loaded.LastReport!);

        // Рекорд вызывающего не мутирован: цензура касается только диска
        // (in-memory сессия остаётся живой для UI).
        Assert.Contains(Secret, record.LastReport!);
    }

    [Fact]
    public void Store_Layers_Redacted()
    {
        SecretRedactor.Register(Secret);
        var store = CreateStore();

        store.SaveLayers("agent1", new AgentLayers { L1 = $"история {Secret}", L3 = "чистый слой" });
        var loaded = store.LoadLayers("agent1");

        Assert.NotNull(loaded);
        Assert.DoesNotContain(Secret, loaded!.L1!);
        Assert.Contains(SecretRedactor.Placeholder, loaded.L1!);
        Assert.Equal("чистый слой", loaded.L3); // слои без секретов — без изменений
    }

    [Fact]
    public void Store_Layers_NoSecrets_RoundTripUnchanged()
    {
        var store = CreateStore();
        store.SaveLayers("agent1", new AgentLayers { L1 = "слой", L2 = null, L3 = null });

        var loaded = store.LoadLayers("agent1");

        Assert.NotNull(loaded);
        Assert.Equal("слой", loaded!.L1);
        Assert.Null(loaded.L2);
    }
}