using Shoggoth.Core.Llm;
using Shoggoth.Core.SelfBuild;

namespace Shoggoth.Core.Tools.SelfBuild;

/// <summary>
/// rebuild_harness — самосборка харнесса его же средствами (DESIGN.md §17).
/// Только для директора: воркерам запрещена через DeniedTools профиля.
/// Квота тишины проверяется RebuildService'ом; после успешного ребилда —
/// запрос рестарта (маркер + exit 42, watchdog поднимет новую версию).
/// </summary>
public sealed class RebuildTool : ITool
{
    private readonly RebuildService _rebuild;
    private readonly Action<string>? _restartHook;

    /// <param name="rebuild">Сервис самосборки.</param>
    /// <param name="restartHook">
    /// Хук рестарта (для тестов: вместо Environment.Exit — записать вызов).
    /// null — реальный рестарт: маркер + exit 42.
    /// </param>
    public RebuildTool(RebuildService rebuild, Action<string>? restartHook = null)
    {
        _rebuild = rebuild;
        _restartHook = restartHook;
    }

    public ToolDefinition Definition { get; } = new()
    {
        Name = ToolNames.RebuildHarness,
        Description = "Rebuild and redeploy the harness (self-build, DESIGN.md §17). " +
                      "Available only when the quiet quota is met: all agents have reported " +
                      "and no task is in progress. After a successful rebuild the harness " +
                      "restarts on the new version.",
        ParametersJsonSchema = """{"type":"object","properties":{}}""",
    };

    public async Task<string> ExecuteAsync(
        string argumentsJson,
        ToolContext context,
        CancellationToken cancellationToken = default)
    {
        // Свой ход не считается «работой» в квоте тишины: директор, вызывающий
        // rebuild_harness, — единственный активный агент, и без исключения он
        // вечно блокировал бы самосборку (логическая ошибка, инцидент 2026-12-17).
        var result = await _rebuild.RebuildAsync(cancellationToken, context.AgentId);
        if (!result.Success)
        {
            return $"Error: {result.Message}";
        }

        if (_restartHook is not null)
        {
            _restartHook(result.VersionId!);
            return $"Харнесс пересобран ({result.VersionId}), запрошен рестарт";
        }

        // Квота тишины — point-in-time (волна 2, P2-7): проверялась в начале
        // ребилда, пока шли publish+test, могло прийти сообщение. Перед выходом
        // перепроверяем: не тихо — не выходим, новая версия поднимется при
        // следующем удобном рестарте (pointer уже переключён).
        var quota = _rebuild.CheckQuietQuota(context.AgentId);
        if (!quota.Ok)
        {
            return $"Харнесс пересобран ({result.VersionId}), но рестарт отложен: {quota.Reason}. " +
                   "Новая версия поднимется при следующем рестарте.";
        }

        // D-9 (волна 4): graceful — Request больше не убивает процесс мгновенно,
        // а просит хост остановиться штатно (ход допишет персистентность в finally).
        // 
        // ВАЖНО (фикс 2026-12-17): не вызывать Request() синхронно здесь — это
        // триггерит StopApplication() до того, как AgentLoop успеет записать
        // результат тулзы в conversation. Хост убивает процесс, и сообщение о
        // успешном ребилде теряется. Откладываем на ~100 мс (fire-and-forget):
        // AgentLoop успевает вернуть результат, записать в историю, и только
        // потом хост останавливается.
        _ = Task.Run(async () =>
        {
            await Task.Delay(100); // дать AgentLoop времени записать tool-result
            // T-17: метка «продолжить агента после рестарта» — новая версия
            // хоста прочитает её при старте и проводит continue-turn: модель
            // получит разговор as-is (tool-result уже в истории) и продолжит
            // работу с того же места. Рестарт — не точка паузы.
            RestartRequest.RequestContinue(_rebuild.RunDir, context.AgentId.Value);
            RestartRequest.Request(_rebuild.RunDir);
        });

        return $"Харнесс пересобран ({result.VersionId}), запрошен рестарт — хост выключается";
    }
}
