using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using NetTopologySuite.IO;
using SpatialUploader.Core.Models;

namespace SpatialUploader.Core.Writers;

/// <summary>
/// Bounded-memory <see cref="IDataReader"/> adapter that streams <see cref="SpatialFeature"/> instances
/// from an <see cref="IAsyncEnumerable{T}"/> directly into <see cref="Microsoft.Data.SqlClient.SqlBulkCopy"/>
/// with raw OGC WKB bytes for cross-platform SQL Server spatial ingestion.
/// </summary>
internal sealed class StreamingSpatialDataReader : IDataReader
{
    private const int ProgressRowInterval = 1000;
    private static readonly TimeSpan ProgressTimeInterval = TimeSpan.FromMilliseconds(250);

    private readonly IReadOnlyList<SqlServerBulkWriter.SqlColumnMapping> _columns;
    private readonly string? _wkbColumnName;
    private readonly bool _hasWkbColumn;
    private readonly Channel<SpatialFeature> _channel;
    private readonly CancellationTokenSource _producerCts;
    private readonly Task _producerTask;
    private readonly WKBWriter? _wkbWriter;
    private readonly IProgress<UploadProgress>? _progress;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    private SpatialFeature? _current;
    private byte[]? _currentWkb;
    private TimeSpan _lastReportTime = TimeSpan.Zero;
    private long _rowsRead;
    private bool _isClosed;

    public StreamingSpatialDataReader(
        IAsyncEnumerable<SpatialFeature> features,
        IReadOnlyList<SqlServerBulkWriter.SqlColumnMapping> columns,
        string? wkbColumnName,
        int bufferCapacity,
        IProgress<UploadProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(columns);

        _columns = columns;
        _wkbColumnName = wkbColumnName;
        _hasWkbColumn = !string.IsNullOrEmpty(wkbColumnName);
        _progress = progress;
        _wkbWriter = _hasWkbColumn ? new WKBWriter(ByteOrder.LittleEndian, handleSRID: false) : null;

        int boundedCapacity = Math.Clamp(bufferCapacity > 0 ? bufferCapacity : 5000, 256, 10_000);
        _channel = Channel.CreateBounded<SpatialFeature>(new BoundedChannelOptions(boundedCapacity)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        _producerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _producerTask = Task.Run(() => ProduceAsync(features, _producerCts.Token), CancellationToken.None);
    }

    public long RowsRead => Interlocked.Read(ref _rowsRead);

    public int FieldCount => _columns.Count + (_hasWkbColumn ? 1 : 0);

    public int Depth => 0;

    public bool IsClosed => _isClosed;

    public int RecordsAffected => -1;

    public object this[int i] => GetValue(i);

    public object this[string name] => GetValue(GetOrdinal(name));

    public bool Read()
    {
        if (_isClosed)
        {
            return false;
        }

        SpatialFeature? feature;
        while (!_channel.Reader.TryRead(out feature))
        {
            bool canRead = _channel.Reader.WaitToReadAsync(_producerCts.Token).AsTask().GetAwaiter().GetResult();
            if (!canRead)
            {
                // Propagate any exception raised by the async producer.
                _channel.Reader.Completion.GetAwaiter().GetResult();
                _current = null;
                _currentWkb = null;
                return false;
            }
        }

        _current = feature;
        _currentWkb = _hasWkbColumn && feature.Geometry is not null
            ? _wkbWriter!.Write(feature.Geometry)
            : null;

        long count = Interlocked.Increment(ref _rowsRead);
        if (_progress is not null &&
            (count % ProgressRowInterval == 0 || _stopwatch.Elapsed - _lastReportTime >= ProgressTimeInterval))
        {
            _lastReportTime = _stopwatch.Elapsed;
            double fps = _stopwatch.Elapsed.TotalSeconds > 0 ? count / _stopwatch.Elapsed.TotalSeconds : count;
            _progress.Report(new UploadProgress(
                ProcessedCount: count,
                SucceededCount: count,
                FailedCount: 0,
                FeaturesPerSecond: fps,
                StatusMessage: $"Bulk-copying {count:N0} rows into SQL Server..."));
        }

        return true;
    }

    public string GetName(int i)
    {
        ValidateOrdinal(i);
        return _hasWkbColumn && i == _columns.Count ? _wkbColumnName! : _columns[i].TargetColumnName;
    }

    public int GetOrdinal(string name)
    {
        if (_hasWkbColumn && string.Equals(name, _wkbColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return _columns.Count;
        }

        for (int i = 0; i < _columns.Count; i++)
        {
            if (string.Equals(_columns[i].TargetColumnName, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new IndexOutOfRangeException($"Column '{name}' was not found in StreamingSpatialDataReader.");
    }

    public Type GetFieldType(int i)
    {
        ValidateOrdinal(i);
        return _hasWkbColumn && i == _columns.Count ? typeof(byte[]) : _columns[i].ClrType;
    }

    public string GetDataTypeName(int i) => GetFieldType(i).Name;

    public object GetValue(int i)
    {
        ValidateOrdinal(i);
        if (_current is null)
        {
            throw new InvalidOperationException("No current row is available. Call Read() first.");
        }

        if (_hasWkbColumn && i == _columns.Count)
        {
            return _currentWkb is null ? DBNull.Value : _currentWkb;
        }

        SqlServerBulkWriter.SqlColumnMapping column = _columns[i];
        if (!_current.Attributes.TryGetValue(column.SourceFieldName, out object? rawValue) ||
            rawValue is null ||
            rawValue is DBNull)
        {
            return DBNull.Value;
        }

        return ConvertValue(rawValue, column.ClrType);
    }

    public bool IsDBNull(int i) => GetValue(i) is DBNull;

    public int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    public bool GetBoolean(int i) => Convert.ToBoolean(GetValue(i), CultureInfo.InvariantCulture);
    public byte GetByte(int i) => Convert.ToByte(GetValue(i), CultureInfo.InvariantCulture);
    public char GetChar(int i) => Convert.ToChar(GetValue(i), CultureInfo.InvariantCulture);
    public DateTime GetDateTime(int i) => Convert.ToDateTime(GetValue(i), CultureInfo.InvariantCulture);
    public decimal GetDecimal(int i) => Convert.ToDecimal(GetValue(i), CultureInfo.InvariantCulture);
    public double GetDouble(int i) => Convert.ToDouble(GetValue(i), CultureInfo.InvariantCulture);
    public float GetFloat(int i) => Convert.ToSingle(GetValue(i), CultureInfo.InvariantCulture);
    public Guid GetGuid(int i) => (Guid)GetValue(i);
    public short GetInt16(int i) => Convert.ToInt16(GetValue(i), CultureInfo.InvariantCulture);
    public int GetInt32(int i) => Convert.ToInt32(GetValue(i), CultureInfo.InvariantCulture);
    public long GetInt64(int i) => Convert.ToInt64(GetValue(i), CultureInfo.InvariantCulture);
    public string GetString(int i) => Convert.ToString(GetValue(i), CultureInfo.InvariantCulture) ?? string.Empty;

    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length)
    {
        byte[] data = (byte[])GetValue(i);
        if (buffer is null)
        {
            return data.Length;
        }

        long available = data.Length - fieldOffset;
        if (available <= 0)
        {
            return 0;
        }

        int copyLength = (int)Math.Min(length, available);
        Array.Copy(data, fieldOffset, buffer, bufferoffset, copyLength);
        return copyLength;
    }

    public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length)
    {
        string text = GetString(i);
        if (buffer is null)
        {
            return text.Length;
        }

        long available = text.Length - fieldoffset;
        if (available <= 0)
        {
            return 0;
        }

        int copyLength = (int)Math.Min(length, available);
        text.CopyTo((int)fieldoffset, buffer, bufferoffset, copyLength);
        return copyLength;
    }

    public IDataReader GetData(int i) => throw new NotSupportedException();

    public DataTable? GetSchemaTable() => null;

    public bool NextResult() => false;

    public void Close() => _isClosed = true;

    public void Dispose()
    {
        if (!_isClosed)
        {
            _isClosed = true;
        }

        try
        {
            _producerCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _producerTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Swallow cancellation/fault during teardown; errors are surfaced during Read().
        }
        finally
        {
            _producerCts.Dispose();
        }
    }

    private async Task ProduceAsync(IAsyncEnumerable<SpatialFeature> features, CancellationToken ct)
    {
        try
        {
            await foreach (SpatialFeature feature in features.WithCancellation(ct).ConfigureAwait(false))
            {
                await _channel.Writer.WriteAsync(feature, ct).ConfigureAwait(false);
            }

            _channel.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            _channel.Writer.TryComplete(ex);
        }
    }

    private void ValidateOrdinal(int i)
    {
        if (i < 0 || i >= FieldCount)
        {
            throw new IndexOutOfRangeException($"Column ordinal {i} is outside [0, {FieldCount - 1}].");
        }
    }

    private static object ConvertValue(object value, Type clrType)
    {
        if (clrType == typeof(int))
        {
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        if (clrType == typeof(long))
        {
            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        if (clrType == typeof(double))
        {
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        if (clrType == typeof(decimal))
        {
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }

        if (clrType == typeof(bool))
        {
            return value is bool b ? b : Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }

        if (clrType == typeof(DateTime))
        {
            return value is DateTime dt ? dt : Convert.ToDateTime(value, CultureInfo.InvariantCulture);
        }

        if (clrType == typeof(byte[]))
        {
            return value is byte[] bytes ? bytes : Encoding.UTF8.GetBytes(value.ToString() ?? string.Empty);
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
