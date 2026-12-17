namespace Shoggoth.Host.Components;

/// <summary>
/// Единый источник подсказок семплер-полей: «что поле делает» и «как оно
/// будет отправлено». Один шаблон на все экраны — тексты не дублируются:
/// предложение собирается из уровня-источника значения и текущего
/// эффективного значения поля.
/// </summary>
public static class SamplerHelp
{
    private static readonly Dictionary<string, string> Descriptions = new()
    {
        ["temperature"] = "Температура сэмплинга: 0 — детерминированно, выше — разнообразнее.",
        ["top_p"] = "Nucleus-сэмплинг: доля вероятностной массы (0–1).",
        ["top_k"] = "Учитывать только top-K токенов по вероятности.",
        ["min_p"] = "Минимальная вероятность относительно топ-токена (0–1).",
        ["presence_penalty"] = "Штраф за уже упомянутые в ответе токены (-2..2).",
        ["frequency_penalty"] = "Штраф, пропорциональный числу повторений токена (-2..2).",
        ["repetition_penalty"] = "Штраф за повторение токенов, уже встречающихся в контексте (>0).",
        ["seed"] = "Зерно генератора: одинаковый seed — воспроизводимые ответы.",
        ["effort"] = "Интенсивность размышлений модели (reasoning_effort).",
        ["enable_thinking"] = "Режим размышлений модели (enable_thinking).",
        ["preserve_thinking"] = "Сохранять блоки размышлений в истории (preserve_thinking).",
    };

    /// <summary>Тултип строки: «что поле делает» + «как будет отправлено».</summary>
    public static string RowTooltip(string key, string source, string effective)
    {
        var what = Descriptions.TryGetValue(key, out var d) ? d : "";
        var how = Sending(source, effective);
        return string.IsNullOrEmpty(what) ? how : $"{what}\n{how}";
    }

    /// <summary>
    /// «Как будет отправлено» — по уровню-источнику значения. Цепочка:
    /// агент → профиль → сервер → дефолт (карточка Qwen4).
    /// </summary>
    public static string Sending(string source, string effective) => source switch
    {
        "agent" => $"Будет отправлено как {effective}: оверрайд агента — верх цепочки; пусто — значение профиля.",
        "profile" => $"Будет отправлено как {effective} (профиль), если не переопределено инстансом агента (оверрайд).",
        "server" => $"Будет отправлено как {effective} (сервер), если не переопределено профилем агента; пусто — дефолт карточки.",
        _ => $"Будет отправлено как {effective} (дефолт карточки): вышестоящие уровни ничего не переопределяют.",
    };

    /// <summary>Справка внизу редактора: какой уровень правит текущий экран.</summary>
    public static string ScreenHint(bool agent, bool profile, bool server)
    {
        if (agent && profile && server)
        {
            return "Цепочка целиком: агент → профиль → сервер → дефолт; подсвеченная ячейка — источник эффективного значения.";
        }

        if (agent)
        {
            return "Экран правит оверрайдом агента (верх цепочки); профиль и сервер — read-only.";
        }

        if (profile)
        {
            return "Экран правит профилем агента; оверрайд агента и сервер — read-only.";
        }

        if (server)
        {
            return "Экран правит уровнем сервера: значение применяется, когда оверрайд агента и профиль его не задали.";
        }

        return "";
    }
}
