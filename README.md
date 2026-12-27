# FireUpdater

A Windows command-line tool that upgrades whole Firebird databases, from Firebird **1.0, 1.5, 2.0, 2.1, 2.5, 3.0 or 4.0** to
**3.0, 4.0 or 5.0** (3.0.14, 4.0.7 and 5.0.5 are included). It makes a new database next to the old one, compares every row of the two, and tells you whether
they are identical. The original is only read.

```
fireupdater                                             guided, no knowledge needed
fireupdater check sales.fdb --to 5.0                    what would go wrong
fireupdater upgrade sales.fdb --to 5.0                  one file
fireupdater upgrade D:\databases --to 5.0               a whole folder
fireupdater upgrade oldserver:C:\data\sales.fdb --out newserver:D:\data\sales.fdb
fireupdater verify old.fdb new.fdb                      compare any two databases
fireupdater users security2.fdb                         move the user accounts
```

You can also drag a database file onto `fireupdater.exe`. Nothing has to be installed: the Firebird engines are
included. How to use it is in the [user guide](docs/user-guide.md).

## What it does beyond gbak

- Finds text that was stored without a character set, and shows how it reads in each one before you choose. It then
  corrects only what is wrong, also in table names, keys and compiled code, where `gbak`'s own repair gives up.
- Replaces the functions of the old `ib_udf` and `fbudf` libraries, which Firebird 4.0 no longer has.
- Compiles all stored code in the new version and lists what can no longer be edited, and the new reserved words.
- Names the rows that break the database's own rules, and the tables that are damaged.
- Compares every row, blob, generator and definition afterwards. It only says "identical" when that ran and matched.

## Things to take into account

**Before**

- Close the programs that use the database. A file in use is refused, because a copy could be damaged. To upgrade
  through the server instead, do it when nobody is working: a change during the run makes the comparison fail.
- Free space needed: about two and a half times the size of the database. `--work` puts temporary files on another
  disk.
- If it asks for a character set, look at the samples. A wrong answer changes accented letters for good in the new
  database, and nothing can detect that afterwards. There is one answer for all names. Text in
  tables can have another one for each table and column.
- Prefer upgrading the file over upgrading through a server when old text needs repair. Most of it can only be corrected
  in a copy of the file, and FireUpdater says so when it matters.
- A database of Firebird 1.x that is split over several files can only be upgraded from a backup.

**After**

- Try your programs with the new database before you retire the old one, and keep the original for a while. Identical
  data does not mean that a 15-year-old program accepts the new server: it may need a newer client library (`fbclient`),
  or the old login method switched on.
- Users and passwords are not in the database, unless it is its own security database, which is possible since 3.0.
  `fireupdater users` makes a script for them. The script contains passwords or hashes, so keep it private and delete it
  after use.
- Replaced library functions give the same answers as before. Only mathematics such as `SIN` and `BIN_AND` give NULL for
  NULL, where the library calculated with 0. The report names the ones a database has.
- Functions from other vendors' libraries cannot be converted. The report lists them and what uses them. Firebird does not
  even open a table with a computed column that needs a missing library; `--empty-library-columns` goes on without those.
- Aliases and server settings are outside the database: `fireupdater settings` shows what the new server needs, and
  `fireupdater test` tells why a program cannot sign in. The files of external tables are moved by hand.

**What it does not do**

- Go back to an older version, or read databases older than Firebird 1.0 and InterBase 6. Make a backup of those with
  their own `gbak`, and give that.
- Repair damaged databases. It stops and names the table, because repair can lose rows.
- Open an encrypted database file. Read it through its own server, or decrypt it there first. The new database is not
  encrypted.


**State of version 1.0**

- Tested with databases made by real Firebird 1.5, 2.0, 2.1, 2.5, 3.0 and 4.0 engines and on real servers
  of every version from 2.0, with every character set of Firebird, page sizes from 1 to 16 KB and both dialects. The largest had 10 million
  rows and 200,000 blobs (8 GB, from 2.5): 5 min 17 s, at most 515 MB of memory for all processes together. More than 700 randomly generated databases from 2.0 to 4.0 came out
  identical, also for Firebird's own tools, and so did production databases from 3.0. No production database from 2.0
  or 2.1 has been tried yet, so run `check` first and read what it finds.
- `fireupdater.exe` is not signed. Windows does not mind when it is started from a terminal, but can warn at a
  double-click. The [user guide](docs/user-guide.md#the-quick-way) says how to avoid that.

## Build and test

Needs Windows and the .NET 10 SDK. The first build downloads the official Firebird kits and checks their SHA-256.

```
dotnet build                 build
./eng/run-tests.ps1          all tests, against real engines and servers
./eng/package.ps1            the release zip, in artifacts/
```

- All project documents: [docs/README.md](docs/README.md)
- Rules for AI coding agents: [AGENTS.md](AGENTS.md)

## Licence

Free for everyone to use, change and share, also in paid work: the [MIT licence](LICENSE). The Firebird engines in the
release have their own licences, which are in it.
