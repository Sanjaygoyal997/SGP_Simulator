using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CycleExtractor;

/// <summary>
/// Cuts one equipment's shift-file rows into cycles: from a row where the cycle bit goes 0 -> 1 up to the row
/// where it goes back to 0. Each cycle gets its own file (named after its start time and recipe, e.g.
/// <c>20261208_071530_CT1482MLX3.txt</c>) holding the chosen columns, values copied exactly as logged.
/// </summary>
public sealed class EquipmentExtractor(EquipmentSettings settings, CycleDatabase database, ILogger logger)
{
    private readonly ShiftFileFollower _follower = new(settings.ShiftFolder);
    private readonly List<string> _pending = [];
    private readonly HashSet<string> _warned = [];
    private string[]? _header;
    private Indexes _indexes = null!;
    private bool _started;
    private bool? _wasRunning;
    private string? _cyclePath;
    private CycleRecord? _cycle;

    public string Name => settings.Name;

    /// <summary>Reads the rows added to the current shift file and writes the cycles in them.</summary>
    public void Poll()
    {
        // On start-up the rows already in the current file are skipped: a cycle in progress then is incomplete.
        var rows = _follower.ReadNew(startAtEnd: !_started);
        if (!_started && _follower.CurrentFile is { } file)
            logger.LogInformation("{Equipment}: following {File}", Name, file);
        _started |= _follower.CurrentFile is not null;
        foreach (var row in rows) Process(row);
        Flush();
    }

    /// <summary>Ends the extractor: a cycle in progress is incomplete, so its file and database row are removed
    /// and only whole cycles remain (its rows stay in the shift file).</summary>
    public void Stop()
    {
        _pending.Clear();
        if (_cycle is null) return;
        database.Abandon(_cycle);
        try { File.Delete(_cyclePath!); }
        catch (IOException) { }
        logger.LogInformation("{Equipment}: stopped during cycle {File}; it was incomplete and is removed", Name,
            Path.GetFileName(_cyclePath));
        _cycle = null;
        _cyclePath = null;
    }

    private void Process(ShiftRow row)
    {
        if (!ReferenceEquals(row.Header, _header)) UseHeader(row);
        if (_indexes.CycleBit < 0) return;

        var running = Number(Value(row, _indexes.CycleBit)) is { } bit && bit != 0;
        var started = _wasRunning == false && running;
        _wasRunning = running;
        if (!running)
        {
            if (_cycle is not null) EndCycle(Time(row));
            return;
        }
        if (started)
        {
            if (_cycle is not null) EndCycle(Time(row)); // a 1 -> 1 restart cannot happen, but never leave one open
            BeginCycle(row);
        }
        if (_cycle is not null)
            _pending.Add(string.Join('\t', _indexes.Columns.Select(index => index < 0 ? "null" : Value(row, index))));
    }

    private void UseHeader(ShiftRow row)
    {
        _header = row.Header;
        int Find(string column) =>
            Array.FindIndex(row.Header, name => string.Equals(name.Trim(), column.Trim(), StringComparison.OrdinalIgnoreCase));
        _indexes = new Indexes(Find(settings.CycleBitColumn), Find("(X)"),
            string.IsNullOrWhiteSpace(settings.RecipeColumn) ? -1 : Find(settings.RecipeColumn),
            settings.Columns.Select(column => Find(column.Column)).ToArray());
        if (_indexes.CycleBit < 0) Warn($"cycle bit column '{settings.CycleBitColumn}' is not in {row.File}; no cycles are cut");
        if (!string.IsNullOrWhiteSpace(settings.RecipeColumn) && _indexes.Recipe < 0)
            Warn($"recipe column '{settings.RecipeColumn}' is not in {row.File}");
        for (var i = 0; i < settings.Columns.Count; i++)
            if (_indexes.Columns[i] < 0) Warn($"column '{settings.Columns[i].Column}' is not in {row.File}; written as null");
    }

    private void BeginCycle(ShiftRow row)
    {
        var start = Time(row);
        var recipe = _indexes.Recipe < 0 ? string.Empty : Value(row, _indexes.Recipe).Trim();
        if (recipe == "null") recipe = string.Empty;
        var folder = settings.ResolvedCycleFolder;
        Directory.CreateDirectory(folder);
        var name = start.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var safeRecipe = Regex.Replace(recipe, @"[^A-Za-z0-9._-]+", "_").Trim('_', '.');
        if (safeRecipe.Length > 0) name += "_" + safeRecipe;
        var path = Path.Combine(folder, name + ".txt");
        for (var number = 2; File.Exists(path); number++) path = Path.Combine(folder, $"{name}_{number}.txt");
        File.WriteAllText(path, string.Join('\t', settings.Columns.Select(column => column.ResolvedHeader)) + "\r\n",
            Encoding.Latin1);

        var parent = Path.GetDirectoryName(Path.GetFullPath(settings.ShiftFolder).TrimEnd('\\', '/')) ?? folder;
        _cyclePath = Path.GetFullPath(path);
        _cycle = new CycleRecord(_cyclePath, Path.GetRelativePath(parent, _cyclePath), recipe, start, settings.MachineId);
        database.Start(_cycle);
        logger.LogInformation("{Equipment}: cycle started {File}", Name, Path.GetFileName(path));
    }

    private void EndCycle(DateTime end)
    {
        Flush();
        database.End(_cycle!, end);
        logger.LogInformation("{Equipment}: cycle ended {File} ({Seconds:0} s)", Name, Path.GetFileName(_cyclePath),
            (end - _cycle!.Start).TotalSeconds);
        _cycle = null;
        _cyclePath = null;
    }

    // Rows are appended per poll and the file closed again, so other programs can read it meanwhile.
    private void Flush()
    {
        if (_pending.Count == 0 || _cyclePath is null) return;
        File.AppendAllText(_cyclePath, string.Join("\r\n", _pending) + "\r\n", Encoding.Latin1);
        _pending.Clear();
    }

    // The (X) column is the logger's timestamp (an OLE date); without it, the time the row was read.
    private DateTime Time(ShiftRow row) =>
        _indexes.Time >= 0 && Number(Value(row, _indexes.Time)) is { } date && date > 0
            ? DateTime.FromOADate(date) : DateTime.Now;

    private static string Value(ShiftRow row, int index) => index < row.Values.Length ? row.Values[index] : "null";

    private static double? Number(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private void Warn(string message)
    {
        if (_warned.Add(message)) logger.LogWarning("{Equipment}: {Message}", Name, message);
    }

    private sealed record Indexes(int CycleBit, int Time, int Recipe, int[] Columns);
}
