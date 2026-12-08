# SGP Cycle Extractor

A separate program for the production server. It does not use or change the
simulator. For every configured equipment it follows the current shift file the
SmartOPC Logger writes and creates one file per cycle, plus a row in
`ml.cycle_metadata`.

## What it does

- **Current file:** the newest `.txt` in the equipment's `ShiftFolder`. New rows are
  read as the logger adds them (a row still being written is waited for). When
  the logger starts the next shift file, the rest of the old one is read first,
  so a cycle that runs across the shift change stays one cycle.
- **Cycles:** a cycle runs from the row where `CycleBitColumn` goes 0 -> 1 up to
  the row where it goes back to 0.
- **Cycle files:** `<CycleFolder>/yyyyMMdd_HHmmss_<recipe>.txt`, named after the
  cycle start (from the `(X)` timestamp) and the recipe in `RecipeColumn`. They
  hold only the `Columns` you list, under their `Header`, tab-separated, with the
  values copied exactly as logged. Rows are appended while the cycle runs.
- **Database** (when `ConnectionString` is set), PostgreSQL or SQL Server: a
  row is added to `ml.cycle_metadata` when a cycle starts (`end_time` = `start_time`,
  `actual_cycle_time_seconds` empty) and completed when it ends.
  `set_cycle_time` is the recipe's `master.item_master.cycle_time`
  (`item_code` = recipe, `local_equipment_id` = `MachineId`); `bootstrap_flag`
  is 0; `cycle_filename` is the file's full path. If the database is down, the
  writes wait and are retried every 10 seconds.
- **Start and stop:** at start-up the rows already in the current file are skipped
  and the first cycle is the next 0 -> 1, because a cycle in progress would be
  incomplete. Stopping the program during a cycle removes that cycle's file and
  database row; its rows are still in the shift file.

## Settings (`appsettings.json` next to the program)

```json
{
  "Extractor": {
    "PollSeconds": 1,
    "Database": {
      "Provider": "SqlServer",
      "ConnectionString": "Server=localhost;Database=SmartGatePlus;User Id=sa;Password=...;TrustServerCertificate=True",
      "PlantId": 1
    },
    "Equipment": [
      {
        "Name": "PCP001",
        "ShiftFolder": "C:\\SmartOPCLogger\\Output\\Curing\\PCP001",
        "CycleFolder": "",
        "CycleBitColumn": "ch1(Y)",
        "RecipeColumn": "ch15(Y)",
        "MachineId": 101,
        "Columns": [
          { "Column": "ch17(Y)", "Header": "Platen temperature" },
          { "Column": "ch27(Y)", "Header": "Pressure" }
        ]
      }
    ]
  }
}
```

| Setting | Meaning |
|---|---|
| `PollSeconds` | how often the shift files are checked |
| `Database:Provider` | `PostgreSQL` or `SqlServer` |
| `Database:ConnectionString` | connection string for that database; leave empty to write cycle files only |
| `Database:PlantId` | `plant_id` of the rows and of the set-cycle-time lookup |
| `Name` | equipment name, used in the log |
| `ShiftFolder` | folder of this equipment's shift files |
| `CycleFolder` | where the cycle files go; empty means `ShiftFolder\Cycles` |
| `CycleBitColumn` | shift-file column of the cycle bit (header text, e.g. `ch1(Y)`) |
| `RecipeColumn` | shift-file column with the recipe name; empty for none |
| `MachineId` | `local_equipment_id` stored as `machine_id`; 0 writes no database rows |
| `Columns` | the cycle-file columns in order: `Column` is the shift-file header, `Header` the name in the cycle file (empty keeps the shift-file header) |

Connection strings:

- SQL Server, SQL login: `Server=localhost;Database=SmartGatePlus;User Id=sa;Password=...;TrustServerCertificate=True`
- SQL Server, Windows login: `Server=localhost;Database=SmartGatePlus;Integrated Security=True;TrustServerCertificate=True`
  (as a service, the service account needs access; set it with `sc config ... obj=`)
- Named instance: `Server=localhost\SQLEXPRESS;...`
- PostgreSQL: `Host=localhost;Port=5432;Database=smart_gate_plus;Username=postgres;Password=...`

Both use the same table, `ml.cycle_metadata`, and fill only the columns it has
(`datetime`/`bit`/`float` on SQL Server, `timestamp`/`smallint`/`double precision`
on PostgreSQL). The set cycle time is read from `master.item_master` in the same
database; if that table is not there, cycles are recorded with 0.

Add one block to `Equipment` per equipment. Columns are found by their header
text in each shift file, so their position may differ between files. A missing
column is reported in the log and written as `null`.

## Build and run on the server

Build once (on any machine with the .NET 8 SDK):

```
dotnet publish tools/CycleExtractor -c Release -r win-x64 --self-contained -o C:\SGP\CycleExtractor
```

Edit `C:\SGP\CycleExtractor\appsettings.json`, then try it in a console window:

```
C:\SGP\CycleExtractor\CycleExtractor.exe
```

It logs each cycle start and end; stop it with Ctrl+C. To run it permanently as
a Windows service (from an administrator prompt):

```
sc create "SGP Cycle Extractor" binPath= "C:\SGP\CycleExtractor\CycleExtractor.exe" start= auto
sc start "SGP Cycle Extractor"
```

Settings changes take effect after a restart (`sc stop` / `sc start`). As a
service, its messages go to the Windows Event Log (Application).
