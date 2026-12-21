using NetTopologySuite.Geometries;

namespace SpatialUploader.Core.Models;

/// <summary>
/// Describes a single attribute column in a spatial layer.
/// </summary>
/// <param name="Name">The column name.</param>
/// <param name="DataType">The logical CLR/data type name (e.g., <c>string</c>, <c>int</c>, <c>long</c>, <c>double</c>, <c>bool</c>, <c>DateTime</c>, <c>byte[]</c>).</param>
/// <param name="MaxLength">Optional maximum length for string/binary columns.</param>
/// <param name="IsNullable">Whether the column allows null values.</param>
public sealed record FieldSchema(
    string Name,
    string DataType,
    int? MaxLength = null,
    bool IsNullable = true);

/// <summary>
/// Describes the schema, geometry type, spatial reference, and feature count of a spatial layer.
/// </summary>
/// <param name="Name">The layer name.</param>
/// <param name="GeometryType">The OGC/GDAL geometry type name (e.g., <c>Point</c>, <c>Polygon</c>, <c>MultiLineString</c>).</param>
/// <param name="Srid">The EPSG Spatial Reference System Identifier, if known.</param>
/// <param name="FeatureCount">Total number of features reported by the data source.</param>
/// <param name="Fields">Attribute field definitions in source order.</param>
public sealed record LayerMetadata(
    string Name,
    string GeometryType,
    int? Srid,
    long FeatureCount,
    IReadOnlyList<FieldSchema> Fields)
{
    /// <summary>
    /// Gets a value indicating whether this layer contains spatial geometries.
    /// Returns <c>false</c> when <see cref="GeometryType"/> is null, empty, <c>None</c>, <c>Unknown</c>, or <c>wkbNone</c>.
    /// </summary>
    public bool HasGeometry
    {
        get
        {
            if (string.IsNullOrWhiteSpace(GeometryType))
            {
                return false;
            }

            string normalized = GeometryType.Trim();
            return !normalized.Equals("None", StringComparison.OrdinalIgnoreCase) &&
                   !normalized.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
                   !normalized.Equals("wkbNone", StringComparison.OrdinalIgnoreCase);
        }
    }
}

/// <summary>
/// Represents a single spatial feature streamed from a data source.
/// </summary>
/// <param name="SourceFid">The source feature identifier (FID or 1-based row index).</param>
/// <param name="Geometry">The parsed NetTopologySuite geometry, or <c>null</c> if missing or unparseable.</param>
/// <param name="Attributes">Read-only map of attribute column names to values.</param>
public sealed record SpatialFeature(
    long SourceFid,
    Geometry? Geometry,
    IReadOnlyDictionary<string, object?> Attributes);

/// <summary>
/// Represents a structured error recorded for an individual feature during processing or upload.
/// </summary>
/// <param name="SourceFid">The source feature identifier associated with the error.</param>
/// <param name="Stage">The pipeline stage where the failure occurred (e.g., <c>Read</c>, <c>Validation</c>, <c>Reprojection</c>, <c>Write</c>).</param>
/// <param name="Reason">A concise, human-readable failure reason.</param>
/// <param name="Details">Optional additional diagnostic details.</param>
public sealed record UploadErrorRecord(
    long SourceFid,
    string Stage,
    string Reason,
    string? Details = null);

/// <summary>
/// Configuration options governing reading, validation, reprojection, error reporting, and bulk upload.
/// </summary>
public sealed record UploadOptions
{
    /// <summary>
    /// Path to the input spatial dataset file.
    /// </summary>
    public string InputPath { get; init; } = string.Empty;

    /// <summary>
    /// Optional layer name within multi-layer sources (e.g., GeoPackage). Defaults to the first layer when null.
    /// </summary>
    public string? LayerName { get; init; }

    /// <summary>
    /// Optional target EPSG SRID. When specified and different from the source SRID, geometries are reprojected.
    /// </summary>
    public int? TargetSrid { get; init; }

    /// <summary>
    /// When <c>true</c>, invalid geometries are automatically repaired using NetTopologySuite's <c>GeometryFixer</c>.
    /// </summary>
    public bool FixInvalidGeometries { get; init; }

    /// <summary>
    /// When <c>true</c>, skips creating a spatial index on the destination table after upload.
    /// </summary>
    public bool SkipSpatialIndex { get; init; }

    /// <summary>
    /// Optional file path where rejected feature errors are written as CSV.
    /// </summary>
    public string? ErrorLogPath { get; init; }

    /// <summary>
    /// Number of features buffered per bulk write batch. Defaults to 5000.
    /// </summary>
    public int BatchSize { get; init; } = 5000;
}

/// <summary>
/// Periodic progress snapshot reported during an upload pipeline run.
/// </summary>
/// <param name="ProcessedCount">Total number of features processed so far.</param>
/// <param name="SucceededCount">Number of features successfully written.</param>
/// <param name="FailedCount">Number of features that failed validation or upload.</param>
/// <param name="FeaturesPerSecond">Current throughput in features per second.</param>
/// <param name="StatusMessage">Human-readable status update.</param>
public sealed record UploadProgress(
    long ProcessedCount,
    long SucceededCount,
    long FailedCount,
    double FeaturesPerSecond,
    string StatusMessage);

/// <summary>
/// Final summary produced when an upload pipeline completes.
/// </summary>
/// <param name="TotalFeatures">Total number of features processed.</param>
/// <param name="SucceededCount">Number of features successfully uploaded.</param>
/// <param name="FailedCount">Number of features skipped due to errors.</param>
/// <param name="Duration">Total elapsed time for the upload.</param>
/// <param name="AverageFeaturesPerSecond">Average throughput over the full upload duration.</param>
/// <param name="ErrorLogPath">Path to the error CSV report, if one was written.</param>
public sealed record UploadSummary(
    long TotalFeatures,
    long SucceededCount,
    long FailedCount,
    TimeSpan Duration,
    double AverageFeaturesPerSecond,
    string? ErrorLogPath);

/// <summary>
/// Result of validating, optionally repairing, and optionally reprojecting a single <see cref="SpatialFeature"/>.
/// </summary>
/// <param name="IsValid"><c>true</c> if the feature passed validation (possibly after repair/reprojection); otherwise <c>false</c>.</param>
/// <param name="Feature">The validated and transformed feature when <paramref name="IsValid"/> is <c>true</c>; otherwise <c>null</c>.</param>
/// <param name="Error">Structured error details when <paramref name="IsValid"/> is <c>false</c>; otherwise <c>null</c>.</param>
/// <param name="WasRepaired"><c>true</c> if the geometry was repaired during validation.</param>
/// <param name="WasReprojected"><c>true</c> if the geometry was reprojected to a target SRID.</param>
public sealed record ValidationResult(
    bool IsValid,
    SpatialFeature? Feature,
    UploadErrorRecord? Error,
    bool WasRepaired = false,
    bool WasReprojected = false)
{
    /// <summary>
    /// Creates a successful validation result.
    /// </summary>
    public static ValidationResult Success(
        SpatialFeature feature,
        bool wasRepaired = false,
        bool wasReprojected = false) =>
        new(true, feature, null, wasRepaired, wasReprojected);

    /// <summary>
    /// Creates a failed validation result with an associated error record.
    /// </summary>
    public static ValidationResult Failure(UploadErrorRecord error) =>
        new(false, null, error);
}
