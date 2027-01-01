using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using WinUIEx.Maps.Rendering.Diagnostics;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class RasterTileManager
{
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
            new TilesetWorker(this, layer.RuntimeId, layer.TilesetSource!)).ToArray();
        foreach (var worker in previous.Except(_tilesets))
            worker.Stop();
        if ((_tilesetCamera ?? _scene) is { } scene)
            foreach (var worker in _tilesets)
                worker.Update(scene);
    }

    private sealed class TilesetWorker(RasterTileManager owner, long id, Uri source)
    {
        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
        }) { Timeout = TimeSpan.FromSeconds(20) };

        private readonly CancellationTokenSource _lifetime = new();
        private Ogc3DLocalTiles? _local;
        private readonly Channel<MapScene> _updates = Channel.CreateBounded<MapScene>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private readonly Dictionary<Ogc3DTileNode, Entry> _cache = [];
        private readonly Ogc3DTileSelection _selection = new();
        private readonly Dictionary<Ogc3DTileNode, long> _retry = [];
        private volatile MapScene? _latest;
        private int _started;
        private long _pass;
        private long _bytes;
        private double _ground;
        private const int MaxPoints = SplatCamera.MaxPoints;
        private const long MaxBytes = 128L << 20;
        internal long Id => id;
        internal volatile bool IsIdle = true;

        private sealed record Entry(Ogc3DTileNode? Root, SpzCloud? Cloud, long Size)
        {
            internal long Used;
        }

        internal void Update(MapScene scene)
        {
            if (SplatCamera.SameView(_latest, scene))
                return;
            _latest = scene;
            IsIdle = false;
            _updates.Writer.TryWrite(scene);
            if (Interlocked.Exchange(ref _started, 1) == 0)
                _ = Task.Run(RunAsync);
        }

        internal void Stop() => _ = _lifetime.CancelAsync();

        private async Task RunAsync()
        {
            var token = _lifetime.Token;
            var scheduler = new LatestWorkScheduler<Ogc3DTileNode>(4);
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
                        await Task.Delay(15000, token);
                    }
                }
                _ground = await EstimateGroundAsync(root, token);
                SplatWorkspace workspace = new();
                HashSet<Ogc3DTileNode> displayed = [];
                while (true)
                {
                    var scene = await _updates.Reader.ReadAsync(token);
                    bool changed = true;
                    while (ReferenceEquals(_latest, scene))
                    {
                        token.ThrowIfCancellationRequested();
                        _pass++;
                        var camera = new SplatCamera(scene, _ground);
                        _selection.Update(root, camera.Visible, Lookup, MaxPoints,
                            node => _retry.GetValueOrDefault(node) <= Environment.TickCount64, camera.Priority);
                        Trim();
                        var batch = _bytes >= MaxBytes || _cache.Count >= 4096 ? [] :
                            _selection.Missing.Take(12).ToArray();
                        var loaded = new Entry?[batch.Length];
                        long reserved = _bytes;
                        var pending = scheduler.Publish(batch, () => !token.IsCancellationRequested &&
                            ReferenceEquals(scene, _latest), async node =>
                            {
                                var result = await TryFetchAsync(node, token);
                                if (result != null && Interlocked.Add(ref reserved, result.Size) <= MaxBytes)
                                    loaded[Array.IndexOf(batch, node)] = result;
                            });
                        var draw = _selection.Visible;
                        if ((changed || !displayed.SetEquals(draw)) && ReferenceEquals(scene, _latest))
                        {
                            long start = Stopwatch.GetTimestamp();
                            var frame = camera.Project(draw.Select(n => (n, _cache[n].Cloud!)), token, workspace);
                            MapControlEventSource.Log.Ogc3DTileFrame(draw.Count, frame.Count,
                                _bytes, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                            workspace.Sorted = await owner._renderer.PublishSplatsAsync(id, scene, frame, token);
                            if (ReferenceEquals(scene, _latest))
                            {
                                displayed.Clear();
                                displayed.UnionWith(draw);
                                changed = false;
                            }
                        }
                        await pending;
                        for (int i = 0; i < batch.Length; i++)
                        {
                            if (loaded[i] is { } entry)
                                Store(batch[i], entry);
                            else if (ReferenceEquals(scene, _latest))
                                _retry[batch[i]] = Environment.TickCount64 + 15000;
                        }
                        if (batch.Length == 0)
                        {
                            IsIdle = ReferenceEquals(scene, _latest);
                            if (_retry.Count != 0)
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
                            break;
                        }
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
            catch (Exception) when (!token.IsCancellationRequested)
            {
                MapControlEventSource.Log.Ogc3DTileIssue(2);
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
                    (bytes, uri) = await DownloadAsync(uri, limit, deadline.Token);
                if (node != null && bytes.AsSpan().StartsWith("glTF"u8))
                {
                    var cloud = SpzDecoder.Decode(bytes, token);
                    if (cloud.Points.Length > MaxPoints || cloud.ByteSize > MaxBytes / 2)
                        throw new InvalidDataException();
                    return new(null, cloud, cloud.ByteSize);
                }
                return new(Ogc3DTileTree.Parse(bytes, uri, node), null, bytes.LongLength * 3);
            }
                finally { owner._networkSlots.Release(); }
            }

            private static async Task<(byte[], Uri)> DownloadAsync(Uri uri, int limit, CancellationToken token)
            {
                using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > limit)
                    throw new InvalidDataException();
                using var stream = await response.Content.ReadAsStreamAsync(token);
                using var output = new MemoryStream();
                byte[] chunk = new byte[65536];
                int read;
                while ((read = await stream.ReadAsync(chunk, token)) != 0)
                {
                    if (output.Length + read > limit)
                        throw new InvalidDataException();
                    output.Write(chunk, 0, read);
                }
                return (output.ToArray(), response.RequestMessage!.RequestUri!);
        }

        private void Store(Ogc3DTileNode node, Entry entry)
        {
            _cache.Add(node, entry);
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
                        entry = await TryFetchAsync(node, token);
                        if (entry == null)
                            break;
                        if (_bytes + entry.Size > MaxBytes)
                            break;
                        Store(node, entry);
                    }
                    if (entry.Root != null)
                    {
                        node = entry.Root;
                        continue;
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
            return new(entry.Root, entry.Cloud?.Points.Length ?? 0, entry.Cloud?.LinearColor == true ? 1 : 0);
        }

        private void Trim()
        {
            if (_bytes < MaxBytes * 3 / 4 && _cache.Count <= 2048)
                return;
            foreach (var item in _cache.Where(p => p.Value.Used != _pass).OrderBy(p => p.Value.Used).ToArray())
            {
                _cache.Remove(item.Key);
                _bytes -= item.Value.Size;
                if (_bytes < MaxBytes * 3 / 4 && _cache.Count <= 2048)
                    break;
            }
        }
    }
}
