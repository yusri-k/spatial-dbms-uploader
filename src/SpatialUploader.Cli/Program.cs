using System.CommandLine;
using Spectre.Console;
using SpatialUploader.Cli.Commands;

namespace SpatialUploader.Cli;

/// <summary>
/// Entry point for the Spatial DBMS Uploader command-line interface.
/// </summary>
public static class Program
{
    internal const int ExitSuccess = 0;
    internal const int ExitError = 1;
    internal const int ExitCancelled = 130;

    public static async Task<int> Main(string[] args)
    {
        var rootCommand = new RootCommand("High-performance cross-platform Spatial DBMS Uploader CLI (PostGIS & SQL Server).")
        {
            InspectCommand.Create(),
            UploadCommand.Create()
        };

        using var cts = new CancellationTokenSource();

        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            if (!cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        };

        Console.CancelKeyPress += cancelHandler;

        try
        {
            ParseResult parseResult = rootCommand.Parse(args);
            return await parseResult.InvokeAsync(cancellationToken: cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine("[yellow]Operation cancelled by user.[/]");
            return ExitCancelled;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red bold]Fatal error:[/] {Markup.Escape(ex.Message)}");
            return ExitError;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
}
