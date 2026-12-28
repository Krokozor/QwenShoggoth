using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Канонические тестовые профили (DRY-аудит 2026-12-26 §2.3): одна и та же
/// пара worker/director регистрировалась в десятках тестовых классов — при
/// смене формы обновлять в одном месте. Тестам с кастомными полями (Limits,
/// Role, AllowedTools...) строить профиль инлайн — это вариация, не дубль.
/// </summary>
public static class TestProfiles
{
    public static AgentProfile Worker() => new()
    {
        Id = "worker",
        Name = "Worker",
        SystemPrompt = "Ты — исполнитель.",
    };

    public static AgentProfile Director() => new()
    {
        Id = "director",
        Name = "Director",
        SystemPrompt = "Ты — директор.",
    };
}

/// <summary>
/// Временный каталог для тестов (DRY-аудит 2026-12-26 §2.3): создаётся в
/// конструкторе, удаляется в Dispose (best effort — блокировка файла
/// антивирусом/индексатором не должна ронять прогон). Вместо копирования
/// «поле + конструктор + Dispose» в каждом классе. Свойство зовётся Root,
/// а не Path: внутри класса System.IO.Path резолвился бы в свойство (та же
/// история, что в RoslynTrackTool.ResolveProjectFile).
/// </summary>
public sealed class TempRoot : IDisposable
{
    public TempRoot(string prefix = "shoggoth-test")
    {
        Root = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    /// <summary>Абсолютный путь; существует всё время жизни фикстуры.</summary>
    public string Root { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, true);
        }
        catch
        {
            // best effort: блокировка (антивирус, индексатор) не роняет Dispose
        }
    }
}