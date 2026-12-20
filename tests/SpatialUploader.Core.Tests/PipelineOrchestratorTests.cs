using System.Runtime.CompilerServices;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Pipeline;
using SpatialUploader.Core.Validation;

namespace SpatialUploader.Core.Tests;

public sealed class PipelineOrchestratorTests : IDisposable
{
    private readonly WKTReader _wktReader = new();
    private readonly string _tempDir;

    public PipelineOrchestratorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spatial_uploader_pipeline_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task ExecuteAsync_MixedValidAndInvalidFeatures_WritesValidSkipsInvalidAndLogsErrors()
    {
        Geometry validPoly = _wktReader.Read("POLYGON ((0 0, 5 0, 5 5, 0 5, 0 0))");
        validPoly.SRID = 4326;

        Geometry invalidBowtie = _wktReader.Read("POLYGON ((0 0, 5 5, 5 0, 0 5, 0 0))");
        invalidBowtie.SRID = 4326;

        Geometry validPoint = _wktReader.Read("POINT (106.8456 -6.2088)");
        validPoint.SRID = 4326;

        var layer = new LayerMetadata(
            Name: "parcels",
            GeometryType: "Geometry",
            Srid: 4326,
            FeatureCount: 4,
            Fields: [new FieldSchema("name", "string")]);

        var sourceFeatures = new List<SpatialFeature>
        {
            new(1, validPoly, new Dictionary<string, object?> { ["name"] = "valid_1" }),
            new(2, invalidBowtie, new Dictionary<string, object?> { ["name"] = "bad_bowtie" }),
            new(3, null, new Dictionary<string, object?> { ["name"] = "null_geom" }),
            new(4, validPoint, new Dictionary<string, object?> { ["name"] = "valid_2" })
        };

        var fakeReader = new FakeSpatialReader([layer], sourceFeatures);
        var fakeWriter = new FakeSpatialBulkWriter();
        var validator = new DefaultSpatialValidator();
        var orchestrator = new UploadPipelineOrchestrator(fakeReader, validator, _ => fakeWriter);

        string errorLogPath = Path.Combine(_tempDir, "upload_errors.csv");
        var options = new UploadOptions
        {
            InputPath = "in_memory.geojson",
            FixInvalidGeometries = false,
            ErrorLogPath = errorLogPath,
            BatchSize = 100
        };

        var progressUpdates = new List<UploadProgress>();
        IProgress<UploadProgress> progress = new SynchronousProgress<UploadProgress>(p => progressUpdates.Add(p));

        UploadSummary summary = await orchestrator.ExecuteAsync(
            DatabaseProvider.PostGis,
            "Host=localhost;Database=gis",
            "public.parcels",
            TableWriteMode.Replace,
            options,
            progress);

        Assert.Equal(4, summary.TotalFeatures);
        Assert.Equal(2, summary.SucceededCount);
        Assert.Equal(2, summary.FailedCount);
        Assert.True(summary.Duration >= TimeSpan.Zero);
        Assert.True(summary.AverageFeaturesPerSecond > 0);
        Assert.Equal(errorLogPath, summary.ErrorLogPath);

        Assert.Equal(2, fakeWriter.WrittenFeatures.Count);
        Assert.Equal([1L, 4L], fakeWriter.WrittenFeatures.Select(f => f.SourceFid).ToArray());
        Assert.Equal("public.parcels", fakeWriter.LastTableName);
        Assert.Equal(TableWriteMode.Replace, fakeWriter.LastMode);

        // Progress should have initial inspection, writer updates, and completion snapshot.
        Assert.True(progressUpdates.Count >= 3);
        UploadProgress finalProgress = progressUpdates[^1];
        Assert.Equal(4, finalProgress.ProcessedCount);
        Assert.Equal(2, finalProgress.SucceededCount);
        Assert.Equal(2, finalProgress.FailedCount);

        // Verify error CSV recorded both failed rows.
        Assert.True(File.Exists(errorLogPath));
        string[] errorLines = await File.ReadAllLinesAsync(errorLogPath);
        Assert.Equal(3, errorLines.Length);
        Assert.Equal("SourceFid,Stage,Reason,Details", errorLines[0]);
        Assert.StartsWith("2,Validation,", errorLines[1], StringComparison.Ordinal);
        Assert.StartsWith("3,Validation,", errorLines[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WithAutoRepairAndTargetSrid_RepairsReprojectsAndUpdatesTargetSchema()
    {
        Geometry invalidBowtie = _wktReader.Read("POLYGON ((106.80 -6.20, 106.85 -6.25, 106.85 -6.20, 106.80 -6.25, 106.80 -6.20))");
        invalidBowtie.SRID = 4326;

        var layer = new LayerMetadata(
            Name: "zones",
            GeometryType: "Polygon",
            Srid: 4326,
            FeatureCount: 1,
            Fields: [new FieldSchema("code", "string")]);

        var fakeReader = new FakeSpatialReader(
            [layer],
            [new SpatialFeature(10, invalidBowtie, new Dictionary<string, object?> { ["code"] = "Z1" })]);
        var fakeWriter = new FakeSpatialBulkWriter();
        var orchestrator = new UploadPipelineOrchestrator(fakeReader, new DefaultSpatialValidator(), _ => fakeWriter);

        var options = new UploadOptions
        {
            InputPath = "zones.gpkg",
            FixInvalidGeometries = true,
            TargetSrid = 3857
        };

        UploadSummary summary = await orchestrator.ExecuteAsync(
            DatabaseProvider.SqlServer,
            "Server=localhost;Database=gis",
            "dbo.zones",
            TableWriteMode.Create,
            options);

        Assert.Equal(1, summary.TotalFeatures);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(0, summary.FailedCount);
        Assert.Null(summary.ErrorLogPath);

        Assert.NotNull(fakeWriter.LastSchema);
        Assert.Equal(3857, fakeWriter.LastSchema!.Srid);

        SpatialFeature written = Assert.Single(fakeWriter.WrittenFeatures);
        Assert.NotNull(written.Geometry);
        Assert.True(written.Geometry!.IsValid);
        Assert.Equal(3857, written.Geometry.SRID);
    }

    [Fact]
    public async Task ExecuteAsync_MultiLayerAndProviderRouting_SelectsRequestedLayerAndWriter()
    {
        var layer1 = new LayerMetadata("buildings", "Polygon", 4326, 0, []);
        var layer2 = new LayerMetadata("roads", "LineString", 4326, 1, []);
        Geometry roadGeom = _wktReader.Read("LINESTRING (0 0, 1 1)");
        roadGeom.SRID = 4326;

        var fakeReader = new FakeSpatialReader(
            [layer1, layer2],
            [new SpatialFeature(5, roadGeom, new Dictionary<string, object?>())]);

        var postgisWriter = new FakeSpatialBulkWriter();
        var sqlServerWriter = new FakeSpatialBulkWriter();

        var orchestrator = new UploadPipelineOrchestrator(
            fakeReader,
            new DefaultSpatialValidator(),
            provider => provider switch
            {
                DatabaseProvider.PostGis => postgisWriter,
                DatabaseProvider.SqlServer => sqlServerWriter,
                _ => throw new ArgumentOutOfRangeException(nameof(provider))
            });

        UploadSummary summary = await orchestrator.ExecuteAsync(
            DatabaseProvider.SqlServer,
            "Server=localhost;Database=gis",
            "roads",
            TableWriteMode.Append,
            new UploadOptions { InputPath = "city.gpkg", LayerName = "ROADS" });

        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal("roads", fakeReader.LastRequestedLayerName);
        Assert.Empty(postgisWriter.WrittenFeatures);
        Assert.Single(sqlServerWriter.WrittenFeatures);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => orchestrator.ExecuteAsync(
            DatabaseProvider.PostGis,
            "Host=localhost;Database=gis",
            "missing",
            TableWriteMode.Create,
            new UploadOptions { InputPath = "city.gpkg", LayerName = "does_not_exist" }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeSpatialReader(
        IReadOnlyList<LayerMetadata> layers,
        IReadOnlyList<SpatialFeature> features) : ISpatialReader
    {
        public string? LastRequestedLayerName { get; private set; }

        public Task<IReadOnlyList<LayerMetadata>> InspectAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult(layers);

        public async IAsyncEnumerable<SpatialFeature> ReadFeaturesAsync(
            string filePath,
            string? layerName = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            LastRequestedLayerName = layerName;
            await Task.Yield();
            foreach (SpatialFeature feature in features)
            {
                ct.ThrowIfCancellationRequested();
                yield return feature;
            }
        }
    }

    private sealed class FakeSpatialBulkWriter : ISpatialBulkWriter
    {
        public List<SpatialFeature> WrittenFeatures { get; } = [];
        public string? LastTableName { get; private set; }
        public TableWriteMode? LastMode { get; private set; }
        public LayerMetadata? LastSchema { get; private set; }

        public Task TestConnectionAsync(string connectionString, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task<long> WriteAsync(
            string connectionString,
            string tableName,
            TableWriteMode mode,
            LayerMetadata schema,
            IAsyncEnumerable<SpatialFeature> features,
            UploadOptions options,
            IProgress<UploadProgress>? progress = null,
            CancellationToken ct = default)
        {
            LastTableName = tableName;
            LastMode = mode;
            LastSchema = schema;

            long count = 0;
            await foreach (SpatialFeature feature in features.WithCancellation(ct))
            {
                WrittenFeatures.Add(feature);
                count++;
                progress?.Report(new UploadProgress(count, count, 0, count, $"Wrote {count} features"));
            }

            return count;
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
