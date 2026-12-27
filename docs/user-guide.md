# User guide

FireUpdater makes a new copy of a Firebird database in a newer version, and compares every row of the two. It
upgrades databases from Firebird 1.0 to 4.0, and backups made by `gbak`, to 3.0, 4.0 or 5.0. Your original is only read.

It runs on 64-bit Windows. Firebird does not have to be installed.

## The quick way

Double-click `fireupdater.exe`, or drag a database file onto it. It asks for the version and where the new database
goes, shows what it found, and asks before it starts. It can also upgrade a folder or a database on a server, move the
users of an old server, and find out why a program cannot sign in.

The new database is saved next to the old one, as `sales.fb50.fdb` for `sales.fdb`. A report goes with it.

**When Windows says it "protected your PC":** the program is not signed, and Windows marks what a browser downloads.
Right-click the zip, choose Properties, tick Unblock, and only then unpack it. Or choose "More info" and "Run anyway".
Started from a terminal, Windows does not ask.

**When the power fails or the program is killed:** start the same upgrade again. It goes on from the last large step that
was finished, as long as the original has not changed. The comparison always runs in full.

## Before you start

- **A database in several files** is upgraded by giving the first one. Keep the others in the same folder. The new
  database is one file.
- **Close the programs that use the database,** or upgrade it through its server (see below).
- **Have free space** for about two and a half times the size of the database. With `--work` on another disk, the disk
  of the result needs one and a half times.
- **Keep the original** until your programs have worked with the new database for a while.

## Commands

| Command | What it does |
| --- | --- |
| `fireupdater check sales.fdb --to 5.0` | Lists what would go wrong. Creates nothing |
| `fireupdater upgrade sales.fdb --to 5.0` | Upgrades and compares |
| `fireupdater upgrade sales.fbk --to 5.0` | The same from a backup |
| `fireupdater upgrade D:\databases --to 5.0` | Does this for every database in the folder. Run it again to continue |
| `fireupdater verify old.fdb new.fdb` | Compares two databases of any version |
| `fireupdater users security2.fdb` | Makes a script with the old server's users, from a copy of its security database |
| `fireupdater users oldserver:C:\data\sales.fdb` | The same from the running server. Any database on it will do |
| `fireupdater settings "C:\Program Files\Firebird\Firebird_2_5"` | Shows which aliases and settings of the old server the new one needs |
| `fireupdater test newserver:sales --user MARIA` | Signs in as a program would, with a new and an old client library, and explains what is in the way |
| `fireupdater support sales.fdb` | Checks the database and writes a file for a bug report: versions, steps and messages, without names, rows or passwords |

Add `--help` to a command for its options. The common ones are `--out` for another name or folder, and `--work` for
temporary files on another disk. `check` also says roughly how long the upgrade takes on this computer.

The Firebird in the program is 5.0.5, 4.0.7 or 3.0.14, and `--to 5.0.5` works too. The new database is the same for every
5.0.x server. For the same reason a database that is 5.0 already needs no upgrade: to go from 5.0.1 to 5.0.5, install the
new server and keep the file.

## A whole folder

Databases are found by what is in the file, so their names do not matter. Backups are skipped. Drag the folder onto
`fireupdater.exe` and it checks every database first and asks all its questions, so that the long work needs nobody. The
command never asks: a database with a question is left for later, and the others are done. At the end there is one report
for the folder, `fireupdater.report.html`, with a link to that of each database.

When `sales.fdb` and `sales.gdb` are in one folder, the second result is called `sales.gdb.fb50.fdb`.

## Backups, and Firebird 1.x

A backup is known by its content, whatever its name. The old Firebird restores it first, and the comparison starts from
there: what the backup itself left out cannot be noticed.

No Firebird after 1.5 opens a 1.x or InterBase 6 database. FireUpdater backs it up with 1.5, restores that with 2.0,
and checks that every table has the same number of rows. The full comparison starts from there. For an older InterBase,
make a backup with its own `gbak` and give that.

A 1.x database cannot be read through its server. Copy the file while the server is stopped, or make a backup with the
server's own `gbak`. Only `fireupdater users` works with a running 1.x server.

## Databases on a server

Write the server before the path. Add the port when it is not 3050.

```
fireupdater upgrade oldserver:C:\data\sales.fdb --out D:\new\sales.fdb
fireupdater upgrade oldserver/3051:C:\data\sales.fdb --out newserver:D:\data\sales.fdb
```

FireUpdater asks for the passwords. In a script, set `FIREUPDATER_PASSWORD` for the source and
`FIREUPDATER_TO_PASSWORD` for the target. `--user` and `--to-user` change the user from SYSDBA.

A database that is locked for `nbackup` can be read this way too, with everything that was changed since. An encrypted
database can only be read this way, because its server has the key. The new database is **not encrypted**, and
neither are the temporary files: encrypt it again on the new server.

Do this when nobody is working. A change made during the upgrade makes the comparison fail, and FireUpdater says what was
changed. To try it while people work, make a backup with that server's `gbak`, and upgrade the backup.

Some old text can only be repaired in a copy of the file: emoji in columns of character set UNICODE_FSS, accented letters in
ASCII columns, text longer than its column, and an answer for single columns. When the program says so, stop the old server
and copy the database file, or make a backup with that server's `gbak`, and upgrade the copy or the backup.

A connection that cannot be made is tried once more. If one breaks later, or a server stops, the run ends and says so. The old database is unchanged. An incomplete new one
that could not be removed any more is named, so that it can be deleted on the server.

## When it stops

**"Text was stored without a character set."** Old versions let programs store names, comments and code without
saying in which character set. FireUpdater shows a sample in several character sets: pick the one that reads
correctly. On the command line, use `--names-charset WIN1252`, or `--text-charset` for text in tables. A wrong choice
changes accented letters, so look at the sample.

Text in tables can come from several systems. Then give tables or columns their own:
`--text-charset "WIN1252;LOG.NOTE=DOS850"` reads the column `NOTE` of `LOG` as DOS850 and all other wrong text as WIN1252.
The guided screen can ask for each column.

Only text that is wrong is changed; the report says how much. On a server Firebird's own repair is used, which knows
fewer cases. When it is not enough, FireUpdater asks you to copy the database file and upgrade that.

**"Must not be empty, but rows have no value."** The database breaks its own rule. The message lists the rows. Give
them a value in the original and run the upgrade again.

**"Has several rows with the same ..., which must be unique",** or rows that point to something that does not exist. A
damaged index in the old database let them in. Correct the rows in the original and run the upgrade again.

**"Columns are calculated with a library that is not here."** Firebird does not even open such a table without the library
(a UDF, such as those of FreeAdhocUDF). With `--empty-library-columns`, or "Yes" on the guided screen, these columns are
NULL in the new database. Everything else is there and is compared. The report has the commands that bring the formulas back,
once a 64-bit version of the library is installed on the new server. This works for files and backups of 2.x. For 3.0 and
later, and for a database on a server, remove the columns on the old server first.

**"Transactions were prepared, but never finished."** A change over two databases at once was cut off halfway. The
message says how to keep or undo it with the old Firebird's `gfix`.

**"Firebird waited for another program on this computer."** All Firebird programs of a computer tell each other about new
databases. One of them is frozen or was ended by force. Close it, or restart the Firebird service or the computer. It can
also happen while programs of two releases of one version start and end side by side, such as 4.0.0 and 4.0.7.

**"The database file is damaged",** or tables have rows that cannot be read. The message names every such table. Repair is
a decision for a person, because it can lose rows. Look for an older backup first, or start with Firebird's own
`gfix -validate` on a copy.

**"Text that no longer fits its character set."** A column was given another character set, such as UTF8, while it held old
text, by a domain or in the system tables. No Firebird can read those rows, but nothing is damaged. The message has the
statements that take the character set away again. After that, upgrade.

**"The Unicode collations of this database belong to another version of the ICU library."** Only for a database on a server.
It came there from another computer, and nothing is damaged. The message says what to do. Files are adapted in the copy.

**"This database sorts by the rules of a language."** It has collations made with `LOCALE=`, on Linux. Firebird 2.5 and 3.0 for
Windows know no languages, so let FireUpdater read it through its own server: `fireupdater upgrade SERVER:DATABASE`.

**"Dates outside the years 1 to 9999."** Firebird 1.x and 2.0 stored them, mostly after a sum that went wrong, and no
later version reads them. The message names the columns. Correct or empty those rows in the original.

**"Not identical."** The result is kept as `sales.fb50.not-identical.fdb` so that it can be examined. Do not use it.
The report says which tables and columns differ.

## After the upgrade

The report lists what applies to your database. These come up most:

- **Users are not in the database.** Move them with `fireupdater users`. It makes new passwords, or keeps the old ones
  with `--keep-passwords`, for which it needs the security database: a running server does not give out passwords. The
  script also has the comments and extra attributes of accounts, who may create databases, and mappings. It says how to
  run it. Keep it private. A database of 3.0 or later that is its own security database (`SecurityDatabase` in
  `databases.conf`) does have its users: they come along with their passwords.
- **Old library functions.** Firebird 4.0 and later no longer have `ib_udf` and `fbudf`. Their functions are replaced by
  ones that give the same answers, also for amounts that are rounded. Only mathematics such as `SIN` and `BIN_AND` give
  NULL for NULL now, where the library calculated with 0. The report names the ones your database has.
- **A Linux server** may have another version of the ICU library than the one the new database was made with. If it says that
  a collation "is not installed", run `gfix -icu DATABASE` there once. When FireUpdater writes straight to that server, as in
  `--out linuxserver:/data/sales.fdb`, this is not needed.
- **Functions from other vendors** need a 64-bit version of their library on the new server. Firebird does not open a table
  with a computed column that calls one while the library is missing, and cannot build an index on one. The check names
  these columns and indexes. Remove them on the old server first, and add them again on the new one.
- **Names with accents, from Firebird 2.0 or older.** Such a name could only be used by programs that connect without a
  character set. In the new database it is the other way round, and those programs stop with "Cannot transliterate
  character between character sets". Let them connect with the character set that you chose for the names, such as
  `WIN1252`. The report lists the names.
- **Text in tables that was corrected.** The same goes for programs that wrote it without a character set. They would now
  show two wrong characters for each accented letter, and stop with "Malformed string" when they write one. Let them
  connect with the character set that you chose for the text. The report lists the columns.
- **Columns in ASCII with accented letters.** Old versions stored such letters there, and Firebird 3.0 and later refuse
  them. If your database has any, its ASCII columns get no character set (`NONE`) in the new one: every byte stays, and
  programs read and write as before. Procedures with a variable in ASCII have to be changed by hand.
- **Text longer than its column.** Before 4.0, a column in `UNICODE_FSS` took up to three times as many letters as it was
  declared for. Newer versions refuse such a text. Coming from 2.5 or older, these columns become as long as their longest
  text. Coming from 3.0, or from a server, the check tells you which columns to make longer first.
- **Reserved words.** A column named `OFFSET` or `BOOLEAN` still works, but SQL must write it in double quotes.
- **Times with a time zone** are the same moment as before. The new server may know newer rules, as for Canada and Morocco
  since 2026, and then shows another local time for dates after the change.
- **Old programs** may need a newer Firebird client library, or the old login method switched on at the server.
  `fireupdater test` tells which of the two, and what to write where. Since 4.0, `CURRENT_TIMESTAMP`, `CURRENT_TIME` and
  sums of `BIGINT` or `NUMERIC(18,2)` have types that old programs do not know. `DataTypeCompatibility = 2.5` (or `3.0`)
  for the database, in the server's `databases.conf`, gives them the old ones.
- **A shadow,** the live second copy of a database, is not made again. Create it on the new server with `CREATE SHADOW`.
- **The owner.** A new file keeps the old owner. On a server, the new database belongs to the user of `--to-user`.
- **Aliases and settings** are in the files of the old server. `fireupdater settings` turns them into text for the new
  one, and leaves out what no longer exists.
- **External table files** are outside the database, and have to be copied by hand. The report names each file.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Done, and identical |
| 1 | Failed. Nothing was left behind |
| 3 | Something must be fixed or answered first |
| 4 | Not identical |
| 130 | Stopped with Ctrl+C. Nothing was left behind |

For a folder, the code is that of its worst database.

## For other programs

With `--json`, `check`, `upgrade` and `verify` print one JSON object per line and nothing else:

| Line | When |
| --- | --- |
| `{"step":"Convert"}` | A step begins |
| `{"step":"Verify","detail":"SALES, 40,000","done":0.38}` | At most twice a second. `done` goes from 0 to 1, and 0 means that nobody can tell |
| `{"step":"Verify","summary":"..."}` | A step ends |
| `{"result":{...},"report":"...","code":0}` | The end. `result` is what the JSON report has |
| `{"error":"...","advice":"...","code":1}` | It failed |

A problem that needs an answer has a `question`: the `option` to run it again with, and in `previews` how the text reads
in each character set. A folder run prints `{"database":"..."}` before each one, and ends with a list of all.
