using System.Globalization;
using System.Text;
using SpatialUploader.Core.Models;

namespace SpatialUploader.Core.Reporting;

/// <summary>
/// Writes structured <see cref="UploadErrorRecord"/> rows to an RFC 4180-compliant CSV report file.
/// </summary>
public sealed class ErrorReportWriter : IAsyncDisposable, IDisposable
{
    private const string CsvHeader = "SourceFid,Stage,Reason,Details";

    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private int _disposed;
    private long _errorCount;

    /// <summary>
    /// Initializes a new <see cref="ErrorReportWriter"/> writing UTF-8 CSV output to <paramref name="filePath"/>.
    /// </summary>
    /// <param name="filePath">Destination CSV file path.</param>
    public ErrorReportWriter(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Error report path must not be null or empty.", nameof(filePath));
        }

        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        FilePath = filePath;
        _writer = new StreamWriter(
            filePath,
            append: false,
            encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        _writer.WriteLine(CsvHeader);
    }

    /// <summary>
    /// Gets the destination CSV file path.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Gets the total number of error records written so far.
    /// </summary>
    public long ErrorCount => Interlocked.Read(ref _errorCount);

    /// <summary>
    /// Writes a single error record synchronously as a CSV row.
    /// </summary>
    /// <param name="record">The error record to append.</param>
    public void Write(UploadErrorRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        _syncLock.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _writer.WriteLine(FormatRecord(record));
            Interlocked.Increment(ref _errorCount);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>
    /// Writes a single error record asynchronously as a CSV row.
    /// </summary>
    /// <param name="record">The error record to append.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task WriteAsync(UploadErrorRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _writer.WriteLineAsync(FormatRecord(record).AsMemory(), ct).ConfigureAwait(false);
            Interlocked.Increment(ref _errorCount);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>
    /// Flushes buffered CSV data to the underlying stream synchronously.
    /// </summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        _syncLock.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _writer.Flush();
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>
    /// Flushes buffered CSV data to the underlying stream asynchronously.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _syncLock.Wait();
        try
        {
            _writer.Flush();
            _writer.Dispose();
        }
        finally
        {
            _syncLock.Release();
            _syncLock.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _writer.FlushAsync().ConfigureAwait(false);
            await _writer.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
            _syncLock.Dispose();
        }
    }

    internal static string FormatRecord(UploadErrorRecord record)
    {
        string fid = record.SourceFid.ToString(CultureInfo.InvariantCulture);
        string stage = EscapeCsvField(record.Stage);
        string reason = EscapeCsvField(record.Reason);
        string details = EscapeCsvField(record.Details);
        return $"{fid},{stage},{reason},{details}";
    }

    internal static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        bool needsQuoting = value.Contains(',')
            || value.Contains('"')
            || value.Contains('\r')
            || value.Contains('\n');

        if (!needsQuoting)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
