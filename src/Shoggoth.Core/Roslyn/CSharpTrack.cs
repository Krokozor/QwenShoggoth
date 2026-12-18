using System.Xml.Linq;
using Shoggoth.Core.IO;

namespace Shoggoth.Core.Roslyn;

/// <summary>
/// Per-agent C#-трек (ROSLYN.md волна 3, порт QP CSharpSessionTrack): какой
/// внешний солюшен трекают C#-тулзы агента. Хранится в папке данных
/// агента (csharp.json, через ToolContext.ResolveAgentPath) и переживает
/// рестарт. Трек НЕЗАВИСИМ от рабочей папки: смена WorkDir трек не сбрасывает;
/// явный трек выигрывает у home-преднастройки (даже в workdir харнесса можно
/// оттрекать внешний проект).
///
/// Формат: { "projectFile": "V:\\...\\Game.sln", "projects": ["Game", "Game.Editor"] }
/// Битый/отсутствующий файл → null («трека нет») — не роняет приложение.
/// </summary>
public static class CSharpTrack
{
    public const string FileName = "csharp.json";

    public sealed record Track(string ProjectFile, string[] Projects);

    /// <summary>
    /// Загрузка трека из файла. null — трека нет (файла нет, пуст или повреждён:
    /// повреждённый файл трактуется как «нет трека», а не как ошибка).
    /// </summary>
    public static Track? Load(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return null;
            }
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(filePath));
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return null;
            }
            var file = doc.RootElement.TryGetProperty("projectFile", out var f) ? f.GetString() : null;
            if (string.IsNullOrWhiteSpace(file))
            {
                return null;
            }

            var projects = new List<string>();
            if (doc.RootElement.TryGetProperty("projects", out var p)
                && p.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var el in p.EnumerateArray())
                {
                    var s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        projects.Add(s);
                    }
                }
            }
            return new Track(file, projects.ToArray());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Атомарное сохранение (AtomicFile: temp + replace, директории создаются).</summary>
    public static void Save(string filePath, string projectFile, string[] projects) =>
        AtomicFile.WriteAllText(filePath, System.Text.Json.JsonSerializer.Serialize(
            new { projectFile, projects },
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));

    /// <summary>Снять трек (сброс к home-преднастройке/честной ошибке — см. RoslynToolTarget).</summary>
    public static void Clear(string filePath)
    {
        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }
    }

    /// <summary>
    /// Список проектов из САМОГО файла солюшена (slnx/sln — текст, воркспейс не
    /// нужен — холодная загрузка ради счётчика запрещена). csproj — один проект.
    /// Не распарсилось — пустой массив (трек при этом работает, счётчик 0).
    /// Порт QP CSharpSessionTrack.ParseProjects.
    /// </summary>
    public static string[] ParseProjects(string projectFile)
    {
        try
        {
            return Path.GetExtension(projectFile).ToLowerInvariant() switch
            {
                ".slnx" => ParseSlnx(projectFile),
                ".sln" => ParseSln(projectFile),
                ".csproj" => [Path.GetFileNameWithoutExtension(projectFile)],
                _ => [],
            };
        }
        catch
        {
            return [];
        }
    }

    // slnx — XML: <Project Path="..." Name="..."/> (могут быть вложенными в <Folder>).
    private static string[] ParseSlnx(string path)
    {
        var doc = XDocument.Load(path);
        var names = new List<string>();
        foreach (var el in doc.Descendants("Project"))
        {
            string? name = el.Attribute("Name")?.Value;
            if (string.IsNullOrWhiteSpace(name))
            {
                string? p = el.Attribute("Path")?.Value;
                name = p is null ? null : Path.GetFileNameWithoutExtension(p);
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }
        return names.ToArray();
    }

    // sln — текст: Project("{GUID}") = "Name", "path\to\csproj", "{GUID2}"
    private static string[] ParseSln(string path)
    {
        var names = new List<string>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (!line.StartsWith("Project(\"", StringComparison.Ordinal))
            {
                continue;
            }
            var first = line.IndexOf('"');
            var eq = line.IndexOf(") = \"", first);
            if (eq < 0)
            {
                continue;
            }
            var nameStart = eq + 5;
            var nameEnd = line.IndexOf('"', nameStart);
            if (nameEnd < 0)
            {
                continue;
            }
            var name = line[nameStart..nameEnd];
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }
        return names.ToArray();
    }
}