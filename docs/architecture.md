# Architecture

FireUpdater is one C# program. Firebird's own tools do the conversion (`gbak`); FireUpdater finds the problems that
make them fail, repairs what can be repaired, and proves the result.

## One engine per process

A Firebird engine can be loaded once per process, and each on-disk format needs its own engine. So the program starts
itself again as `fireupdater __worker` for every task inside a database. The request goes in as one line of JSON, and
progress and the result come back as lines of JSON (`Workers/`). A worker ends itself with a kill, because the 2.5
engine takes three seconds to shut down.

| Database | Engine that reads it |
| --- | --- |
| 2.0, 2.1, 2.5 | 2.5.9 embedded |
| 3.0 | 3.0.14 |
| 4.0, 5.0 | 5.0.4 |

Workers use Firebird's C API through `Firebird/Isc.cs`. A connection has character set NONE, so text arrives as the
bytes that are stored and nothing converts it on the way.

`FirebirdEnvironment` gives each process its engine and temporary folder. It leaves the lock folder at Firebird's
default: its shared memory has machine-wide names, and a private folder fails while another Firebird program runs.

## The steps of an upgrade

`Upgrading/Upgrader.cs` runs them; `Session` holds the source, the target and the temporary folder.

1. **Copy.** The header page is read without an engine (`HeaderPage`), and unsafe files are refused. The working copy is
   marked read-only. A source on a server is not copied.
2. **Read.** `FingerprintReader` hashes every row (SHA-256) and adds the hashes up per table, so row order does not
   matter. `ObjectReader` reads all structure from the system tables.
3. **Check.** `Checker` looks for known problems, restores an empty copy in the new version and compiles all stored code
   there (`Compiler`).
4. **Back up** with the source's `gbak`, and **restore** with the target's, under the old owner's name.
5. **Repair.** For 4.0 and later, the functions of ib_udf and fbudf are replaced (see below). Indexes that needed them
   are built.
6. **Verify.** The result is read the same way and `Comparer` compares. What is not known to be harmless is an error.
   Only then does the file get its final name.

## Old library functions

Firebird 4.0 has no ib_udf and fbudf. `LegacyFunctions` replaces their functions in three ways:

- **Firebird's own script** (`udf_replace.sql`), limited to these two libraries. It goes by name alone, and would also
  replace another vendor's `TRUNCATE`.
- **Functions in SQL** for what the script skips and for functions with another name, such as `ABS`, `MOD` and `LPAD`.
  They keep the declared types and follow the library's source, because code such as `MOD(A, B) / 2` depends on that.
- **The built-in function** for plain mathematics, such as `SIN` and `SQRT`. Stored code still calls the declared
  function, and SQL cannot name the built-in one beside it. So the calls are changed in the temporary backup, one byte
  each, and the declaration is dropped. Firebird refuses the drop when a call was missed, and the user is told.

## Rules that must hold

- The source is opened for reading only, and never by an engine.
- Everything unfinished is in one temporary folder, which is removed however the run ends.
- An existing database is never replaced. On a server, only a database that this run's `gbak` said it created is removed.
- "Identical" is only said when the comparison ran and found nothing.
- Passwords go to child processes through the environment or standard input, never on a command line.

## Limits

- Rows are streamed, and binary blobs are hashed in pieces, so memory does not grow with the table. A single text blob in
  UTF8 or UNICODE_FSS is held in memory while it is checked.
- A result on a server is not marked read-only when the source was.
- A server source must be quiet during the run: it is read and backed up in separate transactions.
