using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Reflection;

using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class MapCameraTests
{
    [TestMethod]
    [DataRow(256d)]
    [DataRow(600d)]
    [DataRow(1080d)]
    public void PerspectiveDistanceUsesConfiguredVerticalFieldOfView(double height)
    {
        double fieldOfView = (double)typeof(MapCamera).GetField(
            "VerticalFieldOfViewDegrees", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetRawConstantValue()!;
        Assert.IsGreaterThan(0d, fieldOfView);
        Assert.IsLessThan(180d - 2 * MapCamera.MaximumPitch, fieldOfView);
        double expected = height / (2 * Math.Tan(fieldOfView * Math.PI / 360));
        Assert.AreEqual(expected, MapCamera.GetPerspectiveDistance(height), 1e-9);
        Assert.AreEqual(expected * 2, MapCamera.GetPerspectiveDistance(height * 2), 1e-9);
    }

    [TestMethod]
    [DataRow(0d)]
    [DataRow(37d)]
    public void MaximumPitchViewportCornersRemainInFrontOfHorizon(double heading)
    {
        const double height = 600;
        foreach (double x in new[] { -500d, 0, 500 })
        {
            foreach (double y in new[] { -height / 2, 0, height / 2 })
            {
                MapCamera.UntransformViewportOffset(x, y, heading, MapCamera.MaximumPitch,
                    height, out double mapX, out double mapY);
                Assert.IsTrue(double.IsFinite(mapX) && double.IsFinite(mapY));
                MapCamera.TransformViewportOffset(mapX, mapY, heading, MapCamera.MaximumPitch,
                    height, out double projectedX, out double projectedY);
                Assert.AreEqual(x, projectedX, 1e-9);
                Assert.AreEqual(y, projectedY, 1e-9);
            }
        }
    }

    [TestMethod]
    [DataRow(179d, 4.25, 4, 60d, true)]
    [DataRow(-179d, 5.25, 5, 45d, false)]
    [DataRow(0d, 1d, 1, 0d, false)]
    public void ResidentCoverageMatchesWrappedSceneInstances(
        double longitude, double zoom, int level, double pitch, bool elevated)
    {
        var camera = MapCamera.CreateScene(longitude, 30, zoom, level, 1200, 800, 30, pitch);
        var bounds = MapCamera.GetTileBounds(camera, level, MapCamera.LabelCollisionMargin, elevated);
        var scene = MapCamera.CreateScene(longitude, 30, zoom, level, 1200, 800, 30, pitch,
            MapCamera.LabelCollisionMargin, elevated);
        var keys = scene.RequiredTiles.ToHashSet();
        var instances = scene.VisibleTiles.Select(tile => (tile.WorldX, tile.Id.Y)).ToHashSet();
        int width = 1 << level;
        for (int y = 0; y < width; y++)
        for (int x = 0; x < width; x++)
        {
            var id = new TileId(level, x, y);
            Assert.AreEqual(keys.Contains(id), bounds.Contains(id));
            for (int worldX = x - width; worldX < 2 * width; worldX += width)
                Assert.AreEqual(instances.Contains((worldX, y)), bounds.Contains(worldX, y));
        }
    }

    [TestMethod]
    public void RequiredTilesAreCachedPerImmutableScene()
    {
        MapScene scene = MapCamera.CreateScene(179, 0, 1, 1600, 512);
        IReadOnlyList<TileId> required = scene.RequiredTiles;
        Assert.AreSame(required, scene.RequiredTiles);
        MapScene changed = MapCamera.CreateScene(0, 0, 2, 1600, 512);
        Assert.AreNotSame(required, changed.RequiredTiles);
        Assert.IsTrue(changed.RequiredTiles.All(tile => tile.Zoom == 2));
    }

    [TestMethod]
    public void RequiredTilesPreserveNearestWrapAndStableTies()
    {
        MapScene scene = MapCamera.CreateScene(179, 0, 1, 2400, 512);
        TileId[] expected = scene.VisibleTiles
            .Select((tile, index) => new
            {
                tile.Id,
                Index = index,
                Distance = Math.Pow(tile.Left + tile.Size / 2 - scene.ViewportWidth / 2, 2) +
                    Math.Pow(tile.Top + tile.Size / 2 - scene.ViewportHeight / 2, 2),
            })
            .OrderBy(tile => tile.Distance)
            .ThenBy(tile => tile.Index)
            .DistinctBy(tile => tile.Id)
            .Select(tile => tile.Id)
            .ToArray();
        Assert.AreSequenceEqual(expected, scene.RequiredTiles);
    }

    [TestMethod]
    public async Task RequiredTilesPublishOneSnapshotToConcurrentReaders()
    {
        MapScene scene = MapCamera.CreateScene(179, 0, 1, 2400, 512);
        IReadOnlyList<TileId>[] results = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => Task.Run(() => scene.RequiredTiles)));
        foreach (IReadOnlyList<TileId> result in results)
        {
            Assert.AreSame(results[0], result);
            Assert.AreEqual(result.Count, result.Distinct().Count());
        }
    }

    [TestMethod]
    [DataRow(2d, 1d)]
    [DataRow(0.5, -1d)]
    [DataRow(1d, 0d)]
    public void PinchScaleConvertsToAdditiveZoomDelta(double scale, double expectedZoomDelta)
    {
        Assert.IsTrue(MapCamera.TryGetZoomDeltaFromScale(scale, out double zoomDelta));

        Assert.AreEqual(Math.Round((double)(expectedZoomDelta), 10), Math.Round((double)(zoomDelta), 10));
    }

    [TestMethod]
    [DataRow(0d)]
    [DataRow(-1d)]
    [DataRow(double.NaN)]
    [DataRow(double.PositiveInfinity)]
    public void InvalidPinchScaleIsRejected(double scale)
    {
        Assert.IsFalse(MapCamera.TryGetZoomDeltaFromScale(scale, out double zoomDelta));

        Assert.AreEqual(0, zoomDelta);
    }

    [TestMethod]
    public void ZoomOneWorldUsesFourTiles()
    {
        MapScene scene = MapCamera.CreateScene(0, 0, 1, 512, 512);

        Assert.AreEqual(1, scene.TileZoom);
        Assert.AreSequenceEqual(
            new[] {
                new TileId(1, 0, 0),
                new TileId(1, 1, 0),
                new TileId(1, 0, 1),
                new TileId(1, 1, 1),
            },
            scene.RequiredTiles);
    }

    [TestMethod]
    public void FractionalZoomUsesBestLowerIntegerTileLevel()
    {
        MapScene scene = MapCamera.CreateScene(0, 0, 5.75, 800, 600);

        Assert.AreEqual(5, scene.TileZoom);
        foreach (var tile in scene.RequiredTiles)
        {
            Assert.AreEqual(5, tile.Zoom);
        }
        foreach (var tile in scene.VisibleTiles)
        {
            Assert.AreEqual(
                Math.Round(256 * Math.Pow(2, 0.75), 6),
                Math.Round(tile.Size, 6));
        }
    }

    [TestMethod]
    public void LowerSourceLevelCoversDisplayWithLargerTiles()
    {
        MapScene scene = MapCamera.CreateScene(12.5683, 55.6761, 22, 19, 1200, 800);

        Assert.AreEqual(19, scene.TileZoom);
        foreach (var tile in scene.RequiredTiles)
        {
            Assert.AreEqual(19, tile.Zoom);
        }
        foreach (var tile in scene.VisibleTiles)
        {
            Assert.AreEqual(2048, tile.Size);
        }
        Assert.IsTrue(scene.RequiredTiles.Count <= 4);
    }

    [TestMethod]
    public void VisibleTilesCoverViewportAtUsableZoom()
    {
        const double width = 1000;
        const double height = 600;

        MapScene scene = MapCamera.CreateScene(-122.33, 47.61, 3.25, width, height);

        Assert.IsTrue(scene.VisibleTiles.Min(tile => tile.Left) <= 0);
        Assert.IsTrue(scene.VisibleTiles.Max(tile => tile.Left + tile.Size) >= width);
        Assert.IsTrue(scene.VisibleTiles.Min(tile => tile.Top) <= 0);
        Assert.IsTrue(scene.VisibleTiles.Max(tile => tile.Top + tile.Size) >= height);
    }

    [TestMethod]
    public void RequiredTilesArePrioritizedFromViewportCenterOutward()
    {
        MapScene scene = MapCamera.CreateScene(-122.33, 47.61, 5.25, 1200, 800);

        double centerX = scene.ViewportWidth / 2;
        double centerY = scene.ViewportHeight / 2;
        double[] distances = scene.RequiredTiles
            .Select(id => scene.VisibleTiles
                .Where(tile => tile.Id == id)
                .Min(tile =>
                    Math.Pow((tile.Left + (tile.Size / 2)) - centerX, 2) +
                    Math.Pow((tile.Top + (tile.Size / 2)) - centerY, 2)))
            .ToArray();

        Assert.AreSequenceEqual(distances.Order(), distances);
        VisibleTile first = scene.VisibleTiles
            .Where(tile => tile.Id == scene.RequiredTiles[0])
            .MinBy(tile =>
                Math.Pow((tile.Left + (tile.Size / 2)) - centerX, 2) +
                Math.Pow((tile.Top + (tile.Size / 2)) - centerY, 2));
        Assert.IsInRange(first.Left, first.Left + first.Size, centerX);
        Assert.IsInRange(first.Top, first.Top + first.Size, centerY);
    }

    [TestMethod]
    public void WrappedTilePriorityUsesClosestVisibleInstance()
    {
        MapScene scene = MapCamera.CreateScene(179, 0, 1, 1600, 512);

        Assert.AreEqual(scene.RequiredTiles.Count, scene.RequiredTiles.Distinct().Count());
        Assert.AreEqual(
            scene.VisibleTiles
                .OrderBy(tile =>
                    Math.Pow((tile.Left + (tile.Size / 2)) - (scene.ViewportWidth / 2), 2) +
                    Math.Pow((tile.Top + (tile.Size / 2)) - (scene.ViewportHeight / 2), 2))
                .First()
                .Id,
            scene.RequiredTiles[0]);
    }

    [TestMethod]
    public void DatelineViewportWrapsCanonicalTileCoordinates()
    {
        MapScene scene = MapCamera.CreateScene(179, 0, 1, 1024, 256);

        foreach (var tile in scene.RequiredTiles)
        {
            Assert.IsInRange(0, 1, tile.X);
        }
        Assert.Contains(tile => tile.WorldX >= 2, scene.VisibleTiles);
        Assert.Contains(tile => tile.WorldX < 0, scene.VisibleTiles);
    }

    [TestMethod]
    [DataRow(90d)]
    [DataRow(-90d)]
    public void LatitudeIsClampedToWebMercator(double latitude)
    {
        MapScene scene = MapCamera.CreateScene(0, latitude, 4, 512, 512);

        Assert.IsInRange(-MapCamera.MaximumLatitude, MapCamera.MaximumLatitude, scene.Latitude);
        Assert.IsNotEmpty(scene.VisibleTiles);
        foreach (var tile in scene.RequiredTiles)
        {
            Assert.IsInRange(0, (1 << tile.Zoom) - 1, tile.Y);
        }
    }

    [TestMethod]
    public void NonFiniteCameraValuesUseSafeDefaults()
    {
        MapScene scene = MapCamera.CreateScene(double.NaN, double.NaN, double.PositiveInfinity, 512, 512);

        Assert.AreEqual(0, scene.Longitude);
        Assert.AreEqual(0, scene.Latitude);
        Assert.AreEqual(0, scene.Zoom);
        Assert.IsNotEmpty(scene.VisibleTiles);
    }

    [TestMethod]
    [DataRow(0d, 0d)]
    [DataRow(360d, 0d)]
    [DataRow(450d, 90d)]
    [DataRow(-90d, 270d)]
    [DataRow(double.NaN, 0d)]
    public void HeadingIsNormalized(double heading, double expected)
    {
        Assert.AreEqual(expected, MapCamera.NormalizeHeading(heading));
    }

    [TestMethod]
    [DataRow(-1d, 0d)]
    [DataRow(0d, 0d)]
    [DataRow(30d, 30d)]
    [DataRow(60d, 60d)]
    [DataRow(61d, 60d)]
    [DataRow(double.NaN, 0d)]
    public void PitchIsNormalized(double pitch, double expected)
    {
        Assert.AreEqual(expected, MapCamera.NormalizePitch(pitch));
    }

    [TestMethod]
    public void HeadingRotatesEastTowardTopOfViewport()
    {
        Assert.IsTrue(MapCamera.TryProjectLocation(
            1,
            0,
            0,
            0,
            4,
            1000,
            600,
            90,
            out MapViewportPoint point));

        Assert.AreEqual(500, point.X, 0.000000001);
        Assert.IsLessThan(300, point.Y);
    }

    [TestMethod]
    public void RotatedProjectionAndLocationConversionRoundTrip()
    {
        Assert.IsTrue(MapCamera.TryProjectLocation(
            -121.9,
            47.8,
            -122.33,
            47.61,
            8,
            1000,
            600,
            37,
            out MapViewportPoint point));
        Assert.IsTrue(MapCamera.TryGetLocationFromOffset(
            -122.33,
            47.61,
            8,
            1000,
            600,
            point.X,
            point.Y,
            37,
            out MapCenter location));

        Assert.AreEqual(-121.9, location.Longitude, 0.000000001);
        Assert.AreEqual(47.8, location.Latitude, 0.000000001);
    }

    [TestMethod]
    public void PitchedProjectionAndLocationConversionRoundTrip()
    {
        Assert.IsTrue(MapCamera.TryProjectLocation(
            -121.9,
            47.8,
            -122.33,
            47.61,
            8,
            1000,
            600,
            37,
            45,
            out MapViewportPoint point));
        Assert.IsTrue(MapCamera.TryGetLocationFromOffset(
            -122.33,
            47.61,
            8,
            1000,
            600,
            point.X,
            point.Y,
            37,
            45,
            out MapCenter location));

        Assert.AreEqual(-121.9, location.Longitude, 0.000000001);
        Assert.AreEqual(47.8, location.Latitude, 0.000000001);
    }

    [TestMethod]
    public void PitchCreatesPerspectiveAroundViewportCenter()
    {
        MapCamera.TransformViewportOffset(
            100,
            -200,
            heading: 0,
            pitch: 60,
            viewportHeight: 600,
            out double upperX,
            out double upperY);
        MapCamera.TransformViewportOffset(
            100,
            200,
            heading: 0,
            pitch: 60,
            viewportHeight: 600,
            out double lowerX,
            out double lowerY);

        Assert.IsLessThan(100, upperX);
        Assert.IsGreaterThan(100, lowerX);
        Assert.IsLessThan(0, upperY);
        Assert.IsGreaterThan(0, lowerY);
        Assert.IsTrue(Math.Abs(upperY) < Math.Abs(lowerY));
    }

    [TestMethod]
    public void RotationKeepsGeographicAnchorUnderGestureCenter()
    {
        const double horizontalOffset = 180;
        const double verticalOffset = -90;
        MapCenter anchor = MapCamera.LocationAtOffset(
            -122.33,
            47.61,
            8,
            horizontalOffset,
            verticalOffset,
            15);
        MapCenter rotatedCenter = MapCamera.CenterForLocationAtOffset(
            anchor,
            8,
            horizontalOffset,
            verticalOffset,
            70);
        MapCenter locationAfterRotation = MapCamera.LocationAtOffset(
            rotatedCenter.Longitude,
            rotatedCenter.Latitude,
            8,
            horizontalOffset,
            verticalOffset,
            70);

        Assert.AreEqual(
            anchor.Longitude,
            locationAfterRotation.Longitude,
            0.000000001);
        Assert.AreEqual(
            anchor.Latitude,
            locationAfterRotation.Latitude,
            0.000000001);
    }

    [TestMethod]
    public void RotatedSceneCoversUnrotatedViewportBounds()
    {
        MapScene scene = MapCamera.CreateScene(
            0,
            0,
            4,
            1000,
            600,
            heading: 45);
        MapCamera.GetUnrotatedViewportSize(
            scene.ViewportWidth,
            scene.ViewportHeight,
            scene.Heading,
            out double coverageWidth,
            out double coverageHeight);
        double coverageLeft = (scene.ViewportWidth - coverageWidth) / 2;
        double coverageTop = (scene.ViewportHeight - coverageHeight) / 2;

        Assert.IsTrue(
            scene.VisibleTiles.Min(tile => tile.Left) <= coverageLeft);
        Assert.IsTrue(
            scene.VisibleTiles.Max(tile => tile.Left + tile.Size) >=
                coverageLeft + coverageWidth);
        Assert.IsTrue(
            scene.VisibleTiles.Min(tile => tile.Top) <= coverageTop);
        Assert.IsTrue(
            scene.VisibleTiles.Max(tile => tile.Top + tile.Size) >=
                coverageTop + coverageHeight);
    }

    [TestMethod]
    public void PitchedSceneCoversTheInverseProjectedViewport()
    {
        // Keep the widened far-field footprint inside the finite Mercator latitude range.
        MapScene scene = MapCamera.CreateScene(
            0,
            0,
            8,
            1000,
            600,
            heading: 25,
            pitch: 60);
        MapCamera.GetMapPlaneViewportBounds(
            scene.ViewportWidth,
            scene.ViewportHeight,
            scene.Heading,
            scene.Pitch,
            out double minimumX,
            out double minimumY,
            out double maximumX,
            out double maximumY);

        Assert.AreEqual(60, scene.Pitch);
        Assert.IsTrue(
            scene.VisibleTiles.Min(tile => tile.Left) <=
                (scene.ViewportWidth / 2) + minimumX);
        Assert.IsTrue(
            scene.VisibleTiles.Max(tile => tile.Left + tile.Size) >=
                (scene.ViewportWidth / 2) + maximumX);
        Assert.IsTrue(
            scene.VisibleTiles.Min(tile => tile.Top) <=
                (scene.ViewportHeight / 2) + minimumY);
        Assert.IsTrue(
            scene.VisibleTiles.Max(tile => tile.Top + tile.Size) >=
                (scene.ViewportHeight / 2) + maximumY);
    }

    [TestMethod]
    public void TouchRotationWaitsForActivationThreshold()
    {
        TouchRotationState state = new();

        Assert.AreEqual(0, state.GetRotationDelta(9.9));
        Assert.AreEqual(0, state.GetRotationDelta(-9.9));
        Assert.AreEqual(0, state.GetRotationDelta(9.9));
        Assert.IsFalse(state.IsActive);
        Assert.AreEqual(1, state.GetRotationDelta(11));
        Assert.IsTrue(state.IsActive);
        Assert.AreEqual(2, state.GetRotationDelta(13));
        Assert.AreEqual(-5, state.GetRotationDelta(8));
        state.Reset();
        Assert.AreEqual(0, state.GetRotationDelta(8));
        Assert.IsFalse(state.IsActive);
    }

    [TestMethod]
    [DataRow(0d, 120d, -80d)]
    [DataRow(30d, -75d, 110d)]
    [DataRow(60d, 95d, -140d)]
    public void ProjectivePanTransformMatchesCameraProjection(
        double pitch,
        double offsetX,
        double offsetY)
    {
        const double viewportHeight = 768;
        MapViewportProjectiveTransform transform =
            MapViewportProjectiveTransform.CreatePan(
                offsetX,
                offsetY,
                pitch,
                viewportHeight);
        MapScreenPoint[] points =
        [
            new(-400, -280),
            new(350, -250),
            new(-300, 220),
            new(420, 300),
            new(0, 0),
        ];

        foreach (MapScreenPoint point in points)
        {
            MapCamera.UntransformViewportOffset(
                point.X,
                point.Y,
                heading: 0,
                pitch,
                viewportHeight,
                out double mapX,
                out double mapY);
            MapCamera.TransformViewportOffset(
                mapX + offsetX,
                mapY + offsetY,
                heading: 0,
                pitch,
                viewportHeight,
                out double expectedX,
                out double expectedY);
            MapScreenPoint actual = transform.Transform(point);

            Assert.AreEqual(expectedX, actual.X, 0.001);
            Assert.AreEqual(expectedY, actual.Y, 0.001);
        }
    }

    [TestMethod]
    public void PitchedProjectionDoesNotMirrorPointsBeyondThePerspectiveHorizon()
    {
        double viewportHeight = 512;
        double horizon = MapCamera.GetPerspectiveDistance(viewportHeight) /
            Math.Sin(60 * Math.PI / 180);

        MapCamera.TransformViewportOffset(
            0,
            horizon + 100,
            heading: 0,
            pitch: 60,
            viewportHeight,
            out double x,
            out double y);

        Assert.AreEqual(0, x, 0.001);
        Assert.IsGreaterThan(0, y);
        Assert.IsTrue(double.IsFinite(y));
    }

    [TestMethod]
    public void ZoomCenterKeepsLocationAtCursorFixed()
    {
        MapCenter anchor = MapCamera.LocationAtOffset(
            -98,
            39,
            3,
            350,
            -180);
        MapCenter targetCenter = MapCamera.CenterForLocationAtOffset(
            anchor,
            7,
            350,
            -180);

        MapCenter locationAfterZoom = MapCamera.LocationAtOffset(
            targetCenter.Longitude,
            targetCenter.Latitude,
            7,
            350,
            -180);

        Assert.AreEqual(Math.Round((double)(anchor.Longitude), 10), Math.Round((double)(locationAfterZoom.Longitude), 10));
        Assert.AreEqual(Math.Round((double)(anchor.Latitude), 10), Math.Round((double)(locationAfterZoom.Latitude), 10));
    }

    [TestMethod]
    public void CursorAnchoredZoomWrapsAcrossDateline()
    {
        MapCenter anchor = MapCamera.LocationAtOffset(179, 0, 2, 300, 0);
        MapCenter targetCenter = MapCamera.CenterForLocationAtOffset(anchor, 5, 300, 0);
        MapCenter locationAfterZoom = MapCamera.LocationAtOffset(
            targetCenter.Longitude,
            targetCenter.Latitude,
            5,
            300,
            0);

        Assert.AreEqual(Math.Round((double)(anchor.Longitude), 10), Math.Round((double)(locationAfterZoom.Longitude), 10));
    }

    [TestMethod]
    public void LocationFromOffsetConvertsViewportPoint()
    {
        bool converted = MapCamera.TryGetLocationFromOffset(
            -122.33,
            47.61,
            6,
            1000,
            600,
            750,
            150,
            out MapCenter location);
        MapCenter expected = MapCamera.LocationAtOffset(-122.33, 47.61, 6, 250, -150);

        Assert.IsTrue(converted);
        Assert.AreEqual(Math.Round((double)(expected.Longitude), 10), Math.Round((double)(location.Longitude), 10));
        Assert.AreEqual(Math.Round((double)(expected.Latitude), 10), Math.Round((double)(location.Latitude), 10));
    }

    [TestMethod]
    [DataRow(-1d, 300d)]
    [DataRow(1001d, 300d)]
    [DataRow(500d, -1d)]
    [DataRow(500d, 601d)]
    [DataRow(double.NaN, 300d)]
    public void LocationFromOffsetRejectsPointsOutsideViewport(double x, double y)
    {
        Assert.IsFalse(MapCamera.TryGetLocationFromOffset(
            0,
            0,
            4,
            1000,
            600,
            x,
            y,
            out _));
    }

    [TestMethod]
    public void ProjectedCameraCenterIsViewportCenter()
    {
        Assert.IsTrue(MapCamera.TryProjectLocation(
            -122.33, 47.61,
            -122.33, 47.61,
            8, 1000, 600,
            out MapViewportPoint point));

        Assert.AreEqual(Math.Round((double)(500), 10), Math.Round((double)(point.X), 10));
        Assert.AreEqual(Math.Round((double)(300), 10), Math.Round((double)(point.Y), 10));
    }

    [TestMethod]
    public void ProjectionUsesShortestWrapAcrossDateline()
    {
        Assert.IsTrue(MapCamera.TryProjectLocation(
            -179.9, 0,
            179.9, 0,
            3, 1000, 600,
            out MapViewportPoint point));

        Assert.IsInRange(500, 502, point.X);
        Assert.AreEqual(Math.Round((double)(300), 10), Math.Round((double)(point.Y), 10));
    }

    [TestMethod]
    public void ShortWorldKeepsRequestedCameraLatitude()
    {
        Assert.IsTrue(MapCamera.TryProjectLocation(
            0, 80,
            0, 80,
            1, 1000, 600,
            out MapViewportPoint point));

        Assert.AreEqual(Math.Round((double)(300), 10), Math.Round((double)(point.Y), 10));
    }

    [TestMethod]
    [DataRow(MapCamera.MaximumLatitude, 300d)]
    [DataRow(-MapCamera.MaximumLatitude, 44d)]
    public void VerticalWorldEdgeMayReachViewportCenter(
        double latitude,
        double expectedTileTop)
    {
        MapScene scene = MapCamera.CreateScene(0, latitude, 1, 1000, 600);
        VisibleTile tile = latitude > 0
            ? scene.VisibleTiles.Single(tile => tile.Id.Y == 0 && tile.WorldX == 0)
            : scene.VisibleTiles.Single(tile => tile.Id.Y == 1 && tile.WorldX == 0);

        Assert.AreEqual(expectedTileTop, tile.Top, 0.000000001);
    }

    [TestMethod]
    public void LowZoomAnchorRemainsAtPointerWithinRelaxedVerticalClamp()
    {
        const double initialZoom = 0;
        const double targetZoom = 1;
        const double viewportWidth = 640;
        const double viewportHeight = 480;
        const double horizontalOffset = 0;
        const double verticalOffset = -61;
        MapCenter anchor = MapCamera.LocationAtOffset(
            0,
            0,
            initialZoom,
            horizontalOffset,
            verticalOffset);
        MapCenter targetCenter = MapCamera.CenterForLocationAtOffset(
            anchor,
            targetZoom,
            horizontalOffset,
            verticalOffset);

        Assert.IsTrue(MapCamera.TryProjectLocation(
            anchor.Longitude,
            anchor.Latitude,
            targetCenter.Longitude,
            targetCenter.Latitude,
            targetZoom,
            viewportWidth,
            viewportHeight,
            out MapViewportPoint projected));

        Assert.AreEqual(viewportWidth / 2, projected.X, 0.000000001);
        Assert.AreEqual((viewportHeight / 2) + verticalOffset, projected.Y, 0.000000001);
    }

    [TestMethod]
    [DataRow(80d)]
    [DataRow(-80d)]
    public void ProjectionPreservesMercatorNorthSouthDirection(double locationLatitude)
    {
        Assert.IsTrue(MapCamera.TryProjectLocation(
            0, locationLatitude,
            0, 0,
            1, 1000, 600,
            out MapViewportPoint point));

        Assert.IsTrue(locationLatitude > 0 ? point.Y < 300 : point.Y > 300);
    }

    [TestMethod]
    [DataRow(double.NaN, 0d)]
    [DataRow(0d, double.PositiveInfinity)]
    public void ProjectionRejectsNonFiniteLocation(double longitude, double latitude)
    {
        Assert.IsFalse(MapCamera.TryProjectLocation(
            longitude, latitude,
            0, 0,
            4, 1000, 600,
            out _));
    }

    [TestMethod]
    [DataRow(-16d, -31d, 32d, 32d, true)]
    [DataRow(999d, 599d, 32d, 32d, true)]
    [DataRow(1000d, 100d, 32d, 32d, false)]
    [DataRow(-32d, 100d, 32d, 32d, false)]
    [DataRow(100d, 600d, 32d, 32d, false)]
    [DataRow(100d, -32d, 32d, 32d, false)]
    public void RectangleCullingIncludesOnlyViewportIntersections(
        double left,
        double top,
        double width,
        double height,
        bool expected)
    {
        Assert.AreEqual(
            expected,
            MapCamera.IsRectangleVisible(left, top, width, height, 1000, 600));
    }
}
