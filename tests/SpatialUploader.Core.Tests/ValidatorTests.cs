using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Validation;

namespace SpatialUploader.Core.Tests;

public sealed class ValidatorTests
{
    private readonly DefaultSpatialValidator _validator = new();
    private readonly WKTReader _wktReader = new();

    private static LayerMetadata CreateMetadata(int? srid = 4326, string geomType = "Polygon") =>
        new("test_layer", geomType, srid, 1, [new FieldSchema("name", "string")]);

    [Fact]
    public void ValidateAndTransform_ValidPolygon_PassesUnchanged()
    {
        Geometry polygon = _wktReader.Read("POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0))");
        polygon.SRID = 4326;
        var feature = new SpatialFeature(1, polygon, new Dictionary<string, object?> { ["name"] = "parcel_1" });
        var options = new UploadOptions { FixInvalidGeometries = false };

        ValidationResult result = _validator.ValidateAndTransform(feature, CreateMetadata(4326), options);

        Assert.True(result.IsValid);
        Assert.False(result.WasRepaired);
        Assert.False(result.WasReprojected);
        Assert.Null(result.Error);
        Assert.NotNull(result.Feature);
        Assert.Same(polygon, result.Feature!.Geometry);
        Assert.Equal(4326, result.Feature.Geometry!.SRID);
    }

    [Fact]
    public void ValidateAndTransform_SelfIntersectingBowtie_FailsWhenFixDisabled()
    {
        // Classic self-intersecting bowtie polygon
        Geometry bowtie = _wktReader.Read("POLYGON ((0 0, 10 10, 10 0, 0 10, 0 0))");
        bowtie.SRID = 4326;
        Assert.False(bowtie.IsValid);

        var feature = new SpatialFeature(42, bowtie, new Dictionary<string, object?> { ["name"] = "bowtie" });
        var options = new UploadOptions { FixInvalidGeometries = false };

        ValidationResult result = _validator.ValidateAndTransform(feature, CreateMetadata(4326), options);

        Assert.False(result.IsValid);
        Assert.Null(result.Feature);
        Assert.NotNull(result.Error);
        Assert.Equal(42, result.Error!.SourceFid);
        Assert.Equal("Validation", result.Error.Stage);
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Reason));
        Assert.False(string.IsNullOrWhiteSpace(result.Error.Details));
    }

    [Fact]
    public void ValidateAndTransform_SelfIntersectingBowtie_SucceedsWhenFixEnabled()
    {
        Geometry bowtie = _wktReader.Read("POLYGON ((0 0, 10 10, 10 0, 0 10, 0 0))");
        bowtie.SRID = 4326;
        Assert.False(bowtie.IsValid);

        var feature = new SpatialFeature(43, bowtie, new Dictionary<string, object?> { ["name"] = "bowtie_fixed" });
        var options = new UploadOptions { FixInvalidGeometries = true };

        ValidationResult result = _validator.ValidateAndTransform(feature, CreateMetadata(4326), options);

        Assert.True(result.IsValid);
        Assert.True(result.WasRepaired);
        Assert.Null(result.Error);
        Assert.NotNull(result.Feature);
        Assert.NotNull(result.Feature!.Geometry);
        Assert.True(result.Feature.Geometry!.IsValid);
        Assert.False(result.Feature.Geometry.IsEmpty);
        Assert.Equal(4326, result.Feature.Geometry.SRID);
    }

    [Fact]
    public void ValidateAndTransform_NullGeometry_ReturnsErrorWithoutThrowing()
    {
        var feature = new SpatialFeature(99, null, new Dictionary<string, object?> { ["name"] = "missing_geom" });
        var options = new UploadOptions { FixInvalidGeometries = true };

        ValidationResult result = _validator.ValidateAndTransform(feature, CreateMetadata(4326), options);

        Assert.False(result.IsValid);
        Assert.Null(result.Feature);
        Assert.NotNull(result.Error);
        Assert.Equal(99, result.Error!.SourceFid);
        Assert.Equal("Validation", result.Error.Stage);
        Assert.Contains("null", result.Error.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateAndTransform_EmptyGeometry_ReturnsErrorWithoutThrowing()
    {
        Geometry empty = _wktReader.Read("POLYGON EMPTY");
        empty.SRID = 4326;
        var feature = new SpatialFeature(100, empty, new Dictionary<string, object?>());
        var options = new UploadOptions { FixInvalidGeometries = true };

        ValidationResult result = _validator.ValidateAndTransform(feature, CreateMetadata(4326), options);

        Assert.False(result.IsValid);
        Assert.Null(result.Feature);
        Assert.NotNull(result.Error);
        Assert.Equal(100, result.Error!.SourceFid);
        Assert.Equal("Validation", result.Error.Stage);
        Assert.Contains("empty", result.Error.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateAndTransform_DifferentTargetSrid_ReprojectsWithTraditionalGisAxisOrder()
    {
        // Jakarta coordinates in EPSG:4326 (lon, lat)
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        Point point = factory.CreatePoint(new Coordinate(106.8456, -6.2088));
        var feature = new SpatialFeature(7, point, new Dictionary<string, object?> { ["city"] = "Jakarta" });
        var options = new UploadOptions { TargetSrid = 3857 };

        ValidationResult result = _validator.ValidateAndTransform(feature, CreateMetadata(4326, "Point"), options);

        Assert.True(result.IsValid, result.Error?.Details ?? result.Error?.Reason);
        Assert.True(result.WasReprojected);
        Assert.NotNull(result.Feature?.Geometry);
        Assert.Equal(3857, result.Feature!.Geometry!.SRID);

        var projected = Assert.IsType<Point>(result.Feature.Geometry);
        // Expected Web Mercator meters: X ≈ 11,893,998.18, Y ≈ -692,542.44
        Assert.InRange(projected.X, 11_893_000, 11_895_000);
        Assert.InRange(projected.Y, -693_500, -691_500);
    }

    [Fact]
    public void ValidateAndTransform_InvalidTargetSrid_ReturnsErrorWithoutThrowing()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        Point point = factory.CreatePoint(new Coordinate(10.0, 20.0));
        var feature = new SpatialFeature(8, point, new Dictionary<string, object?>());
        var options = new UploadOptions { TargetSrid = 99999999 };

        ValidationResult result = _validator.ValidateAndTransform(feature, CreateMetadata(4326, "Point"), options);

        Assert.False(result.IsValid);
        Assert.Null(result.Feature);
        Assert.NotNull(result.Error);
        Assert.Equal(8, result.Error!.SourceFid);
        Assert.Equal("Reprojection", result.Error.Stage);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("None", false)]
    [InlineData("none", false)]
    [InlineData("Unknown", false)]
    [InlineData("wkbNone", false)]
    [InlineData("WKBNONE", false)]
    [InlineData("Point", true)]
    [InlineData("Polygon", true)]
    [InlineData("MultiLineString", true)]
    [InlineData("Geometry", true)]
    public void LayerMetadata_HasGeometry_EvaluatesGeometryTypeCorrectly(string? geometryType, bool expected)
    {
        var metadata = new LayerMetadata("tbl", geometryType!, null, 10, []);

        Assert.Equal(expected, metadata.HasGeometry);
    }

    [Fact]
    public void ValidateAndTransform_NonSpatialLayerWithNullGeometry_PassesWithoutError()
    {
        var nonSpatialMetadata = CreateMetadata(srid: null, geomType: "None");
        Assert.False(nonSpatialMetadata.HasGeometry);

        var feature = new SpatialFeature(
            SourceFid: 12,
            Geometry: null,
            Attributes: new Dictionary<string, object?> { ["name"] = "attribute_only_row" });

        var options = new UploadOptions
        {
            FixInvalidGeometries = false,
            TargetSrid = 3857
        };

        ValidationResult result = _validator.ValidateAndTransform(feature, nonSpatialMetadata, options);

        Assert.True(result.IsValid);
        Assert.Null(result.Error);
        Assert.False(result.WasRepaired);
        Assert.False(result.WasReprojected);
        Assert.Same(feature, result.Feature);
        Assert.Null(result.Feature!.Geometry);
    }
}
