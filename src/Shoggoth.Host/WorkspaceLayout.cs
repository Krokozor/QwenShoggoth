namespace Shoggoth.Host;

/// <summary>
/// Дефолтная раскладка нод «Пространства» (Фаза 0 WORKSPACE_DECOMPOSE):
/// аккуратное дерево — листья получают слоты слева направо, родители
/// центрируются над детьми, глубина = уровень Y. Чистая функция без
/// зависимостей от Blazor/JS: выносится из Workspace.razor, чтобы
/// раскладку можно было покрыть xunit-тестами (см. WorkspaceLayoutTests).
///
/// Слот = дефолтная ширина ноды (--ws-node-min-w = 400px в app.css) +
/// зазор 60; levelH — дефолтная высота (420) + тот же зазор. Слот уже
/// ширины ноды — соседние листья наезжали бы друг на друга.
///
/// Родитель, которого нет в списке, или нода со своим же ParentId —
/// корень. Дубликаты Id — ArgumentException (ToDictionary), как было
/// в исходном Layout(): молча сливать ноды нельзя.
/// </summary>
public static class WorkspaceLayout
{
    /// <summary>Минимальная проекция ноды, нужная раскладке.</summary>
    public sealed record Node(string Id, string? ParentId)
    {
        public double AutoX { get; set; }
        public double AutoY { get; set; }
    }

    public const double SlotWidth = 460;
    public const double LevelHeight = 480;

    public static void Assign(IReadOnlyList<Node> nodes)
    {
        var byId = nodes.ToDictionary(n => n.Id);
        var children = new Dictionary<string, List<Node>>();
        var roots = new List<Node>();
        foreach (var node in nodes)
        {
            if (node.ParentId is not null && byId.ContainsKey(node.ParentId)
                && node.ParentId != node.Id)
            {
                if (!children.TryGetValue(node.ParentId, out var list))
                {
                    children[node.ParentId] = list = [];
                }

                list.Add(node);
            }
            else
            {
                roots.Add(node);
            }
        }

        var nextLeaf = 0;
        void AssignX(Node node)
        {
            if (children.TryGetValue(node.Id, out var kids) && kids.Count > 0)
            {
                foreach (var kid in kids)
                {
                    AssignX(kid);
                }

                node.AutoX = (kids[0].AutoX + kids[^1].AutoX) / 2;
            }
            else
            {
                node.AutoX = nextLeaf * SlotWidth;
                nextLeaf++;
            }
        }

        void AssignY(Node node, int depth)
        {
            node.AutoY = depth * LevelHeight;
            if (children.TryGetValue(node.Id, out var kids))
            {
                foreach (var kid in kids)
                {
                    AssignY(kid, depth + 1);
                }
            }
        }

        foreach (var root in roots)
        {
            AssignX(root);
            AssignY(root, 0);
        }
    }
}
