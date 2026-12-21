using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SpatialUploader.Gui.ViewModels;

namespace SpatialUploader.Gui;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private async void OnBrowseInputFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        IStorageProvider? storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storageProvider is null)
        {
            return;
        }

        IReadOnlyList<IStorageFile> files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Spatial or Tabular Dataset",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Spatial & Tabular Datasets")
                {
                    Patterns = ["*.gpkg", "*.shp", "*.dbf", "*.geojson", "*.csv"]
                },
                new FilePickerFileType("GeoPackage (*.gpkg)") { Patterns = ["*.gpkg"] },
                new FilePickerFileType("Shapefile (*.shp)") { Patterns = ["*.shp"] },
                new FilePickerFileType("dBASE Table (*.dbf)") { Patterns = ["*.dbf"] },
                new FilePickerFileType("GeoJSON (*.geojson)") { Patterns = ["*.geojson"] },
                new FilePickerFileType("CSV (*.csv)") { Patterns = ["*.csv"] }
            ]
        });

        string? localPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            await viewModel.InspectSourceAsync(localPath);
        }
    }

    private async void OnBrowseErrorLogClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        IStorageProvider? storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storageProvider is null)
        {
            return;
        }

        IStorageFile? file = await storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Error Report CSV",
            SuggestedFileName = "upload_errors.csv",
            DefaultExtension = "csv",
            FileTypeChoices =
            [
                new FilePickerFileType("CSV Files (*.csv)") { Patterns = ["*.csv"] }
            ]
        });

        string? localPath = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            viewModel.ErrorLogPath = localPath;
        }
    }
}
