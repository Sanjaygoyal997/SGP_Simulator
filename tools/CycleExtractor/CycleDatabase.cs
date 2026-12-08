using System.Collections.Concurrent;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace CycleExtractor;

/// <summary>A cycle as recorded in ml.cycle_metadata.</summary>
/// <param name="FilePath">The cycle file's absolute path (cycle_filename).</param>
/// <param name="RelativePath">The path below the equipment's parent folder (cycle_filepath, if that column exists).</param>
public sealed record CycleRecord(string FilePath, string RelativePath, string Recipe, DateTime Start, int MachineId);

/// <summary>
/// Records cycles in ml.cycle_metadata in the background: a row is added when a cycle starts (end_time equal to
/// start_time, no actual cycle time), completed when it ends, and deleted when the extractor stops mid-cycle.
/// Writes run in order; a failed write is retried every 10 seconds, so a database outage loses nothing.
/// </summary>
public sealed class CycleDatabase : IAsyncDisposable
{
    private enum Kind { Start, End, Abandon }

    private sealed record Operation(Kind Kind, CycleRecord Cycle, DateTime End = default);

    private readonly string _connectionString;
    private readonly int _plantId;
    private readonly ILogger<CycleDatabase> _logger;
    private readonly ConcurrentQueue<Operation> _queue = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Dictionary<string, long> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int, string), int> _setSeconds = new();
    private readonly Task _loop;
    private string? _lastError;

    public CycleDatabase(ExtractorSettings settings, ILogger<CycleDatabase> logger)
    {
        _connectionString = settings.Database.ConnectionString;
        _plantId = settings.Database.PlantId;
        _logger = logger;
        _loop = Enabled ? Task.Run(LoopAsync) : Task.CompletedTask;
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_connectionString);

    public void Start(CycleRecord cycle) => Enqueue(new Operation(Kind.Start, cycle));

    public void End(CycleRecord cycle, DateTime end) => Enqueue(new Operation(Kind.End, cycle, end));

    public void Abandon(CycleRecord cycle) => Enqueue(new Operation(Kind.Abandon, cycle));

    private void Enqueue(Operation operation)
    {
        if (Enabled && operation.Cycle.MachineId > 0) _queue.Enqueue(operation);
    }

    private async Task LoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                if (_queue.TryPeek(out var operation))
                {
                    await WriteAsync(operation, _stopping.Token);
                    _queue.TryDequeue(out _);
                    if (_lastError is not null) _logger.LogInformation("Database writes work again");
                    _lastError = null;
                    continue;
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                if (_lastError != error.Message)
                    _logger.LogError(error, "Writing ml.cycle_metadata failed; retrying every 10 seconds");
                _lastError = error.Message;
                await Delay(TimeSpan.FromSeconds(10));
                continue;
            }
            await Delay(TimeSpan.FromMilliseconds(500));
        }
    }

    private async Task WriteAsync(Operation operation, CancellationToken cancellationToken)
    {
        var cycle = operation.Cycle;
        switch (operation.Kind)
        {
            case Kind.Start:
                _open[cycle.FilePath] = await InsertAsync(cycle, cancellationToken);
                break;
            // An id is forgotten only once its write succeeded, so a retry finds it again.
            case Kind.End when _open.TryGetValue(cycle.FilePath, out var id):
                await ExecuteAsync("UPDATE ml.cycle_metadata SET end_time = $1, actual_cycle_time_seconds = $2 WHERE id = $3",
                    [Text(Time(operation.End)), Text(Seconds(operation.End - cycle.Start)), new NpgsqlParameter { Value = id }],
                    cancellationToken);
                _open.Remove(cycle.FilePath);
                break;
            case Kind.Abandon when _open.TryGetValue(cycle.FilePath, out var id):
                await ExecuteAsync("DELETE FROM ml.cycle_metadata WHERE id = $1", [new NpgsqlParameter { Value = id }],
                    cancellationToken);
                _open.Remove(cycle.FilePath);
                break;
        }
    }

    private async Task<long> InsertAsync(CycleRecord cycle, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var table = await ColumnsAsync(connection, cancellationToken);
        var values = new Dictionary<string, string>
        {
            ["cycle_filename"] = cycle.FilePath,
            ["cycle_filepath"] = cycle.RelativePath,
            ["recipe_name"] = cycle.Recipe,
            ["start_time"] = Time(cycle.Start),
            ["end_time"] = Time(cycle.Start),
            ["set_cycle_time"] = (await SetSecondsAsync(connection, cycle, cancellationToken)).ToString(CultureInfo.InvariantCulture),
            ["created_at"] = Time(cycle.Start),
            ["machine_id"] = cycle.MachineId.ToString(CultureInfo.InvariantCulture),
            ["plant_id"] = _plantId.ToString(CultureInfo.InvariantCulture),
            ["bootstrap_flag"] = "0"
        }.Where(value => table.ContainsKey(value.Key)).ToArray();
        await using var command = new NpgsqlCommand(
            $"INSERT INTO ml.cycle_metadata ({string.Join(", ", values.Select(value => value.Key))}) " +
            $"VALUES ({string.Join(", ", values.Select((_, index) => "$" + (index + 1)))}) RETURNING id", connection);
        foreach (var (column, value) in values)
            command.Parameters.Add(Text(table[column] is int length && value.Length > length ? value[..length] : value));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    // The recipe's cycle_time in master.item_master (item_code = recipe), 0 when it has none.
    private async Task<int> SetSecondsAsync(NpgsqlConnection connection, CycleRecord cycle,
        CancellationToken cancellationToken)
    {
        if (cycle.Recipe.Length == 0) return 0;
        if (_setSeconds.TryGetValue((cycle.MachineId, cycle.Recipe), out var known)) return known;
        int seconds;
        try
        {
            await using var command = new NpgsqlCommand("""
                SELECT cycle_time FROM master.item_master
                WHERE item_code = $1 AND local_equipment_id = $2 AND plant_id = $3 AND COALESCE(is_deleted, 0) = 0
                LIMIT 1
                """, connection);
            command.Parameters.Add(new NpgsqlParameter { Value = cycle.Recipe });
            command.Parameters.Add(new NpgsqlParameter { Value = cycle.MachineId });
            command.Parameters.Add(new NpgsqlParameter { Value = _plantId });
            seconds = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
        }
        catch (PostgresException error)
        {
            // No master data in this database: the cycle is still recorded, without a set cycle time.
            _logger.LogWarning("Set cycle time of {Recipe} not found: {Error}", cycle.Recipe, error.MessageText);
            seconds = 0;
        }
        return _setSeconds[(cycle.MachineId, cycle.Recipe)] = seconds;
    }

    private async Task ExecuteAsync(string sql, NpgsqlParameter[] parameters, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Columns of ml.cycle_metadata and their length limits, read every time so added columns are used at once.
    private static async Task<Dictionary<string, int?>> ColumnsAsync(NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT column_name, character_maximum_length FROM information_schema.columns
            WHERE table_schema = 'ml' AND table_name = 'cycle_metadata'
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new Dictionary<string, int?>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
            columns[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        if (columns.Count == 0) throw new InvalidOperationException("Table ml.cycle_metadata was not found.");
        return columns;
    }

    // Values are sent untyped, so PostgreSQL converts them to whatever types the table uses.
    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Unknown };

    private static string Time(DateTime time) => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local))
        .ToString("yyyy-MM-dd HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private static string Seconds(TimeSpan duration) =>
        Math.Round(duration.TotalSeconds, 3).ToString(CultureInfo.InvariantCulture);

    private async Task Delay(TimeSpan delay)
    {
        try { await Task.Delay(delay, _stopping.Token); }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        // Give queued writes (including deletes of cut-off cycles) up to 10 seconds.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!_queue.IsEmpty && _lastError is null && DateTime.UtcNow < until) await Task.Delay(100);
        _stopping.Cancel();
        await _loop;
    }
}
