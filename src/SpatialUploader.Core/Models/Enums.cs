namespace SpatialUploader.Core.Models;

/// <summary>
/// Supported target spatial database providers.
/// </summary>
public enum DatabaseProvider
{
    /// <summary>
    /// PostgreSQL with the PostGIS spatial extension.
    /// </summary>
    PostGis = 0,

    /// <summary>
    /// Microsoft SQL Server with native spatial types.
    /// </summary>
    SqlServer = 1
}

/// <summary>
/// Controls how the target database table is handled before writing features.
/// </summary>
public enum TableWriteMode
{
    /// <summary>
    /// Create a new table and fail if it already exists.
    /// </summary>
    Create = 0,

    /// <summary>
    /// Drop and recreate the target table if it already exists.
    /// </summary>
    Replace = 1,

    /// <summary>
    /// Append features to an existing table (or create it if missing).
    /// </summary>
    Append = 2
}
