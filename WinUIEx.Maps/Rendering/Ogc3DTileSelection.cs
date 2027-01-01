namespace WinUIEx.Maps.Rendering;

/// <summary>Resolves explicit REPLACE trees independently of the tile content encoding.</summary>
internal sealed class Ogc3DTileSelection
{
    internal readonly record struct Content(Ogc3DTileNode? ExternalRoot, int Cost, int CompositeGroup);

    internal delegate bool Visibility(Ogc3DTileNode node, out double screenError);

    private HashSet<Ogc3DTileNode> _refined = [];
    internal HashSet<Ogc3DTileNode> Visible { get; } = [];
    internal List<Ogc3DTileNode> Missing { get; } = [];

    internal void Update(Ogc3DTileNode root, Visibility intersects,
        Func<Ogc3DTileNode, Content?> lookup, int budget, Func<Ogc3DTileNode, bool>? canRequest = null,
        Func<Ogc3DTileNode, double>? priority = null)
    {
        Visible.Clear();
        Missing.Clear();
        var queue = new PriorityQueue<(Ogc3DTileNode Node, int Depth, int Cost), double>();
        var refined = new HashSet<Ogc3DTileNode>();
        List<(Ogc3DTileNode Node, int Depth, Content Content)> candidates = [];
        int? group = null;

        bool Cover(Ogc3DTileNode node, int depth)
        {
            if (depth > 64)
                return false;
            if (!intersects(node, out _))
                return true;
            if (node.Content != null)
            {
                if (lookup(node) is not { } content)
                {
                    if (canRequest == null || canRequest(node))
                        Missing.Add(node);
                    return false;
                }
                if (content.ExternalRoot != null)
                    return Cover(content.ExternalRoot, depth + 1);
                candidates.Add((node, depth, content));
                return true;
            }
            bool ready = node.Children.Length != 0;
            foreach (var child in node.Children)
                ready &= Cover(child, depth + 1);
            return ready;
        }

        void Add(Ogc3DTileNode node, int depth, Content content)
        {
            group ??= content.CompositeGroup;
            Visible.Add(node);
            budget -= content.Cost;
            if (node.Children.Length != 0 && intersects(node, out double error) &&
                error > (_refined.Contains(node) ? 5 : 7))
                queue.Enqueue((node, depth, content.Cost), -error / (1 + (priority?.Invoke(node) ?? 0)));
        }

        // Without a renderable ancestor, display each available branch independently.
        Cover(root, 0);
        if (priority != null)
            Missing.Sort((a, b) => priority(a).CompareTo(priority(b)));
        foreach (var (node, depth, content) in candidates)
            if (group == null || group == content.CompositeGroup)
                Add(node, depth, content);
        // Never discard whole coarse branches to meet the detail budget. The
        // renderer can sample their contents while preserving spatial coverage.
        while (budget > 0 && queue.TryDequeue(out var work, out _))
        {
            candidates.Clear();
            bool ready = true;
            foreach (var child in work.Node.Children)
                ready &= Cover(child, work.Depth + 1);
            if (!ready || candidates.Count == 0 || candidates.Any(n => n.Content.CompositeGroup != group) ||
                candidates.Sum(n => (long)n.Content.Cost) > budget + (long)work.Cost)
                continue;
            Visible.Remove(work.Node);
            refined.Add(work.Node);
            budget += work.Cost;
            foreach (var (node, depth, content) in candidates)
                Add(node, depth, content);
        }
        _refined = refined;
    }
}
