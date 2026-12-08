namespace CycleExtractor;

/// <summary>The "Extractor" section of appsettings.json.</summary>
public sealed class ExtractorSettings
{
    /// <summary>How often the shift files are checked for new rows.</summary>
    public double PollSeconds { get; set; } = 1;

    public DatabaseSettings Database { get; set; } = new();

    public List<EquipmentSettings> Equipment { get; set; } = [];
}

public sealed class DatabaseSettings
{
    /// <summary>"PostgreSQL" (default) or "SqlServer".</summary>
    public string Provider { get; set; } = "PostgreSQL";

    /// <summary>Connection string for the provider; empty writes cycle files only.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>plant_id of the rows, and the plant used to look up set cycle times.</summary>
    public int PlantId { get; set; } = 1;

    public bool IsSqlServer => Provider.Trim().ToLowerInvariant() is "sqlserver" or "mssql" or "sql server";
}

/// <summary>One equipment: the folder its logger writes shift files to, and how to cut them into cycles.</summary>
public sealed class EquipmentSettings
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Folder holding the equipment's shift files; the newest .txt is the current one.</summary>
    public string ShiftFolder { get; set; } = string.Empty;

    /// <summary>Folder for the cycle files; empty means a Cycles folder inside the shift folder.</summary>
    public string CycleFolder { get; set; } = string.Empty;

    /// <summary>Shift-file column of the cycle bit: 0 -> 1 starts a cycle, 1 -> 0 ends it.</summary>
    public string CycleBitColumn { get; set; } = "ch1(Y)";

    /// <summary>Optional shift-file column holding the recipe name.</summary>
    public string RecipeColumn { get; set; } = string.Empty;

    /// <summary>master.equipment_master local_equipment_id, stored as machine_id; 0 writes no database rows.</summary>
    public int MachineId { get; set; }

    /// <summary>Columns of the cycle files, in this order.</summary>
    public List<CycleFileColumn> Columns { get; set; } = [];

    public string ResolvedCycleFolder =>
        string.IsNullOrWhiteSpace(CycleFolder) ? Path.Combine(ShiftFolder, "Cycles") : CycleFolder;
}

/// <summary>A shift-file column copied into the cycle files, under its own header if given.</summary>
public sealed class CycleFileColumn
{
    public string Column { get; set; } = string.Empty;

    public string Header { get; set; } = string.Empty;

    public string ResolvedHeader => string.IsNullOrWhiteSpace(Header) ? Column : Header.Trim();
}
