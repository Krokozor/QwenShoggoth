using System.Text;
using System.Text.Json;
using Shoggoth.Core.Tools;

namespace Shoggoth.Host;

/// <summary>
/// CHAT_VISUALS волна 3 (переписана по фидбэку владельца 2026-12-25: прежний
/// «весь old_string красным / весь new_string зелёным» выглядел мусором):
/// настоящий построчный дифф edit_file из структурированных аргументов вызова.
/// LCS-сличение old_string и new_string после срезки общего префикса/суффикса;
/// унивид-вид: hunks «@@ … @@», контекст 3 строки, номера строк, счётчик
/// +N −M в шапке файла. write_file — целиком зелёный pre (полная перезапись)
/// с тем же счётчиком. Ограничители: LCS-матрица ≤ MaxLcsCells (больше — середина
/// оптом), рендер ≤ MaxRenderedLines строк (иначе голова+хвост и «⋯ пропущено ⋯»).
///
/// Чистая функция — тестируется в Host.Tests (конвенция ChatStyle/AgentMarkdown).
/// Весь текст экранируется: аргументы приходят от модели, разметка — наша.
/// </summary>
public static class FileToolDiff
{
    private const int Context = 3;
    private const long MaxLcsCells = 4_000_000;
    private const int MaxRenderedLines = 1500;

    /// <summary>
    /// Отрендерить вызов как дифф. False — для прочих тулз и непарсящихся
    /// аргументов (вызывающий деградирует в сырой JSON аргументов).
    /// </summary>
    public static bool TryRender(string toolName, string argumentsJson, out string html)
    {
        html = "";
        if (toolName != ToolNames.WriteFile && toolName != ToolNames.EditFile)
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetString(root, "path", out var path))
            {
                return false;
            }

            var sb = new StringBuilder();
            sb.Append("<div class=\"file-diff\"><div class=\"file-diff-path\">")
              .Append(Escape(path));

            if (toolName == ToolNames.EditFile)
            {
                if (!TryGetString(root, "old_string", out var oldString)
                    || !TryGetString(root, "new_string", out var newString))
                {
                    return false;
                }

                var ops = ComputeDiffOps(SplitLines(oldString), SplitLines(newString));
                // Счётчик — по ПОЛНОМУ диффу (как git): усечение DOM не должно
                // врать про размер правки (+750 −750 при реальных +2001 −2001).
                AppendStats(sb, CountAdded(ops), CountRemoved(ops));
                sb.Append("</div>");
                AppendBody(sb, TruncateForDom(ops));
            }
            else
            {
                if (!TryGetString(root, "content", out var content))
                {
                    return false;
                }

                var lines = SplitLines(content);
                AppendStats(sb, lines.Length, 0);
                sb.Append("</div><pre class=\"file-diff-new\">")
                  .Append(Escape(string.Join("\n", lines.Select(line => "+ " + line))))
                  .Append("</pre>");
            }

            sb.Append("</div>");
            html = sb.ToString();
            return true;
        }
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = "";
        return root.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && (value = property.GetString() ?? "") is not null;
    }

    private enum OpKind { Equal, Delete, Insert, Omit }

    /// <summary>Одна операция диффа. Номера строк — 0-based внутри своего
    /// фрагмента (у edit_file позиции в файле нет — аргументы только фрагмент).
    /// Omit: Omitted = сколько строк пропущено (усечение хвоста ради DOM).</summary>
    private readonly record struct DiffOp(OpKind Kind, string Text, int OldLine, int NewLine, int Omitted);

    /// <summary>CRLF→LF, срезка пустого хвостового элемента после последнего
    /// перевода строки (иначе у контента, оканчивающегося на "\n", в диффе
    /// висит лишняя пустая строка).</summary>
    private static string[] SplitLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0)
        {
            lines = lines[..^1];
        }
        return lines;
    }

    private static List<DiffOp> ComputeDiffOps(string[] oldLines, string[] newLines)
    {
        var ops = new List<DiffOp>();

        // Общий префикс/суффикс срезаем — LCS от этого не меняется, а типичная
        // правка (локальный фрагмент в большом тексте) сразу становится мелкой.
        int prefix = 0;
        while (prefix < oldLines.Length && prefix < newLines.Length
               && oldLines[prefix] == newLines[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < oldLines.Length - prefix && suffix < newLines.Length - prefix
               && oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
        {
            suffix++;
        }

        for (int i = 0; i < prefix; i++)
        {
            ops.Add(new DiffOp(OpKind.Equal, oldLines[i], i, i, 0));
        }

        DiffMiddle(oldLines, prefix, oldLines.Length - suffix,
                   newLines, prefix, newLines.Length - suffix, ops);

        for (int i = 0; i < suffix; i++)
        {
            int oldIndex = oldLines.Length - suffix + i;
            ops.Add(new DiffOp(OpKind.Equal, oldLines[oldIndex], oldIndex, newLines.Length - suffix + i, 0));
        }

        return ops;
    }

    /// <summary>LCS-матрица по середине (после срезки префикса/суффикса).
    /// Если произведение сторон больше MaxLcsCells — не считаем: середина
    /// оптом (все старые строки удалены, все новые добавлены).</summary>
    private static void DiffMiddle(
        string[] oldLines, int oldStart, int oldEnd,
        string[] newLines, int newStart, int newEnd,
        List<DiffOp> ops)
    {
        int n = oldEnd - oldStart;
        int m = newEnd - newStart;
        if (n == 0 && m == 0)
        {
            return;
        }

        if ((long)n * m > MaxLcsCells)
        {
            for (int i = oldStart; i < oldEnd; i++)
            {
                ops.Add(new DiffOp(OpKind.Delete, oldLines[i], i, -1, 0));
            }
            for (int j = newStart; j < newEnd; j++)
            {
                ops.Add(new DiffOp(OpKind.Insert, newLines[j], -1, j, 0));
            }
            return;
        }

        // dp[i,j] — длина НОП oldLines[oldStart+i..oldEnd) и newLines[newStart+j..newEnd)
        var dp = new int[(n + 1) * (m + 1)];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                dp[i * (m + 1) + j] = oldLines[oldStart + i] == newLines[newStart + j]
                    ? dp[(i + 1) * (m + 1) + (j + 1)] + 1
                    : Math.Max(dp[(i + 1) * (m + 1) + j], dp[i * (m + 1) + (j + 1)]);
            }
        }

        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (oldLines[oldStart + x] == newLines[newStart + y])
            {
                ops.Add(new DiffOp(OpKind.Equal, oldLines[oldStart + x], oldStart + x, newStart + y, 0));
                x++;
                y++;
            }
            else if (dp[(x + 1) * (m + 1) + y] >= dp[x * (m + 1) + (y + 1)])
            {
                ops.Add(new DiffOp(OpKind.Delete, oldLines[oldStart + x], oldStart + x, -1, 0));
                x++;
            }
            else
            {
                ops.Add(new DiffOp(OpKind.Insert, newLines[newStart + y], -1, newStart + y, 0));
                y++;
            }
        }

        while (x < n)
        {
            ops.Add(new DiffOp(OpKind.Delete, oldLines[oldStart + x], oldStart + x, -1, 0));
            x++;
        }
        while (y < m)
        {
            ops.Add(new DiffOp(OpKind.Insert, newLines[newStart + y], -1, newStart + y, 0));
            y++;
        }
    }

    /// <summary>Потолок DOM: больше MaxRenderedLines операций — голова, «⋯
    /// пропущено ⋯», хвост. Номера строк в операциях абсолютные, поэтому
    /// заголовки hunks остаются верными после усечения.</summary>
    private static List<DiffOp> TruncateForDom(List<DiffOp> ops)
    {
        if (ops.Count <= MaxRenderedLines)
        {
            return ops;
        }

        int half = MaxRenderedLines / 2;
        var truncated = new List<DiffOp>(MaxRenderedLines + 1);
        truncated.AddRange(ops.Take(half));
        truncated.Add(new DiffOp(OpKind.Omit, "", -1, -1, ops.Count - MaxRenderedLines));
        truncated.AddRange(ops.Skip(ops.Count - half));
        return truncated;
    }

    /// <summary>Hunk = полуинтервал [From, To) операций: регион изменений ±
    /// контекст. Окна, которые пересекаются или касаются, сливаются в один
    /// hunk (зазор между регионами ≤ 2*Context — как в git unified).</summary>
    private static List<(int From, int To)> BuildHunks(List<DiffOp> ops)
    {
        var hunks = new List<(int From, int To)>();
        int i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind is not (OpKind.Delete or OpKind.Insert))
            {
                i++;
                continue;
            }

            int regionEnd = i;
            while (regionEnd < ops.Count && ops[regionEnd].Kind is OpKind.Delete or OpKind.Insert)
            {
                regionEnd++;
            }

            int from = Math.Max(0, i - Context);
            int to = Math.Min(ops.Count, regionEnd + Context);
            if (hunks.Count > 0 && from <= hunks[^1].To)
            {
                hunks[^1] = (hunks[^1].From, Math.Max(hunks[^1].To, to));
            }
            else
            {
                hunks.Add((from, to));
            }

            i = regionEnd;
        }

        return hunks;
    }

    private static void AppendBody(StringBuilder sb, List<DiffOp> ops)
    {
        var hunks = BuildHunks(ops);
        if (hunks.Count == 0)
        {
            // Старое и новое идентичны — тела диффа нет (шапка с +0 −0 остаётся).
            return;
        }

        sb.Append("<div class=\"file-diff-body\">");
        foreach (var (from, to) in hunks)
        {
            AppendHunkHeader(sb, ops, from, to);
            for (int i = from; i < to; i++)
            {
                AppendLine(sb, ops[i]);
            }
        }
        sb.Append("</div>");
    }

    private static void AppendHunkHeader(StringBuilder sb, List<DiffOp> ops, int from, int to)
    {
        int oldCount = 0, newCount = 0, oldStart = -1, newStart = -1;
        for (int i = from; i < to; i++)
        {
            var op = ops[i];
            if (op.Kind is OpKind.Equal or OpKind.Delete)
            {
                oldCount++;
                oldStart = oldStart >= 0 ? oldStart : op.OldLine;
            }
            if (op.Kind is OpKind.Equal or OpKind.Insert)
            {
                newCount++;
                newStart = newStart >= 0 ? newStart : op.NewLine;
            }
        }

        sb.Append("<div class=\"file-diff-hunk\">@@ ");
        AppendSide(sb, "-", oldStart, oldCount);
        sb.Append(' ');
        AppendSide(sb, "+", newStart, newCount);
        sb.Append(" @@</div>");
    }

    /// <summary>«-12,7» / «-12» (count=1) / «-0,0» (нет старых строк) — формат git.</summary>
    private static void AppendSide(StringBuilder sb, string sign, int start, int count)
    {
        if (count == 0)
        {
            sb.Append(sign).Append("0,0");
            return;
        }

        sb.Append(sign).Append(start + 1);
        if (count > 1)
        {
            sb.Append(',').Append(count);
        }
    }

    private static void AppendLine(StringBuilder sb, DiffOp op)
    {
        switch (op.Kind)
        {
            case OpKind.Omit:
                sb.Append("<div class=\"file-diff-line fd-omit\"><span class=\"fd-code\">⋯ пропущено ")
                  .Append(op.Omitted.ToString(System.Globalization.CultureInfo.InvariantCulture))
                  .Append(" строк ⋯</span></div>");
                return;
            case OpKind.Delete:
                sb.Append("<div class=\"file-diff-line fd-del\"><span class=\"fd-ln\">")
                  .Append((op.OldLine + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                  .Append("</span><span class=\"fd-sign\">-</span><span class=\"fd-code\">")
                  .Append(Escape(op.Text)).Append("</span></div>");
                return;
            case OpKind.Insert:
                sb.Append("<div class=\"file-diff-line fd-add\"><span class=\"fd-ln\">")
                  .Append((op.NewLine + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                  .Append("</span><span class=\"fd-sign\">+</span><span class=\"fd-code\">")
                  .Append(Escape(op.Text)).Append("</span></div>");
                return;
            default:
                sb.Append("<div class=\"file-diff-line fd-ctx\"><span class=\"fd-ln\">")
                  .Append((op.OldLine + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                  .Append("</span><span class=\"fd-sign\"> </span><span class=\"fd-code\">")
                  .Append(Escape(op.Text)).Append("</span></div>");
                return;
        }
    }

    private static int CountAdded(List<DiffOp> ops) => ops.Count(op => op.Kind == OpKind.Insert);

    private static int CountRemoved(List<DiffOp> ops) => ops.Count(op => op.Kind == OpKind.Delete);

    private static void AppendStats(StringBuilder sb, int added, int removed)
    {
        sb.Append("<span class=\"file-diff-stats\">")
          .Append("<span class=\"fd-stat-add\">+")
          .Append(added.ToString(System.Globalization.CultureInfo.InvariantCulture))
          .Append("</span>");
        if (removed > 0)
        {
            sb.Append("<span class=\"fd-stat-del\">−")
              .Append(removed.ToString(System.Globalization.CultureInfo.InvariantCulture))
              .Append("</span>");
        }
        sb.Append("</span>");
    }

    private static string Escape(string text) => text
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;");
}