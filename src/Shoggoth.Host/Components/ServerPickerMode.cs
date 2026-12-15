namespace Shoggoth.Host.Components;

/// <summary>
/// Режим <c>ServerPicker</c>:
/// <list type="bullet">
/// <item><description><see cref="Single"/> — пин сервера (клик выбирает один);</description></item>
/// <item><description><see cref="Multi"/> — мультивыбор галочками;</description></item>
/// <item><description><see cref="Ordered"/> — упорядоченный белый список
/// (SERVER_PREFERENCE): приоритет = порядок строк, drag-and-drop за шторку.</description></item>
/// </list>
/// </summary>
public enum ServerPickerMode
{
    Single,
    Multi,
    Ordered,
}