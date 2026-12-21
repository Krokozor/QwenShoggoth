using System.Text.RegularExpressions;
using Shoggoth.Host;
using Xunit;

namespace Shoggoth.Host.Tests;

/// <summary>
/// Guard-тест дрейфа ключей localStorage между C# и JS (чекпойнт
/// WORKSPACE_DECOMPOSE): реестр <see cref="WorkspaceStorageKeys"/> и константы
/// в начале workspace.js — два источника одной правды. Ключ, поменянный только
/// на одной стороне, молча теряет состояние другой. Тест статически читает
/// workspace.js и сверяет множество литералов с реестром.
/// </summary>
public class WorkspaceJsStorageKeysTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !dir.EnumerateFiles("*.slnx").Any()
               && !dir.EnumerateFiles("*.sln").Any())
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static string ReadWorkspaceJs()
    {
        var path = Path.Combine(RepoRoot(), "src", "Shoggoth.Host", "wwwroot", "workspace.js");
        Assert.True(File.Exists(path), $"workspace.js не найден: {path}");
        return File.ReadAllText(path);
    }

    [Fact]
    public void WorkspaceJs_UsesExactlyTheRegisteredWorkspaceKeys()
    {
        var found = Regex.Matches(ReadWorkspaceJs(), @"shoggoth\.workspace-[a-z0-9-]+-v\d+")
            .Select(m => m.Value)
            .ToHashSet();

        var expected = new[]
        {
            WorkspaceStorageKeys.Layout,
            WorkspaceStorageKeys.LayoutPrev,
            WorkspaceStorageKeys.EdgeStyle,
            WorkspaceStorageKeys.SpawnStyle,
            WorkspaceStorageKeys.AnimEnabled,
            WorkspaceStorageKeys.SquirmEco,
            WorkspaceStorageKeys.Background,
            WorkspaceStorageKeys.NodeSep,
        }.ToHashSet();

        Assert.Equal(expected, found);
    }

    [Fact]
    public void WorkspaceJs_MirrorsUiPrefsKey()
        => Assert.Contains(WorkspaceStorageKeys.UiPrefsMirror, ReadWorkspaceJs());

    [Fact]
    public void WorkspaceJs_UsesChatLockPrefix()
        // Замок скролла ноды читает JS напрямую (C# пишет через JS.Invoke).
        => Assert.Contains(WorkspaceStorageKeys.ChatLock(""), ReadWorkspaceJs());
}
