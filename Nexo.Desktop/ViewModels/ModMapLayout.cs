using System.Windows;
using Nexo.Core.Contracts.Content;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace Nexo.Desktop.ViewModels;

// Compute graph topology and initial placement off the dispatcher. Paths identify local files,
// so shared titles and duplicate mods do not get collapsed into a single node.
internal sealed class ModMapLayout
{
    private const double CellWidth = 224, RowHeight = 61;
    internal sealed class Node(string key, string caption, ModEntry? data, bool problem)
    {
        internal readonly string Key = key;
        internal readonly string Caption = caption;
        internal readonly ModEntry? Data = data;
        internal readonly bool Problem = problem;
        internal readonly List<Connection> Adjacent = [];
        internal readonly HashSet<Node> Users = [];
        internal readonly HashSet<Node> Requires = [];
        internal Group Group = null!;
        internal Rect Bounds;
        internal bool IsHub => Users.Count >= 2 || Data == null;
    }

    internal sealed record Connection(Node From, Node To, ModEdge Edge);

    internal sealed class Group(Node? head)
    {
        internal readonly Node? Head = head;
        internal readonly List<Node> Members = [];
        internal Rect Bounds;
        internal int Rows;

        // The layout is column-major. A dependency such as Fabric API can have
        // hundreds of members. Only visit the cells covered by this viewport.
        internal void CollectVisible(Rect viewport, List<Node> result)
        {
            if (Head != null && viewport.IntersectsWith(Head.Bounds)) result.Add(Head);
            if (Members.Count == 0) return;
            if (viewport.Contains(Bounds)) { result.AddRange(Members); return; }
            var first = Members[0].Bounds;
            var x0 = Math.Max(0, (int)Math.Ceiling((viewport.Left - first.Right) / CellWidth));
            var x1 = Math.Min((Members.Count - 1) / Rows, (int)Math.Floor((viewport.Right - first.Left) / CellWidth));
            var y0 = Math.Max(0, (int)Math.Ceiling((viewport.Top - first.Bottom) / RowHeight));
            var y1 = Math.Min(Rows - 1, (int)Math.Floor((viewport.Bottom - first.Top) / RowHeight));
            for (int column = x0; column <= x1; column++)
            {
                int end = Math.Min(Members.Count - 1, column * Rows + y1);
                for (int i = column * Rows + y0; i <= end; ++i) result.Add(Members[i]);
            }
        }

        internal Node? At(Point point)
        {
            if (Head != null && Head.Bounds.Contains(point)) return Head;
            if (Members.Count == 0) return null;
            var first = Members[0].Bounds;
            int x = (int)Math.Floor((point.X - first.Left) / CellWidth);
            int y = (int)Math.Floor((point.Y - first.Top) / RowHeight);
            if (x < 0 || y < 0 || y >= Rows) return null;
            int index = x * Rows + y;
            return index < Members.Count && Members[index].Bounds.Contains(point) ? Members[index] : null;
        }
        internal void Move(Vector delta)
        {
            Bounds.Offset(delta);
            foreach (var member in Members) member.Bounds.Offset(delta);
            if (Head != null) Head.Bounds.Offset(delta);
        }
    }

    internal readonly Dictionary<string, Node> Nodes = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<Connection> Links = [];
    internal readonly List<Connection> Alerts = [];
    internal readonly List<Group> Groups = [];
    internal Size Size { get; private set; }

    internal ModMapLayout(IReadOnlyList<ModEntry> mods, ModGraph graph, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var mod in mods)
            Nodes.Add(mod.FilePath, new(mod.FilePath, mod.DisplayName, mod, graph.HasProblem(mod)));
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            var target = Nodes[mod.FilePath];
            var visited = new HashSet<(Node, ModEdgeKind)>();
            foreach (var edge in graph.Links(mod))
            {
                Node source;
                if (edge.Target is { } provider) source = Nodes[provider.FilePath];
                else if (edge.MissingId is { } missing)
                {
                    var key = "\0" + missing;
                    if (!Nodes.TryGetValue(key, out var stub)) Nodes[key] = stub = new(key, edge.Label, null, true);
                    source = stub;
                }
                else continue;
                if (source == target || !visited.Add((source, edge.Kind))) continue;
                var link = new Connection(source, target, edge);
                Links.Add(link);
                source.Adjacent.Add(link);
                target.Adjacent.Add(link);
                if (edge.Issue || edge.Kind == ModEdgeKind.Incompatible) Alerts.Add(link);
                if (edge.Kind != ModEdgeKind.Required) continue;
                target.Requires.Add(source);
                source.Users.Add(target);
            }
        }

        // A shared library heads a group. Prefer the more specific library if there are several.
        var assigned = new Dictionary<Node, Group>();
        var loose = new Group(null);
        foreach (var node in Nodes.Values.Where(n => n.IsHub))
        {
            var group = new Group(node);
            assigned[node] = node.Group = group;
            Groups.Add(group);
        }
        foreach (var node in Nodes.Values.Where(n => !n.IsHub))
        {
            var dependency = node.Requires.Where(n => n.IsHub).OrderBy(n => n.Users.Count)
                .ThenBy(n => n.Caption, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (dependency != null) assigned[node] = assigned[dependency];
        }
        // Walk chains iteratively. A cycle with no shared owner stays in the loose group.
        var chain = new List<Node>();
        foreach (var node in Nodes.Values.Where(n => !n.IsHub))
        {
            ct.ThrowIfCancellationRequested();
            var cursor = node;
            chain.Clear();
            while (!assigned.ContainsKey(cursor))
            {
                assigned[cursor] = loose;
                chain.Add(cursor);
                if (cursor.Users.Count != 1) break;
                cursor = cursor.Users.First();
            }
            foreach (var part in chain) assigned[part] = assigned[cursor];
            node.Group = assigned[node];
            node.Group.Members.Add(node);
        }
        if (loose.Members.Count > 0) Groups.Add(loose);
        foreach (var group in Groups)
            group.Members.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Caption, b.Caption));
        Arrange();
    }

    private void SortGroups() => Groups.Sort((a, b) =>
    {
        int result = (a.Head?.Data == null && a.Head != null ? 0 : 1).CompareTo(b.Head?.Data == null && b.Head != null ? 0 : 1);
        if (result == 0) result = b.Members.Count.CompareTo(a.Members.Count);
        if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(a.Head?.Caption, b.Head?.Caption);
        return result != 0 ? result : StringComparer.OrdinalIgnoreCase.Compare(a.Head?.Key, b.Head?.Key);
    });

    internal void BringToFront(Group group)
    {
        if (Groups.Count == 0 || Groups[^1] == group || !Groups.Remove(group)) return;
        Groups.Add(group);
    }

    internal void Arrange()
    {
        SortGroups();
        var lanes = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Nodes.Count * 0.5)));
        var heights = new double[lanes];
        var width = 0d;
        foreach (var group in Groups)
        {
            var count = group.Members.Count;
            var span = Math.Clamp((count + 7) / 8, 1, lanes);
            int start = 0;
            double top = double.MaxValue;
            for (var i = 0; i <= lanes - span; i++)
            {
                var height = heights[i];
                for (int j = 1; j < span && height < top; j++) height = Math.Max(height, heights[i + j]);
                if (height >= top) continue;
                start = i;
                top = height;
                if (top == 0) break;
            }
            int rows = group.Rows = (count + span - 1) / span;
            var x = start * CellWidth + 10;
            var y = top + 10;
            var header = group.Head == null ? 34 : 68;
            var rect = group.Bounds = new Rect(x, y, span * CellWidth - 16, rows * RowHeight + header + 6);
            if (group.Head is { } head)
                head.Bounds = new Rect(x + 10, y + 10, rect.Width - 20, 46);
            for (int i = 0; i < count; i++)
                group.Members[i].Bounds = new Rect(x + 10 + i / rows * CellWidth, y + header + i % rows * RowHeight, CellWidth - 36, 48);
            for (var i = 0; i < span; i++) heights[start + i] = rect.Bottom + 8;
            width = Math.Max(width, rect.Right + 10);
        }
        Size = new Size(width, heights.Max() + 2);
    }

    internal Node? At(Point point)
    {
        for (int index = Groups.Count - 1; index >= 0; index--)
        {
            var group = Groups[index];
            if (!group.Bounds.Contains(point)) continue;
            if (group.At(point) is { } node) return node;
        }
        return null;
    }
}
