using System.Globalization;

namespace OpsDashboard.Core.Services;

public sealed record PlacedNode(ServiceNode Node, double X, double Y, double Width, double Height, int Rank);

/// <param name="Path">SVG path data.</param>
/// <param name="LabelX">Where to put the edge's label.</param>
public sealed record PlacedEdge(ServiceEdge Edge, string Path, double LabelX, double LabelY, bool Backwards);

public sealed record MapLayout(IReadOnlyList<PlacedNode> Nodes, IReadOnlyList<PlacedEdge> Edges, double Width, double Height);

/// <summary>
/// Lays the map out left to right: callers before the services they call (by longest call path), then each column
/// ordered so lines cross as little as possible. Calls that go back (cycles) curve underneath. Pure.
/// </summary>
public static class ServiceLayout
{
    public const double NodeWidth = 210;
    public const double NodeHeight = 74;
    public const double ColumnGap = 130;
    public const double RowGap = 30;
    public const double Margin = 24;

    public static MapLayout Compute(ServiceMap map)
    {
        var nodes = map.Nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var edges = map.Edges.Where(e => nodes.ContainsKey(e.From) && nodes.ContainsKey(e.To) && !e.From.Equals(e.To, StringComparison.OrdinalIgnoreCase)).ToList();
        var outgoing = edges.ToLookup(e => e.From, StringComparer.OrdinalIgnoreCase);

        // Drop the edges that close a cycle (found by depth-first search) so ranks are well defined.
        var back = new HashSet<ServiceEdge>();
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 1 visiting, 2 done
        void Visit(string id)
        {
            state[id] = 1;
            foreach (var e in outgoing[id].OrderBy(e => e.To, StringComparer.OrdinalIgnoreCase))
            {
                switch (state.GetValueOrDefault(e.To))
                {
                    case 1: back.Add(e); break;
                    case 0: Visit(e.To); break;
                }
            }
            state[id] = 2;
        }
        foreach (var id in nodes.Keys.OrderBy(id => edges.Any(e => e.To.Equals(id, StringComparison.OrdinalIgnoreCase)) ? 1 : 0).ThenBy(id => id, StringComparer.OrdinalIgnoreCase))
        {
            if (state.GetValueOrDefault(id) == 0)
                Visit(id);
        }
        var forward = edges.Where(e => !back.Contains(e)).ToList();

        // Rank = longest path from a node with no callers.
        var rank = nodes.Keys.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var e in forward)
            {
                if (rank[e.To] < rank[e.From] + 1)
                {
                    rank[e.To] = rank[e.From] + 1;
                    changed = true;
                }
            }
        }

        // Order each column: services first, then by name; then two passes placing nodes near their callers.
        var columns = rank.GroupBy(r => r.Value).OrderBy(g => g.Key)
            .Select(g => g.Select(r => r.Key).OrderBy(id => nodes[id].Kind).ThenBy(id => nodes[id].Name, StringComparer.OrdinalIgnoreCase).ToList())
            .ToList();
        var position = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        void Number() { foreach (var column in columns) for (var i = 0; i < column.Count; i++) position[column[i]] = i; }
        Number();
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var column in columns.Skip(1))
            {
                var order = column
                    .Select(id => (id, callers: forward.Where(e => e.To.Equals(id, StringComparison.OrdinalIgnoreCase)).Select(e => position[e.From]).ToList()))
                    .OrderBy(x => x.callers.Count == 0 ? double.MaxValue : x.callers.Average())
                    .ThenBy(x => nodes[x.id].Name, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.id)
                    .ToList();
                column.Clear();
                column.AddRange(order);
            }
            Number();
        }

        var tallest = columns.Count == 0 ? 0 : columns.Max(c => c.Count);
        var height = Margin * 2 + Math.Max(1, tallest) * NodeHeight + Math.Max(0, tallest - 1) * RowGap + (back.Count > 0 ? 60 : 0);
        var placed = new Dictionary<string, PlacedNode>(StringComparer.OrdinalIgnoreCase);
        for (var c = 0; c < columns.Count; c++)
        {
            // Centre shorter columns vertically.
            var columnHeight = columns[c].Count * NodeHeight + (columns[c].Count - 1) * RowGap;
            var top = Margin + (tallest * NodeHeight + (tallest - 1) * RowGap - columnHeight) / 2;
            for (var i = 0; i < columns[c].Count; i++)
            {
                var id = columns[c][i];
                placed[id] = new PlacedNode(nodes[id], Margin + c * (NodeWidth + ColumnGap), top + i * (NodeHeight + RowGap), NodeWidth, NodeHeight, c);
            }
        }

        var bottom = placed.Count == 0 ? Margin : placed.Values.Max(p => p.Y + p.Height);
        var placedEdges = edges.Select(e => Route(e, placed[e.From], placed[e.To], back.Contains(e) || placed[e.To].Rank <= placed[e.From].Rank, bottom)).ToList();
        var width = Margin * 2 + Math.Max(1, columns.Count) * NodeWidth + Math.Max(0, columns.Count - 1) * ColumnGap;
        return new MapLayout(placed.Values.ToList(), placedEdges, width, height);
    }

    private static PlacedEdge Route(ServiceEdge edge, PlacedNode from, PlacedNode to, bool backwards, double bottom)
    {
        if (!backwards)
        {
            double sx = from.X + from.Width, sy = from.Y + from.Height / 2, tx = to.X, ty = to.Y + to.Height / 2;
            var bend = (tx - sx) / 2;
            return new PlacedEdge(edge, $"M {F(sx)} {F(sy)} C {F(sx + bend)} {F(sy)}, {F(tx - bend)} {F(ty)}, {F(tx)} {F(ty)}", (sx + tx) / 2, (sy + ty) / 2, false);
        }

        // Back to an earlier (or the same) column: leave from the bottom, loop under everything, come up into the target.
        double bx = from.X + from.Width / 2, by = from.Y + from.Height, ex = to.X + to.Width / 2, ey = to.Y + to.Height, low = bottom + 40;
        return new PlacedEdge(edge, $"M {F(bx)} {F(by)} C {F(bx)} {F(low)}, {F(ex)} {F(low)}, {F(ex)} {F(ey)}", (bx + ex) / 2, low - 10, true);
    }

    private static string F(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}
