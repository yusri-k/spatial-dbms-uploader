using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Valid;
using OSGeo.OSR;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Readers;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using OgrGeometry = OSGeo.OGR.Geometry;

namespace SpatialUploader.Core.Validation;

/// <summary>
/// Default feature validator supporting geometry validity checks, NetTopologySuite auto-repair,
/// and GDAL/OSR coordinate reprojection without throwing on invalid feature data.
/// </summary>
public sealed class DefaultSpatialValidator : ISpatialValidator
{
    private const int OgrErrNone = 0;

    /// <inheritdoc />
    public ValidationResult ValidateAndTransform(
        SpatialFeature feature,
        LayerMetadata sourceMetadata,
        UploadOptions options)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ArgumentNullException.ThrowIfNull(sourceMetadata);
        ArgumentNullException.ThrowIfNull(options);

        if (!sourceMetadata.HasGeometry)
        {
            return ValidationResult.Success(feature);
        }

        string currentStage = "Validation";

        try
        {
            NtsGeometry? geometry = feature.Geometry;
            if (geometry is null)
            {
                return ValidationResult.Failure(new UploadErrorRecord(
                    feature.SourceFid,
                    currentStage,
                    "Geometry is null."));
            }

            if (geometry.IsEmpty)
            {
                return ValidationResult.Failure(new UploadErrorRecord(
                    feature.SourceFid,
                    currentStage,
                    "Geometry is empty."));
            }

            int? sourceSrid = ResolveSrid(geometry, sourceMetadata);
            bool wasRepaired = false;
            bool wasReprojected = false;

            var validOp = new IsValidOp(geometry);
            if (!validOp.IsValid)
            {
                string? validationDetails = validOp.ValidationError?.Message;

                if (!options.FixInvalidGeometries)
                {
                    return ValidationResult.Failure(new UploadErrorRecord(
                        feature.SourceFid,
                        currentStage,
                        "Geometry is invalid.",
                        validationDetails));
                }

                NtsGeometry repaired = GeometryFixer.Fix(geometry);
                if (repaired is null || repaired.IsEmpty)
                {
                    return ValidationResult.Failure(new UploadErrorRecord(
                        feature.SourceFid,
                        currentStage,
                        "Geometry became empty after auto-repair.",
                        validationDetails));
                }

                if (sourceSrid.HasValue)
                {
                    repaired.SRID = sourceSrid.Value;
                }

                var repairedValidOp = new IsValidOp(repaired);
                if (!repairedValidOp.IsValid)
                {
                    return ValidationResult.Failure(new UploadErrorRecord(
                        feature.SourceFid,
                        currentStage,
                        "Geometry remains invalid after auto-repair.",
                        repairedValidOp.ValidationError?.Message ?? validationDetails));
                }

                geometry = repaired;
                wasRepaired = true;
            }

            if (options.TargetSrid is > 0 &&
                sourceSrid.HasValue &&
                sourceSrid.Value != options.TargetSrid.Value)
            {
                currentStage = "Reprojection";
                (NtsGeometry? reprojected, string? reprojectionError) =
                    ReprojectGeometry(geometry, sourceSrid.Value, options.TargetSrid.Value);

                if (reprojected is null || reprojected.IsEmpty)
                {
                    return ValidationResult.Failure(new UploadErrorRecord(
                        feature.SourceFid,
                        currentStage,
                        $"Failed to reproject geometry from EPSG:{sourceSrid.Value} to EPSG:{options.TargetSrid.Value}.",
                        reprojectionError));
                }

                var reprojectedValidOp = new IsValidOp(reprojected);
                if (!reprojectedValidOp.IsValid)
                {
                    if (options.FixInvalidGeometries)
                    {
                        NtsGeometry repairedAfterReproject = GeometryFixer.Fix(reprojected);
                        if (repairedAfterReproject is null || repairedAfterReproject.IsEmpty || !repairedAfterReproject.IsValid)
                        {
                            return ValidationResult.Failure(new UploadErrorRecord(
                                feature.SourceFid,
                                currentStage,
                                "Reprojected geometry is invalid and could not be repaired.",
                                reprojectedValidOp.ValidationError?.Message));
                        }

                        repairedAfterReproject.SRID = options.TargetSrid.Value;
                        reprojected = repairedAfterReproject;
                        wasRepaired = true;
                    }
                    else
                    {
                        return ValidationResult.Failure(new UploadErrorRecord(
                            feature.SourceFid,
                            currentStage,
                            "Reprojected geometry is invalid.",
                            reprojectedValidOp.ValidationError?.Message));
                    }
                }

                geometry = reprojected;
                wasReprojected = true;
            }
            else if (sourceSrid.HasValue && geometry.SRID <= 0)
            {
                geometry = geometry.Copy();
                geometry.SRID = sourceSrid.Value;
            }

            SpatialFeature resultFeature = ReferenceEquals(geometry, feature.Geometry)
                ? feature
                : feature with { Geometry = geometry };

            return ValidationResult.Success(resultFeature, wasRepaired, wasReprojected);
        }
        catch (Exception ex)
        {
            return ValidationResult.Failure(new UploadErrorRecord(
                feature.SourceFid,
                currentStage,
                $"Unexpected error during {currentStage.ToLowerInvariant()}.",
                ex.Message));
        }
    }

    private static int? ResolveSrid(NtsGeometry geometry, LayerMetadata sourceMetadata)
    {
        if (geometry.SRID > 0)
        {
            return geometry.SRID;
        }

        if (sourceMetadata.Srid is > 0)
        {
            return sourceMetadata.Srid;
        }

        return null;
    }

    private static (NtsGeometry? Geometry, string? ErrorDetails) ReprojectGeometry(
        NtsGeometry geometry,
        int sourceSrid,
        int targetSrid)
    {
        GdalSpatialReader.EnsureInitialized();

        var wkbWriter = new WKBWriter();
        byte[] sourceWkb = wkbWriter.Write(geometry);

        using var ogrGeom = OgrGeometry.CreateFromWkb(sourceWkb);
        if (ogrGeom is null)
        {
            return (null, "Could not construct OGR geometry from WKB.");
        }

        using var sourceSrs = new SpatialReference(null);
        if (sourceSrs.ImportFromEPSG(sourceSrid) != OgrErrNone)
        {
            return (null, $"Unsupported or unknown source EPSG code: {sourceSrid}.");
        }

        using var targetSrs = new SpatialReference(null);
        if (targetSrs.ImportFromEPSG(targetSrid) != OgrErrNone)
        {
            return (null, $"Unsupported or unknown target EPSG code: {targetSrid}.");
        }

        // Enforce traditional GIS (X=lon/easting, Y=lat/northing) axis order under GDAL 3+.
        sourceSrs.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        targetSrs.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);

        using var transform = new CoordinateTransformation(sourceSrs, targetSrs);
        int transformStatus = ogrGeom.Transform(transform);
        if (transformStatus != OgrErrNone)
        {
            return (null, $"OGR Transform returned error code {transformStatus}.");
        }

        var wkbReader = new WKBReader();
        NtsGeometry? transformed = GdalSpatialReader.ConvertOgrToNts(ogrGeom, wkbReader, targetSrid);
        if (transformed is null)
        {
            return (null, "Could not convert transformed OGR geometry back to WKB/NTS.");
        }

        if (!HasFiniteCoordinates(transformed))
        {
            return (null, "Transformed geometry contains non-finite (NaN or Infinity) coordinates.");
        }

        return (transformed, null);
    }

    private static bool HasFiniteCoordinates(NtsGeometry geometry)
    {
        foreach (Coordinate coord in geometry.Coordinates)
        {
            if (!double.IsFinite(coord.X) || !double.IsFinite(coord.Y))
            {
                return false;
            }
        }

        return true;
    }
}
