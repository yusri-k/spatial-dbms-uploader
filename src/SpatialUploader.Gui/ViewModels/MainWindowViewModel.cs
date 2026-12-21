using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Pipeline;
using SpatialUploader.Core.Readers;
using SpatialUploader.Core.Validation;
using SpatialUploader.Core.Writers;

namespace SpatialUploader.Gui.ViewModels;

/// <summary>
/// Main window ViewModel coordinating database connectivity checks, spatial file inspection,
/// streaming bulk upload execution, cancellation, and live progress/log presentation.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly ISpatialReader _reader;
    private readonly ISpatialValidator _validator;
    private readonly Func<DatabaseProvider, ISpatialBulkWriter> _writerFactory;
    private readonly Action<Action> _uiDispatcher;

    private CancellationTokenSource? _uploadCts;
    private string? _lastAutoFilledTableName;

    /// <summary>
    /// Initializes a new <see cref="MainWindowViewModel"/> with default production Core services.
    /// </summary>
    public MainWindowViewModel()
        : this(
            new GdalSpatialReader(),
            new DefaultSpatialValidator(),
            CreateDefaultWriter,
            action => Dispatcher.UIThread.Post(action))
    {
    }

    /// <summary>
    /// Initializes a new <see cref="MainWindowViewModel"/> with explicit dependencies.
    /// </summary>
    public MainWindowViewModel(
        ISpatialReader reader,
        ISpatialValidator validator,
        Func<DatabaseProvider, ISpatialBulkWriter> writerFactory,
        Action<Action> uiDispatcher)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _writerFactory = writerFactory ?? throw new ArgumentNullException(nameof(writerFactory));
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));

        AppendLog("Spatial DBMS Uploader ready.");
    }

    // -------------------------------------------------------------------------
    // Database Connection Section
    // -------------------------------------------------------------------------

    public IReadOnlyList<DatabaseProvider> AvailableProviders { get; } = Enum.GetValues<DatabaseProvider>();

    public IReadOnlyList<TableWriteMode> AvailableModes { get; } = Enum.GetValues<TableWriteMode>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStringWatermark))]
    [NotifyPropertyChangedFor(nameof(ExecutionSummaryText))]
    private DatabaseProvider _selectedProvider = DatabaseProvider.PostGis;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartUploadCommand))]
    private string _connectionString = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionPasswordChar))]
    private bool _showConnectionString;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExecutionSummaryText))]
    [NotifyCanExecuteChangedFor(nameof(StartUploadCommand))]
    private string _tableName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExecutionSummaryText))]
    private TableWriteMode _selectedMode = TableWriteMode.Create;

    [ObservableProperty]
    private string _connectionStatus = "Not tested";

    public char ConnectionPasswordChar => ShowConnectionString ? '\0' : '•';

    public string ConnectionStringWatermark =>
        SelectedProvider == DatabaseProvider.PostGis
            ? "Host=localhost;Port=5432;Database=gis;Username=postgres;Password=..."
            : "Server=localhost,1433;Database=gis;User Id=sa;Password=...;TrustServerCertificate=True;";

    // -------------------------------------------------------------------------
    // Data Source Section
    // -------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartUploadCommand))]
    private string _inputFilePath = string.Empty;

    public ObservableCollection<LayerMetadata> Layers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedGeometry))]
    [NotifyPropertyChangedFor(nameof(AreGeometryOptionsEnabled))]
    [NotifyPropertyChangedFor(nameof(IsNonSpatialLayerSelected))]
    [NotifyPropertyChangedFor(nameof(LayerPreviewText))]
    [NotifyPropertyChangedFor(nameof(ExecutionSummaryText))]
    private LayerMetadata? _selectedLayer;

    [ObservableProperty]
    private string _targetSridText = string.Empty;

    [ObservableProperty]
    private bool _fixInvalidGeometries = true;

    [ObservableProperty]
    private bool _skipSpatialIndex;

    [ObservableProperty]
    private string _errorLogPath = string.Empty;

    [ObservableProperty]
    private int _batchSize = 5000;

    /// <summary>
    /// Gets a value indicating whether the currently selected layer contains geometry data.
    /// </summary>
    public bool HasSelectedGeometry => SelectedLayer?.HasGeometry == true;

    /// <summary>
    /// Gets a value indicating whether geometry-specific controls (Target SRID, auto-repair, spatial index) are enabled.
    /// </summary>
    public bool AreGeometryOptionsEnabled => !IsBusy && HasSelectedGeometry;

    /// <summary>
    /// Gets a value indicating whether a non-spatial (attribute-only) layer is currently selected.
    /// </summary>
    public bool IsNonSpatialLayerSelected => SelectedLayer is not null && !SelectedLayer.HasGeometry;

    public string LayerPreviewText => BuildLayerPreview(SelectedLayer);

    public string ExecutionSummaryText => BuildExecutionSummary();

    // -------------------------------------------------------------------------
    // Execution & Logs Section
    // -------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreGeometryOptionsEnabled))]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartUploadCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelUploadCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private string _progressStatus = "Processed: 0 | Succeeded: 0 | Failed: 0 | 0.0 feat/s";

    public ObservableCollection<string> LogLines { get; } = [];

    public string LogText => string.Join(Environment.NewLine, LogLines);

    // -------------------------------------------------------------------------
    // Partial Property Hooks
    // -------------------------------------------------------------------------

    partial void OnSelectedLayerChanged(LayerMetadata? value)
    {
        if (value is null)
        {
            return;
        }

        bool canAutoFill = string.IsNullOrWhiteSpace(TableName) ||
                           string.Equals(TableName, _lastAutoFilledTableName, StringComparison.Ordinal);

        if (canAutoFill)
        {
            string rawName = !string.IsNullOrWhiteSpace(value.Name)
                ? value.Name
                : Path.GetFileNameWithoutExtension(InputFilePath);

            string sanitized = SanitizeToSnakeCase(rawName);
            if (!string.IsNullOrEmpty(sanitized))
            {
                _lastAutoFilledTableName = sanitized;
                TableName = sanitized;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Commands & Operations
    // -------------------------------------------------------------------------

    private bool CanTestConnection() =>
        !IsBusy && !string.IsNullOrWhiteSpace(ConnectionString);

    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        ConnectionStatus = $"Testing {SelectedProvider} connection...";
        AppendLog($"Testing connection to {SelectedProvider}...");

        try
        {
            ISpatialBulkWriter writer = _writerFactory(SelectedProvider);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await Task.Run(() => writer.TestConnectionAsync(ConnectionString, cts.Token), cts.Token)
                .ConfigureAwait(true);

            ConnectionStatus = $"Connected ({SelectedProvider})";
            AppendLog($"Connection test succeeded for {SelectedProvider}.");
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"Connection failed: {ex.Message}";
            AppendLog($"ERROR: Connection test failed ({SelectedProvider}): {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Inspects a selected spatial or tabular dataset file and populates discovered layers and schema preview.
    /// </summary>
    /// <param name="filePath">Local path to the file chosen by the user.</param>
    public async Task InspectSourceAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        InputFilePath = filePath;
        Layers.Clear();
        SelectedLayer = null;

        if (!File.Exists(filePath))
        {
            AppendLog($"ERROR: Selected file does not exist: {filePath}");
            return;
        }

        IsBusy = true;
        AppendLog($"Inspecting dataset: {filePath}");

        try
        {
            IReadOnlyList<LayerMetadata> discovered = await Task.Run(() => _reader.InspectAsync(filePath))
                .ConfigureAwait(true);

            foreach (LayerMetadata layer in discovered)
            {
                Layers.Add(layer);
            }

            SelectedLayer = Layers.FirstOrDefault();

            if (Layers.Count == 0)
            {
                AppendLog("No readable layers found in the selected dataset.");
            }
            else
            {
                LayerMetadata first = Layers[0];
                if (!first.HasGeometry)
                {
                    AppendLog(
                        $"Found {Layers.Count} layer(s). Active layer '{first.Name}': " +
                        $"None (Attribute table only), SRID N/A, {first.FeatureCount:N0} row(s), {first.Fields.Count} column(s).");
                }
                else
                {
                    AppendLog(
                        $"Found {Layers.Count} layer(s). Active layer '{first.Name}': " +
                        $"{first.GeometryType}, SRID {(first.Srid?.ToString(CultureInfo.InvariantCulture) ?? "Unknown")}, " +
                        $"{first.FeatureCount:N0} feature(s), {first.Fields.Count} column(s).");
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR: Failed to inspect '{filePath}': {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanStartUpload() =>
        !IsBusy &&
        !string.IsNullOrWhiteSpace(InputFilePath) &&
        !string.IsNullOrWhiteSpace(ConnectionString) &&
        !string.IsNullOrWhiteSpace(TableName);

    [RelayCommand(CanExecute = nameof(CanStartUpload))]
    private async Task StartUploadAsync()
    {
        if (!File.Exists(InputFilePath))
        {
            AppendLog($"ERROR: Input file not found: {InputFilePath}");
            return;
        }

        bool isSpatial = SelectedLayer is null || SelectedLayer.HasGeometry;
        int? targetSrid = null;

        if (isSpatial && !string.IsNullOrWhiteSpace(TargetSridText))
        {
            if (!int.TryParse(TargetSridText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSrid) ||
                parsedSrid <= 0)
            {
                AppendLog($"ERROR: Invalid Target SRID '{TargetSridText}'. Enter a positive integer EPSG code (e.g. 4326 or 3857).");
                return;
            }

            targetSrid = parsedSrid;
        }

        int effectiveBatchSize = BatchSize > 0 ? BatchSize : 5000;
        long expectedTotal = SelectedLayer?.FeatureCount ?? 0;

        var options = new UploadOptions
        {
            InputPath = InputFilePath,
            LayerName = SelectedLayer?.Name,
            TargetSrid = targetSrid,
            FixInvalidGeometries = isSpatial && FixInvalidGeometries,
            SkipSpatialIndex = !isSpatial || SkipSpatialIndex,
            ErrorLogPath = string.IsNullOrWhiteSpace(ErrorLogPath) ? null : ErrorLogPath.Trim(),
            BatchSize = effectiveBatchSize
        };

        var orchestrator = new UploadPipelineOrchestrator(_reader, _validator, _writerFactory);

        _uploadCts?.Dispose();
        _uploadCts = new CancellationTokenSource();
        CancellationToken ct = _uploadCts.Token;

        IsBusy = true;
        ProgressValue = 0;
        IsProgressIndeterminate = expectedTotal <= 0;
        ProgressStatus = "Processed: 0 | Succeeded: 0 | Failed: 0 | 0.0 feat/s";

        string tableModeNote = isSpatial
            ? $"TargetSRID: {targetSrid?.ToString(CultureInfo.InvariantCulture) ?? "Source"}, AutoRepair: {options.FixInvalidGeometries}, SkipIndex: {options.SkipSpatialIndex}"
            : "(table only — attributes only, spatial index skipped)";

        AppendLog(
            $"Starting upload -> Provider: {SelectedProvider}, Table: {TableName}, Mode: {SelectedMode}, " +
            $"Layer: {options.LayerName ?? "(first)"}, {tableModeNote}.");

        IProgress<UploadProgress> progressReporter = new CallbackProgress(update =>
        {
            _uiDispatcher(() =>
            {
                if (expectedTotal > 0)
                {
                    IsProgressIndeterminate = false;
                    ProgressValue = Math.Clamp(update.ProcessedCount * 100.0 / expectedTotal, 0.0, 100.0);
                }

                ProgressStatus = FormatProgressStatus(update);
            });
        });

        try
        {
            UploadSummary summary = await Task.Run(
                () => orchestrator.ExecuteAsync(
                    SelectedProvider,
                    ConnectionString,
                    TableName,
                    SelectedMode,
                    options,
                    progressReporter,
                    ct),
                ct).ConfigureAwait(true);

            IsProgressIndeterminate = false;
            ProgressValue = 100;
            ProgressStatus = string.Create(
                CultureInfo.InvariantCulture,
                $"Processed: {summary.TotalFeatures:N0} | Succeeded: {summary.SucceededCount:N0} | Failed: {summary.FailedCount:N0} | {summary.AverageFeaturesPerSecond:N1} feat/s");

            string completionSuffix = isSpatial ? string.Empty : " (table only)";
            AppendLog(
                $"Upload completed{completionSuffix} in {summary.Duration:hh\\:mm\\:ss\\.fff}: " +
                $"Total={summary.TotalFeatures:N0}, Succeeded={summary.SucceededCount:N0}, " +
                $"Failed={summary.FailedCount:N0}, Avg={summary.AverageFeaturesPerSecond:N1} feat/s.");

            if (!string.IsNullOrWhiteSpace(summary.ErrorLogPath))
            {
                AppendLog($"Error CSV log saved to: {summary.ErrorLogPath}");
            }
        }
        catch (OperationCanceledException)
        {
            IsProgressIndeterminate = false;
            AppendLog("Upload cancelled by user.");
        }
        catch (Exception ex)
        {
            IsProgressIndeterminate = false;
            AppendLog($"ERROR: Upload failed: {ex.Message}");
        }
        finally
        {
            _uploadCts?.Dispose();
            _uploadCts = null;
            IsBusy = false;
        }
    }

    private bool CanCancelUpload() => IsBusy && _uploadCts is not null && !_uploadCts.IsCancellationRequested;

    [RelayCommand(CanExecute = nameof(CanCancelUpload))]
    private void CancelUpload()
    {
        if (_uploadCts is { IsCancellationRequested: false })
        {
            AppendLog("Cancellation requested...");
            _uploadCts.Cancel();
            CancelUploadCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void ClearLogs()
    {
        LogLines.Clear();
        OnPropertyChanged(nameof(LogText));
    }

    private void AppendLog(string message)
    {
        string entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogLines.Add(entry);
        OnPropertyChanged(nameof(LogText));
    }

    private static string FormatProgressStatus(UploadProgress update) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Processed: {update.ProcessedCount:N0} | Succeeded: {update.SucceededCount:N0} | Failed: {update.FailedCount:N0} | {update.FeaturesPerSecond:N1} feat/s");

    private string BuildExecutionSummary()
    {
        string targetDisplay = string.IsNullOrWhiteSpace(TableName) ? "(unspecified table)" : TableName.Trim();
        string suffix = SelectedLayer is not null && !HasSelectedGeometry ? " (table only)" : string.Empty;
        return $"Target: {SelectedProvider} -> {targetDisplay} [{SelectedMode}]{suffix}";
    }

    private static string BuildLayerPreview(LayerMetadata? layer)
    {
        if (layer is null)
        {
            return "Select a spatial or tabular dataset (.gpkg, .shp, .dbf, .geojson, .csv) to preview its geometry type, SRID, feature count, and columns.";
        }

        string geometryText = layer.HasGeometry
            ? layer.GeometryType
            : "None (Attribute table only)";

        string sridText = !layer.HasGeometry
            ? "N/A"
            : layer.Srid.HasValue
                ? $"EPSG:{layer.Srid.Value.ToString(CultureInfo.InvariantCulture)}"
                : "Unknown";

        string countLabel = layer.HasGeometry ? "Features" : "Rows";

        var sb = new StringBuilder();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Geometry: {geometryText}   |   SRID: {sridText}   |   {countLabel}: {layer.FeatureCount:N0}"));

        if (layer.Fields.Count == 0)
        {
            sb.Append("Columns (0): (none)");
        }
        else
        {
            sb.Append($"Columns ({layer.Fields.Count}): ");
            sb.Append(string.Join(", ", layer.Fields.Select(f =>
                f.MaxLength.HasValue ? $"{f.Name} ({f.DataType}[{f.MaxLength.Value}])" : $"{f.Name} ({f.DataType})")));
        }

        return sb.ToString();
    }

    internal static string SanitizeToSnakeCase(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return string.Empty;
        }

        string trimmed = Path.GetFileNameWithoutExtension(rawName.Trim());
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            trimmed = rawName.Trim();
        }

        var sb = new StringBuilder(trimmed.Length + 8);
        bool previousWasUnderscore = false;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsLetterOrDigit(c))
            {
                if (char.IsUpper(c) &&
                    i > 0 &&
                    !previousWasUnderscore &&
                    (char.IsLower(trimmed[i - 1]) ||
                     (i + 1 < trimmed.Length && char.IsLower(trimmed[i + 1]) && char.IsUpper(trimmed[i - 1]))))
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(c));
                previousWasUnderscore = false;
            }
            else if (sb.Length > 0 && !previousWasUnderscore)
            {
                sb.Append('_');
                previousWasUnderscore = true;
            }
        }

        return sb.ToString().Trim('_');
    }

    private static ISpatialBulkWriter CreateDefaultWriter(DatabaseProvider provider) =>
        provider switch
        {
            DatabaseProvider.PostGis => new PostgisBulkWriter(),
            DatabaseProvider.SqlServer => new SqlServerBulkWriter(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported database provider.")
        };

    private sealed class CallbackProgress(Action<UploadProgress> onReport) : IProgress<UploadProgress>
    {
        public void Report(UploadProgress value) => onReport(value);
    }
}
