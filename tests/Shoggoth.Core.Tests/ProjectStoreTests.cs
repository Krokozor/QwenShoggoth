using Shoggoth.Core.Projects;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// JsonProjectStore (PROJECTS.md, волна 1): источник истины — каталоги
/// проектов; projects.json — кэш. Синтез записи при отсутствующем/битом
/// project.json, удаление из кэша, wire-формат.
/// </summary>
public class ProjectStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_projects_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly JsonFileStore _store;
    private readonly JsonProjectStore _projects;

    public ProjectStoreTests()
    {
        Directory.CreateDirectory(_root);
        _store = new JsonFileStore(_root);
        _projects = new JsonProjectStore(_store);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    [Fact]
    public void LoadAll_NoDirectories_Empty()
    {
        Assert.Empty(_projects.LoadAll());
    }

    [Fact]
    public void Save_ThenLoadAll_Roundtrip()
    {
        var project = new Project
        {
            Id = "aaaa1111",
            Name = "Тест",
            NameSource = ProjectNameSource.Pending,
            Status = ProjectStatus.Paused,
        };

        _projects.Save(project);

        var loaded = Assert.Single(_projects.LoadAll());
        Assert.Equal("aaaa1111", loaded.Id);
        Assert.Equal("Тест", loaded.Name);
        Assert.Equal(ProjectNameSource.Pending, loaded.NameSource);
        Assert.Equal(ProjectStatus.Paused, loaded.Status);
    }

    [Fact]
    public void Save_WritesProjectJsonAndCache()
    {
        _projects.Save(new Project { Id = "aaaa1111", Name = "Тест" });

        Assert.True(File.Exists(Path.Combine(_root, "projects", "aaaa1111", "project.json")));
        Assert.True(File.Exists(Path.Combine(_root, "projects.json")));
    }

    [Fact]
    public void Find_Existing_ReturnsProject()
    {
        _projects.Save(new Project { Id = "aaaa1111", Name = "А" });
        _projects.Save(new Project { Id = "bbbb2222", Name = "Б" });

        var found = _projects.Find("bbbb2222");

        Assert.NotNull(found);
        Assert.Equal("Б", found!.Name);
        Assert.Null(_projects.Find("zzzz9999"));
    }

    [Fact]
    public void LoadAll_MissingProjectJson_SynthesizesFromDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_root, "projects", "bbbb2222"));

        var loaded = Assert.Single(_projects.LoadAll());
        Assert.Equal("bbbb2222", loaded.Id);
        Assert.Equal("bbbb2222", loaded.Name);
        Assert.Equal(ProjectNameSource.User, loaded.NameSource);
    }

    [Fact]
    public void LoadAll_CorruptProjectJson_SynthesizesFromDirectory()
    {
        var dir = Path.Combine(_root, "projects", "cccc3333");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "project.json"), "{ не json");

        var loaded = Assert.Single(_projects.LoadAll());
        Assert.Equal("cccc3333", loaded.Id);
        Assert.Equal(ProjectNameSource.User, loaded.NameSource);
    }

    [Fact]
    public void LoadAll_IgnoresFilesInProjectsDir()
    {
        Directory.CreateDirectory(Path.Combine(_root, "projects"));
        File.WriteAllText(Path.Combine(_root, "projects", "README.txt"), "x");

        Assert.Empty(_projects.LoadAll());
    }

    [Fact]
    public void Delete_RemovesFromCache()
    {
        _projects.Save(new Project { Id = "aaaa1111", Name = "А" });
        _projects.Save(new Project { Id = "bbbb2222", Name = "Б" });

        Assert.True(_projects.Delete("aaaa1111"));

        var cache = _store.Read<List<Project>>("projects.json");
        Assert.NotNull(cache);
        Assert.DoesNotContain(cache!, p => p.Id == "aaaa1111");
        Assert.Contains(cache!, p => p.Id == "bbbb2222");

        Assert.False(_projects.Delete("zzzz9999"));
    }

    [Fact]
    public void RebuildCache_RestoresIndexFromDirectories()
    {
        _projects.Save(new Project { Id = "aaaa1111", Name = "А" });
        File.Delete(Path.Combine(_root, "projects.json"));

        _projects.RebuildCache();

        var cache = _store.Read<List<Project>>("projects.json");
        Assert.NotNull(cache);
        Assert.Equal("aaaa1111", Assert.Single(cache!).Id);
    }

    [Fact]
    public void Project_WireFormat_SnakeCaseEnums()
    {
        _projects.Save(new Project { Id = "aaaa1111", Name = "Тест", NameSource = ProjectNameSource.Pending });

        var text = File.ReadAllText(Path.Combine(_root, "projects", "aaaa1111", "project.json"));
        Assert.Contains("\"NameSource\"", text);
        Assert.Contains("\"pending\"", text);
    }
}
