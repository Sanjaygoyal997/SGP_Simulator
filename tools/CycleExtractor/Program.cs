using CycleExtractor;

// Settings are read from appsettings.json next to the program, also when it runs as a Windows service.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Services.AddWindowsService(options => options.ServiceName = "SGP Cycle Extractor");
var settings = builder.Configuration.GetSection("Extractor").Get<ExtractorSettings>() ?? new ExtractorSettings();
Validate(settings);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<CycleDatabase>();
builder.Services.AddHostedService<ExtractorService>();
builder.Build().Run();

static void Validate(ExtractorSettings settings)
{
    if (settings.Equipment.Count == 0)
        throw new InvalidOperationException("Add at least one equipment to Extractor:Equipment in appsettings.json.");
    if (settings.Database.Provider.Trim().ToLowerInvariant() is not ("postgresql" or "postgres" or "sqlserver" or "mssql" or "sql server"))
        throw new InvalidOperationException("Extractor:Database:Provider must be PostgreSQL or SqlServer.");
    if (settings.PollSeconds <= 0) throw new InvalidOperationException("Extractor:PollSeconds must be positive.");
    foreach (var equipment in settings.Equipment)
    {
        var name = string.IsNullOrWhiteSpace(equipment.Name) ? "(no name)" : equipment.Name;
        if (string.IsNullOrWhiteSpace(equipment.Name)) throw new InvalidOperationException("Every equipment needs a Name.");
        if (string.IsNullOrWhiteSpace(equipment.ShiftFolder))
            throw new InvalidOperationException($"Equipment {name} needs a ShiftFolder.");
        if (string.IsNullOrWhiteSpace(equipment.CycleBitColumn))
            throw new InvalidOperationException($"Equipment {name} needs a CycleBitColumn.");
        if (equipment.Columns.Count == 0 || equipment.Columns.Any(column => string.IsNullOrWhiteSpace(column.Column)))
            throw new InvalidOperationException($"Equipment {name} needs Columns, each with a Column name.");
    }
    var duplicate = settings.Equipment.GroupBy(equipment => equipment.Name, StringComparer.OrdinalIgnoreCase)
        .FirstOrDefault(group => group.Count() > 1);
    if (duplicate is not null) throw new InvalidOperationException($"Equipment {duplicate.Key} is listed twice.");
}

/// <summary>Polls every equipment's current shift file and writes its cycles until the program stops.</summary>
internal sealed class ExtractorService(ExtractorSettings settings, CycleDatabase database, ILogger<ExtractorService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var extractors = settings.Equipment.Select(equipment => new EquipmentExtractor(equipment, database, logger)).ToArray();
        logger.LogInformation("Extracting cycles of {Count} equipment; database {Database}", extractors.Length,
            database.Description);
        var failures = new Dictionary<string, string>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.PollSeconds));
        try
        {
            do
            {
                foreach (var extractor in extractors)
                {
                    try
                    {
                        extractor.Poll();
                        failures.Remove(extractor.Name);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // A file locked or a folder offline: try again on the next poll, logging each new error once.
                        if (failures.GetValueOrDefault(extractor.Name) != error.Message)
                            logger.LogWarning("{Equipment}: {Error}", extractor.Name, error.Message);
                        failures[extractor.Name] = error.Message;
                    }
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var extractor in extractors) extractor.Stop();
        }
    }
}
