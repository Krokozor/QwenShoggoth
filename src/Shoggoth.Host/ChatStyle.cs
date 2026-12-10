using System.Text.RegularExpressions;

namespace Shoggoth.Host;

/// <summary>
/// Стили отображения чата (CHAT_STYLE_EDGES): подписи сообщений и валидация
/// цветов профиля. Чистые функции — тестируются в Host.Tests (конвенция
/// AgentMarkdown/ToolCallText).
///
/// Подпись — отдельная строка над контентом сообщения (решение владельца
/// 2026-12-10): «user» для человека, «от {имя}» для сообщения агента,
/// «{тип} · {модель}@{слот}» для assistant. Компакт-режим (настройка
/// «подписи в чатах» выкл) — строка подписи не рендерится вовсе.
/// </summary>
public static partial class ChatStyle
{
    // Hex-цвет для style-атрибута: строго #rrggbb. Профиль — пользовательский
    // JSON (config/profiles/*.json): без валидации через конфиг прошла бы
    // произвольная CSS-подстановка (инъекция).
    [GeneratedRegex(@"^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColorRegex();

    /// <summary>
    /// Валидировать цвет профиля «#rrggbb» для style-атрибутов. Невалидный/
    /// пустой → null (UI деградирует мягко: фолбэк-цвет роли). Валидный —
    /// нормализуется к нижнему регистру (input type=color отдаёт #rrggbb).
    /// </summary>
    public static string? SanitizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return null;
        }

        var trimmed = color.Trim();
        return HexColorRegex().IsMatch(trimmed) ? trimmed.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Разобрать отправителя «agent:{id}» → id агента. Иначе null: «human»
    /// (человек), «runtime» (хост), null (старая история). Формат задаёт
    /// ToolContext.Actor ($"agent:{AgentId.Value}").
    /// </summary>
    public static string? ParseAgentFrom(string? from)
    {
        if (from is null || !from.StartsWith("agent:", StringComparison.Ordinal))
        {
            return null;
        }

        var id = from["agent:".Length..];
        return id.Length == 0 ? null : id;
    }

    /// <summary>
    /// Подпись user-сообщения: «human»/null → «user»; «agent:{id}» →
    /// «от {имя}» (имя резолвит вызывающая сторона; нет сессии — id);
    /// прочее («runtime») — как есть.
    /// </summary>
    public static string UserSignature(string? from, string? agentName = null)
    {
        if (ParseAgentFrom(from) is { } id)
        {
            return $"от {agentName ?? id}";
        }

        return string.IsNullOrWhiteSpace(from) || from == "human" ? "user" : from;
    }

    /// <summary>
    /// Подпись assistant-сообщения: «{тип} · {модель}@{слот}». Тип — id
    /// профиля (director/worker/…). Модель пуста (D-10, одномодельный
    /// сервер) → «@{слот}». ServerId null (старая история) → только тип
    /// (или «агент», если профиля нет).
    /// </summary>
    public static string AssistantSignature(string? profileId, string? model, string? serverId)
    {
        string? slot = null;
        if (!string.IsNullOrWhiteSpace(serverId))
        {
            slot = string.IsNullOrWhiteSpace(model)
                ? $"@{serverId}"
                : $"{model}@{serverId}";
        }

        var type = string.IsNullOrWhiteSpace(profileId) ? null : profileId;
        return type is null
            ? slot ?? "агент"
            : slot is null ? type : $"{type} · {slot}";
    }
}