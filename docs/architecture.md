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
| 4.0, 5.0 | 5.0.5 |

Two more engines are only used through their `gbak`, 1.5.6 and 2.0.7. They are 32-bit, which no worker could load.

Workers use Firebird's C API through `Firebird/Isc.cs`. A connection has character set NONE, so text arrives as the
bytes that are stored and nothing converts it on the way.

`FirebirdEnvironment` gives each process its engine and temporary folder. It leaves the lock folder at Firebird's
default: its shared memory has machine-wide names, and a private folder fails while another Firebird program runs.

## The steps of an upgrade

`Upgrading/Upgrader.cs` runs them; `Session` holds the source, the target and the temporary folder.

1. **Copy.** The header page is read without an engine (`HeaderPage`), and unsafe files are refused. The working copy is
   marked read-only. A source on a server is not copied. `WorkArea` works next to the result, or in the user's temporary
   folder when Firebird cannot work there: on a network share, under a very long path, or with letters outside the code
   page of this Windows.
   A database split over several files is joined into one working copy (`HeaderPage.Join`): every file but the first loses
   its own header page, and the first no longer names another.
   A backup is restored here instead (`Session.TakeFile`), by the oldest engine that reads its format. For all formats
   before 2.1 that is 2.0: it accepts names in an unknown character set, which every later `gbak` refuses even with its
   own option for them. A 1.x database is backed up by 1.5 and restored by 2.0, and the rows of each table are counted on
   both sides.
2. **Read.** `FingerprintReader` hashes every row (SHA-256) and adds the hashes up per table, so row order does not
   matter. For the same reason several readers can share one large table, each taking the rows whose number ends in its
   part of a byte. `ObjectReader` reads all structure from the system tables. Text in a wrong character set is then corrected in
   the working copy (see below), and the fingerprint has the corrected text to compare with.
3. **Check.** `Checker` looks for known problems, restores an empty copy in the new version and compiles all stored code
   there (`Compiler`). `KeyCheck` then looks for rows that break a unique or foreign key, without using the indexes: a
   damaged index is how such rows come to exist. `RuleCheck` looks for rows that break a CHECK, which are only mentioned.
4. **Convert.** The source's `gbak` writes a backup and the target's restores it at the same time, under the old owner's
   name (`Tool.RunJoined`), so no backup file takes up space. The restoring one knows by itself when it has everything;
   the other is not waited for, because the `gbak` of 2.5 takes three seconds to end. The empty copy of step 3 is made
   the same way. Rows are written by one writer: with several (`-par`) they end up in another order, and programs that
   read without ORDER BY show that. The 5.0 engine does build indexes with several (`ParallelWorkers`).
5. **Repair.** For 4.0 and later, the functions of ib_udf and fbudf are replaced (see below). Indexes that needed them
   are built.
6. **Verify.** The result is read the same way and `Comparer` compares. What is not known to be harmless is an error.
   Only then does the file get its final name. On another disk it is copied under a temporary name first, and compared.

What is compared: every row, generators and the counters of identity columns, and every column that a system table has in
both versions, compiled code included. A restore copies compiled code byte for byte, and `LegacyFunctions` turns its own
changes back before comparing. What belongs to the engine is told by its system flag, not by its name.
Computed columns are calculated and compared. On a server that could change the original, because raising a generator is
never undone: `SideEffects` finds the columns and CHECK rules that can do it, and those do not run there.
Between two files the views are opened and compared too, each for at most ten seconds. A difference there is a remark
and not an error, since nothing in a view is stored. A view can run code, so the result is marked read-only until the
comparison is over.
`ComparerTests` changes each of these things one at a time and expects it to be noticed.

## Text without a character set

Before 2.1 a program could store any bytes as a name, a comment, code or text. `gbak` has options for this, but they
convert what was right as well, know only UNICODE_FSS columns, forget the comment on the database, and leave the old
names in compiled code. So for files from 2.0 to 2.5 the working copy is corrected before `gbak` sees it. The 2.5 engine
still lets system tables be written.

- `NameRepair` corrects names, comments, source and the names inside compiled code. The engine refuses to change what
  belongs to a constraint, a generator's name or a permission, so those are taken off and put back.
- `TableTextRepair` corrects rows. Triggers are switched off meanwhile. The indexes of those tables too, because the
  engine works out keys for the old text and fails; the new Firebird builds them.
- `ColumnRepair` changes how columns are declared, not their rows, where the old version let in what the new one refuses:
  columns in ASCII lose their character set when some hold accented letters, and columns in UNICODE_FSS become as long as
  their longest text, because before 4.0 only the bytes counted. That happens before `TableTextRepair`, whose text takes
  more bytes, and pages get larger when an index key needs it. Keys are taken off meanwhile. `Comparer` expects exactly
  these differences and notes them. On request (`--empty-library-columns`) it also takes out formulas that need a library
  that is not here. Firebird opens no table with such a column. The column keeps its type, `Session.Emptied` has the
  commands that bring the formula back, and all that follows sees a database without the problem.
- `SplitLetters` deals with letters beyond the first 65,536, such as emoji. When Firebird converts text to UNICODE_FSS it
  stores them as two halves, and then no `gbak` restores them. They are made whole in the working copy, of every version,
  and the new Firebird stores them once more after the restore, which splits them again. The bytes end up the same.
- `CollationRepair` takes the Unicode collations over to the ICU library that is here. A database notes the version it was
  made with, on Linux often another, and the engine then reads no table that uses them. `FingerprintReader` tries each one
  before it reads rows. From 3.0 on it does what `gfix -icu` does, without starting a trigger.
- A source on a server is never written to. There `gbak`'s options are used.
- Text in tables can have another character set for each table and column (`TextCharsets`). A character set in which some
  of the bytes mean nothing is refused, because the result would hold invisible control characters.

## Damage

A damaged database shows itself in many ways: an error number, a crash of the engine, or nonsense in the header.
`FirebirdException.IsDamage` knows the numbers, and `WorkerProcess` turns a crash into the same advice. Every table that
cannot be read is named, not only the first (`Fingerprint.UnreadableTables`), and nothing is converted then. Two reasons
are no damage and have their own advice: dates that no calendar has (`ImpossibleDates`), and text whose column got another
character set later (`UnreadableText`). `RandomTests` damages pages at random and expects either a refusal or an identical
result.

## Old library functions

Firebird 4.0 has no ib_udf and fbudf. `LegacyFunctions` replaces their functions in three ways:

- **Functions in SQL** for nearly all of them, whatever name the database gave them. They keep the declared types and
  follow the library's source, because code such as `MOD(A, B) / 2` depends on that: they count bytes, take NULL for 0 or
  empty text unless the function was declared with `NULL`, and round as the library did. `ProblemTests` compares them
  with the libraries themselves, which the 2.5 engine still has.
- **Firebird's own script** (`udf_replace.sql`) for the few that are left, such as `DOW`, whose answer depends on the
  language of the server. The script is limited to these two libraries, because it goes by name alone and would also
  replace another vendor's `TRUNCATE`. For the others it is not good enough: its `ROUND(0.4999)` is 1, its `TRUNCATE(0)`
  is -1, and its texts end after 255 characters.
- **The built-in function** for plain mathematics, such as `SIN` and `SQRT`. Stored code still calls the declared
  function, and SQL cannot name the built-in one beside it. So the calls are changed in the backup on its way, one byte
  each, and the declaration is dropped. Firebird refuses the drop when a call was missed, and the user is told.

A function of any other library stays as it is, and nothing here can call it. Firebird does not even open a table with a
computed column that needs one, and refuses every query for which it looks at an index that does. So `ObjectReader` follows
`RDB$DEPENDENCIES` from each function, also through stored functions and packages, and `Checker` names such columns and
indexes before anything is converted (`Fingerprint.HasIndexWithoutLibrary`, `PluginColumns`).

## Rules that must hold

- The source is opened for reading only, and never by an engine.
- Everything unfinished is in one temporary folder, which is removed when the run ends. A run that is killed cannot do
  that, so the next one does: each folder has a file `in-use` that its run holds open, and only a folder whose file
  nobody holds is removed (`WorkArea.RemoveLeftovers`).
- Between two files, that folder also has a save point (`SavePoint`), written before and after the conversion, once the
  databases it tells about are on the disk. The next run of the same upgrade goes on from there. Its key has the size and
  time of the source, the versions and the character sets, so nothing else can use it. It never holds a password, and the
  comparison never relies on it.
- Whatever this program starts ends with it, also when it is killed (`Running`, with a Windows job). A `gbak` would
  otherwise go on writing.
- Firebird's tools get NUL as their input (`Tool`). When a backup ends too early or a disk is full, `gbak` asks for the
  next disk, and with any other input it asks on a console that nobody sees, and waits for ever.
- `gbak` runs with `-k`, or it would write the shadow of the original again, where the original has it.
- An existing database is never replaced. On a server, only a database that this run's `gbak` said it created is removed.
- Database triggers, such as one on connect, do not run. Firebird allows skipping them to the owner and SYSDBA only, so
  they do run when someone else checks or compares a database on a server.
- "Identical" is only said when the comparison ran and found nothing.
- An engine that uses neither processor nor disk for five minutes is mentioned, and never stopped: with a server, the
  work may be done elsewhere.
- Passwords go to child processes through the environment or standard input, never on a command line.

## Limits

- Rows are streamed, and binary blobs are hashed in pieces, so memory does not grow with the table. A single text blob in
  UTF8 or UNICODE_FSS is held in memory while it is checked.
- A result on a server is not marked read-only when the source was.
- A server source must be quiet during the run: it is read and backed up in separate transactions.
