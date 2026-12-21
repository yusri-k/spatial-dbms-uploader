using System.Diagnostics;
using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace SpatialUploader.Core.Writers;

/// <summary>
/// High-throughput PostGIS bulk writer backed by Npgsql binary COPY and NetTopologySuite.
/// </summary>
public sealed class PostgisBulkWriter : ISpatialBulkWriter
{
    private const string DefaultSchema = "public";
    private const string GeometryColumnName = "geom";
    private const int ProgressRowInterval = 1000;
    private static readonly TimeSpan ProgressTimeInterval = TimeSpan.FromMilliseconds(250);

    /// <inheritdoc />
    public async Task TestConnectionAsync(string connectionString, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must not be null or empty.", nameof(connectionString));
        }

        await using var dataSource = CreateDataSource(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT postgis_version();", connection);

        object? version = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (version is null || version is DBNull || string.IsNullOrWhiteSpace(version.ToString()))
        {
            throw new InvalidOperationException("PostGIS extension is not available on the target PostgreSQL database.");
        }
    }

    /// <inheritdoc />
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
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must not be null or empty.", nameof(connectionString));
        }

        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(options);

        (string dbSchema, string dbTable) = ParseQualifiedTableName(tableName);
        bool includeGeometry = schema.HasGeometry;
        int effectiveSrid = includeGeometry ? ResolveEffectiveSrid(schema, options) : 0;
        IReadOnlyList<ColumnMapping> columns = BuildColumnMappings(schema.Fields, includeGeometry);

        if (!includeGeometry && columns.Count == 0)
        {
            throw new InvalidOperationException("Cannot write a non-spatial table with zero attribute columns.");
        }

        await using var dataSource = CreateDataSource(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);

        await PrepareTargetTableAsync(connection, dbSchema, dbTable, mode, columns, effectiveSrid, includeGeometry, ct)
            .ConfigureAwait(false);

        string copySql = BuildCopyCommand(dbSchema, dbTable, columns, includeGeometry);
        long writtenCount = 0;
        var stopwatch = Stopwatch.StartNew();
        TimeSpan lastReportTime = TimeSpan.Zero;

        await using (var importer = await connection.BeginBinaryImportAsync(copySql, ct).ConfigureAwait(false))
        {
            await foreach (SpatialFeature feature in features.WithCancellation(ct).ConfigureAwait(false))
            {
                await importer.StartRowAsync(ct).ConfigureAwait(false);

                foreach (ColumnMapping column in columns)
                {
                    if (!feature.Attributes.TryGetValue(column.SourceFieldName, out object? rawValue) ||
                        rawValue is null ||
                        rawValue is DBNull)
                    {
                        await importer.WriteNullAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        object converted = ConvertAttributeValue(rawValue, column.NpgsqlDbType);
                        await importer.WriteAsync(converted, column.NpgsqlDbType, ct).ConfigureAwait(false);
                    }
                }

                if (includeGeometry)
                {
                    if (feature.Geometry is null)
                    {
                        await importer.WriteNullAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        NtsGeometry geomToWrite = PrepareGeometryForSrid(feature.Geometry, effectiveSrid);
                        await importer.WriteAsync(geomToWrite, NpgsqlDbType.Geometry, ct).ConfigureAwait(false);
                    }
                }

                writtenCount++;

                if (progress is not null &&
                    (writtenCount % ProgressRowInterval == 0 ||
                     stopwatch.Elapsed - lastReportTime >= ProgressTimeInterval))
                {
                    lastReportTime = stopwatch.Elapsed;
                    double fps = CalculateRate(writtenCount, stopwatch.Elapsed);
                    progress.Report(new UploadProgress(
                        ProcessedCount: writtenCount,
                        SucceededCount: writtenCount,
                        FailedCount: 0,
                        FeaturesPerSecond: fps,
                        StatusMessage: $"Imported {writtenCount:N0} rows into PostgreSQL..."));
                }
            }

            await importer.CompleteAsync(ct).ConfigureAwait(false);
        }

        if (includeGeometry && !options.SkipSpatialIndex)
        {
            progress?.Report(new UploadProgress(
                ProcessedCount: writtenCount,
                SucceededCount: writtenCount,
                FailedCount: 0,
                FeaturesPerSecond: CalculateRate(writtenCount, stopwatch.Elapsed),
                StatusMessage: "Creating PostGIS GIST spatial index and running ANALYZE..."));

            // CREATE INDEX CONCURRENTLY must run outside an explicit transaction block.
            string createIndexSql = BuildCreateSpatialIndexSql(dbSchema, dbTable);
            await using (var indexCmd = new NpgsqlCommand(createIndexSql, connection) { CommandTimeout = 0 })
            {
                await indexCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            string analyzeSql = BuildAnalyzeSql(dbSchema, dbTable);
            await using (var analyzeCmd = new NpgsqlCommand(analyzeSql, connection) { CommandTimeout = 0 })
            {
                await analyzeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        else if (!includeGeometry)
        {
            progress?.Report(new UploadProgress(
                ProcessedCount: writtenCount,
                SucceededCount: writtenCount,
                FailedCount: 0,
                FeaturesPerSecond: CalculateRate(writtenCount, stopwatch.Elapsed),
                StatusMessage: "Running PostgreSQL ANALYZE..."));

            string analyzeSql = BuildAnalyzeSql(dbSchema, dbTable);
            await using var analyzeCmd = new NpgsqlCommand(analyzeSql, connection) { CommandTimeout = 0 };
            await analyzeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return writtenCount;
    }

    internal static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.UseNetTopologySuite();
        return builder.Build();
    }

    internal static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("PostgreSQL identifier must not be null or empty.", nameof(identifier));
        }

        if (identifier.Contains('\0'))
        {
            throw new ArgumentException("PostgreSQL identifier cannot contain null characters.", nameof(identifier));
        }

        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    internal static (string Schema, string Table) ParseQualifiedTableName(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name must not be null or empty.", nameof(tableName));
        }

        if (tableName.Contains('\0'))
        {
            throw new ArgumentException("Table name cannot contain null characters.", nameof(tableName));
        }

        List<string> parts = SplitIdentifierParts(tableName.Trim());
        return parts.Count switch
        {
            1 => (DefaultSchema, parts[0]),
            2 => (parts[0], parts[1]),
            _ => throw new ArgumentException(
                $"Invalid PostgreSQL table name '{tableName}'. Expected 'table' or 'schema.table'.",
                nameof(tableName))
        };
    }

    internal static string FormatQualifiedTableName(string schema, string table) =>
        $"{QuoteIdentifier(schema)}.{QuoteIdentifier(table)}";

    internal static string MapToPostgresType(FieldSchema field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return MapToPostgresTypeName(field.DataType);
    }

    internal static string BuildDropTableSql(string schema, string table) =>
        $"DROP TABLE IF EXISTS {FormatQualifiedTableName(schema, table)};";

    internal static string BuildCreateTableSql(
        string schema,
        string table,
        IReadOnlyList<FieldSchema> fields,
        int srid,
        bool includeGeometry = true)
    {
        IReadOnlyList<ColumnMapping> columns = BuildColumnMappings(fields, includeGeometry);
        return BuildCreateTableSql(schema, table, columns, srid, includeGeometry);
    }

    internal static string BuildCopyCommand(
        string schema,
        string table,
        IReadOnlyList<FieldSchema> fields,
        bool includeGeometry = true)
    {
        IReadOnlyList<ColumnMapping> columns = BuildColumnMappings(fields, includeGeometry);
        return BuildCopyCommand(schema, table, columns, includeGeometry);
    }

    internal static string BuildSpatialIndexName(string table)
    {
        var sb = new StringBuilder("idx_");
        foreach (char c in table)
        {
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        }

        const string suffix = "_geom_gist";
        const int maxPostgresIdentifierLength = 63;
        int maxBaseLength = maxPostgresIdentifierLength - suffix.Length;
        if (sb.Length > maxBaseLength)
        {
            sb.Length = maxBaseLength;
        }

        sb.Append(suffix);
        return sb.ToString();
    }

    internal static string BuildCreateSpatialIndexSql(string schema, string table)
    {
        string indexName = QuoteIdentifier(BuildSpatialIndexName(table));
        string qualifiedTable = FormatQualifiedTableName(schema, table);
        return $"CREATE INDEX CONCURRENTLY IF NOT EXISTS {indexName} ON {qualifiedTable} USING GIST ({QuoteIdentifier(GeometryColumnName)});";
    }

    internal static string? BuildCreateSpatialIndexSql(string schema, string table, bool includeGeometry) =>
        includeGeometry ? BuildCreateSpatialIndexSql(schema, table) : null;

    internal static string BuildAnalyzeSql(string schema, string table) =>
        $"ANALYZE {FormatQualifiedTableName(schema, table)};";

    private static async Task PrepareTargetTableAsync(
        NpgsqlConnection connection,
        string dbSchema,
        string dbTable,
        TableWriteMode mode,
        IReadOnlyList<ColumnMapping> columns,
        int effectiveSrid,
        bool includeGeometry,
        CancellationToken ct)
    {
        switch (mode)
        {
            case TableWriteMode.Create:
            {
                string createSql = BuildCreateTableSql(dbSchema, dbTable, columns, effectiveSrid, includeGeometry);
                await using var cmd = new NpgsqlCommand(createSql, connection);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                break;
            }
            case TableWriteMode.Replace:
            {
                string dropSql = BuildDropTableSql(dbSchema, dbTable);
                await using (var dropCmd = new NpgsqlCommand(dropSql, connection))
                {
                    await dropCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                string createSql = BuildCreateTableSql(dbSchema, dbTable, columns, effectiveSrid, includeGeometry);
                await using (var createCmd = new NpgsqlCommand(createSql, connection))
                {
                    await createCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                break;
            }
            case TableWriteMode.Append:
            {
                const string existsSql = """
                    SELECT EXISTS (
                        SELECT 1
                        FROM information_schema.tables
                        WHERE table_schema = @schema
                          AND table_name = @table
                    );
                    """;
                await using var checkCmd = new NpgsqlCommand(existsSql, connection);
                checkCmd.Parameters.AddWithValue("@schema", dbSchema);
                checkCmd.Parameters.AddWithValue("@table", dbTable);

                bool exists = await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is true;
                if (!exists)
                {
                    throw new InvalidOperationException(
                        $"Target table {FormatQualifiedTableName(dbSchema, dbTable)} does not exist for Append mode.");
                }

                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported table write mode.");
        }
    }

    private static string BuildCreateTableSql(
        string schema,
        string table,
        IReadOnlyList<ColumnMapping> columns,
        int srid,
        bool includeGeometry)
    {
        if (!includeGeometry && columns.Count == 0)
        {
            throw new InvalidOperationException("Cannot build CREATE TABLE DDL for a non-spatial table with zero columns.");
        }

        int safeSrid = srid >= 0 ? srid : 0;
        var columnDefinitions = new List<string>(columns.Count + (includeGeometry ? 1 : 0));

        foreach (ColumnMapping column in columns)
        {
            string nullability = column.IsNullable ? string.Empty : " NOT NULL";
            columnDefinitions.Add($"    {QuoteIdentifier(column.TargetColumnName)} {column.PostgresType}{nullability}");
        }

        if (includeGeometry)
        {
            columnDefinitions.Add(
                $"    {QuoteIdentifier(GeometryColumnName)} geometry(Geometry, {safeSrid.ToString(CultureInfo.InvariantCulture)})");
        }

        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ");
        sb.Append(FormatQualifiedTableName(schema, table));
        sb.AppendLine(" (");
        sb.AppendLine(string.Join($",{Environment.NewLine}", columnDefinitions));
        sb.Append(");");

        return sb.ToString();
    }

    private static string BuildCopyCommand(
        string schema,
        string table,
        IReadOnlyList<ColumnMapping> columns,
        bool includeGeometry)
    {
        var columnList = new List<string>(columns.Count + (includeGeometry ? 1 : 0));
        foreach (ColumnMapping column in columns)
        {
            columnList.Add(QuoteIdentifier(column.TargetColumnName));
        }

        if (includeGeometry)
        {
            columnList.Add(QuoteIdentifier(GeometryColumnName));
        }

        return $"COPY {FormatQualifiedTableName(schema, table)} ({string.Join(", ", columnList)}) FROM STDIN (FORMAT BINARY)";
    }

    private static IReadOnlyList<ColumnMapping> BuildColumnMappings(
        IReadOnlyList<FieldSchema> fields,
        bool includeGeometry = true)
    {
        var mappings = new List<ColumnMapping>(fields.Count);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (includeGeometry)
        {
            usedNames.Add(GeometryColumnName);
        }

        foreach (FieldSchema field in fields)
        {
            string baseName = field.Name.Trim();
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = $"col_{mappings.Count + 1}";
            }

            string targetName = EnsureUniqueColumnName(baseName, usedNames);
            string pgType = MapToPostgresTypeName(field.DataType);
            NpgsqlDbType npgsqlType = MapToNpgsqlDbType(pgType);

            mappings.Add(new ColumnMapping(field.Name, targetName, pgType, npgsqlType, field.IsNullable));
        }

        return mappings;
    }

    private static string EnsureUniqueColumnName(string baseName, HashSet<string> usedNames)
    {
        if (usedNames.Add(baseName))
        {
            return baseName;
        }

        int suffix = 1;
        while (true)
        {
            string candidate = $"{baseName}_{suffix}";
            if (usedNames.Add(candidate))
            {
                return candidate;
            }

            suffix++;
        }
    }

    private static string MapToPostgresTypeName(string dataType) =>
        dataType.Trim().ToLowerInvariant() switch
        {
            "int" or "int32" or "integer" or "short" or "int16" => "integer",
            "long" or "int64" or "bigint" => "bigint",
            "double" or "float" or "single" or "real" => "double precision",
            "decimal" or "numeric" => "numeric",
            "bool" or "boolean" => "boolean",
            "datetime" or "date" or "dateonly" or "timestamp" => "timestamp",
            "byte[]" or "binary" or "bytea" => "bytea",
            _ => "text"
        };

    private static NpgsqlDbType MapToNpgsqlDbType(string postgresType) =>
        postgresType switch
        {
            "integer" => NpgsqlDbType.Integer,
            "bigint" => NpgsqlDbType.Bigint,
            "double precision" => NpgsqlDbType.Double,
            "numeric" => NpgsqlDbType.Numeric,
            "boolean" => NpgsqlDbType.Boolean,
            "timestamp" => NpgsqlDbType.Timestamp,
            "bytea" => NpgsqlDbType.Bytea,
            _ => NpgsqlDbType.Text
        };

    private static object ConvertAttributeValue(object value, NpgsqlDbType dbType) =>
        dbType switch
        {
            NpgsqlDbType.Integer => Convert.ToInt32(value, CultureInfo.InvariantCulture),
            NpgsqlDbType.Bigint => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            NpgsqlDbType.Double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            NpgsqlDbType.Numeric => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            NpgsqlDbType.Boolean => value is bool b ? b : Convert.ToBoolean(value, CultureInfo.InvariantCulture),
            NpgsqlDbType.Timestamp => value is DateTime dt
                ? DateTime.SpecifyKind(dt, DateTimeKind.Unspecified)
                : DateTime.SpecifyKind(Convert.ToDateTime(value, CultureInfo.InvariantCulture), DateTimeKind.Unspecified),
            NpgsqlDbType.Bytea => value is byte[] bytes ? bytes : Encoding.UTF8.GetBytes(value.ToString() ?? string.Empty),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };

    private static NtsGeometry PrepareGeometryForSrid(NtsGeometry geometry, int effectiveSrid)
    {
        if (effectiveSrid <= 0 || geometry.SRID == effectiveSrid)
        {
            return geometry;
        }

        NtsGeometry copy = geometry.Copy();
        copy.SRID = effectiveSrid;
        return copy;
    }

    private static int ResolveEffectiveSrid(LayerMetadata schema, UploadOptions options)
    {
        if (options.TargetSrid is > 0)
        {
            return options.TargetSrid.Value;
        }

        if (schema.Srid is > 0)
        {
            return schema.Srid.Value;
        }

        return 0;
    }

    private static List<string> SplitIdentifierParts(string input)
    {
        var parts = new List<string>(2);
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < input.Length && input[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == '.')
            {
                string segment = current.ToString().Trim();
                if (string.IsNullOrWhiteSpace(segment))
                {
                    throw new ArgumentException($"Invalid empty identifier segment in '{input}'.", nameof(input));
                }

                parts.Add(segment);
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        if (inQuotes)
        {
            throw new ArgumentException($"Unterminated quoted identifier in '{input}'.", nameof(input));
        }

        string finalSegment = current.ToString().Trim();
        if (string.IsNullOrWhiteSpace(finalSegment))
        {
            throw new ArgumentException($"Invalid empty identifier segment in '{input}'.", nameof(input));
        }

        parts.Add(finalSegment);
        return parts;
    }

    private static double CalculateRate(long count, TimeSpan elapsed) =>
        elapsed.TotalSeconds > 0 ? count / elapsed.TotalSeconds : count;

    private readonly record struct ColumnMapping(
        string SourceFieldName,
        string TargetColumnName,
        string PostgresType,
        NpgsqlDbType NpgsqlDbType,
        bool IsNullable);
}
