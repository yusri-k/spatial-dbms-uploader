using NetTopologySuite.Geometries;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Readers;

namespace SpatialUploader.Core.Tests;

public sealed class ReaderTests : IDisposable
{
    private readonly GdalSpatialReader _reader = new();
    private readonly string _tempDir;

    public ReaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spatial_uploader_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task InspectAndRead_GeoJson_ReturnsMetadataAndStreamsFeatures()
    {
        string geoJsonPath = Path.Combine(_tempDir, "cities.geojson");
        const string geoJson = """
        {
          "type": "FeatureCollection",
          "features": [
            {
              "type": "Feature",
              "properties": { "name": "Jakarta", "population": 10560000, "active": true },
              "geometry": { "type": "Point", "coordinates": [106.8456, -6.2088] }
            },
            {
              "type": "Feature",
              "properties": { "name": "Surabaya", "population": 2870000, "active": false },
              "geometry": { "type": "Point", "coordinates": [112.7521, -7.2575] }
            }
          ]
        }
        """;
        await File.WriteAllTextAsync(geoJsonPath, geoJson);

        IReadOnlyList<LayerMetadata> layers = await _reader.InspectAsync(geoJsonPath);

        LayerMetadata layer = Assert.Single(layers);
        Assert.Equal("Point", layer.GeometryType);
        Assert.Equal(4326, layer.Srid);
        Assert.Equal(2, layer.FeatureCount);
        Assert.Contains(layer.Fields, f => f.Name == "name" && f.DataType == "string");
        Assert.Contains(layer.Fields, f => f.Name == "population");

        var features = new List<SpatialFeature>();
        await foreach (SpatialFeature feature in _reader.ReadFeaturesAsync(geoJsonPath, layer.Name))
        {
            features.Add(feature);
        }

        Assert.Equal(2, features.Count);

        SpatialFeature first = features[0];
        Assert.Equal("Jakarta", first.Attributes["name"]);
        Assert.Equal(10560000, Convert.ToInt64(first.Attributes["population"]));
        Point firstPoint = Assert.IsType<Point>(first.Geometry);
        Assert.Equal(4326, firstPoint.SRID);
        Assert.Equal(106.8456, firstPoint.X, 4);
        Assert.Equal(-6.2088, firstPoint.Y, 4);

        SpatialFeature second = features[1];
        Assert.Equal("Surabaya", second.Attributes["name"]);
        Point secondPoint = Assert.IsType<Point>(second.Geometry);
        Assert.Equal(112.7521, secondPoint.X, 4);
        Assert.Equal(-7.2575, secondPoint.Y, 4);
    }

    [Fact]
    public async Task InspectAndRead_CsvWithLonLat_ParsesPointGeometries()
    {
        string csvPath = Path.Combine(_tempDir, "stations.csv");
        const string csv = """
        id,name,Lon,Lat
        1,Station Alpha,106.8272,-6.1754
        2,Station Beta,107.6191,-6.9175
        3,Station Broken,not_a_number,-6.5000
        """;
        await File.WriteAllTextAsync(csvPath, csv);

        IReadOnlyList<LayerMetadata> layers = await _reader.InspectAsync(csvPath);

        LayerMetadata layer = Assert.Single(layers);
        Assert.Equal("Point", layer.GeometryType);
        Assert.Equal(4326, layer.Srid);
        Assert.Equal(3, layer.FeatureCount);

        var features = new List<SpatialFeature>();
        await foreach (SpatialFeature feature in _reader.ReadFeaturesAsync(csvPath))
        {
            features.Add(feature);
        }

        Assert.Equal(3, features.Count);

        Assert.Equal("Station Alpha", features[0].Attributes["name"]);
        Point p1 = Assert.IsType<Point>(features[0].Geometry);
        Assert.Equal(4326, p1.SRID);
        Assert.Equal(106.8272, p1.X, 4);
        Assert.Equal(-6.1754, p1.Y, 4);

        Assert.Equal("Station Beta", features[1].Attributes["name"]);
        Point p2 = Assert.IsType<Point>(features[1].Geometry);
        Assert.Equal(107.6191, p2.X, 4);
        Assert.Equal(-6.9175, p2.Y, 4);

        // Unparseable coordinates yield null geometry so validator can log & skip without crashing.
        Assert.Equal("Station Broken", features[2].Attributes["name"]);
        Assert.Null(features[2].Geometry);
    }

    [Fact]
    public async Task InspectAndRead_CsvWithWkt_ParsesPolygonGeometries()
    {
        string csvPath = Path.Combine(_tempDir, "parcels.csv");
        const string csv = """
        code,WKT
        P-01,"POLYGON ((0 0, 4 0, 4 4, 0 4, 0 0))"
        P-02,"SRID=4326;POLYGON ((10 10, 12 10, 12 12, 10 12, 10 10))"
        """;
        await File.WriteAllTextAsync(csvPath, csv);

        IReadOnlyList<LayerMetadata> layers = await _reader.InspectAsync(csvPath);

        LayerMetadata layer = Assert.Single(layers);
        Assert.Equal("Polygon", layer.GeometryType);
        Assert.Equal(2, layer.FeatureCount);

        var features = new List<SpatialFeature>();
        await foreach (SpatialFeature feature in _reader.ReadFeaturesAsync(csvPath))
        {
            features.Add(feature);
        }

        Assert.Equal(2, features.Count);
        Polygon poly1 = Assert.IsType<Polygon>(features[0].Geometry);
        Assert.Equal(16.0, poly1.Area, 6);

        Polygon poly2 = Assert.IsType<Polygon>(features[1].Geometry);
        Assert.Equal(4326, poly2.SRID);
        Assert.Equal(4.0, poly2.Area, 6);
    }

    [Fact]
    public async Task InspectAndRead_CsvWithLongitudeLatitudeAndXYAliases_ParsesPoints()
    {
        string lonLatPath = Path.Combine(_tempDir, "longlat.csv");
        await File.WriteAllTextAsync(lonLatPath, "label,LONGITUDE,LATITUDE\nA,12.34,56.78\n");

        string xyPath = Path.Combine(_tempDir, "xy.csv");
        await File.WriteAllTextAsync(xyPath, "label,x,y\nB,-122.4194,37.7749\n");

        var lonLatFeatures = new List<SpatialFeature>();
        await foreach (SpatialFeature f in _reader.ReadFeaturesAsync(lonLatPath))
        {
            lonLatFeatures.Add(f);
        }

        Point p1 = Assert.IsType<Point>(Assert.Single(lonLatFeatures).Geometry);
        Assert.Equal(12.34, p1.X, 4);
        Assert.Equal(56.78, p1.Y, 4);
        Assert.Equal(4326, p1.SRID);

        var xyFeatures = new List<SpatialFeature>();
        await foreach (SpatialFeature f in _reader.ReadFeaturesAsync(xyPath))
        {
            xyFeatures.Add(f);
        }

        Point p2 = Assert.IsType<Point>(Assert.Single(xyFeatures).Geometry);
        Assert.Equal(-122.4194, p2.X, 4);
        Assert.Equal(37.7749, p2.Y, 4);
        Assert.Equal(4326, p2.SRID);
    }

    [Fact]
    public async Task InspectAndRead_GeoPackage_ReturnsLayersAndStreamsSelectedLayer()
    {
        GdalSpatialReader.EnsureInitialized();

        string gpkgPath = Path.Combine(_tempDir, "sample.gpkg");
        using (var driver = OSGeo.OGR.Ogr.GetDriverByName("GPKG"))
        {
            Assert.NotNull(driver);
            using var ds = driver.CreateDataSource(gpkgPath, null);
            using var srs = new OSGeo.OSR.SpatialReference(null);
            srs.ImportFromEPSG(4326);

            using var layer = ds.CreateLayer("roads", srs, OSGeo.OGR.wkbGeometryType.wkbLineString, null);
            using var nameField = new OSGeo.OGR.FieldDefn("road_name", OSGeo.OGR.FieldType.OFTString);
            layer.CreateField(nameField, 1);

            using var featureDefn = layer.GetLayerDefn();
            using var feature = new OSGeo.OGR.Feature(featureDefn);
            feature.SetField("road_name", "Jl. Sudirman");
            using var line = new OSGeo.OGR.Geometry(OSGeo.OGR.wkbGeometryType.wkbLineString);
            line.AddPoint_2D(106.82, -6.21);
            line.AddPoint_2D(106.83, -6.22);
            feature.SetGeometry(line);
            layer.CreateFeature(feature);
        }

        IReadOnlyList<LayerMetadata> layers = await _reader.InspectAsync(gpkgPath);
        LayerMetadata roadsLayer = Assert.Single(layers);
        Assert.Equal("roads", roadsLayer.Name);
        Assert.Equal("LineString", roadsLayer.GeometryType);
        Assert.Equal(4326, roadsLayer.Srid);
        Assert.Equal(1, roadsLayer.FeatureCount);

        var streamed = new List<SpatialFeature>();
        await foreach (SpatialFeature feature in _reader.ReadFeaturesAsync(gpkgPath, "roads"))
        {
            streamed.Add(feature);
        }

        SpatialFeature road = Assert.Single(streamed);
        Assert.Equal("Jl. Sudirman", road.Attributes["road_name"]);
        LineString geom = Assert.IsType<LineString>(road.Geometry);
        Assert.Equal(4326, geom.SRID);
        Assert.Equal(2, geom.NumPoints);
    }

    [Fact]
    public async Task ReadFeaturesAsync_CancelledToken_ThrowsOperationCanceledException()
    {
        string csvPath = Path.Combine(_tempDir, "cancel.csv");
        await File.WriteAllTextAsync(csvPath, "name,lon,lat\nA,1,2\nB,3,4\n");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (SpatialFeature _ in _reader.ReadFeaturesAsync(csvPath, ct: cts.Token))
            {
            }
        });
    }

    [Fact]
    public async Task InspectAndRead_StandaloneDbf_ReturnsNoneGeometryAndStreamsAttributes()
    {
        GdalSpatialReader.EnsureInitialized();

        string dbfDir = Path.Combine(_tempDir, "dbf_only");
        Directory.CreateDirectory(dbfDir);
        string dbfPath = Path.Combine(dbfDir, "census.dbf");

        using (var driver = OSGeo.OGR.Ogr.GetDriverByName("ESRI Shapefile"))
        {
            Assert.NotNull(driver);
            using var ds = driver.CreateDataSource(dbfDir, null);
            using var layer = ds.CreateLayer("census", null, OSGeo.OGR.wkbGeometryType.wkbNone, null);

            using var regionField = new OSGeo.OGR.FieldDefn("region", OSGeo.OGR.FieldType.OFTString);
            regionField.SetWidth(40);
            layer.CreateField(regionField, 1);

            using var popField = new OSGeo.OGR.FieldDefn("pop", OSGeo.OGR.FieldType.OFTInteger);
            layer.CreateField(popField, 1);

            using var defn = layer.GetLayerDefn();

            using (var f1 = new OSGeo.OGR.Feature(defn))
            {
                f1.SetField("region", "Jakarta");
                f1.SetField("pop", 10560000);
                layer.CreateFeature(f1);
            }

            using (var f2 = new OSGeo.OGR.Feature(defn))
            {
                f2.SetField("region", "Bali");
                f2.SetField("pop", 4362000);
                layer.CreateFeature(f2);
            }
        }

        Assert.True(File.Exists(dbfPath));
        Assert.False(File.Exists(Path.Combine(dbfDir, "census.shp")));

        IReadOnlyList<LayerMetadata> layers = await _reader.InspectAsync(dbfPath);
        LayerMetadata metadata = Assert.Single(layers);
        Assert.Equal("census", metadata.Name);
        Assert.Equal("None", metadata.GeometryType);
        Assert.False(metadata.HasGeometry);
        Assert.Null(metadata.Srid);
        Assert.Equal(2, metadata.FeatureCount);
        Assert.Contains(metadata.Fields, f => f.Name.Equals("region", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(metadata.Fields, f => f.Name.Equals("pop", StringComparison.OrdinalIgnoreCase));

        var rows = new List<SpatialFeature>();
        await foreach (SpatialFeature row in _reader.ReadFeaturesAsync(dbfPath))
        {
            rows.Add(row);
        }

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Null(r.Geometry));
        Assert.Equal("Jakarta", rows[0].Attributes["region"]);
        Assert.Equal(10560000L, Convert.ToInt64(rows[0].Attributes["pop"]));
        Assert.Equal("Bali", rows[1].Attributes["region"]);
        Assert.Equal(4362000L, Convert.ToInt64(rows[1].Attributes["pop"]));
    }

    [Fact]
    public async Task ReadFeaturesAsync_UnsupportedExtension_ThrowsNotSupportedException()
    {
        string badPath = Path.Combine(_tempDir, "data.txt");
        await File.WriteAllTextAsync(badPath, "hello");

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
        {
            await foreach (SpatialFeature _ in _reader.ReadFeaturesAsync(badPath))
            {
            }
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
