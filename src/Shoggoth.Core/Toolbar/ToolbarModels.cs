namespace Shoggoth.Core.Toolbar;

/// <summary>
/// Сторона прилипания виджета в тулбаре (TOOLBAR_WIDGETS): порядок
/// упорядочивается внутри стороны.
/// </summary>
public enum ToolbarSide
{
    Left,
    Right,
}

/// <summary>
/// Дескриптор виджета хедера: стабильный ключ, имя для редактора, сторона и
/// дефолты (видимость/порядок). Рендер живёт в UI (дескриптор — только меты).
/// </summary>
public sealed record ToolbarWidgetDescriptor(
    string Id,
    string Title,
    ToolbarSide DefaultSide,
    bool DefaultVisible,
    int DefaultOrder);

/// <summary>
/// Персистентная запись настройки виджета (config/toolbar.json): переопределяет
/// дескриптор (сторона/видимость/порядок). Отсутствует — берутся дефолты.
/// </summary>
public sealed class ToolbarWidgetEntry
{
    public string Surface { get; set; } = "";
    public string Id { get; set; } = "";
    public ToolbarSide Side { get; set; }
    public bool Visible { get; set; }
    public int Order { get; set; }
}

/// <summary>
/// Конфиг тулбаров (глобальный, один на приложение): список записей
/// «поверхность + виджет». Пустой/битый файл → дефолты дескрипторов.
/// </summary>
public sealed class ToolbarConfig
{
    public List<ToolbarWidgetEntry> Widgets { get; set; } = [];
}

/// <summary>Эффективный вид виджета после слияния дескриптора и записи конфига.</summary>
public sealed record ResolvedWidget(
    ToolbarWidgetDescriptor Descriptor,
    ToolbarSide Side,
    bool Visible,
    int Order);