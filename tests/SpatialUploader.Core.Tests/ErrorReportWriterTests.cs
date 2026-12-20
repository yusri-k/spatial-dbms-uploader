using SpatialUploader.Core.Models;
using SpatialUploader.Core.Reporting;

namespace SpatialUploader.Core.Tests;

public sealed class ErrorReportWriterTests : IDisposable
{
    private readonly string _tempDir;

    public ErrorReportWriterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spatial_uploader_error_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task WriteAndDisposeAsync_EscapesCommasQuotesAndNewlines()
    {
        string csvPath = Path.Combine(_tempDir, "nested", "errors.csv");

        await using (var writer = new ErrorReportWriter(csvPath))
        {
            writer.Write(new UploadErrorRecord(
                SourceFid: 1,
                Stage: "Validation",
                Reason: "Geometry is invalid",
                Details: "Self-intersection at (10.5, 20.5)"));

            await writer.WriteAsync(new UploadErrorRecord(
                SourceFid: 2,
                Stage: "Reprojection",
                Reason: "Transform \"EPSG:9999\" failed",
                Details: "Line 1\nLine 2, with \"quotes\""));

            await writer.WriteAsync(new UploadErrorRecord(
                SourceFid: 3,
                Stage: "Validation",
                Reason: "Geometry is null",
                Details: null));

            Assert.Equal(3, writer.ErrorCount);
        }

        string content = await File.ReadAllTextAsync(csvPath);
        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);

        string expected =
            "SourceFid,Stage,Reason,Details\n" +
            "1,Validation,Geometry is invalid,\"Self-intersection at (10.5, 20.5)\"\n" +
            "2,Reprojection,\"Transform \"\"EPSG:9999\"\" failed\",\"Line 1\nLine 2, with \"\"quotes\"\"\"\n" +
            "3,Validation,Geometry is null,\n";

        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void Dispose_CalledMultipleTimes_IsIdempotent()
    {
        string csvPath = Path.Combine(_tempDir, "idempotent.csv");
        var writer = new ErrorReportWriter(csvPath);
        writer.Write(new UploadErrorRecord(10, "Validation", "Empty geometry"));

        writer.Dispose();
        writer.Dispose();

        string[] lines = File.ReadAllLines(csvPath);
        Assert.Equal(2, lines.Length);
        Assert.Equal("SourceFid,Stage,Reason,Details", lines[0]);
        Assert.Equal("10,Validation,Empty geometry,", lines[1]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
