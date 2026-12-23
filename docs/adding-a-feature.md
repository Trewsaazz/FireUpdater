# Adding a feature

## A new check

1. Make the database that shows the problem: SQL in `tests/fixtures/sql/` when it needs a real 2.0 engine
   (`eng/make-fixtures.ps1`), otherwise in the test itself with `TestFolder.Sql`.
2. Write the failing test in `ProblemTests`.
3. Add the check to `Upgrading/Checker.cs`. Choose the kind: `Blocks` when the upgrade would fail or lose something,
   `NeedsAnswer` when only the user can know, `Automatic` when it is repaired, `Attention` for the rest.
4. Say what is wrong, where, and what to do. The screen and the report show it without further work.

## Something new to read from a database

Add a `WorkerTask`, its method in `WorkerTasks.cs`, and call it with `Session.Run` or `Session.Source`. Never load an
engine in the main process.

## A new Firebird version

1. Add the kit to `eng/fetch-engines.ps1`, and the version to `Engine.cs`.
2. Add its on-disk structure to `HeaderPage.cs`, from `src/jrd/ods.h`.
3. Add it to the test targets and run everything. New system columns only need work when `Comparer` reports them.

## A difference that is harmless

Add it to `Comparer` as narrowly as possible, with the reason, and add a case to `VerifyTests` that proves the real
difference next to it is still caught.

## Before you finish

Run the tests that concern the change while working, and `./eng/run-tests.ps1` once at the end.
