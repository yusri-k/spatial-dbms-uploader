using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Writers;

namespace SpatialUploader.Core.Tests;

public sealed class BulkWriterSqlTests
{
    [Theory]
    [InlineData("roads", "public", "roads", "\"public\".\"roads\"")]
    [InlineData("gis.parcels", "gis", "parcels", "\"gis\".\"parcels\"")]
    [InlineData("\"My.Schema\".\"My\"\"Table\"", "My.Schema", "My\"Table", "\"My.Schema\".\"My\"\"Table\"")]
    public void Postgis_ParseAndFormatTableName_QuotesIdentifiersSafely(
        string rawInput,
        string expectedSchema,
        string expectedTable,
        string expectedQualified)
    {
        (string schema, string table) = PostgisBulkWriter.ParseQualifiedTableName(rawInput);

        Assert.Equal(expectedSchema, schema);
        Assert.Equal(expectedTable, table);
        Assert.Equal(expectedQualified, PostgisBulkWriter.FormatQualifiedTableName(schema, table));
    }

    [Fact]
    public void Postgis_QuoteIdentifier_EscapesInjectionPayload()
    {
        string malicious = "roads\"; DROP TABLE users; --";
        string quoted = PostgisBulkWriter.QuoteIdentifier(malicious);

        Assert.Equal("\"roads\"\"; DROP TABLE users; --\"", quoted);
        Assert.Throws<ArgumentException>(() => PostgisBulkWriter.QuoteIdentifier(" "));
        Assert.Throws<ArgumentException>(() => PostgisBulkWriter.QuoteIdentifier("bad\0name"));
        Assert.Throws<ArgumentException>(() => PostgisBulkWriter.ParseQualifiedTableName("a.b.c"));
    }

    [Fact]
    public void Postgis_BuildCreateTableCopyAndIndexSql_MapsTypesAndProtectsGeometryColumn()
    {
        FieldSchema[] fields =
        [
            new("id", "long", IsNullable: false),
            new("name", "string", MaxLength: 120),
            new("area", "double"),
            new("is_active", "bool"),
            new("created_at", "DateTime"),
            new("payload", "byte[]"),
            new("geom", "string") // Collides with spatial geom column -> should be deduplicated.
        ];

        string createSql = PostgisBulkWriter.BuildCreateTableSql("gis", "parcels", fields, 4326);
        Assert.Contains("CREATE TABLE \"gis\".\"parcels\"", createSql);
        Assert.Contains("\"id\" bigint NOT NULL,", createSql);
        Assert.Contains("\"name\" text,", createSql);
        Assert.Contains("\"area\" double precision,", createSql);
        Assert.Contains("\"is_active\" boolean,", createSql);
        Assert.Contains("\"created_at\" timestamp,", createSql);
        Assert.Contains("\"payload\" bytea,", createSql);
        Assert.Contains("\"geom_1\" text,", createSql);
        Assert.Contains("\"geom\" geometry(Geometry, 4326)", createSql);

        string copySql = PostgisBulkWriter.BuildCopyCommand("gis", "parcels", fields);
        Assert.Equal(
            "COPY \"gis\".\"parcels\" (\"id\", \"name\", \"area\", \"is_active\", \"created_at\", \"payload\", \"geom_1\", \"geom\") FROM STDIN (FORMAT BINARY)",
            copySql);

        string indexSql = PostgisBulkWriter.BuildCreateSpatialIndexSql("gis", "parcels");
        Assert.Equal(
            "CREATE INDEX CONCURRENTLY IF NOT EXISTS \"idx_parcels_geom_gist\" ON \"gis\".\"parcels\" USING GIST (\"geom\");",
            indexSql);

        string analyzeSql = PostgisBulkWriter.BuildAnalyzeSql("gis", "parcels");
        Assert.Equal("ANALYZE \"gis\".\"parcels\";", analyzeSql);

        // Long table names must clamp index names to PostgreSQL's 63-char limit.
        string longIndexName = PostgisBulkWriter.BuildSpatialIndexName(new string('a', 100));
        Assert.True(longIndexName.Length <= 63);
        Assert.EndsWith("_geom_gist", longIndexName, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("roads", "dbo", "roads", "[dbo].[roads]")]
    [InlineData("geo.parcels", "geo", "parcels", "[geo].[parcels]")]
    [InlineData("[My.Schema].[Weird]]Table]", "My.Schema", "Weird]Table", "[My.Schema].[Weird]]Table]")]
    public void SqlServer_ParseAndFormatTableName_QuotesIdentifiersSafely(
        string rawInput,
        string expectedSchema,
        string expectedTable,
        string expectedQualified)
    {
        (string schema, string table) = SqlServerBulkWriter.ParseQualifiedTableName(rawInput);

        Assert.Equal(expectedSchema, schema);
        Assert.Equal(expectedTable, table);
        Assert.Equal(expectedQualified, SqlServerBulkWriter.FormatQualifiedTableName(schema, table));
    }

    [Fact]
    public void SqlServer_QuoteIdentifier_EscapesInjectionPayload()
    {
        string malicious = "roads]; DROP TABLE users; --";
        string quoted = SqlServerBulkWriter.QuoteIdentifier(malicious);

        Assert.Equal("[roads]]; DROP TABLE users; --]", quoted);
        Assert.Throws<ArgumentException>(() => SqlServerBulkWriter.QuoteIdentifier(""));
        Assert.Throws<ArgumentException>(() => SqlServerBulkWriter.QuoteIdentifier("bad\0name"));
        Assert.Throws<ArgumentException>(() => SqlServerBulkWriter.ParseQualifiedTableName("a.b.c"));
    }

    [Fact]
    public void SqlServer_BuildDdlWkbConversionAndSpatialIndexSql_GeneratesValidStatements()
    {
        FieldSchema[] fields =
        [
            new("code", "string", MaxLength: 64, IsNullable: false),
            new("notes", "string"),
            new("count", "int"),
            new("big_id", "long"),
            new("score", "double"),
            new("enabled", "bool"),
            new("updated_at", "DateTime")
        ];

        string createSql = SqlServerBulkWriter.BuildCreateTableSql("geo", "sites", fields);
        Assert.Contains("CREATE TABLE [geo].[sites]", createSql);
        Assert.Contains("[__spatial_id] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY CLUSTERED,", createSql);
        Assert.Contains("[code] NVARCHAR(64) NOT NULL,", createSql);
        Assert.Contains("[notes] NVARCHAR(MAX) NULL,", createSql);
        Assert.Contains("[count] INT NULL,", createSql);
        Assert.Contains("[big_id] BIGINT NULL,", createSql);
        Assert.Contains("[score] FLOAT NULL,", createSql);
        Assert.Contains("[enabled] BIT NULL,", createSql);
        Assert.Contains("[updated_at] DATETIME2 NULL,", createSql);
        Assert.Contains("[geom] GEOMETRY NULL,", createSql);
        Assert.Contains("[wkb_temp] VARBINARY(MAX) NULL", createSql);

        string convertSql = SqlServerBulkWriter.BuildWkbConversionSql("geo", "sites");
        Assert.Equal(
            "UPDATE [geo].[sites] SET [geom] = geometry::STGeomFromWKB([wkb_temp], @srid) WHERE [wkb_temp] IS NOT NULL AND [geom] IS NULL;",
            convertSql);

        string dropTempSql = SqlServerBulkWriter.BuildDropTempWkbColumnSql("geo", "sites");
        Assert.Equal("ALTER TABLE [geo].[sites] DROP COLUMN [wkb_temp];", dropTempSql);

        string bboxSql = SqlServerBulkWriter.BuildBoundingBoxQuerySql("geo", "sites");
        Assert.Contains("geometry::EnvelopeAggregate([geom])", bboxSql);

        string spatialIndexSql = SqlServerBulkWriter.BuildCreateSpatialIndexSql("geo", "sites", 100.5, -10.25, 120.75, 5.5);
        Assert.Equal(
            "CREATE SPATIAL INDEX [sidx_sites_geom] ON [geo].[sites] ([geom]) WITH (BOUNDING_BOX = (100.5, -10.25, 120.75, 5.5));",
            spatialIndexSql);

        // Degenerate single-point bounding box must be expanded so xmin < xmax and ymin < ymax.
        string degenerateIndexSql = SqlServerBulkWriter.BuildCreateSpatialIndexSql("geo", "sites", 10.0, 20.0, 10.0, 20.0);
        Assert.Contains("WITH (BOUNDING_BOX = (9.9999, 19.9999, 10.0001, 20.0001));", degenerateIndexSql);
    }

    [Fact]
    public void StreamingSpatialDataReader_StreamsAsyncFeaturesAsOgcWkbAndAttributes()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        Point point = factory.CreatePoint(new Coordinate(106.8456, -6.2088));

        var features = ToAsyncEnumerable(
        [
            new SpatialFeature(1, point, new Dictionary<string, object?> { ["name"] = "Jakarta", ["pop"] = 10560000L }),
            new SpatialFeature(2, null, new Dictionary<string, object?> { ["name"] = null, ["pop"] = 0L })
        ]);

        var columns = new SqlServerBulkWriter.SqlColumnMapping[]
        {
            new("name", "name", "NVARCHAR(MAX)", typeof(string), true),
            new("pop", "pop", "BIGINT", typeof(long), false)
        };

        using var reader = new StreamingSpatialDataReader(
            features,
            columns,
            "wkb_temp",
            bufferCapacity: 256,
            progress: null,
            CancellationToken.None);

        Assert.Equal(3, reader.FieldCount);
        Assert.Equal("name", reader.GetName(0));
        Assert.Equal("pop", reader.GetName(1));
        Assert.Equal("wkb_temp", reader.GetName(2));
        Assert.Equal(2, reader.GetOrdinal("wkb_temp"));

        Assert.True(reader.Read());
        Assert.Equal("Jakarta", reader.GetString(0));
        Assert.Equal(10560000L, reader.GetInt64(1));
        Assert.False(reader.IsDBNull(2));

        byte[] wkb = Assert.IsType<byte[]>(reader.GetValue(2));
        Geometry parsed = new WKBReader().Read(wkb);
        Point parsedPoint = Assert.IsType<Point>(parsed);
        Assert.Equal(106.8456, parsedPoint.X, 4);
        Assert.Equal(-6.2088, parsedPoint.Y, 4);

        Assert.True(reader.Read());
        Assert.True(reader.IsDBNull(0));
        Assert.Equal(0L, reader.GetInt64(1));
        Assert.True(reader.IsDBNull(2));

        Assert.False(reader.Read());
        Assert.Equal(2, reader.RowsRead);
    }

    [Fact]
    public void Postgis_NonSpatialTable_OmitsGeometryColumnAndSpatialIndex()
    {
        var metadata = new LayerMetadata(
            Name: "lookup_codes",
            GeometryType: "None",
            Srid: null,
            FeatureCount: 5,
            Fields:
            [
                new FieldSchema("code", "string", IsNullable: false),
                new FieldSchema("label", "string"),
                new FieldSchema("rank", "int")
            ]);

        Assert.False(metadata.HasGeometry);

        string createSql = PostgisBulkWriter.BuildCreateTableSql(
            "public",
            "lookup_codes",
            metadata.Fields,
            srid: 0,
            includeGeometry: metadata.HasGeometry);

        Assert.Contains("CREATE TABLE \"public\".\"lookup_codes\"", createSql);
        Assert.Contains("\"code\" text NOT NULL,", createSql);
        Assert.Contains("\"label\" text,", createSql);
        Assert.Contains("\"rank\" integer", createSql);
        Assert.DoesNotContain("geometry(", createSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"geom\"", createSql, StringComparison.OrdinalIgnoreCase);

        string copySql = PostgisBulkWriter.BuildCopyCommand(
            "public",
            "lookup_codes",
            metadata.Fields,
            includeGeometry: metadata.HasGeometry);

        Assert.Equal(
            "COPY \"public\".\"lookup_codes\" (\"code\", \"label\", \"rank\") FROM STDIN (FORMAT BINARY)",
            copySql);

        Assert.Null(PostgisBulkWriter.BuildCreateSpatialIndexSql("public", "lookup_codes", includeGeometry: false));
        Assert.Equal("ANALYZE \"public\".\"lookup_codes\";", PostgisBulkWriter.BuildAnalyzeSql("public", "lookup_codes"));
    }

    [Fact]
    public void SqlServer_NonSpatialTable_OmitsGeometryTempWkbAndSpatialIndex()
    {
        var metadata = new LayerMetadata(
            Name: "lookup_codes",
            GeometryType: "wkbNone",
            Srid: null,
            FeatureCount: 5,
            Fields:
            [
                new FieldSchema("code", "string", MaxLength: 32, IsNullable: false),
                new FieldSchema("amount", "double")
            ]);

        Assert.False(metadata.HasGeometry);

        string createSql = SqlServerBulkWriter.BuildCreateTableSql(
            "dbo",
            "lookup_codes",
            metadata.Fields,
            includeGeometry: metadata.HasGeometry);

        Assert.Contains("CREATE TABLE [dbo].[lookup_codes]", createSql);
        Assert.Contains("[code] NVARCHAR(32) NOT NULL,", createSql);
        Assert.Contains("[amount] FLOAT NULL", createSql);
        Assert.DoesNotContain("[geom]", createSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[wkb_temp]", createSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GEOMETRY", createSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[__spatial_id]", createSql, StringComparison.OrdinalIgnoreCase);

        Assert.Null(SqlServerBulkWriter.BuildCreateSpatialIndexSql(
            "dbo",
            "lookup_codes",
            0,
            0,
            10,
            10,
            includeGeometry: false));
    }

    [Fact]
    public void StreamingSpatialDataReader_WithoutWkbColumn_StreamsAttributesOnly()
    {
        var features = ToAsyncEnumerable(
        [
            new SpatialFeature(1, null, new Dictionary<string, object?> { ["code"] = "ID-01", ["rank"] = 10 }),
            new SpatialFeature(2, null, new Dictionary<string, object?> { ["code"] = "ID-02", ["rank"] = null })
        ]);

        var columns = new SqlServerBulkWriter.SqlColumnMapping[]
        {
            new("code", "code", "NVARCHAR(32)", typeof(string), false),
            new("rank", "rank", "INT", typeof(int), true)
        };

        using var reader = new StreamingSpatialDataReader(
            features,
            columns,
            wkbColumnName: null,
            bufferCapacity: 256,
            progress: null,
            CancellationToken.None);

        Assert.Equal(2, reader.FieldCount);
        Assert.Equal("code", reader.GetName(0));
        Assert.Equal("rank", reader.GetName(1));
        Assert.Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("wkb_temp"));

        Assert.True(reader.Read());
        Assert.Equal("ID-01", reader.GetString(0));
        Assert.Equal(10, reader.GetInt32(1));

        Assert.True(reader.Read());
        Assert.Equal("ID-02", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));

        Assert.False(reader.Read());
        Assert.Equal(2, reader.RowsRead);
    }

    private static async IAsyncEnumerable<SpatialFeature> ToAsyncEnumerable(IEnumerable<SpatialFeature> items)
    {
        await Task.Yield();
        foreach (SpatialFeature item in items)
        {
            yield return item;
        }
    }
}
