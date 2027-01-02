namespace WinUIEx.Maps.Rendering;

/// <summary>Resolves explicit REPLACE trees independently of the tile content encoding.</summary>
internal sealed class Ogc3DTileSelection
{
    internal readonly record struct Content(Ogc3DTileNode? ExternalRoot, int Cost, int CompositeGroup);

    internal delegate bool Visibility(Ogc3DTileNode node, out double screenError);

    private HashSet<Ogc3DTileNode> _refined = [];
    internal HashSet<Ogc3DTileNode> Visible { get; } = [];
    internal HashSet<Ogc3DTileNode> Buffered { get; } = [];
    private readonly List<Ogc3DTileNode> _bufferRequests = [];
    internal int MissingBufferedCount => _bufferRequests.Count;
    internal Dictionary<Ogc3DTileNode, int> MeshFallbacks { get; } = [];
    internal List<Ogc3DTileNode> Missing { get; } = [];
    internal int MissingCoverageCount { get; private set; }

    internal void Update(Ogc3DTileNode root, Visibility intersects,
        Func<Ogc3DTileNode, Content?> lookup, int budget, Func<Ogc3DTileNode, bool>? canRequest = null,
        Func<Ogc3DTileNode, double>? priority = null, Visibility? meshBuffer = null)
    {
        Visible.Clear();
        Buffered.Clear();
        _bufferRequests.Clear();
        MeshFallbacks.Clear();
        Missing.Clear();
        var queue = new PriorityQueue<(Ogc3DTileNode Node, int Depth, int Cost), (bool Buffered, double Score)>();
        var refined = new HashSet<Ogc3DTileNode>();
        List<(Ogc3DTileNode Node, int Depth, Content Content, bool Buffered, double Error)> candidates = [];
        int? group = null;

        bool Cover(Ogc3DTileNode node, int depth, bool residentOnly = false)
        {
            if (depth > 64)
                return false;
            bool buffered = !intersects(node, out double error);
            if (buffered && (meshBuffer == null || !meshBuffer(node, out error)))
                return true;
            // Skip globe-scale geometry that cannot be projected across a flat
            // map at street zoom. Still follow external manifest links.
            bool skipCoarse = node.Radius > 10000 && node.Children.Length != 0 &&
                node.Content?.AbsolutePath.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) == true &&
                error > 512;
            if (node.Content != null && !skipCoarse)
            {
                if (lookup(node) is not { } content)
                {
                    // Zooming out can make a previously skipped ancestor
                    // eligible before it is resident. Keep its descendants
                    // selected (and protected from eviction) in the meantime.
                    if (_refined.Contains(node) && (error > 5 || meshBuffer != null))
                    {
                        refined.Add(node);
                        if (CoverChildren(node, depth, residentOnly || error <= 5) && error > 5)
                            return true;
                    }
                    if (!residentOnly && (canRequest == null || canRequest(node)))
                        (buffered ? _bufferRequests : Missing).Add(node);
                    return false;
                }
                if (content.ExternalRoot != null)
                    return Cover(content.ExternalRoot, depth + 1, residentOnly);
                if (residentOnly && _refined.Contains(node))
                {
                    int start = candidates.Count;
                    if (CoverChildren(node, depth, true) && candidates.Count > start)
                    {
                        refined.Add(node);
                        return true;
                    }
                    candidates.RemoveRange(start, candidates.Count - start);
                }
                candidates.Add((node, depth, content, buffered, residentOnly ? 0 : error));
                return true;
            }
            if (skipCoarse)
                refined.Add(node);
            return CoverChildren(node, depth, residentOnly);
        }

        bool CoverChildren(Ogc3DTileNode node, int depth, bool residentOnly = false)
        {
            bool ready = node.Children.Length != 0;
            foreach (var child in node.Children)
                ready &= Cover(child, depth + 1, residentOnly);
            return ready;
        }

        void Add(Ogc3DTileNode node, int depth, Content content, bool buffered, double error)
        {
            group ??= content.CompositeGroup;
            Visible.Add(node);
            budget -= content.Cost;
            if (buffered)
                Buffered.Add(node);
            if (node.Children.Length != 0 && error > (_refined.Contains(node) ? 5 : 7))
            {
                // A foreground box can straddle the eye with its center far
                // outside the viewport. Its projected error still matters.
                double penalty = content.CompositeGroup == 2 ? 0 : priority?.Invoke(node) ?? 0;
                queue.Enqueue((node, depth, content.Cost), (buffered, -error / (1 + penalty)));
            }
        }

        // Without a renderable ancestor, display each available branch independently.
        Cover(root, 0);
        MissingCoverageCount = Missing.Count;
        if (priority != null)
        {
            Missing.Sort((a, b) => priority(a).CompareTo(priority(b)));
            _bufferRequests.Sort((a, b) => priority(a).CompareTo(priority(b)));
        }
        int bufferCoverage = _bufferRequests.Count;
        foreach (var (node, depth, content, buffered, error) in candidates)
            if (group == null || group == content.CompositeGroup)
                Add(node, depth, content, buffered, error);
        // Never discard whole coarse branches to meet the detail budget. The
        // renderer can sample their contents while preserving spatial coverage.
        while (budget > 0 && queue.TryDequeue(out var work, out _))
        {
            candidates.Clear();
            int missingBefore = Missing.Count;
            bool ready = CoverChildren(work.Node, work.Depth);
            // A newly exposed sibling must not collapse an already refined
            // mesh subtree. Opaque meshes can fill gaps behind the children;
            // transparent splats still require atomic replacement.
            bool onlyBufferMissing = meshBuffer != null && Missing.Count == missingBefore;
            if (candidates.Count == 0 || candidates.Any(n => n.Content.CompositeGroup != group) ||
                (!ready && (group != 2 || (!_refined.Contains(work.Node) && !onlyBufferMissing))) ||
                candidates.Sum(n => (long)n.Content.Cost) > budget + (ready ? (long)work.Cost : 0))
                continue;
            if (ready)
            {
                Visible.Remove(work.Node);
                Buffered.Remove(work.Node);
                budget += work.Cost;
            }
            else
                MeshFallbacks.Add(work.Node, work.Depth);
            refined.Add(work.Node);
            foreach (var (node, depth, content, buffered, error) in candidates)
                Add(node, depth, content, buffered, error);
        }
        // Keep coverage ahead of refinement, and the viewport first within each tier.
        if (bufferCoverage > 0)
            Missing.InsertRange(MissingCoverageCount, _bufferRequests.Take(bufferCoverage));
        if (_bufferRequests.Count > bufferCoverage)
            Missing.AddRange(_bufferRequests.Skip(bufferCoverage));
        _refined = refined;
    }
}
