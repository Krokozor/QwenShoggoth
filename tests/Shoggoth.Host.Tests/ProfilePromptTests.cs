using Shoggoth.Host.Components;

namespace Shoggoth.Host.Tests;

public class ProfilePromptTests
{
    [Fact]
    public void WithContract_KeepsRoleAndAddsInstructionsOnlyOnce()
    {
        var draft = ProfilePrompt.WithContract("Ревьюер", " Файл\nСтрока ");

        Assert.Equal("Ревьюер\n\nФормат результата:\nФайл\nСтрока", draft);
        Assert.Equal(draft, ProfilePrompt.WithContract(draft, "Файл\r\nСтрока"));
    }

    [Fact]
    public void WithContract_EmptyContractLeavesPromptUnchanged()
    {
        Assert.Equal("Аналитик\n", ProfilePrompt.WithContract("Аналитик\n", " \n "));
    }

    [Fact]
    public void WithContract_DoesNotMistakeSubstringForCopiedBlock()
    {
        Assert.EndsWith("Формат результата:\nJSON", ProfilePrompt.WithContract("Проверь JSON", "JSON"));
    }

    [Fact]
    public void WithContract_AllowsContractOnly()
    {
        Assert.Equal("Формат результата:\nСписок", ProfilePrompt.WithContract("", "Список"));
    }
}
