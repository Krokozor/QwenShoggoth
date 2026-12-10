// CLI-харнесс (DESIGN.md §16.18): argv-диспетчер, exit codes 0=PASS / 1=FAIL / 2=SKIP-или-неизвестный.
// Сценарий = метод, фикстура = temp-каталог, результат = код возврата.
// Ассертим внешний эффект, при провале печатаем диагностику.
using Shoggoth.Harness;

return args.Length > 0
    ? args[0] switch
    {
        "storage-roundtrip" => await Scenarios.StorageRoundtrip(),
        "scripted-llm" => await Scenarios.ScriptedLlm(),
        "agent-turn" => await Scenarios.AgentTurn(),
        "persistence" => await Scenarios.Persistence(),
        "git-review-flow" => await Scenarios.GitReviewFlow(),
        _ => Scenarios.Usage(args[0]),
    }
    : Scenarios.Usage(null);