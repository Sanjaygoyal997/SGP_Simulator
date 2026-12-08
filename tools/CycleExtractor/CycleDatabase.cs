using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;

namespace CycleExtractor;

/// <summary>A cycle as recorded in ml.cycle_metadata.</summary>
/// <param name="FilePath">The cycle file's absolute path (cycle_filename).</param>
/// <param name="RelativePath">The path below the equipment's parent folder (cycle_filepath, if that column exists).</param>
public sealed record CycleRecord(string FilePath, string RelativePath, string Recipe, DateTime Start, int MachineId);

/// <summary>
/// Records cycles in ml.cycle_metadata (PostgreSQL or SQL Server) in the background: a row is added when a cycle
/// starts (end_time equal to start_time, no actual cycle time), completed when it ends, and deleted when the
/// extractor stops mid-cycle. Writes run in order; a failed write is retried every 10 seconds, so a database
/// outage loses nothing.
/// </summary>
public sealed class CycleDatabase : IAsyncDisposable
{
    private enum Kind { Start, End, Abandon }

    private sealed record Operation(Kind Kind, CycleRecord Cycle, DateTime End = default);

    private readonly string _connectionString;
    private readonly bool _sqlServer;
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
        _sqlServer = settings.Database.IsSqlServer;
        _plantId = settings.Database.PlantId;
        _logger = logger;
        _loop = Enabled ? Task.Run(LoopAsync) : Task.CompletedTask;
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_connectionString);

    public string Description => !Enabled ? "off (files only)" : _sqlServer ? "SQL Server" : "PostgreSQL";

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
        await using var connection = await OpenAsync(cancellationToken);
        switch (operation.Kind)
        {
            case Kind.Start:
                _open[cycle.FilePath] = await InsertAsync(connection, cycle, cancellationToken);
                break;
            // An id is forgotten only once its write succeeded, so a retry finds it again.
            case Kind.End when _open.TryGetValue(cycle.FilePath, out var id):
            {
                var table = await ColumnsAsync(connection, cancellationToken);
                var values = new (string Column, object Value)[]
                {
                    ("end_time", operation.End),
                    ("actual_cycle_time_seconds", Math.Round((operation.End - cycle.Start).TotalSeconds, 3))
                }.Where(value => table.ContainsKey(value.Column)).ToArray();
                await using var command = Command(connection,
                    $"UPDATE ml.cycle_metadata SET {string.Join(", ", values.Select((value, index) =>
                        $"{table[value.Column].Name} = @p{index}"))} WHERE id = @id");
                for (var i = 0; i < values.Length; i++) Add(command, $"p{i}", values[i].Value, table[values[i].Column]);
                AddId(command, id);
                await command.ExecuteNonQueryAsync(cancellationToken);
                _open.Remove(cycle.FilePath);
                break;
            }
            case Kind.Abandon when _open.TryGetValue(cycle.FilePath, out var id):
            {
                await using var command = Command(connection, "DELETE FROM ml.cycle_metadata WHERE id = @id");
                AddId(command, id);
                await command.ExecuteNonQueryAsync(cancellationToken);
                _open.Remove(cycle.FilePath);
                break;
            }
        }
    }

    private async Task<long> InsertAsync(DbConnection connection, CycleRecord cycle, CancellationToken cancellationToken)
    {
        var table = await ColumnsAsync(connection, cancellationToken);
        var values = new (string Column, object Value)[]
        {
            ("cycle_filename", cycle.FilePath),
            ("cycle_filepath", cycle.RelativePath),
            ("recipe_name", cycle.Recipe),
            ("start_time", cycle.Start),
            ("end_time", cycle.Start),
            ("set_cycle_time", await SetSecondsAsync(connection, cycle, cancellationToken)),
            ("created_at", cycle.Start),
            ("machine_id", cycle.MachineId),
            ("plant_id", _plantId),
            ("bootstrap_flag", 0)
        }.Where(value => table.ContainsKey(value.Column)).ToArray();
        var columns = string.Join(", ", values.Select(value => table[value.Column].Name));
        var parameters = string.Join(", ", values.Select((_, index) => $"@p{index}"));
        // SCOPE_IDENTITY rather than OUTPUT, which SQL Server refuses on tables with triggers.
        await using var command = Command(connection, _sqlServer
            ? $"INSERT INTO ml.cycle_metadata ({columns}) VALUES ({parameters}); SELECT CAST(SCOPE_IDENTITY() AS bigint)"
            : $"INSERT INTO ml.cycle_metadata ({columns}) VALUES ({parameters}) RETURNING id");
        for (var i = 0; i < values.Length; i++) Add(command, $"p{i}", values[i].Value, table[values[i].Column]);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    // The recipe's cycle_time in master.item_master (item_code = recipe), 0 when it has none.
    private async Task<int> SetSecondsAsync(DbConnection connection, CycleRecord cycle, CancellationToken cancellationToken)
    {
        if (cycle.Recipe.Length == 0) return 0;
        if (_setSeconds.TryGetValue((cycle.MachineId, cycle.Recipe), out var known)) return known;
        int seconds;
        try
        {
            const string where = "item_code = @recipe AND local_equipment_id = @machine AND plant_id = @plant " +
                                 "AND COALESCE(is_deleted, 0) = 0";
            await using var command = Command(connection, _sqlServer
                ? $"SELECT TOP 1 cycle_time FROM master.item_master WHERE {where}"
                : $"SELECT cycle_time FROM master.item_master WHERE {where} LIMIT 1");
            AddPlain(command, "recipe", cycle.Recipe);
            AddPlain(command, "machine", cycle.MachineId);
            AddPlain(command, "plant", _plantId);
            seconds = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
        }
        catch (DbException error)
        {
            // No such master table in this database: the cycle is still recorded, without a set cycle time.
            _logger.LogWarning("Set cycle time of {Recipe} not found: {Error}", cycle.Recipe, error.Message);
            seconds = 0;
        }
        return _setSeconds[(cycle.MachineId, cycle.Recipe)] = seconds;
    }

    private async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        DbConnection connection = _sqlServer ? new SqlConnection(_connectionString) : new NpgsqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static DbCommand Command(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private sealed record Column(string Name, int? Length);

    // Columns of ml.cycle_metadata (any letter case) with their text length limits; read every time, so columns
    // added to the table are used at once.
    private static async Task<Dictionary<string, Column>> ColumnsAsync(DbConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, """
            SELECT column_name, character_maximum_length FROM information_schema.columns
            WHERE table_schema = 'ml' AND table_name = 'cycle_metadata'
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new Dictionary<string, Column>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            // SQL Server reports -1 for (max) columns.
            int? length = reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1));
            columns[name] = new Column(name, length > 0 ? length : null);
        }
        if (columns.Count == 0) throw new InvalidOperationException("Table ml.cycle_metadata was not found.");
        return columns;
    }

    // PostgreSQL gets every value as untyped text, so it converts them to whatever types the table uses
    // (timestamp or timestamptz, integer or smallint). SQL Server gets typed values, converted the same way.
    private void Add(DbCommand command, string name, object value, Column column)
    {
        if (value is string text && column.Length is int length && text.Length > length) value = text[..length];
        if (!_sqlServer)
        {
            command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Unknown) { Value = Text(value) });
            return;
        }
        var parameter = new SqlParameter(name, value);
        if (value is DateTime) parameter.SqlDbType = SqlDbType.DateTime2;
        command.Parameters.Add(parameter);
    }

    private static void AddId(DbCommand command, long id) => AddPlain(command, "id", id);

    private static void AddPlain(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string Text(object value) => value switch
    {
        DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local))
            .ToString("yyyy-MM-dd HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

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
