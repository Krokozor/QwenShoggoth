namespace Shoggoth.Core.Runtime;

/// <summary>
/// Настройки рантайма хоста (config/settings.json). QP-паттерн: сохранение
/// промптов (SaveGenerationPrompts) по умолчанию ВЫКЛ — полный промпт есть
/// копия растущего чата на каждую итерацию, запись его в историю раздувает
/// хранилище (урок QP: «чтобы не раздувать chat.json», AgentLoop.cs:293-295).
/// Вкл — кнопка «промпт» в чате даст точный срез для диагностики.
///
/// Имя не «HostOptions»: это имя занято в Microsoft.Extensions.Hosting —
/// неоднозначность в любом файле с импортом обоих неймспейсов (Program.cs).
/// </summary>
public sealed class HostRuntimeOptions
{
    /// <summary>
    /// Сохранять снапшот промпта per assistant-сообщение (видимость «что модель
    /// реально видела»). Дефолт — false.
    /// </summary>
    public bool SavePrompts { get; set; }
}
