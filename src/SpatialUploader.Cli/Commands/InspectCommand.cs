using System.CommandLine;
using System.Globalization;
using Spectre.Console;
using SpatialUploader.Core.Models;
using SpatialUploader.Core.Readers;

namespace SpatialUploader.Cli.Commands;

/// <summary>
/// Implements the <c>inspect</c> CLI subcommand to inspect spatial file layers and field schemas.
/// </summary>
internal static class InspectCommand
{
    public static Command Create()
    {
        var inputOption = new Option<string>("--input", "-i")
        {
            Description = "Path to a spatial or tabular dataset (.gpkg, .shp, .dbf, .geojson, or .csv).",
            Required = true
        };

        var command = new Command("inspect", "Inspect spatial layers, geometry types, SRID, feature counts, and attribute schemas.")
        {
            inputOption
        };

        command.SetAction(async (parseResult, ct) =>
        {
            string inputPath = parseResult.GetRequiredValue(inputOption);
            return await ExecuteAsync(inputPath, ct).ConfigureAwait(false);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(string inputPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            AnsiConsole.MarkupLine($"[red bold]Error:[/] Input file not found: [yellow]{Markup.Escape(inputPath ?? string.Empty)}[/]");
            return Program.ExitError;
        }

        try
        {
            var reader = new GdalSpatialReader();
            IReadOnlyList<LayerMetadata> layers = await reader.InspectAsync(inputPath, ct).ConfigureAwait(false);

            AnsiConsole.Write(new Rule($"[cyan bold]Dataset Inspection[/]: {Markup.Escape(Path.GetFileName(inputPath))}")
            {
                Justification = Justify.Left
            });

            if (layers.Count == 0)
            {
                AnsiConsole.MarkupLine("[yellow]No layers were found in the specified file.[/]");
                return Program.ExitSuccess;
            }

            for (int index = 0; index < layers.Count; index++)
            {
                LayerMetadata layer = layers[index];
                RenderLayerOverview(layer, index + 1, layers.Count);
                RenderFieldSchemaTable(layer);
            }

            return Program.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine("[yellow]Inspection cancelled by user.[/]");
            return Program.ExitCancelled;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red bold]Inspection failed:[/] {Markup.Escape(ex.Message)}");
            return Program.ExitError;
        }
    }

    private static void RenderLayerOverview(LayerMetadata layer, int ordinal, int totalLayers)
    {
        var overviewTable = new Table()
            .Border(TableBorder.Rounded)
            .Title($"[bold cyan]Layer {ordinal} of {totalLayers}[/]");

        overviewTable.AddColumn("[bold]Layer Name[/]");
        overviewTable.AddColumn("[bold]Geometry Type[/]");
        overviewTable.AddColumn("[bold]SRID[/]");
        overviewTable.AddColumn(new TableColumn("[bold]Feature Count[/]").RightAligned());

        string geometryDisplay = layer.HasGeometry
            ? $"[green]{Markup.Escape(layer.GeometryType)}[/]"
            : "[yellow]None (non-spatial)[/]";

        string sridDisplay = !layer.HasGeometry
            ? "[dim]N/A[/]"
            : layer.Srid.HasValue
                ? $"EPSG:{layer.Srid.Value.ToString(CultureInfo.InvariantCulture)}"
                : "[dim]Unknown[/]";

        overviewTable.AddRow(
            Markup.Escape(layer.Name),
            geometryDisplay,
            sridDisplay,
            layer.FeatureCount.ToString("N0", CultureInfo.InvariantCulture));

        AnsiConsole.Write(overviewTable);
    }

    private static void RenderFieldSchemaTable(LayerMetadata layer)
    {
        var schemaTable = new Table()
            .Border(TableBorder.Rounded)
            .Title($"[bold]Field Schema — {Markup.Escape(layer.Name)}[/]");

        schemaTable.AddColumn("[bold]Column Name[/]");
        schemaTable.AddColumn("[bold]Data Type[/]");
        schemaTable.AddColumn(new TableColumn("[bold]Max Length[/]").RightAligned());
        schemaTable.AddColumn("[bold]Nullable[/]");

        if (layer.Fields.Count == 0)
        {
            schemaTable.AddRow("[dim](none)[/]", "[dim]—[/]", "[dim]—[/]", "[dim]—[/]");
        }
        else
        {
            foreach (FieldSchema field in layer.Fields)
            {
                string maxLength = field.MaxLength.HasValue
                    ? field.MaxLength.Value.ToString(CultureInfo.InvariantCulture)
                    : "[dim]—[/]";

                string nullable = field.IsNullable ? "[green]Yes[/]" : "[yellow]No[/]";

                schemaTable.AddRow(
                    Markup.Escape(field.Name),
                    $"[cyan]{Markup.Escape(field.DataType)}[/]",
                    maxLength,
                    nullable);
            }
        }

        AnsiConsole.Write(schemaTable);
        AnsiConsole.WriteLine();
    }
}
