using System;
using System.Collections.Generic;
using Windows.Devices.Geolocation;
using WinUIEx.Maps;

namespace WinUIEx.Maps.Extras;

// The same source decoder writes either render tiles or original geographic parts.
internal readonly struct FeatureGeometryWriter
{
    private readonly VectorTileBuilder? _tile;
    private readonly TileFeatureId? _id;
    private readonly List<Geopoint>? _points;
    private readonly List<Geopath>? _paths;
    private readonly List<MapPolygonPart>? _polygons;

    internal FeatureGeometryWriter(VectorTileBuilder tile, TileFeatureId? id)
    {
        _tile = tile;
        _id = id;
    }

    /// <summary>Collects original geometry for feature lookup instead of writing clipped tile geometry.</summary>
    public FeatureGeometryWriter()
    {
        _points = [];
        _paths = [];
        _polygons = [];
    }

    internal bool IsTile => _tile is not null;

    internal MapGeometry? Build()
    {
        if (IsTile)
            throw new InvalidOperationException("A render tile cannot supply original geometry.");
        List<MapGeometry> parts = [];
        if (_points!.Count == 1)
            parts.Add(new MapPointGeometry(_points[0]));
        else if (_points.Count > 1)
            parts.Add(new MapMultiPointGeometry(_points));
        if (_paths!.Count > 0)
            parts.Add(new MapPolylineGeometry(_paths));
        if (_polygons!.Count > 0)
            parts.Add(new MapPolygonGeometry(_polygons));
        return parts.Count switch
        {
            0 => null,
            1 => parts[0],
            _ => new MapGeometryCollection(parts),
        };
    }

    internal void AddPoint(string layer, BasicGeoposition point, ReadOnlySpan<KeyValuePair<string, string>> attributes)
    {
        if (_tile is not null)
            _tile.AddPoint(layer, point, attributes, _id);
        else
            _points!.Add(new Geopoint(point));
    }

    internal void AddLine(string layer, ReadOnlySpan<BasicGeoposition> positions,
        ReadOnlySpan<KeyValuePair<string, string>> attributes)
    {
        if (_tile is not null)
            _tile.AddLine(layer, positions, attributes, _id);
        else
            _paths!.Add(Path(positions));
    }

    internal void AddPolygon(string layer, ReadOnlySpan<ReadOnlyMemory<BasicGeoposition>> rings,
        ReadOnlySpan<KeyValuePair<string, string>> attributes)
    {
        if (_tile is not null)
        {
            _tile.AddPolygon(layer, rings, attributes, _id);
            return;
        }
        var holes = new Geopath[rings.Length - 1];
        for (int i = 1; i < rings.Length; i++)
            holes[i - 1] = Path(rings[i].Span);
        _polygons!.Add(new MapPolygonPart(Path(rings[0].Span), holes));
    }

    private static Geopath Path(ReadOnlySpan<BasicGeoposition> positions)
    {
        var path = new List<BasicGeoposition>(positions.Length);
        foreach (var position in positions)
            path.Add(position);
        return new Geopath(path);
    }
}
