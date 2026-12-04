using System.Collections.Concurrent;
using System.Globalization;
using SgpSimulator.Core.Configuration;
using SgpSimulator.Core.Domain;
using SgpSimulator.Core.OpcLogger;
using SgpSimulator.Core.Output;

namespace SgpSimulator.Configurator;

public sealed record EquipmentRunStatus(
    string Equipment,
    string ProcessId,
    string? OutputFile,
    long RowsWritten,
    DateTimeOffset? LastWrittenAt,
    bool Running,
    string? Error,
    ScheduleState? Schedule = null,
    int CycleFiles = 0,
    string? LastCycleFile = null,
    IReadOnlyList<TagInfo>? Tags = null,
    IReadOnlyList<Abnormality>? Abnormalities = null);

public sealed record LiveSimulationStatus(
    bool Running,
    string? FileName,
    DateTimeOffset? StartedAt,
    IReadOnlyList<EquipmentRunStatus> Equipment);

public sealed record ProcessInfo(string ProcessId, string ActiveRecipe);

public sealed class LiveSimulationManager(
    SimulatorOptions options,
    string outputRoot,
    CycleMetadataSink metadata,
    ILogger<LiveSimulationManager> logger) : IAsyncDisposable
{
    private readonly object _gate = new();
    private LiveSimulationStatus _status = new(false, null, null, []);
    private CancellationTokenSource? _cancellation;
    private Task? _task;
    private Run[] _runs = [];

    public IReadOnlyList<ProcessInfo> Processes => options.GetEffectiveProcesses()
        .Select(process => new ProcessInfo(process.ProcessId, process.ActiveRecipe)).ToArray();

    public LiveSimulationStatus GetStatus()
    {
        lock (_gate) return _status;
    }

    public LiveSimulationStatus Start(string configPath)
    {
        lock (_gate)
        {
            if (_status.Running)
                throw new InvalidOperationException("A simulation is already running.");

            var config = OpcLoggerConfig.Load(configPath);
            OpcLoggerConfig.ValidateEquipmentNames(config.Equipment);
            var enabled = config.Equipment.Where(group => group.Enabled).ToArray();
            if (enabled.Length == 0)
                throw new InvalidOperationException("Enable at least one equipment before starting a simulation.");
            var realtime = enabled.FirstOrDefault(group => group.RuntimeMode != RuntimeMode.Simulation);
            if (realtime is not null)
                throw new InvalidOperationException(
                    $"Equipment '{realtime.Name}' is in Realtime OPC mode. Select Simulation mode or disable it.");

            // Build every equipment before starting any, so a bad one does not leave others half-started.
            var catalog = new SimulationDataCatalog(SimulationDataCatalog.ResolveDirectory(configPath));
            var root = Path.Combine(outputRoot, Path.GetFileNameWithoutExtension(configPath));
            var runs = enabled.Select(group =>
            {
                var process = options.ResolveProcess(group.ProcessId);
                var tickInterval = process.TickIntervalMs ?? options.TickIntervalMs;
                if (tickInterval <= 0)
                    throw new InvalidOperationException($"Process '{process.ProcessId}' needs a positive tick interval.");
                return new Run(group.Name, process.ProcessId, options.GetRecipe(process.ActiveRecipe),
                    new SimulationTagMapper(group, catalog, config.Recipes), new ShiftClock(process.Shift ?? options.Shift),
                    Path.Combine(root, group.Name), tickInterval, group.MasterEquipmentId);
            }).ToArray();
            _runs = runs;

            _cancellation = new CancellationTokenSource();
            _status = new LiveSimulationStatus(true, Path.GetFileName(configPath), DateTimeOffset.Now,
                runs.Select(run => new EquipmentRunStatus(run.Equipment, run.ProcessId, null, 0, null, true, null,
                    Tags: Enumerable.Range(0, run.Mapper.TagCount).Where(index => !run.Mapper.IsRecipeColumn(index))
                        .Select(index => new TagInfo(index, run.Mapper.TagLabel(index))).ToArray(),
                    Abnormalities: [])).ToArray());
            var token = _cancellation.Token;
            _task = Task.WhenAll(runs.Select((run, index) => Task.Run(() => RunAsync(index, run, token))))
                .ContinueWith(_ => { lock (_gate) _status = _status with { Running = false }; },
                    TaskScheduler.Default);
            return _status;
        }
    }

    public async Task<LiveSimulationStatus> StopAsync()
    {
        Task? task;
        lock (_gate)
        {
            if (!_status.Running) return _status;
            _cancellation?.Cancel();
            task = _task;
        }
        if (task is not null) await task;
        return GetStatus();
    }

    /// <summary>Forces a parameter of a running equipment out of its normal pattern until stopped.</summary>
    public LiveSimulationStatus StartAbnormality(string equipment, int tag, AbnormalityMode mode, double amount)
    {
        var (index, run) = FindRun(equipment);
        if (tag < 0 || tag >= run.Mapper.TagCount || run.Mapper.IsRecipeColumn(tag))
            throw new ArgumentException("Choose a parameter of this equipment.");
        if (!double.IsFinite(amount)) throw new ArgumentException("Enter a number.");
        // Restarting the same parameter ends its earlier period first, so the log shows both.
        StopAbnormality(equipment, tag);
        run.Abnormalities[tag] = new Abnormality(tag, run.Mapper.TagLabel(tag), mode, amount, DateTimeOffset.Now);
        Update(index, item => item with { Abnormalities = run.Abnormalities.Values.OrderBy(a => a.Tag).ToArray() });
        return GetStatus();
    }

    /// <summary>Returns the parameter to its normal pattern and logs the abnormal period.</summary>
    public LiveSimulationStatus StopAbnormality(string equipment, int tag)
    {
        var (index, run) = FindRun(equipment);
        if (run.Abnormalities.TryRemove(tag, out var abnormality)) Log(run, abnormality);
        Update(index, item => item with { Abnormalities = run.Abnormalities.Values.OrderBy(a => a.Tag).ToArray() });
        return GetStatus();
    }

    private (int Index, Run Run) FindRun(string equipment)
    {
        lock (_gate)
        {
            if (!_status.Running) throw new InvalidOperationException("Start the live simulation first.");
            var index = Array.FindIndex(_runs, run => string.Equals(run.Equipment, equipment, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || !_status.Equipment[index].Running)
                throw new InvalidOperationException($"Equipment '{equipment}' is not running.");
            return (index, _runs[index]);
        }
    }

    // One line per abnormal period in the equipment folder: the truth to check abnormality detection against.
    private static void Log(Run run, Abnormality abnormality)
    {
        static string Time(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        static string Csv(string text) => text.IndexOfAny([',', '"']) < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
        lock (run)
        {
            var path = Path.Combine(run.Directory, "abnormalities.csv");
            Directory.CreateDirectory(run.Directory);
            if (!File.Exists(path)) File.WriteAllText(path, "start,end,parameter,change\r\n");
            File.AppendAllText(path, string.Join(',', Time(abnormality.StartedAt), Time(DateTimeOffset.Now),
                Csv(abnormality.TagName), Csv(abnormality.Description)) + "\r\n");
        }
    }

    private async Task RunAsync(int index, Run run, CancellationToken cancellationToken)
    {
        try
        {
            var simulator = new ProcessSimulator(run.Recipe);
            var session = run.Mapper.CreateSession(secondsPerRow: run.TickInterval / 1000.0);
            using var writer = new ShiftFileWriter(run.Directory, run.Clock, run.Mapper.TagCount, keepOpen: false);
            using var cycles = new CycleFileWriter(Path.Combine(run.Directory, "Cycles"), run.Mapper.CycleColumns,
                keepOpen: false);
            // The row is added when a cycle starts, completed when it ends, and removed if the run stops mid-cycle.
            cycles.CycleStarted += cycle => metadata.Start(cycle, run.MachineId);
            cycles.CycleCompleted += cycle => metadata.End(cycle, run.MachineId);
            cycles.CycleAbandoned += path => metadata.Abandon(path, run.MachineId);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(run.TickInterval));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var now = DateTime.Now;
                var row = session.Map(simulator.Tick(now));
                foreach (var abnormality in run.Abnormalities.Values)
                    row.Channels[abnormality.Tag] = abnormality.Apply(row.Channels[abnormality.Tag]);
                writer.Write(row);
                writer.Flush();
                cycles.Write(row, session.Running,
                    session.Schedule?.Recipe ?? run.Mapper.RecordedRecipe(row), session.CurrentSetSeconds);
                var outputFile = Path.Combine(run.Directory, run.Clock.Resolve(now).ToFileName());
                Update(index, item => item with
                {
                    RowsWritten = item.RowsWritten + 1, LastWrittenAt = DateTimeOffset.Now, OutputFile = outputFile,
                    Schedule = session.Schedule,
                    CycleFiles = cycles.FilesWritten,
                    LastCycleFile = cycles.CurrentFile
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            logger.LogError(error, "Live simulation of {Equipment} stopped with an error", run.Equipment);
            Update(index, item => item with { Error = error.Message });
        }
        finally
        {
            // Stopping the run ends its abnormal periods.
            foreach (var tag in run.Abnormalities.Keys)
                if (run.Abnormalities.TryRemove(tag, out var abnormality)) Log(run, abnormality);
            Update(index, item => item with { Running = false, Abnormalities = [] });
        }
    }

    private void Update(int index, Func<EquipmentRunStatus, EquipmentRunStatus> change)
    {
        lock (_gate)
        {
            var equipment = _status.Equipment.ToArray();
            equipment[index] = change(equipment[index]);
            _status = _status with { Equipment = equipment };
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cancellation?.Dispose();
    }

    private sealed record Run(string Equipment, string ProcessId, RecipeProfile Recipe, SimulationTagMapper Mapper,
        ShiftClock Clock, string Directory, int TickInterval, int MachineId)
    {
        /// <summary>Active abnormalities by tag index.</summary>
        public ConcurrentDictionary<int, Abnormality> Abnormalities { get; } = new();
    }
}
