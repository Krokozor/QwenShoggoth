using System.Text;

namespace Shoggoth.Core.Compaction;

/// <summary>
/// Слои памяти L1/L2/L3 (DESIGN.md §16.5): L1 — глубокая история (слияния),
/// L2 — середина, L3 — свежее. Хранятся в agents/<id>/layers.json.
/// Ротация: новая сводка сегмента → L3, старый L3 → L2, L1+L2 → слияние → новый L1.
/// </summary>
public sealed class AgentLayers
{
    public string? L1 { get; set; }

    public string? L2 { get; set; }

    public string? L3 { get; set; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(L1) && string.IsNullOrWhiteSpace(L2) && string.IsNullOrWhiteSpace(L3);

    /// <summary>Блок для системного промпта (инжектится после компакции).</summary>
    public string ToPromptBlock()
    {
        var sb = new StringBuilder();
        AppendLayer(sb, "L1 (история)", L1);
        AppendLayer(sb, "L2 (середина)", L2);
        AppendLayer(sb, "L3 (свежее)", L3);
        return sb.ToString().Trim();
    }

    private static void AppendLayer(StringBuilder sb, string title, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        sb.Append("### Слой памяти ").Append(title).Append('\n')
          .Append(content.Trim()).Append("\n\n");
    }
}