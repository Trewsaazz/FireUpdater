# Project layout

| Path | What is there |
| --- | --- |
| `src/FireUpdater/Program.cs` | Entry point: worker, guided screen or command |
| `src/FireUpdater/HeaderPage.cs`, `Engine.cs`, `Tool.cs` | Database file header, engine versions, running gbak, gfix and isql |
| `src/FireUpdater/Firebird/` | C API, connections, text repair, SQL quoting |
| `src/FireUpdater/Workers/` | The worker protocol and every task that runs inside a database |
| `src/FireUpdater/Verify/` | Reading and comparing databases |
| `src/FireUpdater/Upgrading/` | The upgrade steps, the checks, and the users script |
| `src/FireUpdater/Terminal/` | Banner, guided screen, commands, progress |
| `src/FireUpdater/Reporting/` | HTML and JSON report |
| `tests/FireUpdater.Tests/` | Tests, against real engines and real servers |
| `tests/fixtures/` | Databases made by real Firebird 2.0 and 2.1, and the SQL they come from |
| `eng/fetch-engines.ps1` | Downloads the Firebird kits by pinned hash. The build runs it |
| `eng/make-fixtures.ps1` | Rebuilds the fixtures |
| `eng/run-tests.ps1`, `eng/package.ps1` | Tests and the release zip |
| `third_party/` | Downloaded kits and assembled engines. Not in git |
