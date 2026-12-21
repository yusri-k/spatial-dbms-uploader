using System.CommandLine;
using System.Globalization;
using Spectre.Console;
using SpatialUploader.Core.Abstractions;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Pipeline;
using SpatialUploader.Core.Readers;
using SpatialUploader.Core.Validation;
using SpatialUploader.Core.Writers;

namespace SpatialUploader.Cli.Commands;

/// <summary>
/// Implements the <c>upload</c> CLI subcommand for streaming bulk spatial uploads with live Spectre.Console progress.
/// </summary>
internal static class UploadCommand
{
    public static Command Create()
    {
        var inputOption = new Option<string>("--input", "-i")
        {
            Description = "Path to the input spatial or tabular dataset (.gpkg, .shp, .dbf, .geojson, or .csv).",
            Required = true
        };

        var layerOption = new Option<string?>("--layer", "-l")
        {
            Description = "Optional layer name for multi-layer sources (defaults to the first layer)."
        };

        var providerOption = new Option<string>("--provider", "-p")
        {
            Description = "Target spatial DBMS provider: 'postgis' or 'sqlserver'.",
            Required = true
        };

        var connectionOption = new Option<string>("--connection", "-c")
        {
            Description = "Target database connection string.",
            Required = true
        };

        var tableOption = new Option<string>("--table", "-t")
        {
            Description = "Target table name (optionally schema-qualified, e.g., 'public.roads' or 'dbo.roads').",
            Required = true
        };

        var modeOption = new Option<string>("--mode", "-m")
        {
            Description = "Table write mode: 'create', 'replace', or 'append'. Defaults to 'create'.",
            DefaultValueFactory = _ => "create"
        };

        var targetSridOption = new Option<int?>("--target-srid")
        {
            Description = "Optional target EPSG SRID to reproject geometries during upload."
        };

        var fixGeomOption = new Option<bool>("--fix-geom")
        {
            Description = "Automatically repair invalid geometries using NetTopologySuite GeometryFixer.",
            DefaultValueFactory = _ => false
        };

        var skipIndexOption = new Option<bool>("--skip-index")
        {
            Description = "Skip creating a spatial index on the destination table after upload.",
            DefaultValueFactory = _ => false
        };

        var errorLogOption = new Option<string?>("--error-log")
        {
            Description = "Optional CSV file path to log skipped/invalid feature errors."
        };

        var batchSizeOption = new Option<int>("--batch-size")
        {
            Description = "Number of features buffered per bulk batch. Defaults to 5000.",
            DefaultValueFactory = _ => 5000
        };

        var command = new Command("upload", "Stream, validate, and bulk-upload a spatial or tabular dataset to PostGIS or SQL Server.")
        {
            inputOption,
            layerOption,
            providerOption,
            connectionOption,
            tableOption,
            modeOption,
            targetSridOption,
            fixGeomOption,
            skipIndexOption,
            errorLogOption,
            batchSizeOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string inputPath = parseResult.GetRequiredValue(inputOption);
            string? layerName = parseResult.GetValue(layerOption);
            string providerRaw = parseResult.GetRequiredValue(providerOption);
            string connectionString = parseResult.GetRequiredValue(connectionOption);
            string tableName = parseResult.GetRequiredValue(tableOption);
            string modeRaw = parseResult.GetValue(modeOption) ?? "create";
            int? targetSrid = parseResult.GetValue(targetSridOption);
            bool fixGeom = parseResult.GetValue(fixGeomOption);
            bool skipIndex = parseResult.GetValue(skipIndexOption);
            string? errorLogPath = parseResult.GetValue(errorLogOption);
            int batchSize = parseResult.GetValue(batchSizeOption);

            return await ExecuteAsync(
                inputPath,
                layerName,
                providerRaw,
                connectionString,
                tableName,
                modeRaw,
                targetSrid,
                fixGeom,
                skipIndex,
                errorLogPath,
                batchSize,
                ct).ConfigureAwait(false);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        string inputPath,
        string? layerName,
        string providerRaw,
        string connectionString,
        string tableName,
        string modeRaw,
        int? targetSrid,
        bool fixGeom,
        bool skipIndex,
        string? errorLogPath,
        int batchSize,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            AnsiConsole.MarkupLine($"[red bold]Error:[/] Input file not found: [yellow]{Markup.Escape(inputPath ?? string.Empty)}[/]");
            return Program.ExitError;
        }

        if (!TryParseProvider(providerRaw, out DatabaseProvider provider))
        {
            AnsiConsole.MarkupLine(
                $"[red bold]Error:[/] Invalid provider '[yellow]{Markup.Escape(providerRaw)}[/]'. Expected 'postgis' or 'sqlserver'.");
            return Program.ExitError;
        }

        if (!TryParseWriteMode(modeRaw, out TableWriteMode writeMode))
        {
            AnsiConsole.MarkupLine(
                $"[red bold]Error:[/] Invalid mode '[yellow]{Markup.Escape(modeRaw)}[/]'. Expected 'create', 'replace', or 'append'.");
            return Program.ExitError;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            AnsiConsole.MarkupLine("[red bold]Error:[/] Connection string must not be empty.");
            return Program.ExitError;
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            AnsiConsole.MarkupLine("[red bold]Error:[/] Target table name must not be empty.");
            return Program.ExitError;
        }

        if (targetSrid.HasValue && targetSrid.Value <= 0)
        {
            AnsiConsole.MarkupLine($"[red bold]Error:[/] Target SRID must be a positive integer (got {targetSrid.Value}).");
            return Program.ExitError;
        }

        if (batchSize <= 0)
        {
            AnsiConsole.MarkupLine($"[red bold]Error:[/] Batch size must be greater than zero (got {batchSize}).");
            return Program.ExitError;
        }

        var reader = new GdalSpatialReader();
        var options = new UploadOptions
        {
            InputPath = inputPath,
            LayerName = string.IsNullOrWhiteSpace(layerName) ? null : layerName,
            TargetSrid = targetSrid,
            FixInvalidGeometries = fixGeom,
            SkipSpatialIndex = skipIndex,
            ErrorLogPath = string.IsNullOrWhiteSpace(errorLogPath) ? null : errorLogPath,
            BatchSize = batchSize
        };

        var orchestrator = new UploadPipelineOrchestrator(
            reader: reader,
            validator: new DefaultSpatialValidator(),
            writerFactory: ResolveWriter);

        try
        {
            IReadOnlyList<LayerMetadata> layers = await reader.InspectAsync(inputPath, ct).ConfigureAwait(false);
            LayerMetadata? targetLayer = string.IsNullOrWhiteSpace(options.LayerName)
                ? layers.FirstOrDefault()
                : layers.FirstOrDefault(l => string.Equals(l.Name, options.LayerName, StringComparison.OrdinalIgnoreCase));

            bool isNonSpatial = targetLayer is not null && !targetLayer.HasGeometry;
            if (isNonSpatial)
            {
                AnsiConsole.MarkupLine("[yellow]Non-spatial table detected: uploading attributes only (spatial index skipped).[/]");
            }

            UploadSummary summary = await AnsiConsole.Progress()
                .AutoClear(false)
                .HideCompleted(false)
                .Columns(
                    new SpinnerColumn(),
                    new TaskDescriptionColumn(),
                    new ElapsedTimeColumn())
                .StartAsync(async ctx =>
                {
                    ProgressTask task = ctx.AddTask(
                        isNonSpatial ? "[cyan]Initializing table upload...[/]" : "[cyan]Initializing spatial upload...[/]",
                        autoStart: true);
                    task.IsIndeterminate = true;

                    IProgress<UploadProgress> progressReporter = new InlineProgress(update =>
                    {
                        string status = Markup.Escape(update.StatusMessage);
                        task.Description =
                            $"[cyan]{status}[/] " +
                            $"([bold]{update.ProcessedCount:N0}[/] processed | " +
                            $"[green]{update.SucceededCount:N0}[/] ok | " +
                            $"[red]{update.FailedCount:N0}[/] failed | " +
                            $"[yellow]{update.FeaturesPerSecond:N0} feat/s[/])";
                    });

                    UploadSummary result = await orchestrator.ExecuteAsync(
                        provider,
                        connectionString,
                        tableName,
                        writeMode,
                        options,
                        progressReporter,
                        ct).ConfigureAwait(false);

                    task.IsIndeterminate = false;
                    task.Value = task.MaxValue;
                    task.StopTask();
                    return result;
                }).ConfigureAwait(false);

            AnsiConsole.WriteLine();
            RenderSummaryTable(provider, tableName, writeMode, summary, isNonSpatial);
            return Program.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine("[yellow]Upload cancelled by user.[/]");
            return Program.ExitCancelled;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red bold]Upload failed:[/] {Markup.Escape(ex.Message)}");
            return Program.ExitError;
        }
    }

    private static ISpatialBulkWriter ResolveWriter(DatabaseProvider provider) =>
        provider switch
        {
            DatabaseProvider.PostGis => new PostgisBulkWriter(),
            DatabaseProvider.SqlServer => new SqlServerBulkWriter(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported database provider.")
        };

    private static bool TryParseProvider(string raw, out DatabaseProvider provider)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "postgis":
                provider = DatabaseProvider.PostGis;
                return true;
            case "sqlserver":
                provider = DatabaseProvider.SqlServer;
                return true;
            default:
                provider = default;
                return false;
        }
    }

    private static bool TryParseWriteMode(string raw, out TableWriteMode mode)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "create":
                mode = TableWriteMode.Create;
                return true;
            case "replace":
                mode = TableWriteMode.Replace;
                return true;
            case "append":
                mode = TableWriteMode.Append;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    private static void RenderSummaryTable(
        DatabaseProvider provider,
        string tableName,
        TableWriteMode mode,
        UploadSummary summary,
        bool isNonSpatial)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold green]Upload Summary[/]");

        table.AddColumn("[bold]Metric[/]");
        table.AddColumn("[bold]Value[/]");

        string tableDisplay = isNonSpatial
            ? $"{Markup.Escape(tableName)} [yellow](table only)[/]"
            : Markup.Escape(tableName);

        table.AddRow("Provider", $"[cyan]{provider}[/]");
        table.AddRow("Target Table", tableDisplay);
        table.AddRow("Mode", mode.ToString());
        table.AddRow(isNonSpatial ? "Total Rows" : "Total Features", summary.TotalFeatures.ToString("N0", CultureInfo.InvariantCulture));
        table.AddRow("Succeeded", $"[green]{summary.SucceededCount.ToString("N0", CultureInfo.InvariantCulture)}[/]");
        table.AddRow(
            "Failed",
            summary.FailedCount > 0
                ? $"[red]{summary.FailedCount.ToString("N0", CultureInfo.InvariantCulture)}[/]"
                : "0");
        table.AddRow("Duration", summary.Duration.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture));
        table.AddRow(
            isNonSpatial ? "Average Rows/Sec" : "Average Features/Sec",
            $"[yellow]{summary.AverageFeaturesPerSecond.ToString("N1", CultureInfo.InvariantCulture)} {(isNonSpatial ? "rows/s" : "feat/s")}[/]");

        if (!string.IsNullOrWhiteSpace(summary.ErrorLogPath))
        {
            table.AddRow("Error Log Path", Markup.Escape(summary.ErrorLogPath));
        }

        AnsiConsole.Write(table);
    }

    private sealed class InlineProgress(Action<UploadProgress> handler) : IProgress<UploadProgress>
    {
        public void Report(UploadProgress value) => handler(value);
    }
}
