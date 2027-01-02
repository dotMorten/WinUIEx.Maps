using System.Diagnostics;
using System.Threading.Channels;
using Windows.Web.Http.Filters;
using Http = Windows.Web.Http;
using WinUIEx.Maps.Rendering.Diagnostics;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class RasterTileManager
{
    private const long TilesetSoftLimit = 512L << 20;
    private const long TilesetHardLimit = 1L << 30;
    private const int TilesetEntryLimit = 4096;

    // Reserve the maximum supported decoded tile size until its actual size is known.
    internal static int TilesetRequestSlots(long residentBytes, int entries) =>
        Math.Max(0, Math.Min(TilesetEntryLimit - entries,
            (int)((TilesetHardLimit - residentBytes) / Ogc3DTileTree.MaxDecodedTileBytes)));

    private LayerRenderSnapshot[] _tilesetPlan = [];
    private volatile TilesetWorker[] _tilesets = [];
    private volatile MapScene? _tilesetCamera;

    private void UpdateTilesetCamera(MapScene scene)
    {
        _tilesetCamera = scene;
        foreach (var worker in _tilesets)
            worker.Update(scene);
    }

    private void SetTilesets(LayerRenderSnapshot[] plan)
    {
        _tilesetPlan = plan.Where(l => l.TilesetSource != null && l.IsVisible && l.Opacity > 0).ToArray();
        StartTilesets();
    }

    private void StopTilesets()
    {
        foreach (var worker in _tilesets)
            worker.Stop();
        _tilesets = [];
    }

    private void StartTilesets()
    {
        if (_suspended || _disposed)
        {
            StopTilesets();
            return;
        }
        var previous = _tilesets;
        _tilesets = _tilesetPlan.Select(layer =>
            previous.FirstOrDefault(w => w.Id == layer.RuntimeId) ??
            new TilesetWorker(this, layer.RuntimeId, layer.TilesetSource!, layer.TilesetOptions ?? new(null))).ToArray();
        foreach (var worker in previous.Except(_tilesets))
            worker.Stop();
        if ((_tilesetCamera ?? _scene) is { } scene)
            foreach (var worker in _tilesets)
                worker.Update(scene);
    }

    private sealed class TilesetWorker(RasterTileManager owner, long id, Uri source, TilesetOptions options)
    {
        private static readonly Http.HttpClient Client = CreateClient(allowRedirects: true);
        private static readonly Http.HttpClient ScopedClient = CreateClient(allowRedirects: false);

        private static Http.HttpClient CreateClient(bool allowRedirects)
        {
            var filter = CustomTileHttp.CreateHttpFilter();
            filter.AutomaticDecompression = true;
            filter.CookieUsageBehavior = HttpCookieUsageBehavior.NoCookies;
            filter.AllowAutoRedirect = allowRedirects;
            return new(filter);
        }

        private sealed class RequestFailedException(int statusCode) : IOException($"3D Tiles request failed with HTTP status {statusCode}.")
        {
            internal int StatusCode { get; } = statusCode;
        }

        private readonly CancellationTokenSource _lifetime = new();
        private Ogc3DLocalTiles? _local;
        private readonly Channel<bool> _updates = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private readonly Dictionary<Ogc3DTileNode, Entry> _cache = [];
        private readonly Ogc3DTileSelection _selection = new();
        private readonly Dictionary<Ogc3DTileNode, long> _retry = [];
        private volatile MapScene? _latest;
        private int _started;
        private long _pass;
        private long _bytes;
        private double _ground;
        private bool _hasMeshes;
        private const int MaxPoints = SplatCamera.MaxPoints;
        internal long Id => id;
        internal volatile bool IsIdle = true;

        private sealed record Entry(Ogc3DTileNode? Root, SpzCloud? Cloud, long Size, Ogc3DMesh? Mesh = null)
        {
            internal long Used;
        }

        internal void Update(MapScene scene)
        {
            if (SplatCamera.SameView(_latest, scene))
                return;
            _latest = scene;
            IsIdle = false;
            _updates.Writer.TryWrite(true);
            if (Interlocked.Exchange(ref _started, 1) == 0)
                _ = Task.Run(RunAsync);
        }

        internal void Stop() => _ = _lifetime.CancelAsync();

        private async Task RunAsync()
        {
            var token = _lifetime.Token;
            int concurrency = source.IsFile ? 4 : MaximumConcurrentLoads;
            var scheduler = new LatestWorkScheduler<Ogc3DTileNode>(concurrency);
            try
            {
                Ogc3DTileNode? root = null;
                while (root is null)
                {
                    try
                    {
                        if (source.IsFile)
                            _local = new Ogc3DLocalTiles(source);
                        root = (await FetchAsync(_local?.Manifest ?? source, null, token)).Root!;
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        _local?.Dispose();
                        _local = null;
                        MapControlEventSource.Log.Ogc3DTileIssue(1);
                        // A new authenticated root can start a billable session.
                        if (options.HasTransform && !source.IsFile)
                            return;
                        await Task.Delay(15000, token);
                    }
                }
                MeshGround? localGround = root.Radius > 100_000 ? new() : null;
                _ground = localGround != null ? 0 : await EstimateGroundAsync(root, token);
                if (!double.IsFinite(_ground))
                    throw new InvalidDataException("Cannot estimate a finite ground elevation. Check tile bounds and elevation coordinates.");
                SplatWorkspace workspace = new();
                HashSet<Ogc3DTileNode> displayed = [];
                Dictionary<Ogc3DTileNode, Entry?> completed = [];
                MapScene? previousScene = null;
                int outstanding = 0;
                while (true)
                {
                    await _updates.Reader.ReadAsync(token);
                    var scene = _latest!;
                    bool changed = !ReferenceEquals(previousScene, scene);
                    previousScene = scene;
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        // Only this consumer mutates the tree and cache. A completed tile
                        // wakes selection immediately, even if another download is stalled.
                        long pass;
                        lock (completed)
                        {
                            pass = ++_pass;
                            foreach (var (node, entry) in completed)
                            {
                                if (entry != null)
                                    Store(node, entry);
                                else
                                    _retry[node] = Environment.TickCount64 + 15000;
                            }
                            outstanding -= completed.Count;
                            completed.Clear();
                        }
                        bool probe = localGround?.NeedsEstimate(scene) == true;
                        var camera = new SplatCamera(scene, probe ? 0 : _ground);
                        _selection.Update(root, probe ? camera.ProbeGround : camera.Visible, Lookup, MaxPoints,
                            node => _retry.GetValueOrDefault(node) <= Environment.TickCount64, camera.Priority,
                            _hasMeshes && !probe ? camera.MeshBuffer : null);
                        var draw = _selection.Visible;
                        if (probe && draw.Count > 0 && _cache[draw.First()].Mesh != null)
                        {
                            if (localGround!.Estimate(scene, draw.Select(n => _cache[n].Mesh!)) is double elevation)
                            {
                                _ground = elevation;
                                changed = true;
                                continue; // Recompute the frustum before scheduling or publishing.
                            }
                        }
                        Trim();
                        int slots = TilesetRequestSlots(_bytes, _cache.Count);
                        if (slots == 0 && _selection.MissingCoverageCount > 0)
                        {
                            // A newly exposed branch needs space more than optional detail.
                            // Keep coarse coverage pinned and retire detail before fetching.
                            lock (completed)
                                pass = ++_pass;
                            _selection.Update(root, probe ? camera.ProbeGround : camera.Visible, Lookup, 0,
                                node => _retry.GetValueOrDefault(node) <= Environment.TickCount64, camera.Priority);
                            Trim(coverageOnly: true);
                            slots = TilesetRequestSlots(_bytes, _cache.Count);
                        }
                        bool atCapacity = slots == 0 && _selection.Missing.Count != 0;
                        if (atCapacity)
                            MapControlEventSource.Log.Ogc3DCacheLimit(_selection.Missing.Count, _bytes);
                        var batch = _selection.Missing.Take(Math.Min(slots, concurrency * 2)).ToArray();
                        _ = scheduler.Publish(batch, () => !token.IsCancellationRequested, async node =>
                        {
                            // The scheduler excludes active nodes. A node may also have
                            // finished between selection and publication of this batch.
                            lock (completed)
                            {
                                if (pass != _pass || completed.ContainsKey(node) || outstanding >= slots)
                                    return;
                                outstanding++;
                            }
                            Entry? result;
                            try { result = await TryFetchAsync(node, token); }
                            catch (Exception) when (token.IsCancellationRequested) { return; }
                            lock (completed)
                                completed.Add(node, result);
                            _updates.Writer.TryWrite(true);
                        });
                        bool mesh = draw.Count > 0 && _cache[draw.First()].Mesh != null;
                        if ((changed || !displayed.SetEquals(draw)) && (mesh || ReferenceEquals(scene, _latest)))
                        {
                            long start = Stopwatch.GetTimestamp();
                            if (mesh)
                            {
                                var fallbacks = _selection.MeshFallbacks;
                                var ordered = fallbacks.Count == 0 ? draw.ToArray() :
                                    draw.OrderBy(n => fallbacks.GetValueOrDefault(n, int.MaxValue)).ToArray();
                                var meshes = ordered.Select(n => _cache[n].Mesh!).ToArray();
                                int[]? passes = fallbacks.Count == 0 ? null :
                                    ordered.Select(n => fallbacks.GetValueOrDefault(n, int.MaxValue)).ToArray();
                                await owner._renderer.PublishMeshesAsync(id, scene, meshes, probe ? 0 : _ground, token, passes);
                                MapControlEventSource.Log.Ogc3DMeshBuffer(_selection.Buffered.Count, _selection.MissingBufferedCount);
                                if (fallbacks.Count != 0)
                                    MapControlEventSource.Log.Ogc3DMeshFallback(fallbacks.Count, draw.Count - fallbacks.Count);
                                MapControlEventSource.Log.Ogc3DMeshFrame(draw.Count, meshes.Sum(m => m.Triangles),
                                    _bytes, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                            }
                            else
                            {
                                var frame = camera.Project(draw.Select(n => (n, _cache[n].Cloud!)), token, workspace);
                                MapControlEventSource.Log.Ogc3DTileFrame(draw.Count, frame.Count,
                                    _bytes, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                                workspace.Sorted = await owner._renderer.PublishSplatsAsync(id, scene, frame, token);
                            }
                            if (ReferenceEquals(scene, _latest))
                            {
                                displayed.Clear();
                                displayed.UnionWith(draw);
                                changed = false;
                            }
                        }
                        if (batch.Length == 0)
                        {
                            lock (completed)
                                IsIdle = outstanding == 0 && ReferenceEquals(scene, _latest) && !_updates.Reader.TryPeek(out _);
                            if (!atCapacity && _retry.Count != 0)
                            {
                                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                                timeout.CancelAfter(15000);
                                try { await _updates.Reader.WaitToReadAsync(timeout.Token); }
                                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                                {
                                    _retry.Clear();
                                    IsIdle = false;
                                    continue;
                                }
                            }
                        }
                        break;
                    }
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception)
            {
                MapControlEventSource.Log.Ogc3DTileIssue(4);
            }
            finally
            {
                await scheduler.CompleteAsync();
                _local?.Dispose();
                IsIdle = true;
            }
        }

        private async Task<Entry?> TryFetchAsync(Ogc3DTileNode node, CancellationToken token)
        {
            try { return await FetchAsync(node.Content!, node, token); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                if (ex is RequestFailedException http)
                {
                    MapControlEventSource.Log.Ogc3DRequestFailed(node.Depth, http.StatusCode,
                        node.Content!.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                    return null;
                }
                MapControlEventSource.Log.Ogc3DTileIssue(ex switch
                {
                    NotSupportedException => 6,
                    InvalidDataException when node.Content!.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) => 7,
                    InvalidDataException => 8,
                    _ => 2,
                });
                return null;
            }
        }

        private async Task<Entry> FetchAsync(Uri uri, Ogc3DTileNode? node, CancellationToken token)
        {
            await owner._networkSlots.WaitAsync(token);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(30000);
                int limit = node is null ? Ogc3DTileTree.MaxManifestBytes : 32 << 20;
                byte[] bytes;
                if (_local != null)
                    bytes = await _local.ReadAsync(uri, limit, deadline.Token);
                else
                    (bytes, uri) = await DownloadAsync(uri, node?.Manifest, limit, deadline.Token);
                if (node != null && bytes.AsSpan().StartsWith("glTF"u8))
                {
                    if (MeshDecoder.IsMesh(bytes))
                    {
                        var mesh = await Ogc3DMesh.PrepareAsync(node, MeshDecoder.Decode(bytes, token), token);
                        return new(null, null, mesh.ByteSize, mesh);
                    }
                    var cloud = SpzDecoder.Decode(bytes, token);
                    if (cloud.Points.Length > MaxPoints || cloud.ByteSize > Ogc3DTileTree.MaxDecodedTileBytes)
                        throw new InvalidDataException($"Splat tile has {cloud.Points.Length} points and {cloud.ByteSize} bytes; limits are {MaxPoints} points and {Ogc3DTileTree.MaxDecodedTileBytes} bytes.");
                    return new(null, cloud, cloud.ByteSize);
                }
                return new(Ogc3DTileTree.Parse(bytes, uri, node), null, bytes.LongLength * 3);
            }
            finally { owner._networkSlots.Release(); }
        }

        private async Task<(byte[], Uri)> DownloadAsync(Uri uri, Ogc3DTileTree.Document? manifest,
            int limit, CancellationToken token)
        {
            var client = options.HasTransform ? ScopedClient : Client;
            using var request = new Http.HttpRequestMessage(Http.HttpMethod.Get, uri);
            options.Apply(source, request, manifest);
            using var headersDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            headersDeadline.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await client.SendRequestAsync(request, Http.HttpCompletionOption.ResponseHeadersRead)
                .AsTask(headersDeadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new RequestFailedException((int)response.StatusCode);
            using var bytes = await WinRtHttpContentReader.ReadBoundedAsync(response.Content, limit, token);
            // Never use a transformed URI as the base for child links.
            return (bytes.Memory.ToArray(), options.HasTransform ? uri : response.RequestMessage.RequestUri);
        }

        private void Store(Ogc3DTileNode node, Entry entry)
        {
            _cache.Add(node, entry);
            _hasMeshes |= entry.Mesh != null;
            entry.Used = _pass;
            _bytes += entry.Size;
            _retry.Remove(node);
        }

        private async Task<double> EstimateGroundAsync(Ogc3DTileNode root, CancellationToken token)
        {
            // Choose fixed branches, not the initial camera's visible subset.
            List<double> heights = [];
            int samples = Math.Clamp(root.Children.Length, 1, 3);
            for (int i = 0; i < samples; i++)
            {
                var node = root.Content != null || root.Children.Length == 0 ? root :
                    root.Children[i * root.Children.Length / samples];
                for (int depth = 0; depth < 8; depth++)
                {
                    if (node.Content == null)
                    {
                        if (node.Children.Length == 0)
                            break;
                        node = node.Children[0];
                        continue;
                    }
                    if (!_cache.TryGetValue(node, out var entry))
                    {
                        if (TilesetRequestSlots(_bytes, _cache.Count) == 0)
                            break;
                        entry = await TryFetchAsync(node, token);
                        if (entry == null)
                            break;
                        Store(node, entry);
                    }
                    if (entry.Root != null)
                    {
                        node = entry.Root;
                        continue;
                    }
                    if (entry.Mesh is { } mesh)
                    {
                        foreach (var surface in mesh.Surfaces)
                            for (int j = 0; j < surface.Vertices.Length; j += Math.Max(1, surface.Vertices.Length / 2048))
                                heights.Add(surface.Height + surface.Vertices[j].Position.Z * surface.MetersPerWorld);
                        break;
                    }
                    var points = entry.Cloud!.Points;
                    for (int j = 0; j < points.Length; j += Math.Max(1, points.Length / 2048))
                        if (points[j].Color.W > .2f)
                            heights.Add(node.Locate(points[j].Position).Height);
                    break;
                }
                if (root.Content != null)
                    break;
            }
            if (heights.Count < 10)
            {
                MapControlEventSource.Log.Ogc3DTileIssue(3);
                return root.Center.Height;
            }
            heights.Sort();
            return heights[heights.Count / 10];
        }

        private Ogc3DTileSelection.Content? Lookup(Ogc3DTileNode node)
        {
            if (!_cache.TryGetValue(node, out var entry))
                return null;
            entry.Used = _pass;
            if (entry.Mesh != null)
                return new(null, entry.Mesh.Triangles, 2);
            return new(entry.Root, entry.Cloud?.Points.Length ?? 0, entry.Cloud?.LinearColor == true ? 1 : 0);
        }

        private void Trim(bool coverageOnly = false)
        {
            if (_bytes <= TilesetSoftLimit && _cache.Count <= 2048)
                return;
            int count = _cache.Count;
            foreach (var item in _cache.Where(p => p.Value.Used != _pass).OrderBy(p => p.Value.Used).ToArray())
            {
                _cache.Remove(item.Key);
                _bytes -= item.Value.Size;
                if (coverageOnly ? TilesetRequestSlots(_bytes, _cache.Count) > 0 :
                    _bytes <= TilesetSoftLimit && _cache.Count <= 2048)
                    break;
            }
            if (count != _cache.Count)
                MapControlEventSource.Log.Ogc3DCacheTrim(count - _cache.Count, _bytes);
        }
    }
}
