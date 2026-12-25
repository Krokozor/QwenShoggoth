using System.Text.Json;

namespace Shoggoth.Host;

/// <summary>
/// Личные настройки интерфейса (CHAT_STYLE_EDGES волна 3): localStorage
/// ЭТОГО браузера. Пер-браузерные сознательно: у нас многопользовательский
/// доступ из нескольких браузеров (DESIGN §0), а то, что одному наблюдателю
/// шум, другому — рабочая видимость. Серверные настройки (SavePrompts) —
/// другая сущность:
/// config/settings.json, видны всем (HostRuntimeOptions).
///
/// Битый/пустой JSON → дефолты (та же политика, что у конфигов хоста).
/// </summary>
public static class UiPrefs
{
    public const string StorageKey = "shoggoth.ui-prefs-v1";

    public sealed class Prefs
    {
        /// <summary>
        /// Подписи сообщений в чатах («user» / «от {имя}» / «тип · модель@слот»).
        /// Выкл — компактный вид: шапка подписи скрыта, сообщения различаются
        /// цветами рамок. Дефолт — вкл.
        /// </summary>
        public bool ShowSignatures { get; set; } = true;

        /// <summary>
        /// Скрывать вызовы и результаты инструментов в истории AgentChat и AgentNode.
        /// ChatHistory применяет фильтр до выбора окна сообщений. Статус
        /// выполняемого инструмента скрывает только отдельный чат.
        /// </summary>
        public bool HideToolMessages { get; set; }

        /// <summary>
        /// CHAT_VISUALS волна 2: результат тулзы рендерится инлайн в строке
        /// вызова (чип статуса + разворачиваемое тело под строкой); отдельный
        /// пузырь role=tool не рендерится. Выкл — прежний вид: результат
        /// отдельным сообщением со ссылкой «↑ вызов». Настройка — Настройки →
        /// «Интерфейс» → «Чат». Действует на /workspace и /agents/{id}/chat.
        /// </summary>
        public bool InlineToolResults { get; set; } = true;

        /// <summary>
        /// Игнорировать системную настройку «уменьшение движения»
        /// (prefers-reduced-motion). Выкл (дефолт) — приложение уважает ОС:
        /// при выключенных в Windows анимациях щупальца /workspace статичны.
        /// Вкл — анимации работают независимо от ОС: юзер мог выключить их
        /// ради ресурсов (например, под LLM), но всё равно хочет видеть
        /// тентакли. Настройка — Настройки → «Анимации».
        /// </summary>
        public bool IgnoreReducedMotion { get; set; }

        /// <summary>
        /// Размер стикера внимания над нодой в /workspace, px (24–160,
        /// дефолт 48). Настройка — Настройки → «Внимание». Читает attention.js
        /// (кладёт в --ws-attn-size кнопки-маркера); C#-код размер не
        /// применяет, только хранит.
        /// </summary>
        public int AttentionStickerSize { get; set; } = 48;

        /// <summary>
        /// Максимум отображаемых уведомлений в панели (3–50, дефолт 10).
        /// Настройка — Настройки → «Интерфейс» → «Уведомления». Серверный
        /// буфер (NotificationService.Cap = 100) — отдельная величина: буфер
        /// может держать больше, чем панель показывает. Капится при чтении.
        /// </summary>
        public int NotificationsMax { get; set; } = 10;

        /// <summary>
        /// Положение кнопки уведомлений: «top» (под переключателем проектов,
        /// панель раскрывается вниз) или «bottom» (кнопка прижата к низу,
        /// панель раскрывается вверх). Дефолт «top». Настройка — Настройки →
        /// «Интерфейс» → «Уведомления».
        /// </summary>
        public string NotificationsPosition { get; set; } = "top";

        /// <summary>
        /// Стиль отображения TODO-плана агента: «panel» — панель над чатом
        /// (историческое поведение), «canvas» — отдельная нода на канвасе
        /// «Пространства» (тентакль с записной книжкой: нода висит рядом с
        /// агентом, при todo_write вспыхивает). Дефолт «canvas». Настройка —
        /// Настройки → «Интерфейс» → «Чат». Действует на бейдж «☑ TODO» в
        /// шапке карточки агента и в меню «⋮» ноды /workspace.
        /// </summary>
        public string TodoStyle { get; set; } = "canvas";

        /// <summary>
        /// Канбан-чип над нодой агента в /workspace (KANBAN_VISIBILITY волна 1):
        /// id задачи + её статус, цвет по статусу, клик открывает /tasks/{id}.
        /// Вкл (дефолт) — над нодой виден чип, бейдж «задача T-XX» в meta-ряду
        /// скрыт (чип его заменяет). Выкл — чип не рисуется, в meta-ряде
        /// возвращается прежний бейдж «задача T-XX» (задача не теряется).
        /// Настройка — Настройки → «Интерфейс» → «Пространство».
        /// </summary>
        public bool ShowTaskChip { get; set; } = true;

        /// <summary>
        /// Эстетика ноды-доски «аквариум» в /workspace (KANBAN_VISIBILITY волна 5):
        /// «classic» — текущий вид (ёмкости-колонны + глянцевые горошины, дефолт);
        /// «aquarium» — глубоководный резервуар (вода, кастики, пузырек-свечение);
        /// «spores» — органические мембраны + дышащие блобы-споры;
        /// «abyss» — тёмные жёлоба бездны + сильное биолюминесцентное свечение.
        /// Настройка — Настройки → «Интерфейс» → «Пространство» → «Стиль ноды-доски».
        /// </summary>
        public string BoardStyle { get; set; } = "classic";
    }

    /// <summary>Разобрать сохранённые настройки; null/битый JSON → дефолты.</summary>
    public static Prefs Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Prefs();
        }

        try
        {
            return JsonSerializer.Deserialize<Prefs>(json) ?? new Prefs();
        }
        catch (JsonException)
        {
            return new Prefs();
        }
    }

    public static string Serialize(Prefs prefs) => JsonSerializer.Serialize(prefs);
}
