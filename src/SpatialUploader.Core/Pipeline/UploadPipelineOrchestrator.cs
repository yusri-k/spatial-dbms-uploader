using System.Diagnostics;
using System.Runtime.CompilerServices;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Reporting;

namespace SpatialUploader.Core.Pipeline;

/// <summary>
/// Coordinates end-to-end streaming spatial uploads: layer inspection, lazy feature reading,
/// geometry validation/repair/reprojection, CSV error logging, and bulk database writing.
/// </summary>
public sealed class UploadPipelineOrchestrator
{
    private readonly ISpatialReader _reader;
    private readonly ISpatialValidator _validator;
    private readonly Func<DatabaseProvider, ISpatialBulkWriter> _writerFactory;

    /// <summary>
    /// Initializes a new <see cref="UploadPipelineOrchestrator"/>.
    /// </summary>
    /// <param name="reader">Spatial file reader.</param>
    /// <param name="validator">Geometry validator and transformer.</param>
    /// <param name="writerFactory">Factory resolving an <see cref="ISpatialBulkWriter"/> for a target <see cref="DatabaseProvider"/>.</param>
    public UploadPipelineOrchestrator(
        ISpatialReader reader,
        ISpatialValidator validator,
        Func<DatabaseProvider, ISpatialBulkWriter> writerFactory)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _writerFactory = writerFactory ?? throw new ArgumentNullException(nameof(writerFactory));
    }

    /// <summary>
    /// Executes a streaming spatial upload from the source dataset into the target DBMS table.
    /// </summary>
    /// <param name="provider">Target database provider.</param>
    /// <param name="connectionString">Target database connection string.</param>
    /// <param name="tableName">Destination table name (optionally schema-qualified).</param>
    /// <param name="mode">Table creation/replacement/append mode.</param>
    /// <param name="options">Upload configuration options.</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An <see cref="UploadSummary"/> describing final counts, duration, and error log location.</returns>
    public async Task<UploadSummary> ExecuteAsync(
        DatabaseProvider provider,
        string connectionString,
        string tableName,
        TableWriteMode mode,
        UploadOptions options,
        IProgress<UploadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must not be null or empty.", nameof(connectionString));
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name must not be null or empty.", nameof(tableName));
        }

        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.InputPath))
        {
            throw new ArgumentException("InputPath must be provided in UploadOptions.", nameof(options));
        }

        ISpatialBulkWriter writer = _writerFactory(provider)
            ?? throw new InvalidOperationException($"No bulk writer is registered for provider '{provider}'.");

        var stopwatch = Stopwatch.StartNew();

        progress?.Report(new UploadProgress(0, 0, 0, 0, "Inspecting source spatial dataset..."));

        IReadOnlyList<LayerMetadata> layers = await _reader.InspectAsync(options.InputPath, ct).ConfigureAwait(false);
        LayerMetadata sourceLayer = ResolveTargetLayer(layers, options.LayerName, options.InputPath);

        LayerMetadata targetSchema = sourceLayer.HasGeometry && options.TargetSrid is > 0
            ? sourceLayer with { Srid = options.TargetSrid.Value }
            : sourceLayer;

        string? errorLogPath = string.IsNullOrWhiteSpace(options.ErrorLogPath) ? null : options.ErrorLogPath;
        ErrorReportWriter? errorWriter = errorLogPath is not null ? new ErrorReportWriter(errorLogPath) : null;

        long processedCount = 0;
        long failedCount = 0;

        try
        {
            IProgress<UploadProgress>? writerProgress = progress is null
                ? null
                : new InlineProgress(update =>
                {
                    long currentFailed = Interlocked.Read(ref failedCount);
                    long currentProcessed = Math.Max(Interlocked.Read(ref processedCount), update.SucceededCount + currentFailed);
                    double fps = CalculateRate(currentProcessed, stopwatch.Elapsed);

                    progress.Report(new UploadProgress(
                        ProcessedCount: currentProcessed,
                        SucceededCount: update.SucceededCount,
                        FailedCount: currentFailed,
                        FeaturesPerSecond: fps,
                        StatusMessage: update.StatusMessage));
                });

            IAsyncEnumerable<SpatialFeature> validatedFeatures = StreamValidatedFeaturesAsync(
                sourceLayer,
                options,
                errorWriter,
                onProcessed: () => Interlocked.Increment(ref processedCount),
                onFailed: () => Interlocked.Increment(ref failedCount),
                ct);

            long succeededCount = await writer.WriteAsync(
                connectionString,
                tableName,
                mode,
                targetSchema,
                validatedFeatures,
                options,
                writerProgress,
                ct).ConfigureAwait(false);

            stopwatch.Stop();

            long totalProcessed = Math.Max(Interlocked.Read(ref processedCount), succeededCount + Interlocked.Read(ref failedCount));
            long totalFailed = Interlocked.Read(ref failedCount);
            double averageFps = CalculateRate(totalProcessed, stopwatch.Elapsed);

            progress?.Report(new UploadProgress(
                ProcessedCount: totalProcessed,
                SucceededCount: succeededCount,
                FailedCount: totalFailed,
                FeaturesPerSecond: averageFps,
                StatusMessage: $"Completed upload: {succeededCount:N0} succeeded, {totalFailed:N0} failed."));

            return new UploadSummary(
                TotalFeatures: totalProcessed,
                SucceededCount: succeededCount,
                FailedCount: totalFailed,
                Duration: stopwatch.Elapsed,
                AverageFeaturesPerSecond: averageFps,
                ErrorLogPath: errorLogPath);
        }
        finally
        {
            if (errorWriter is not null)
            {
                await errorWriter.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async IAsyncEnumerable<SpatialFeature> StreamValidatedFeaturesAsync(
        LayerMetadata sourceLayer,
        UploadOptions options,
        ErrorReportWriter? errorWriter,
        Action onProcessed,
        Action onFailed,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (SpatialFeature feature in _reader
            .ReadFeaturesAsync(options.InputPath, sourceLayer.Name, ct)
            .ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            onProcessed();

            ValidationResult validation = _validator.ValidateAndTransform(feature, sourceLayer, options);
            if (!validation.IsValid || validation.Feature is null)
            {
                onFailed();

                if (errorWriter is not null)
                {
                    UploadErrorRecord error = validation.Error
                        ?? new UploadErrorRecord(feature.SourceFid, "Validation", "Feature failed validation.");
                    await errorWriter.WriteAsync(error, ct).ConfigureAwait(false);
                }

                continue;
            }

            yield return validation.Feature;
        }
    }

    private static LayerMetadata ResolveTargetLayer(
        IReadOnlyList<LayerMetadata> layers,
        string? requestedLayerName,
        string inputPath)
    {
        if (layers.Count == 0)
        {
            throw new InvalidOperationException($"No layers were found in '{inputPath}'.");
        }

        if (string.IsNullOrWhiteSpace(requestedLayerName))
        {
            return layers[0];
        }

        LayerMetadata? match = layers.FirstOrDefault(
            l => string.Equals(l.Name, requestedLayerName, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            throw new KeyNotFoundException(
                $"Layer '{requestedLayerName}' was not found in '{inputPath}'. Available layers: {string.Join(", ", layers.Select(l => l.Name))}.");
        }

        return match;
    }

    private static double CalculateRate(long count, TimeSpan elapsed) =>
        elapsed.TotalSeconds > 0 ? count / elapsed.TotalSeconds : count;

    /// <summary>
    /// Synchronous <see cref="IProgress{T}"/> adapter avoiding extra thread-pool hops when forwarding progress updates.
    /// </summary>
    private sealed class InlineProgress(Action<UploadProgress> handler) : IProgress<UploadProgress>
    {
        public void Report(UploadProgress value) => handler(value);
    }
}
