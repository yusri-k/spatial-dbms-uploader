# Spatial DBMS Uploader

[![Build and Test](https://github.com/yusri-k/spatial-dbms-uploader/actions/workflows/build-and-test.yml/badge.svg)](https://github.com/yusri-k/spatial-dbms-uploader/actions/workflows/build-and-test.yml)
[![Release Binaries](https://github.com/yusri-k/spatial-dbms-uploader/actions/workflows/release.yml/badge.svg)](https://github.com/yusri-k/spatial-dbms-uploader/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

A high-performance, cross-platform spatial ETL uploader built with **.NET 8**, **GDAL/OGR**, **NetTopologySuite**, **Spectre.Console**, and **Avalonia UI 11**. Designed for Geospatial Data Engineers and GIS Developers who need predictable, bounded-memory ingestion of large vector datasets into **PostgreSQL / PostGIS** and **Microsoft SQL Server**.

---

## Key Features

- **Constant-Memory Streaming Pipeline (`IAsyncEnumerable<SpatialFeature>`)**  
  Streams features lazily from disk through validation, transformation, and database ingestion without loading entire layers into RAM.
- **Multi-Format Vector Reader (GDAL / OGR)**  
  Inspects and streams GeoPackage (`.gpkg`), ESRI Shapefile (`.shp`), GeoJSON (`.geojson`), and delimited text (`.csv`) with automatic case-insensitive detection of WKT/EWKT columns (`wkt`, `geom`, `geometry`) and coordinate pairs (`lon`/`lat`, `longitude`/`latitude`, `x`/`y`).
- **Topology Validation, Auto-Repair & On-the-Fly Reprojection**  
  Validates every geometry with NetTopologySuite, optionally repairs self-intersections and malformed rings via `GeometryFixer`, reprojects CRS via GDAL/PROJ with traditional GIS axis ordering (`OAMS_TRADITIONAL_GIS_ORDER`), and logs rejected rows to an RFC 4180 CSV report without aborting the batch.
- **PostGIS Binary `COPY` Bulk Writer**  
  Uses `Npgsql` binary `COPY ... FROM STDIN (FORMAT BINARY)` with native NetTopologySuite geometry streaming, strict identifier quoting, `Create`/`Replace`/`Append` modes, non-blocking `CREATE INDEX CONCURRENTLY ... USING GIST`, and `ANALYZE`.
- **Cross-Platform SQL Server WKB `SqlBulkCopy` Writer**  
  Zero dependency on native Windows `SqlServerSpatial160.dll` on the client: streams raw OGC WKB bytes through a bounded-channel `IDataReader` into `SqlBulkCopy`, converts geometries server-side with `geometry::STGeomFromWKB`, drops staging columns, computes extents via `geometry::EnvelopeAggregate`, and builds a `SPATIAL INDEX`.
- **Dual Interfaces: Automation CLI & Desktop GUI**  
  Scriptable CLI (`System.CommandLine` + `Spectre.Console` live metrics and schema tables) plus a cross-platform Avalonia 11 MVVM desktop app (`CommunityToolkit.Mvvm`) for interactive inspection and uploads.

---

## Architecture Overview

```text
SpatialDbmsUploader.sln
├── src/
│   ├── SpatialUploader.Core/          # Reusable spatial ETL engine (.NET 8)
│   │   ├── Models/                    # LayerMetadata, SpatialFeature, UploadOptions, UploadSummary
│   │   ├── Abstractions/              # ISpatialReader, ISpatialValidator, ISpatialBulkWriter
│   │   ├── Readers/                   # GdalSpatialReader (streaming OGR -> WKB -> NTS)
│   │   ├── Validation/                # DefaultSpatialValidator (GeometryFixer + GDAL CRS transform)
│   │   ├── Reporting/                 # ErrorReportWriter (RFC 4180 CSV error logger)
│   │   ├── Writers/                   # PostgisBulkWriter, SqlServerBulkWriter, StreamingSpatialDataReader
│   │   └── Pipeline/                  # UploadPipelineOrchestrator (end-to-end streaming coordinator)
│   ├── SpatialUploader.Cli/           # Cross-platform CLI (System.CommandLine + Spectre.Console)
│   │   └── Commands/                  # inspect & upload subcommands
│   └── SpatialUploader.Gui/           # Cross-platform Desktop App (Avalonia 11 + CommunityToolkit.Mvvm)
│       ├── ViewModels/                # MainWindowViewModel
│       └── MainWindow.axaml           # 3-card Fluent UI (Connection, Data Source, Execution & Logs)
└── tests/
    └── SpatialUploader.Core.Tests/    # xUnit test suite (reader, validator, CSV writer, SQL builders, orchestrator)
```

---

## Quick Start (CLI Usage)

### Build from Source

```bash
dotnet restore
dotnet build --configuration Release
dotnet test --configuration Release
```

### 1. Inspect a Spatial Dataset

Inspect layer names, geometry types, EPSG SRID, feature counts, and full attribute column schemas before loading:

```bash
dotnet run --project src/SpatialUploader.Cli -- inspect --input ./data/parcels.gpkg
```

### 2. Bulk Upload to PostgreSQL / PostGIS

Replace an existing table, auto-repair invalid polygons, reproject to Web Mercator (`EPSG:3857`), and log skipped rows to CSV:

```bash
dotnet run --project src/SpatialUploader.Cli -- upload \
  --input ./data/parcels.gpkg \
  --layer parcels \
  --provider postgis \
  --connection "Host=localhost;Port=5432;Database=gis;Username=postgres;Password=secret" \
  --table public.parcels \
  --mode replace \
  --target-srid 3857 \
  --fix-geom \
  --error-log ./logs/parcels_errors.csv
```

### 3. Bulk Upload to Microsoft SQL Server

Stream a CSV with `lon`/`lat` columns directly into SQL Server without `SqlServerSpatial160.dll` on Linux or Windows:

```bash
dotnet run --project src/SpatialUploader.Cli -- upload \
  --input ./data/stations.csv \
  --provider sqlserver \
  --connection "Server=localhost,1433;Database=gis;User Id=sa;Password=YourStrong!Passw0rd;TrustServerCertificate=True;" \
  --table dbo.stations \
  --mode create \
  --batch-size 5000 \
  --fix-geom
```

### Launch the Desktop GUI

```bash
dotnet run --project src/SpatialUploader.Gui --configuration Release
```

---

## Downloading Pre-built Binaries

Self-contained single-file binaries for **Windows (`win-x64`)** and **Linux (`linux-x64`)**—requiring no pre-installed .NET runtime—are published automatically on every version tag (`v*`):

- **[GitHub Releases](https://github.com/yusri-k/spatial-dbms-uploader/releases)**
  - `SpatialUploader-Cli-win-x64.zip` / `SpatialUploader-Cli-linux-x64.tar.gz`
  - `SpatialUploader-Gui-win-x64.zip` / `SpatialUploader-Gui-linux-x64.tar.gz`

---

## Tech Stack

| Layer | Technology |
| :--- | :--- |
| **Runtime & Language** | .NET 8, C# 12 |
| **Geospatial Engine** | GDAL / OGR (`MaxRev.Gdal.Core`), NetTopologySuite (`2.6`) |
| **Database Drivers** | `Npgsql.NetTopologySuite` (PostGIS Binary COPY), `Microsoft.Data.SqlClient` (`SqlBulkCopy`) |
| **CLI** | `System.CommandLine`, `Spectre.Console` |
| **Desktop GUI** | Avalonia UI 11 (`Avalonia.Themes.Fluent`), `CommunityToolkit.Mvvm` |
| **Testing & CI/CD** | xUnit, GitHub Actions (`build-and-test.yml`, `release.yml`) |

---

## License

This project is licensed under the **MIT License** — see the [LICENSE](LICENSE) file for details.
