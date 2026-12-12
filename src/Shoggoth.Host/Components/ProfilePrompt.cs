namespace Shoggoth.Host.Components;

/// <summary>Явное копирование памятки в черновик. История чата и сам профиль здесь не меняются.</summary>
public static class ProfilePrompt
{
    public static string WithContract(string prompt, string contract)
    {
        var instruction = contract.Trim();
        // Совпадение отдельной строки «JSON» не равно подстроке в «Не используй JSON».
        var lines = "\n" + prompt.ReplaceLineEndings("\n") + "\n";
        var block = "\n" + instruction.ReplaceLineEndings("\n") + "\n";
        if (instruction.Length == 0 || lines.Contains(block, StringComparison.Ordinal))
        {
            return prompt;
        }

        var separator = string.IsNullOrWhiteSpace(prompt) ? "" : "\n\n";
        return prompt + separator + "Формат результата:\n" + instruction;
    }
}
