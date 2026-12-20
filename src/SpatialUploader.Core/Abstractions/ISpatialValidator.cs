using SpatialUploader.Core.Models;

namespace SpatialUploader.Core.Abstractions;

/// <summary>
/// Validates, optionally repairs, and optionally reprojects individual spatial features.
/// </summary>
public interface ISpatialValidator
{
    /// <summary>
    /// Validates a feature's geometry, applies auto-repair if configured, and reprojects it when a target SRID is specified.
    /// Implementations must not throw for invalid feature data and instead return a failed <see cref="ValidationResult"/>.
    /// </summary>
    /// <param name="feature">The feature to validate and transform.</param>
    /// <param name="sourceMetadata">Metadata of the layer from which the feature originated.</param>
    /// <param name="options">Upload configuration controlling repair and reprojection behavior.</param>
    /// <returns>A structured <see cref="ValidationResult"/> describing the outcome.</returns>
    ValidationResult ValidateAndTransform(
        SpatialFeature feature,
        LayerMetadata sourceMetadata,
        UploadOptions options);
}
