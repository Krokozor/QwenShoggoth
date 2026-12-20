namespace Shoggoth.Core.Slots;

/// <summary>
/// Единый источник отображения сервера: локальный оверрайд имени (или Id) и,
/// если у сервера включён показ модели (<see cref="ModelProfile.ShowModelInfo"/>),
/// имя модели. Весь UI (селекты серверов, таблицы, чипы) и справка директора
/// (<see cref="ModelProfiles.DirectorNote"/>) берут имя и модель только отсюда,
/// чтобы юзер и директор видели одну и ту же картину без расхождений.
/// </summary>
public static class ServerDisplay
{
    /// <summary>Базовое имя сервера: локальный оверрайд, иначе Id endpoint'а.</summary>
    public static string Name(ServerEndpoint endpoint, ModelProfile? profile) =>
        !string.IsNullOrWhiteSpace(profile?.Name) ? profile!.Name! : endpoint.Id;

    /// <summary>
    /// Модель, которую стоит показывать рядом с именем, либо null — показывать
    /// нечего (показ модели выключен, модель пуста или совпадает с именем).
    /// Единственное место, где решается «светить ли модель»: его используют
    /// и <see cref="Label"/>, и справка директора.
    /// </summary>
    public static string? VisibleModel(ServerEndpoint endpoint, ModelProfile? profile)
    {
        if (profile?.ShowModelInfo != true) return null;
        var model = endpoint.Model;
        return string.IsNullOrWhiteSpace(model) || model == Name(endpoint, profile) ? null : model;
    }

    /// <summary>Полный лейбл: базовое имя + модель через «·», если модель видима.</summary>
    public static string Label(ServerEndpoint endpoint, ModelProfile? profile)
    {
        var name = Name(endpoint, profile);
        var model = VisibleModel(endpoint, profile);
        return model is null ? name : $"{name} · {model}";
    }

    /// <summary>Лейбл по Id endpoint'а; неизвестный Id возвращается как есть
    /// (сирота списка приоритетов не должна ронять UI).</summary>
    public static string ById(SlotManager slots, string id)
    {
        var endpoint = slots.Endpoints.FirstOrDefault(e => e.Id == id);
        return endpoint is null ? id : Label(endpoint, slots.ModelProfiles.Find(endpoint));
    }
}
