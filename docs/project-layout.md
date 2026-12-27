# Project layout

| Path | What is there |
| --- | --- |
| `src/FireUpdater/Program.cs` | Entry point: worker, guided screen or command |
| `src/FireUpdater/HeaderPage.cs`, `BackupFile.cs`, `Engine.cs`, `Tool.cs` | Header of a database or backup, engine versions, running gbak, gfix and isql |
| `src/FireUpdater/Running.cs` | Ending programs together with this one, noticing one that does nothing, keeping the computer awake |
| `src/FireUpdater/Firebird/` | C API, connections, text repair, SQL quoting |
| `src/FireUpdater/Workers/` | The worker protocol and every task that runs inside a database |
| `src/FireUpdater/Verify/` | Reading and comparing databases |
| `src/FireUpdater/Upgrading/` | The upgrade steps, the checks, the users script, and the help with a new server (`ServerSettings`, `ConnectionTest`) |
| `src/FireUpdater/Terminal/` | Banner, guided screen, commands, folders, progress as text and as JSON |
| `src/FireUpdater/Reporting/` | HTML and JSON report, the report of a folder, the support file, and the log of unexpected errors |
| `tests/FireUpdater.Tests/` | Tests, against real engines and real servers |
| `tests/fixtures/` | Databases made by real Firebird 1.5, 2.0, 2.1 and 2.5, and the SQL or script they come from |
| `eng/fetch-engines.ps1` | Downloads the Firebird kits by pinned hash, and lists the files that the program checks before it uses an engine. The build runs it |
| `eng/download.ps1` | The download step of the other scripts, with retries |
| `eng/make-fixtures.ps1` | Rebuilds the fixtures |
| `eng/run-tests.ps1`, `eng/package.ps1` | Tests and the release zip |
| `eng/check-kits.ps1` | Tells when Firebird has a newer kit than the pinned one |
| `.github/workflows/` | `build` on every push, `nightly` with more random databases, `weekly` with `check-kits.ps1`. A `v*` tag makes a draft release |
| `third_party/` | Downloaded kits and assembled engines. Not in git |
