using SpatialUploader.Core.Models;

namespace SpatialUploader.Core.Abstractions;

/// <summary>
/// Reads layer metadata and streams spatial features from vector geospatial files.
/// </summary>
public interface ISpatialReader
{
    /// <summary>
    /// Inspects a spatial file and returns metadata for every available layer.
    /// </summary>
    /// <param name="filePath">Absolute or relative path to the input spatial file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A read-only list of discovered <see cref="LayerMetadata"/> entries.</returns>
    Task<IReadOnlyList<LayerMetadata>> InspectAsync(string filePath, CancellationToken ct = default);

    /// <summary>
    /// Streams features lazily from the specified spatial file and optional layer.
    /// </summary>
    /// <param name="filePath">Absolute or relative path to the input spatial file.</param>
    /// <param name="layerName">Optional layer name. When <c>null</c>, the first layer in the dataset is read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An asynchronous stream of <see cref="SpatialFeature"/> instances.</returns>
    IAsyncEnumerable<SpatialFeature> ReadFeaturesAsync(
        string filePath,
        string? layerName = null,
        CancellationToken ct = default);
}
