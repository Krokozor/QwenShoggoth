namespace Shoggoth.Core.SelfBuild;

/// <summary>
/// Стадия самосборки (DESIGN.md §17): квота → pre-check → снапшот → publish →
/// тест-гейт → pointer. Наблюдатель (лаунчер) показывает прогресс по стадиям.
/// </summary>
public enum RebuildStage
{
    /// <summary>
    /// Roslyn-диагностика домашнего солюшена перед дорогой publish
    /// (ROSLYN.md волна 2, DESIGN.md §17.3). Пропускается, если PreCheck
    /// выключен в конфиге.
    /// </summary>
    PreCheck,

    /// <summary>Проверка квоты тишины и снапшот дерева исходников.</summary>
    Snapshot,

    /// <summary>dotnet publish в run/&lt;id&gt;.</summary>
    Build,

    /// <summary>Тест-гейт (dotnet test Shoggoth.slnx).</summary>
    TestGate,

    /// <summary>Повторный прогон тест-гейта (flaky-страховка, паттерн QP).</summary>
    TestRetry,

    /// <summary>Запись pointer'а и журнала (деплой версии).</summary>
    Deploy,

    /// <summary>Сборка успешна, версия задеплоена.</summary>
    Done,

    /// <summary>Сборка провалена (квота/pre-check/снапшот/сборка/тесты).</summary>
    Failed,
}

/// <summary>
/// Снимок прогресса пересборки — шлётся наблюдателю через
/// <see cref="RebuildService.OnProgress"/>. Счётчики (Passed/Failed/…) заполняются
/// во время тест-гейта: парсятся из вывода dotnet test (<see cref="TestGateTracker"/>);
/// null — счётчик ещё неизвестен.
/// </summary>
/// <param name="Stage">Текущая стадия.</param>
/// <param name="Detail">Человекочитаемая деталь («прогон 1/2», «run/&lt;id&gt;», причина провала).</param>
/// <param name="Passed">Пройдено тестов (накопительно по сборкам тест-гейта).</param>
/// <param name="Failed">Провалено тестов.</param>
/// <param name="Skipped">Пропущено тестов.</param>
/// <param name="Total">Всего тестов.</param>
/// <param name="AssembliesDone">Завершившихся сборок тест-гейта (по одной сводке на сборку).</param>
public sealed record RebuildProgress(
    RebuildStage Stage,
    string? Detail = null,
    int? Passed = null,
    int? Failed = null,
    int? Skipped = null,
    int? Total = null,
    int? AssembliesDone = null);
