using SpatialUploader.Core.Models;

namespace SpatialUploader.Core.Abstractions;

/// <summary>
/// Defines a high-throughput bulk writer for loading spatial features into a target DBMS.
/// </summary>
public interface ISpatialBulkWriter
{
    /// <summary>
    /// Verifies connectivity and spatial extension availability for the target database.
    /// </summary>
    /// <param name="connectionString">Database connection string.</param>
    /// <param name="ct">Cancellation token.</param>
    Task TestConnectionAsync(string connectionString, CancellationToken ct = default);

    /// <summary>
    /// Bulk-writes a stream of validated spatial features into a target database table.
    /// </summary>
    /// <param name="connectionString">Database connection string.</param>
    /// <param name="tableName">Destination table name (optionally schema-qualified).</param>
    /// <param name="mode">Table creation/replacement/append strategy.</param>
    /// <param name="schema">Layer schema describing destination columns, geometry type, and SRID.</param>
    /// <param name="features">Asynchronous stream of validated features to write.</param>
    /// <param name="options">Upload configuration options.</param>
    /// <param name="progress">Optional progress reporter.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The total number of features successfully written.</returns>
    Task<long> WriteAsync(
        string connectionString,
        string tableName,
        TableWriteMode mode,
        LayerMetadata schema,
        IAsyncEnumerable<SpatialFeature> features,
        UploadOptions options,
        IProgress<UploadProgress>? progress = null,
        CancellationToken ct = default);
}
