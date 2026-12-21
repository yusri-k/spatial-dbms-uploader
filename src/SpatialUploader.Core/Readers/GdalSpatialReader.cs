using System.Globalization;
using System.Runtime.CompilerServices;
using MaxRev.Gdal.Core;
using NetTopologySuite.IO;
using OSGeo.OGR;
using OSGeo.OSR;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using OgrGeometry = OSGeo.OGR.Geometry;

namespace SpatialUploader.Core.Readers;

/// <summary>
/// Streaming geospatial vector and tabular reader backed by GDAL/OGR and NetTopologySuite.
/// Supports GeoPackage (<c>.gpkg</c>), Shapefile (<c>.shp</c>), standalone dBASE (<c>.dbf</c>), GeoJSON (<c>.geojson</c>), and CSV (<c>.csv</c>).
/// </summary>
public sealed class GdalSpatialReader : ISpatialReader
{
    private const int OgrErrNone = 0;

    private static readonly Lazy<bool> GdalInit = new(() =>
    {
        GdalBase.ConfigureAll();
        Ogr.RegisterAll();
        return true;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gpkg",
        ".shp",
        ".dbf",
        ".geojson",
        ".csv"
    };

    private static readonly string[] WktColumnCandidates = ["wkt", "geom", "geometry"];

    private static readonly (string Lon, string Lat)[] LonLatColumnPairs =
    [
        ("lon", "lat"),
        ("longitude", "latitude"),
        ("x", "y")
    ];

    /// <summary>
    /// Ensures GDAL and OGR drivers are initialized once in a thread-safe manner.
    /// </summary>
    public static void EnsureInitialized() => _ = GdalInit.Value;

    /// <inheritdoc />
    public Task<IReadOnlyList<LayerMetadata>> InspectAsync(string filePath, CancellationToken ct = default)
    {
        ValidateFilePath(filePath);
        ct.ThrowIfCancellationRequested();
        EnsureInitialized();

        bool isCsv = IsCsvFile(filePath);
        bool isDbf = IsDbfFile(filePath);

        using var dataSource = OpenDataSource(filePath);
        int layerCount = dataSource.GetLayerCount();
        var layers = new List<LayerMetadata>(layerCount);

        for (int i = 0; i < layerCount; i++)
        {
            ct.ThrowIfCancellationRequested();

            using var layer = dataSource.GetLayerByIndex(i);
            if (layer is null)
            {
                continue;
            }

            layers.Add(BuildLayerMetadata(layer, isCsv, isDbf, ct));
        }

        return Task.FromResult<IReadOnlyList<LayerMetadata>>(layers);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SpatialFeature> ReadFeaturesAsync(
        string filePath,
        string? layerName = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ValidateFilePath(filePath);
        ct.ThrowIfCancellationRequested();
        EnsureInitialized();

        await Task.Yield();

        bool isCsv = IsCsvFile(filePath);
        bool isDbf = IsDbfFile(filePath);
        var wkbReader = new WKBReader();

        using var dataSource = OpenDataSource(filePath);
        using var layer = ResolveLayer(dataSource, layerName, filePath);
        using var layerDefn = layer.GetLayerDefn();

        int fieldCount = layerDefn.GetFieldCount();
        var fieldInfos = ReadFieldDescriptors(layerDefn, fieldCount);
        var csvStrategy = isCsv ? DetectCsvGeometryStrategy(fieldInfos) : CsvGeometryStrategy.None;

        int? layerSrid = isDbf
            ? null
            : csvStrategy.Mode == CsvGeometryMode.LonLat
                ? 4326
                : ExtractLayerSrid(layer);

        layer.ResetReading();

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using var feature = layer.GetNextFeature();
            if (feature is null)
            {
                break;
            }

            long fid = feature.GetFID();
            var attributes = ReadAttributes(feature, fieldInfos);
            NtsGeometry? geometry = isDbf
                ? null
                : isCsv
                    ? ReadCsvGeometry(feature, csvStrategy, wkbReader)
                    : ReadOgrGeometry(feature, wkbReader, layerSrid);

            yield return new SpatialFeature(fid, geometry, attributes);
        }
    }

    private static void ValidateFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Input file path must not be null or empty.", nameof(filePath));
        }

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Spatial file not found: '{filePath}'.", filePath);
        }

        string extension = Path.GetExtension(filePath);
        if (!SupportedExtensions.Contains(extension))
        {
            throw new NotSupportedException(
                $"Unsupported spatial file format '{extension}'. Supported formats: {string.Join(", ", SupportedExtensions)}.");
        }
    }

    private static bool IsCsvFile(string filePath) =>
        string.Equals(Path.GetExtension(filePath), ".csv", StringComparison.OrdinalIgnoreCase);

    private static bool IsDbfFile(string filePath) =>
        string.Equals(Path.GetExtension(filePath), ".dbf", StringComparison.OrdinalIgnoreCase);

    private static DataSource OpenDataSource(string filePath)
    {
        var dataSource = Ogr.Open(filePath, 0);
        if (dataSource is null)
        {
            throw new InvalidOperationException($"GDAL/OGR failed to open spatial file '{filePath}'.");
        }

        return dataSource;
    }

    private static Layer ResolveLayer(DataSource dataSource, string? layerName, string filePath)
    {
        if (dataSource.GetLayerCount() == 0)
        {
            throw new InvalidOperationException($"Spatial file '{filePath}' contains no readable layers.");
        }

        Layer? layer = string.IsNullOrWhiteSpace(layerName)
            ? dataSource.GetLayerByIndex(0)
            : dataSource.GetLayerByName(layerName);

        if (layer is null)
        {
            throw new KeyNotFoundException($"Layer '{layerName}' was not found in '{filePath}'.");
        }

        return layer;
    }

    private static LayerMetadata BuildLayerMetadata(Layer layer, bool isCsv, bool isDbf, CancellationToken ct)
    {
        using var layerDefn = layer.GetLayerDefn();
        int fieldCount = layerDefn.GetFieldCount();
        var fieldDescriptors = ReadFieldDescriptors(layerDefn, fieldCount);
        var fields = fieldDescriptors.Select(d => d.Schema).ToArray();

        long featureCount = layer.GetFeatureCount(1);
        string layerName = layer.GetName();

        if (isDbf)
        {
            return new LayerMetadata(layerName, "None", null, featureCount, fields);
        }

        if (isCsv)
        {
            var strategy = DetectCsvGeometryStrategy(fieldDescriptors);
            return strategy.Mode switch
            {
                CsvGeometryMode.LonLat => new LayerMetadata(layerName, "Point", 4326, featureCount, fields),
                CsvGeometryMode.Wkt => InspectCsvWktMetadata(layer, layerName, strategy, featureCount, fields, ct),
                _ => new LayerMetadata(layerName, "None", null, featureCount, fields)
            };
        }

        string geometryType = FormatGeometryType(layer.GetGeomType());
        int? srid = ExtractLayerSrid(layer);

        return new LayerMetadata(layerName, geometryType, srid, featureCount, fields);
    }

    private static LayerMetadata InspectCsvWktMetadata(
        Layer layer,
        string layerName,
        CsvGeometryStrategy strategy,
        long featureCount,
        IReadOnlyList<FieldSchema> fields,
        CancellationToken ct)
    {
        string geometryType = "Geometry";
        int? srid = null;

        layer.ResetReading();
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using var feature = layer.GetNextFeature();
            if (feature is null)
            {
                break;
            }

            if (!feature.IsFieldSetAndNotNull(strategy.WktFieldIndex))
            {
                continue;
            }

            string rawWkt = feature.GetFieldAsString(strategy.WktFieldIndex);
            if (string.IsNullOrWhiteSpace(rawWkt))
            {
                continue;
            }

            (string wktBody, int? parsedSrid) = ParseEwktPrefix(rawWkt);
            try
            {
                using var ogrGeom = OgrGeometry.CreateFromWkt(wktBody);
                if (ogrGeom is not null && !ogrGeom.IsEmpty())
                {
                    geometryType = FormatGeometryType(ogrGeom.GetGeometryType());
                    srid = parsedSrid;
                    break;
                }
            }
            catch
            {
                // Skip malformed WKT during metadata sniffing; validation will report row errors during streaming.
            }
        }

        layer.ResetReading();
        return new LayerMetadata(layerName, geometryType, srid, featureCount, fields);
    }

    private static FieldDescriptor[] ReadFieldDescriptors(FeatureDefn layerDefn, int fieldCount)
    {
        var descriptors = new FieldDescriptor[fieldCount];
        for (int i = 0; i < fieldCount; i++)
        {
            using var fieldDefn = layerDefn.GetFieldDefn(i);
            string name = fieldDefn.GetName();
            FieldType fieldType = fieldDefn.GetFieldType();
            FieldSubType subType = fieldDefn.GetSubType();
            int width = fieldDefn.GetWidth();
            bool isNullable = fieldDefn.IsNullable() != 0;

            string logicalType = MapFieldType(fieldType, subType);
            int? maxLength = width > 0 ? width : null;

            descriptors[i] = new FieldDescriptor(
                i,
                name,
                fieldType,
                subType,
                new FieldSchema(name, logicalType, maxLength, isNullable));
        }

        return descriptors;
    }

    private static Dictionary<string, object?> ReadAttributes(Feature feature, FieldDescriptor[] fieldInfos)
    {
        var attributes = new Dictionary<string, object?>(fieldInfos.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var field in fieldInfos)
        {
            if (!feature.IsFieldSetAndNotNull(field.Index))
            {
                attributes[field.Name] = null;
                continue;
            }

            attributes[field.Name] = ReadFieldValue(feature, field);
        }

        return attributes;
    }

    private static object? ReadFieldValue(Feature feature, FieldDescriptor field)
    {
        if (field.SubType == FieldSubType.OFSTBoolean)
        {
            return feature.GetFieldAsInteger(field.Index) != 0;
        }

        return field.FieldType switch
        {
            FieldType.OFTInteger => feature.GetFieldAsInteger(field.Index),
            FieldType.OFTInteger64 => feature.GetFieldAsInteger64(field.Index),
            FieldType.OFTReal => feature.GetFieldAsDouble(field.Index),
            FieldType.OFTDate or FieldType.OFTDateTime => ReadDateTimeValue(feature, field.Index),
            FieldType.OFTBinary => ReadBinaryValue(feature, field.Index),
            _ => feature.GetFieldAsString(field.Index)
        };
    }

    private static object? ReadDateTimeValue(Feature feature, int fieldIndex)
    {
        feature.GetFieldAsDateTime(
            fieldIndex,
            out int year,
            out int month,
            out int day,
            out int hour,
            out int minute,
            out float second,
            out int tzFlag);

        if (year <= 0 || month is < 1 or > 12 || day is < 1 or > 31)
        {
            return feature.GetFieldAsString(fieldIndex);
        }

        int wholeSeconds = Math.Clamp((int)Math.Floor(second), 0, 59);
        int milliseconds = Math.Clamp((int)Math.Round((second - wholeSeconds) * 1000f), 0, 999);
        DateTimeKind kind = tzFlag == 100 ? DateTimeKind.Utc : DateTimeKind.Unspecified;

        try
        {
            return new DateTime(year, month, day, Math.Clamp(hour, 0, 23), Math.Clamp(minute, 0, 59), wholeSeconds, milliseconds, kind);
        }
        catch (ArgumentOutOfRangeException)
        {
            return feature.GetFieldAsString(fieldIndex);
        }
    }

    private static byte[]? ReadBinaryValue(Feature feature, int fieldIndex)
    {
        string hexOrRaw = feature.GetFieldAsString(fieldIndex);
        if (string.IsNullOrEmpty(hexOrRaw))
        {
            return Array.Empty<byte>();
        }

        try
        {
            return Convert.FromHexString(hexOrRaw);
        }
        catch (FormatException)
        {
            return System.Text.Encoding.UTF8.GetBytes(hexOrRaw);
        }
    }

    private static NtsGeometry? ReadOgrGeometry(Feature feature, WKBReader wkbReader, int? layerSrid)
    {
        using var ogrGeom = feature.GetGeometryRef();
        if (ogrGeom is null)
        {
            return null;
        }

        using var geomSrs = ogrGeom.GetSpatialReference();
        int? srid = TryExtractSrid(geomSrs) ?? layerSrid;

        return ConvertOgrToNts(ogrGeom, wkbReader, srid);
    }

    private static NtsGeometry? ReadCsvGeometry(
        Feature feature,
        CsvGeometryStrategy strategy,
        WKBReader wkbReader)
    {
        if (strategy.Mode == CsvGeometryMode.Wkt)
        {
            if (!feature.IsFieldSetAndNotNull(strategy.WktFieldIndex))
            {
                return null;
            }

            string rawWkt = feature.GetFieldAsString(strategy.WktFieldIndex);
            if (string.IsNullOrWhiteSpace(rawWkt))
            {
                return null;
            }

            (string wktBody, int? parsedSrid) = ParseEwktPrefix(rawWkt);
            try
            {
                using var ogrGeom = OgrGeometry.CreateFromWkt(wktBody);
                return ogrGeom is null ? null : ConvertOgrToNts(ogrGeom, wkbReader, parsedSrid);
            }
            catch
            {
                return null;
            }
        }

        if (strategy.Mode == CsvGeometryMode.LonLat)
        {
            if (!feature.IsFieldSetAndNotNull(strategy.LonFieldIndex) ||
                !feature.IsFieldSetAndNotNull(strategy.LatFieldIndex))
            {
                return null;
            }

            string lonRaw = feature.GetFieldAsString(strategy.LonFieldIndex).Trim();
            string latRaw = feature.GetFieldAsString(strategy.LatFieldIndex).Trim();

            if (!double.TryParse(lonRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon) ||
                !double.TryParse(latRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                !double.IsFinite(lon) ||
                !double.IsFinite(lat))
            {
                return null;
            }

            using var ogrPoint = new OgrGeometry(wkbGeometryType.wkbPoint);
            ogrPoint.AddPoint_2D(lon, lat);
            return ConvertOgrToNts(ogrPoint, wkbReader, 4326);
        }

        return null;
    }

    internal static NtsGeometry? ConvertOgrToNts(OgrGeometry ogrGeometry, WKBReader wkbReader, int? srid)
    {
        uint wkbSize = ogrGeometry.WkbSize();
        if (wkbSize == 0 || wkbSize > int.MaxValue)
        {
            return null;
        }

        byte[] wkbBuffer = new byte[(int)wkbSize];
        int status = ogrGeometry.ExportToWkb(wkbBuffer);
        if (status != OgrErrNone)
        {
            return null;
        }

        NtsGeometry geometry = wkbReader.Read(wkbBuffer);
        if (srid.HasValue && srid.Value > 0)
        {
            geometry.SRID = srid.Value;
        }

        return geometry;
    }

    private static int? ExtractLayerSrid(Layer layer)
    {
        using var srs = layer.GetSpatialRef();
        return TryExtractSrid(srs);
    }

    private static int? TryExtractSrid(SpatialReference? srs)
    {
        if (srs is null)
        {
            return null;
        }

        string? code = srs.GetAuthorityCode(null);
        if (string.IsNullOrWhiteSpace(code))
        {
            try
            {
                srs.AutoIdentifyEPSG();
                code = srs.GetAuthorityCode(null);
            }
            catch
            {
                // Ignore if SRS cannot be auto-identified.
            }
        }

        if (int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out int srid) && srid > 0)
        {
            return srid;
        }

        return null;
    }

    private static (string Wkt, int? Srid) ParseEwktPrefix(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("SRID=", StringComparison.OrdinalIgnoreCase))
        {
            int semicolonIndex = trimmed.IndexOf(';');
            if (semicolonIndex > 5)
            {
                string sridPart = trimmed[5..semicolonIndex].Trim();
                string wktPart = trimmed[(semicolonIndex + 1)..].Trim();
                if (int.TryParse(sridPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int srid) && srid > 0)
                {
                    return (wktPart, srid);
                }

                return (wktPart, null);
            }
        }

        return (trimmed, null);
    }

    private static CsvGeometryStrategy DetectCsvGeometryStrategy(FieldDescriptor[] fields)
    {
        var indexByName = new Dictionary<string, int>(fields.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            indexByName.TryAdd(field.Name.Trim(), field.Index);
        }

        foreach (string wktCandidate in WktColumnCandidates)
        {
            if (indexByName.TryGetValue(wktCandidate, out int wktIndex))
            {
                return CsvGeometryStrategy.FromWkt(wktIndex);
            }
        }

        foreach ((string lonName, string latName) in LonLatColumnPairs)
        {
            if (indexByName.TryGetValue(lonName, out int lonIndex) &&
                indexByName.TryGetValue(latName, out int latIndex))
            {
                return CsvGeometryStrategy.FromLonLat(lonIndex, latIndex);
            }
        }

        return CsvGeometryStrategy.None;
    }

    private static string MapFieldType(FieldType fieldType, FieldSubType subType)
    {
        if (subType == FieldSubType.OFSTBoolean)
        {
            return "bool";
        }

        return fieldType switch
        {
            FieldType.OFTInteger => "int",
            FieldType.OFTInteger64 => "long",
            FieldType.OFTReal => "double",
            FieldType.OFTString => "string",
            FieldType.OFTDate => "DateTime",
            FieldType.OFTDateTime => "DateTime",
            FieldType.OFTTime => "string",
            FieldType.OFTBinary => "byte[]",
            _ => "string"
        };
    }

    private static string FormatGeometryType(wkbGeometryType geomType)
    {
        wkbGeometryType flatType = Ogr.GT_Flatten(geomType);
        return flatType switch
        {
            wkbGeometryType.wkbPoint => "Point",
            wkbGeometryType.wkbLineString => "LineString",
            wkbGeometryType.wkbPolygon => "Polygon",
            wkbGeometryType.wkbMultiPoint => "MultiPoint",
            wkbGeometryType.wkbMultiLineString => "MultiLineString",
            wkbGeometryType.wkbMultiPolygon => "MultiPolygon",
            wkbGeometryType.wkbGeometryCollection => "GeometryCollection",
            wkbGeometryType.wkbNone => "None",
            wkbGeometryType.wkbUnknown => "Geometry",
            _ => flatType.ToString().Replace("wkb", string.Empty, StringComparison.Ordinal)
        };
    }

    private readonly record struct FieldDescriptor(
        int Index,
        string Name,
        FieldType FieldType,
        FieldSubType SubType,
        FieldSchema Schema);

    private enum CsvGeometryMode
    {
        None = 0,
        Wkt = 1,
        LonLat = 2
    }

    private readonly record struct CsvGeometryStrategy(
        CsvGeometryMode Mode,
        int WktFieldIndex,
        int LonFieldIndex,
        int LatFieldIndex)
    {
        public static CsvGeometryStrategy None => new(CsvGeometryMode.None, -1, -1, -1);

        public static CsvGeometryStrategy FromWkt(int wktIndex) =>
            new(CsvGeometryMode.Wkt, wktIndex, -1, -1);

        public static CsvGeometryStrategy FromLonLat(int lonIndex, int latIndex) =>
            new(CsvGeometryMode.LonLat, -1, lonIndex, latIndex);
    }
}
