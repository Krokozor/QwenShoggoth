using System.Text.RegularExpressions;
using Shoggoth.Core.Git;
using Shoggoth.Core.Security;

namespace Shoggoth.Host.Components;

public sealed record PatchLine(string Text, int? Old = null, int? New = null);
public sealed record PatchFile(string Path, List<PatchLine> Lines);
public sealed record DiffSnapshot(ReviewDiff Comparison, string Left, string Right, List<PatchFile> Files)
{
    // Для трёх точек левая сторона — общая база, а не вершина первой ветки.
    public static async Task<(string Left, string Right)> ResolveAsync(IGitService git, RepoConfig repo, ReviewDiff diff)
    {
        var names = diff.Range.Split("...");
        var revs = await git.RunAsync(repo.Path, ["rev-parse", "--revs-only", "--end-of-options",
            "refs/heads/" + names[0], "refs/heads/" + names[1]]);
        var ids = revs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!revs.Success || ids.Length != 2 || ids.Any(id => !id.All(Uri.IsHexDigit)))
            throw new InvalidOperationException($"Не найдены ветки {diff.Range}");
        var common = await git.RunAsync(repo.Path, ["merge-base", ids[0], ids[1]]);
        if (!common.Success) throw new InvalidOperationException("Не найдена общая база сравнения");
        return (common.Output.Trim(), ids[1]);
    }

    public static async Task<DiffSnapshot> LoadAsync(IGitService git, RepoConfig repo, ReviewDiff diff)
    {
        var (left, right) = await ResolveAsync(git, repo, diff);
        var patch = await git.RunAsync(repo.Path, ["-c", "core.quotePath=false", "diff",
            "--no-ext-diff", "--no-color", "--no-renames", "--src-prefix=a/", "--dst-prefix=b/", left, right, "--"]);
        if (!patch.Success || patch.Output.Length > 1_000_000)
            throw new InvalidOperationException("Не удалось получить полный diff до 1 МБ. Проверьте ветки в Git.");
        return Parse(diff, left, right, patch.Output);
    }

    public static DiffSnapshot Parse(ReviewDiff comparison, string left, string right, string patch)
    {
        var files = new List<PatchFile>();
        int old = 0, current = 0;
        var inHunk = false;
        foreach (var line in patch.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("diff --git "))
            {
                files.Add(new(line[11..], []));
                inHunk = false;
            }
            if (files.Count == 0) continue;
            if (!inHunk && (line.StartsWith("--- a/") || line.StartsWith("+++ b/")))
                files[^1] = files[^1] with { Path = line[6..].TrimEnd('\t') };
            if (line.StartsWith("@@ "))
            {
                var match = Regex.Match(line, @"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@");
                inHunk = match.Success;
                if (inHunk)
                {
                    old = int.Parse(match.Groups[1].Value);
                    current = int.Parse(match.Groups[2].Value);
                }
            }
            files[^1].Lines.Add(!inHunk || line.Length == 0 ? new(line) : line[0] switch
            {
                '-' => new(line, old++, null),
                '+' => new(line, null, current++),
                ' ' => new(line, old++, current++),
                _ => new(line)
            });
        }
        return new(comparison, left, right, files);
    }

    public DiffNote Note(PatchFile file, PatchLine line, int count, string message)
    {
        var before = line.New is null;
        var start = line.New ?? line.Old ?? throw new InvalidOperationException("Выберите строку кода.");
        var index = file.Lines.FindIndex(item => ReferenceEquals(item, line));
        var lines = file.Lines.Skip(index).Take(count).ToList();
        if (count is < 1 or > 12 || lines.Count != count || lines.Where((item, n) =>
            (before ? item.Old : item.New) != start + n).Any())
            throw new InvalidOperationException("Выберите до 12 соседних строк одной стороны сравнения.");
        var quote = string.Join('\n', lines.Select(l => l.Text[1..]));
        if (string.IsNullOrWhiteSpace(quote) || quote.Length > 1200 || string.IsNullOrWhiteSpace(message))
            throw new InvalidOperationException("Нужны непустая цитата до 1200 символов и замечание.");
        return new(Comparison, file.Path, before, before ? Left : Right, start, quote, message.Trim());
    }
}

public sealed record DiffNote(ReviewDiff Comparison, string Path, bool Before, string Revision,
    int Start, string Quote, string Message)
{
    private string Range(int start) => $"{start}–{start + Quote.Count(ch => ch == '\n')}";
    public string Location { get; private set; } = "исходная позиция";

    public string Locate(string revision, string? content)
    {
        if (revision == Revision) return "исходная позиция";
        if (content is null) return "устарело или файл недоступен";
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        var expected = Quote.Split('\n');
        var hits = Enumerable.Range(0, Math.Max(0, lines.Length - expected.Length + 1))
            .Where(i => lines.AsSpan(i, expected.Length).SequenceEqual(expected)).Take(2).ToList();
        return hits.Count switch
        {
            0 => "устарело — фрагмент исчез",
            1 => $"сейчас {Range(hits[0] + 1)} в {revision[..Math.Min(12, revision.Length)]}",
            _ => "неоднозначно — несколько совпадений"
        };
    }

    public async Task RefreshAsync(IGitService git, RepoConfig repo)
    {
        var (left, right) = await DiffSnapshot.ResolveAsync(git, repo, Comparison);
        var revision = Before ? left : right;
        if (revision == Revision) { Location = "исходная позиция"; return; }
        var file = await git.RunAsync(repo.Path, ["show", $"{revision}:{Path}"]);
        Location = Locate(revision, file.Success && file.Output.Length <= 1_000_000 ? file.Output : null);
    }

    public string Describe() => SecretRedactor.Redact(
        $"{Comparison.Title} · {(Before ? "до" : "после")} · {Path}:{Range(Start)} @ {Revision} · {Location}\n" +
        $"> {Quote.Replace("\n", "\n> ")}\n{Message}");
}
