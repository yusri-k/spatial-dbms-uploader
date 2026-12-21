using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;

namespace SpatialUploader.Core.Writers;

/// <summary>
/// Cross-platform Microsoft SQL Server bulk writer that streams raw OGC WKB bytes via
/// <see cref="SqlBulkCopy"/> and converts them server-side via <c>geometry::STGeomFromWKB</c>
/// without any native client dependency on <c>SqlServerSpatial160.dll</c>.
/// </summary>
public sealed class SqlServerBulkWriter : ISpatialBulkWriter
{
    private const string DefaultSchema = "dbo";
    private const string PrimaryKeyColumnName = "__spatial_id";
    private const string GeometryColumnName = "geom";
    private const string TempWkbColumnName = "wkb_temp";
    private const double DegenerateBoxPadding = 0.0001;

    /// <inheritdoc />
    public async Task TestConnectionAsync(string connectionString, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string must not be null or empty.", nameof(connectionString));
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT 1;", connection);
        await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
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
        string qualifiedTable = FormatQualifiedTableName(dbSchema, dbTable);
        bool includeGeometry = schema.HasGeometry;
        int effectiveSrid = includeGeometry ? ResolveEffectiveSrid(schema, options) : 0;
        IReadOnlyList<SqlColumnMapping> columns = BuildColumnMappings(schema.Fields, includeGeometry);

        if (!includeGeometry && columns.Count == 0)
        {
            throw new InvalidOperationException("Cannot write a non-spatial table with zero attribute columns.");
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        bool dropTempColumnAfterLoad = await PrepareTargetTableAsync(
            connection,
            dbSchema,
            dbTable,
            mode,
            columns,
            includeGeometry,
            ct).ConfigureAwait(false);

        var stopwatch = Stopwatch.StartNew();
        long writtenCount;

        using (var dataReader = new StreamingSpatialDataReader(
            features,
            columns,
            includeGeometry ? TempWkbColumnName : null,
            options.BatchSize,
            progress,
            ct))
        {
            using var bulkCopy = new SqlBulkCopy(connection)
            {
                DestinationTableName = qualifiedTable,
                EnableStreaming = true,
                BatchSize = options.BatchSize > 0 ? options.BatchSize : 5000,
                BulkCopyTimeout = 0
            };

            foreach (SqlColumnMapping column in columns)
            {
                bulkCopy.ColumnMappings.Add(column.TargetColumnName, column.TargetColumnName);
            }

            if (includeGeometry)
            {
                bulkCopy.ColumnMappings.Add(TempWkbColumnName, TempWkbColumnName);
            }

            await bulkCopy.WriteToServerAsync(dataReader, ct).ConfigureAwait(false);
            writtenCount = dataReader.RowsRead;
        }

        if (includeGeometry)
        {
            progress?.Report(new UploadProgress(
                ProcessedCount: writtenCount,
                SucceededCount: writtenCount,
                FailedCount: 0,
                FeaturesPerSecond: CalculateRate(writtenCount, stopwatch.Elapsed),
                StatusMessage: "Converting WKB payloads to SQL Server geometry on server..."));

            string convertSql = BuildWkbConversionSql(dbSchema, dbTable);
            await using (var convertCmd = new SqlCommand(convertSql, connection) { CommandTimeout = 0 })
            {
                convertCmd.Parameters.Add("@srid", SqlDbType.Int).Value = effectiveSrid;
                await convertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (dropTempColumnAfterLoad)
            {
                string dropColSql = BuildDropTempWkbColumnSql(dbSchema, dbTable);
                await using var dropColCmd = new SqlCommand(dropColSql, connection) { CommandTimeout = 0 };
                await dropColCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (!options.SkipSpatialIndex)
            {
                await CreateSpatialIndexIfNonEmptyAsync(connection, dbSchema, dbTable, writtenCount, stopwatch, progress, ct)
                    .ConfigureAwait(false);
            }
        }

        return writtenCount;
    }

    internal static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("SQL Server identifier must not be null or empty.", nameof(identifier));
        }

        if (identifier.Contains('\0'))
        {
            throw new ArgumentException("SQL Server identifier cannot contain null characters.", nameof(identifier));
        }

        return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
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
                $"Invalid SQL Server table name '{tableName}'. Expected 'table' or 'schema.table'.",
                nameof(tableName))
        };
    }

    internal static string FormatQualifiedTableName(string schema, string table) =>
        $"{QuoteIdentifier(schema)}.{QuoteIdentifier(table)}";

    internal static string MapToSqlServerType(FieldSchema field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return MapToSqlServerTypeName(field.DataType, field.MaxLength);
    }

    internal static string BuildDropTableSql(string schema, string table) =>
        $"DROP TABLE IF EXISTS {FormatQualifiedTableName(schema, table)};";

    internal static string BuildCreateTableSql(
        string schema,
        string table,
        IReadOnlyList<FieldSchema> fields,
        bool includeGeometry = true)
    {
        IReadOnlyList<SqlColumnMapping> columns = BuildColumnMappings(fields, includeGeometry);
        return BuildCreateTableSql(schema, table, columns, includeGeometry);
    }

    internal static string BuildAddTempWkbColumnSql(string schema, string table) =>
        $"ALTER TABLE {FormatQualifiedTableName(schema, table)} ADD {QuoteIdentifier(TempWkbColumnName)} VARBINARY(MAX) NULL;";

    internal static string BuildWkbConversionSql(string schema, string table) =>
        $"UPDATE {FormatQualifiedTableName(schema, table)} " +
        $"SET {QuoteIdentifier(GeometryColumnName)} = geometry::STGeomFromWKB({QuoteIdentifier(TempWkbColumnName)}, @srid) " +
        $"WHERE {QuoteIdentifier(TempWkbColumnName)} IS NOT NULL AND {QuoteIdentifier(GeometryColumnName)} IS NULL;";

    internal static string BuildDropTempWkbColumnSql(string schema, string table) =>
        $"ALTER TABLE {FormatQualifiedTableName(schema, table)} DROP COLUMN {QuoteIdentifier(TempWkbColumnName)};";

    internal static string BuildBoundingBoxQuerySql(string schema, string table)
    {
        string qualifiedTable = FormatQualifiedTableName(schema, table);
        string geomCol = QuoteIdentifier(GeometryColumnName);
        return $"""
            SELECT
                env.STPointN(1).STX AS xmin,
                env.STPointN(1).STY AS ymin,
                env.STPointN(3).STX AS xmax,
                env.STPointN(3).STY AS ymax
            FROM (
                SELECT geometry::EnvelopeAggregate({geomCol}).STEnvelope() AS env
                FROM {qualifiedTable}
                WHERE {geomCol} IS NOT NULL
            ) AS bounds
            WHERE env IS NOT NULL AND env.STIsEmpty() = 0;
            """;
    }

    internal static string BuildSpatialIndexName(string table)
    {
        var sb = new StringBuilder("sidx_");
        foreach (char c in table)
        {
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        }

        const string suffix = "_geom";
        const int maxSqlServerIdentifierLength = 128;
        int maxBaseLength = maxSqlServerIdentifierLength - suffix.Length;
        if (sb.Length > maxBaseLength)
        {
            sb.Length = maxBaseLength;
        }

        sb.Append(suffix);
        return sb.ToString();
    }

    internal static string BuildCreateSpatialIndexSql(
        string schema,
        string table,
        double xmin,
        double ymin,
        double xmax,
        double ymax)
    {
        if (xmax <= xmin)
        {
            xmin -= DegenerateBoxPadding;
            xmax += DegenerateBoxPadding;
        }

        if (ymax <= ymin)
        {
            ymin -= DegenerateBoxPadding;
            ymax += DegenerateBoxPadding;
        }

        string indexName = QuoteIdentifier(BuildSpatialIndexName(table));
        string qualifiedTable = FormatQualifiedTableName(schema, table);
        string bbox = string.Create(
            CultureInfo.InvariantCulture,
            $"({xmin:R}, {ymin:R}, {xmax:R}, {ymax:R})");

        return $"CREATE SPATIAL INDEX {indexName} ON {qualifiedTable} ({QuoteIdentifier(GeometryColumnName)}) WITH (BOUNDING_BOX = {bbox});";
    }

    internal static string? BuildCreateSpatialIndexSql(
        string schema,
        string table,
        double xmin,
        double ymin,
        double xmax,
        double ymax,
        bool includeGeometry) =>
        includeGeometry ? BuildCreateSpatialIndexSql(schema, table, xmin, ymin, xmax, ymax) : null;

    private static async Task<bool> PrepareTargetTableAsync(
        SqlConnection connection,
        string dbSchema,
        string dbTable,
        TableWriteMode mode,
        IReadOnlyList<SqlColumnMapping> columns,
        bool includeGeometry,
        CancellationToken ct)
    {
        switch (mode)
        {
            case TableWriteMode.Create:
            {
                string createSql = BuildCreateTableSql(dbSchema, dbTable, columns, includeGeometry);
                await using var cmd = new SqlCommand(createSql, connection);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return includeGeometry;
            }
            case TableWriteMode.Replace:
            {
                string dropSql = BuildDropTableSql(dbSchema, dbTable);
                await using (var dropCmd = new SqlCommand(dropSql, connection))
                {
                    await dropCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                string createSql = BuildCreateTableSql(dbSchema, dbTable, columns, includeGeometry);
                await using (var createCmd = new SqlCommand(createSql, connection))
                {
                    await createCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                return includeGeometry;
            }
            case TableWriteMode.Append:
            {
                string qualifiedTable = FormatQualifiedTableName(dbSchema, dbTable);
                const string existsSql = "SELECT CASE WHEN OBJECT_ID(@qualifiedTable, 'U') IS NOT NULL THEN 1 ELSE 0 END;";
                await using (var checkCmd = new SqlCommand(existsSql, connection))
                {
                    checkCmd.Parameters.Add("@qualifiedTable", SqlDbType.NVarChar, 512).Value = qualifiedTable;
                    int exists = Convert.ToInt32(await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                    if (exists == 0)
                    {
                        throw new InvalidOperationException(
                            $"Target table {qualifiedTable} does not exist for Append mode.");
                    }
                }

                if (!includeGeometry)
                {
                    return false;
                }

                const string hasTempColSql = "SELECT CASE WHEN COL_LENGTH(@qualifiedTable, @tempCol) IS NOT NULL THEN 1 ELSE 0 END;";
                bool hasTempCol;
                await using (var colCmd = new SqlCommand(hasTempColSql, connection))
                {
                    colCmd.Parameters.Add("@qualifiedTable", SqlDbType.NVarChar, 512).Value = qualifiedTable;
                    colCmd.Parameters.Add("@tempCol", SqlDbType.NVarChar, 128).Value = TempWkbColumnName;
                    hasTempCol = Convert.ToInt32(await colCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
                }

                if (!hasTempCol)
                {
                    string addColSql = BuildAddTempWkbColumnSql(dbSchema, dbTable);
                    await using var addCmd = new SqlCommand(addColSql, connection);
                    await addCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return true;
                }

                return false;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported table write mode.");
        }
    }

    private static async Task CreateSpatialIndexIfNonEmptyAsync(
        SqlConnection connection,
        string dbSchema,
        string dbTable,
        long writtenCount,
        Stopwatch stopwatch,
        IProgress<UploadProgress>? progress,
        CancellationToken ct)
    {
        string qualifiedTable = FormatQualifiedTableName(dbSchema, dbTable);
        string rawIndexName = BuildSpatialIndexName(dbTable);

        const string indexExistsSql = """
            SELECT CASE WHEN EXISTS (
                SELECT 1
                FROM sys.indexes
                WHERE name = @indexName
                  AND object_id = OBJECT_ID(@qualifiedTable)
            ) THEN 1 ELSE 0 END;
            """;

        await using (var existsCmd = new SqlCommand(indexExistsSql, connection))
        {
            existsCmd.Parameters.Add("@indexName", SqlDbType.NVarChar, 128).Value = rawIndexName;
            existsCmd.Parameters.Add("@qualifiedTable", SqlDbType.NVarChar, 512).Value = qualifiedTable;
            int exists = Convert.ToInt32(await existsCmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (exists != 0)
            {
                return;
            }
        }

        string bboxSql = BuildBoundingBoxQuerySql(dbSchema, dbTable);
        double? xmin = null, ymin = null, xmax = null, ymax = null;

        await using (var bboxCmd = new SqlCommand(bboxSql, connection) { CommandTimeout = 0 })
        await using (var reader = await bboxCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false) &&
                !reader.IsDBNull(0) &&
                !reader.IsDBNull(1) &&
                !reader.IsDBNull(2) &&
                !reader.IsDBNull(3))
            {
                xmin = reader.GetDouble(0);
                ymin = reader.GetDouble(1);
                xmax = reader.GetDouble(2);
                ymax = reader.GetDouble(3);
            }
        }

        if (xmin.HasValue && ymin.HasValue && xmax.HasValue && ymax.HasValue)
        {
            progress?.Report(new UploadProgress(
                ProcessedCount: writtenCount,
                SucceededCount: writtenCount,
                FailedCount: 0,
                FeaturesPerSecond: CalculateRate(writtenCount, stopwatch.Elapsed),
                StatusMessage: "Creating SQL Server SPATIAL INDEX..."));

            string createIndexSql = BuildCreateSpatialIndexSql(
                dbSchema,
                dbTable,
                xmin.Value,
                ymin.Value,
                xmax.Value,
                ymax.Value);

            await using var indexCmd = new SqlCommand(createIndexSql, connection) { CommandTimeout = 0 };
            await indexCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static string BuildCreateTableSql(
        string schema,
        string table,
        IReadOnlyList<SqlColumnMapping> columns,
        bool includeGeometry)
    {
        if (!includeGeometry && columns.Count == 0)
        {
            throw new InvalidOperationException("Cannot build CREATE TABLE DDL for a non-spatial table with zero columns.");
        }

        var columnDefinitions = new List<string>(columns.Count + (includeGeometry ? 3 : 0));

        if (includeGeometry)
        {
            columnDefinitions.Add($"    {QuoteIdentifier(PrimaryKeyColumnName)} BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY CLUSTERED");
        }

        foreach (SqlColumnMapping column in columns)
        {
            string nullability = column.IsNullable ? " NULL" : " NOT NULL";
            columnDefinitions.Add($"    {QuoteIdentifier(column.TargetColumnName)} {column.SqlServerType}{nullability}");
        }

        if (includeGeometry)
        {
            columnDefinitions.Add($"    {QuoteIdentifier(GeometryColumnName)} GEOMETRY NULL");
            columnDefinitions.Add($"    {QuoteIdentifier(TempWkbColumnName)} VARBINARY(MAX) NULL");
        }

        var sb = new StringBuilder();
        sb.Append("CREATE TABLE ");
        sb.Append(FormatQualifiedTableName(schema, table));
        sb.AppendLine(" (");
        sb.AppendLine(string.Join($",{Environment.NewLine}", columnDefinitions));
        sb.Append(");");

        return sb.ToString();
    }

    private static IReadOnlyList<SqlColumnMapping> BuildColumnMappings(
        IReadOnlyList<FieldSchema> fields,
        bool includeGeometry = true)
    {
        var mappings = new List<SqlColumnMapping>(fields.Count);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (includeGeometry)
        {
            usedNames.Add(PrimaryKeyColumnName);
            usedNames.Add(GeometryColumnName);
            usedNames.Add(TempWkbColumnName);
        }

        foreach (FieldSchema field in fields)
        {
            string baseName = field.Name.Trim();
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = $"col_{mappings.Count + 1}";
            }

            string targetName = EnsureUniqueColumnName(baseName, usedNames);
            string sqlType = MapToSqlServerTypeName(field.DataType, field.MaxLength);
            Type clrType = MapToClrType(field.DataType);

            mappings.Add(new SqlColumnMapping(field.Name, targetName, sqlType, clrType, field.IsNullable));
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

    private static string MapToSqlServerTypeName(string dataType, int? maxLength) =>
        dataType.Trim().ToLowerInvariant() switch
        {
            "int" or "int32" or "integer" or "short" or "int16" => "INT",
            "long" or "int64" or "bigint" => "BIGINT",
            "double" or "float" or "single" or "real" => "FLOAT",
            "decimal" or "numeric" => "DECIMAL(18, 6)",
            "bool" or "boolean" => "BIT",
            "datetime" or "date" or "dateonly" or "timestamp" => "DATETIME2",
            "byte[]" or "binary" or "bytea" => "VARBINARY(MAX)",
            _ => maxLength is > 0 and <= 4000 ? $"NVARCHAR({maxLength.Value})" : "NVARCHAR(MAX)"
        };

    private static Type MapToClrType(string dataType) =>
        dataType.Trim().ToLowerInvariant() switch
        {
            "int" or "int32" or "integer" or "short" or "int16" => typeof(int),
            "long" or "int64" or "bigint" => typeof(long),
            "double" or "float" or "single" or "real" => typeof(double),
            "decimal" or "numeric" => typeof(decimal),
            "bool" or "boolean" => typeof(bool),
            "datetime" or "date" or "dateonly" or "timestamp" => typeof(DateTime),
            "byte[]" or "binary" or "bytea" => typeof(byte[]),
            _ => typeof(string)
        };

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
        bool inBrackets = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (inBrackets)
            {
                if (c == ']')
                {
                    if (i + 1 < input.Length && input[i + 1] == ']')
                    {
                        current.Append(']');
                        i++;
                    }
                    else
                    {
                        inBrackets = false;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '[')
            {
                inBrackets = true;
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

        if (inBrackets)
        {
            throw new ArgumentException($"Unterminated bracketed identifier in '{input}'.", nameof(input));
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

    internal readonly record struct SqlColumnMapping(
        string SourceFieldName,
        string TargetColumnName,
        string SqlServerType,
        Type ClrType,
        bool IsNullable);
}
