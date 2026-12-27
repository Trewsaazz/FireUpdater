# FireUpdater roadmap

FireUpdater takes a Firebird database made by version 2.0 or later, upgrades it to the version you pick,
and proves that the data arrived intact. You give it a file or a server, and you get back a new database.
The original is never changed.

**Contents:** [Where things stand](#where-things-stand) · [What it looks like](#what-it-looks-like) ·
[What lossless means](#what-lossless-means) · [Already tested](#already-tested) ·
[Technical decisions](#technical-decisions) · [Safety rules](#safety-rules) · [Phases](#phases) ·
[After 1.0](#after-10) · [Later](#later) · [Difficulty](#difficulty) · [Open decisions](#open-decisions)

## Where things stand

- Version 1.0 is built: phases 0 to 6, and phase 7, except for the open boxes below.
- A review on 2026-12-26 read all the code and tried what looked wrong on small databases. It found mistakes, also in
  parts whose boxes are ticked. They are in [Phase 8](#phase-8-fix-what-the-review-found-l).
- **The goal after 1.0** is that people with an old Firebird database reach for this program first. That takes trust
  before features, so the order is: fix (8), test everything (9), then grow (10 to 13).
- **Next up:** Phase 8, starting with 8.1. At the same time, collect real databases from 2.0 and 2.1: so far only two
  production databases, both from 3.0, have been upgraded.

## What it looks like

Running `fireupdater` with no arguments opens the interactive screen:

```text
███████╗██╗██████╗ ███████╗
██╔════╝██║██╔══██╗██╔════╝
█████╗  ██║██████╔╝█████╗
██╔══╝  ██║██╔══██╗██╔══╝
██║     ██║██║  ██║███████╗
╚═╝     ╚═╝╚═╝  ╚═╝╚══════╝
██╗   ██╗██████╗ ██████╗  █████╗ ████████╗███████╗██████╗
██║   ██║██╔══██╗██╔══██╗██╔══██╗╚══██╔══╝██╔════╝██╔══██╗
██║   ██║██████╔╝██║  ██║███████║   ██║   █████╗  ██████╔╝
██║   ██║██╔═══╝ ██║  ██║██╔══██║   ██║   ██╔══╝  ██╔══██╗
╚██████╔╝██║     ██████╔╝██║  ██║   ██║   ███████╗██║  ██║
 ╚═════╝ ╚═╝     ╚═════╝ ╚═╝  ╚═╝   ╚═╝   ╚══════╝╚═╝  ╚═╝

  Upgrade a Firebird database. Your original is never changed.

  What do you want to upgrade?
  > A database file
    A database on a server
    A whole folder
```

- **Colour:** each word runs from burgundy `#B0274F` at the top (a lighter FireStudio burgundy, readable on
  black) through orange `#F3722C` to yellow `#FFD166` at the base, like a flame.
- **Entrance:** the letters light up once from the bottom row to the top, in under half a second. Any key
  skips it.
- **Fits everywhere:** the two words are stacked so the banner is 58 columns wide and fits an 80-column
  window. Narrower windows and consoles without Unicode get the plain word `FireUpdater`.
- **Stays out of the way:** no banner, colour or animation when a command is given, when output goes to a
  file, or when `NO_COLOR` is set (the banner then prints in one colour).

A finished upgrade, illustrated:

```text
  sales.fdb     Firebird 2.0 (ODS 11.0), 1.2 GB, WIN1252
  Upgrade to    Firebird 5.0

  Check         2 things to fix, both can be done automatically
  Convert       done
  Repair        6 old UDFs replaced, 1 index rebuilt
  Verify        84 tables, 3,120,448 rows, all identical

  Saved         sales.fb50.fdb
  Report        sales.fb50.report.html
```

The same thing without the screen, for scripts and scheduled jobs:

```text
fireupdater check   sales.fdb --to 5.0
fireupdater upgrade sales.fdb --to 5.0 --out D:\new\sales.fdb
fireupdater upgrade server/3050:C:\data\sales.fdb --user SYSDBA --to 5.0
fireupdater verify  sales.fdb D:\new\sales.fdb
```

## What lossless means

"Lossless" has to be a checkable promise, so this is what it covers:

| | Contents |
| --- | --- |
| **Must be identical** | Every row and every value in stored columns, byte for byte, including blobs; NULLs; generator values; tables, columns, domains, keys, constraints, indexes, views, triggers, procedures, exceptions, roles and grants; the SQL dialect |
| **Changed on purpose, and listed in the report** | Old UDFs replaced by built-in functions; text whose character set had to be repaired; names or code changed because a word became reserved |
| **Not inside the database file** | Users and passwords, external table files, third-party UDF libraries, server configuration. Reported, and handled where possible in Phase 6 |
| **Not kept, and harmless** | Page layout, old record versions, transaction numbers |

Computed columns are calculated, not stored. They are compared separately, and a difference is a warning.

If verification does not match, the tool says so, exits with an error and does not call the output upgraded.

## Already tested

Done by hand with the official 64-bit kits 2.5.9 and 5.0.4, on small databases created by a real
Firebird 2.0.7. These cover a handful of rows, not real customer data.

| Question | Result |
| --- | --- |
| Can the 2.5.9 engine read a 2.0 file (ODS 11.0)? | Yes, and it runs embedded, with no server installed |
| Can 5.0.4 restore that backup directly? | Yes. No stops at 3.0 or 4.0 are needed |
| Is the data the same? | Yes: accented WIN1252 text, a text blob, large and negative decimals, dates, 64-bit integers, the generator value and a computed column were identical |
| What does one `ñ` in a trigger comment do? | **The restore fails** with "Malformed string" and leaves a partial file. `-fix_fss_metadata WIN1252` fixes it, but only if you know the right character set |
| What does a procedure using a column named `over` do? | It restores and runs, but **can no longer be edited**: the word is now reserved. Nothing warns you |
| What do old UDFs do? | Tables open, views that use them fail. An index that uses one makes the restore **fail with the database offline** |
| Can the UDF case be repaired? | Yes: `gfix -online`, then Firebird's own `udf_replace.sql`, then reactivate the index |

So the plain path works, and ordinary old databases break it. That is why the check, repair and verify steps
are the product, and running `gbak` is the small part.

Not tested yet: remote servers, targets other than 5.0, sources other than 2.0, dialect 1, large databases.

## Technical decisions

**Stack: C# on .NET 10, Windows x64, Spectre.Console for the screen.** It matches the C# and tooling already
used in FireStudio and Cinder. The heavy work is done by Firebird's own tools, so a faster language would
gain little.

**Use Firebird's own `gbak`; never read or write the database format ourselves.** The engine that made the
data is the only trustworthy reader of it.

**Ship four engines side by side (2.5, 3.0, 4.0, 5.0).** Unpacked, 2.5.9 is about 14 MB, 3.0 is 44 MB and 5.0 is 68 MB
before trimming. They are downloaded at build time with pinned SHA-256 hashes, as FireStudio does, and
shipped with the tool, because database servers are often offline.

| Source | On-disk version | Engine that reads it |
| --- | --- | --- |
| Firebird 2.0, 2.1, 2.5 | ODS 11.0, 11.1, 11.2 | 2.5.9 |
| Firebird 3.0 | ODS 12.x | 3.0.14 |
| Firebird 4.0, 5.0 | ODS 13.0, 13.1 | 5.0.5 |

Targets for 1.0 are 3.0, 4.0 and 5.0 (decided 2026-12-23). The 4.0.7 kit is there only to create 4.0 targets. Upgrades only, no downgrades.
Files older than ODS 11.0 (InterBase, Firebird 1.x) are refused with a clear message.

**One engine per process.** Two Firebird client libraries in one process clash over configuration and
support files. The tool starts a copy of itself as a worker for each engine and reads the results back.

**Verification does not depend on row order.** The source worker and the target worker each read every row as
raw bytes, hash it, and add the hashes up per table. Equal row counts and equal sums mean equal tables,
without needing a primary key or a sort. Structure is compared from the system tables.

**Workers use Firebird's C API directly.** One set of declarations works with all four engines, 2.5 included, so no
.NET provider is needed.

## Safety rules

These hold in every phase:

1. The source is never modified. Opening a database can write to it, so the tool works on a copy.
2. A file that is in use is never copied, because the copy could be corrupt. The user is told to stop the
   server or use the server option.
3. Free disk space is checked first: room for the copy, the backup and the result.
4. The result is written under a temporary name and renamed only after verification passes.
5. An existing file is never overwritten.
6. Passwords are prompted for or read from an environment variable, and never logged or put on a command line.
7. Nothing is sent over the internet.

## Phases

Each phase ends with something usable. Sizes are relative: S, M, L, XL.

### Phase 0: Foundation (M)

- [x] Solution, tests, CI on Windows, and `architecture.md`, `project-layout.md`, `adding-a-feature.md`
- [x] Firebird kits downloaded by pinned hash (adapt FireStudio's `eng/Firebird.props` and `.targets`)
- [x] Script that builds fixture databases with real 2.0, 2.1, 2.5, 3.0, 4.0 and 5.0 engines (extend
      FireStudio's `make-test-databases.ps1`)
- [x] Trial: read a 2.0 file through the 2.5.9 engine from C#, with the .NET provider, else the C API
- [x] Trial: back up from a running 2.0 and 2.5 server over the network

**Done when** CI builds every fixture, and a C# worker prints every row of the 2.0 fixture.

### Phase 1: Upgrade a file (M)

- [x] Detect the version, dialect, page size and character set of a file
- [x] `fireupdater upgrade FILE --to VERSION`: copy, back up, restore, rename
- [x] Disk space check, file-in-use check, progress, Ctrl+C with cleanup, clear exit codes
- [x] The banner

**Done when** every clean fixture upgrades to every target above its own version, the source file's hash is
unchanged, and cancelling at any step leaves no output file.

### Phase 2: Prove it is lossless (L)

- [x] Row, blob and generator comparison for every table
- [x] Structure comparison: every object type listed under [What lossless means](#what-lossless-means)
- [x] `fireupdater verify A B`, and an HTML and JSON report
- [x] Upgrade fails if verification fails

**Done when** changing one byte, one NULL, one grant or one generator in a result is caught, and a table far
larger than memory verifies without memory growing.

### Phase 3: Survive real old databases (XL)

The hardest phase, and the reason to use this tool instead of `gbak`.

- [x] `fireupdater check`: list every problem before touching anything, without changing anything
- [x] Character sets: detect malformed text, suggest a character set, show a preview of the repaired text
      and let the user confirm. Never guess silently
- [x] Old UDFs: replace the standard ones with Firebird's script, list third-party ones with every object
      that uses them
- [x] Reserved words: compile all stored code on an empty copy of the target and list what no longer compiles
- [x] NULLs in NOT NULL columns: list the exact rows
- [x] Duplicate keys and broken foreign keys: list the exact rows, before the work starts (8.6)
- [x] Damaged databases: detect, explain and stop. Repair stays a manual decision
- [x] SQL dialect 1: keep the dialect, and warn about what changes
- [x] A fixture for every problem above

**Done when** each broken fixture either upgrades and verifies, or stops with a message that names the object
and says what to do.

### Phase 4: The interactive screen (M)

- [x] Guided flow: choose source, choose version, review the check, confirm, watch progress, see the result
- [x] Drag a file onto the window or the `.exe`
- [x] Banner entrance, narrow and non-Unicode fallbacks, `NO_COLOR`

**Done when** someone who has never used Firebird tools can upgrade a file without reading documentation.

### Phase 5: Servers (L)

- [x] Back up from a remote server, version 2.0 and later, with the matching client
- [x] Restore to a local file, or to a new database on a target server
- [x] Warn when other users are connected. Changes made after the backup starts are not in the result, and
      verification needs the source to be quiet
- [x] Old and new logins, wire encryption, and clear messages for each connection failure

**Done when** a 2.0 server and a 2.5 server upgrade to a 5.0 server in CI, and a source that changes during
the run is reported as not verified.

### Phase 6: Whole folders and users (M)

- [x] Upgrade a folder: one summary, one failure does not stop the rest, and a rerun skips finished files
- [x] Copy users from the old security database. Old passwords cannot become modern (SRP) passwords, so new
      ones are generated, or the old login method is kept if the user chooses it
- [x] Read `aliases.conf` and list the entries that need moving (12.5)

**Done when** a folder of mixed versions with one broken database finishes and reports all of them correctly.

### Phase 7: Release 1.0 (M)

- [ ] Trial runs on real old databases, with their owners' permission
- [x] Speed: parallel restore where the target supports it, and measured times for large files
- [ ] Signing and a winget package. The zip and the licence notices are done
- [ ] A page on the EASystems site. The user guide is done

**Done when** at least ten real databases, including three from 2.0 or 2.1, have upgraded and verified.

## After 1.0

**Seen** means it was reproduced on a small database on 2026-12-26. **Read** means it follows from the code and still
has to be reproduced. Every fix starts with a test that fails, as `AGENTS.md` asks.

### Phase 8: Fix what the review found (L)

**It says "identical" when something is different.** These come first, because they break the one promise.

- [x] **8.1 Counters of identity columns are not compared.** With the counter of a result set back to 1, `verify` still
      said "Identical", and the next insert failed on a duplicate key. Sources from 3.0 and 4.0. *Seen*
- [x] **8.2 Compiled code without its source is not compared.** Two procedures with different code and the source
      removed were "Identical". Two of our own repairs edit compiled code, so a slip there would go unnoticed. Now it is
      compared, and `check` lists code without source. *Seen*
- [x] **8.3 Users' objects named `RDB$`, `MON$` or `SEC$` are skipped.** A missing index and a different default on a
      table `RDB$MINE` were not noticed. Go by the system flag, not by the name. *Seen*
- [x] **8.4 Permissions on system tables disappear without a word.** Report them. *Seen*
- [x] **8.5 Changes the report does not mention:** a shadow that is not recreated, a result on a server that belongs to
      whoever logged in instead of the old owner, and small pages that became 8 KB. Only a source on a server tells that
      it has a shadow: in a copied file the engine hides it. A server on the same computer with a shadow could not be
      upgraded at all, because `gbak` wanted to write the shadow again. *Seen*

**It fails after hours of work, when it could have known in the first minutes.**

- [x] **8.6 Duplicate keys and broken foreign keys.** `check` says "no problems", and the upgrade ends as "not
      identical". Find them in the check and list the rows. *Seen for duplicates.*
      Unique indexes on an expression are still only noticed after the restore
- [x] **8.7 An old `.not-identical.fdb` file.** The next run does everything again and only then stops because that file
      exists. Look for it at the start. *Seen*
- [x] **8.8 `--work` on another disk.** Free space on the disk of the result is never checked. Moving the result there
      is a copy under its final name, so a power cut leaves half a file that looks finished, against safety rule 4. Copy
      under a temporary name, compare, then rename. *Read*
- [x] **8.9 Malformed text in Asian character sets.** Bad SJIS_0208 text passes the check and stops the restore. Check
      EUCJ_0208, KSC_5601, BIG_5 and GB_2312 too. *Seen for SJIS_0208*
- [x] **8.10 A report that cannot be written.** The upgrade worked, but the program says it failed and returns 1, which
      the user guide explains as "nothing was left behind". The report now goes to the temporary folder then. *Read*

**It stops or crashes on ordinary things.**

- [x] **8.11 Network folders.** A result or `--work` on `\\server\share` ends in a crash. Firebird itself takes such a
      path for the name of a server and tries to sign in there, so work on a local disk and copy the result over. *Seen*
- [x] **8.12 Long folder names.** At 239 characters it stops with "Cannot transliterate character". Use a short work
      folder without asking. *Seen*
- [x] **8.13 One unreadable file ends a folder run.** The databases after it are not tried and there is no summary. *Seen*
- [x] **8.14 A folder run takes its own files for new work:** results for another version (`sales.fb40.fdb` with
      `--to 5.0`) and what a crashed run left in `fireupdater-...` folders. *Seen*
- [x] **8.15 Unexpected errors show a stack trace.** Say what happened in plain words and write the rest to a log
      file. *Seen in 8.11*
- [x] **8.16 Repairing text in a table holds every corrected value in memory.** Do it in portions. *Read*
- [x] **8.17 Passwords with letters outside Western Europe.** With `€` in the password the login is refused. The same
      code handles user names. *Seen for €*

**What it says is wrong or no help.**

- [x] **8.18 `check` says "and 4 more, listed in the report", but makes no report.** Nor does an upgrade that stops
      before it starts. Both create nothing, so they show the whole list instead. *Seen for `check`*
- [x] **8.19 External routines (UDR) are not mentioned.** A view that used one was broken in the result, after "no
      problems". Report them like old UDFs, and blob filters too. *Seen for UDR*
- [x] **8.20 Transactions in limbo.** The message is only "record from transaction 7 is stuck in limbo". Explain it, and
      say how to settle them with `gfix`. *Seen*
- [x] **8.21 InterBase files.** A file from InterBase XE is called "older than Firebird 2.0", with advice that cannot
      work. Name it as InterBase. *Seen*
- [x] **8.22 A report that already exists is overwritten,** against safety rule 5. *Seen*
- [x] **8.23 Dropping two files on the program** gives "Unknown command". Upgrade both. *Seen*

**The engines.**

- [x] **8.25 Emoji and other letters of four bytes in UNICODE_FSS columns.** Plain `gbak` cannot restore them in any
      version, and FireUpdater took them for text in another character set. *Seen*
- [x] **8.26 Two databases that differ only in their extension,** such as `sales.fdb` and `sales.gdb` in one folder. The
      second got the message that its result already exists, and the next run called it "already done". *Seen*
- [x] **8.27 An option with a typing mistake was ignored,** and a name that Windows does not allow for the new file was
      refused only after all the work. Both are said at once now. *Seen*
- [x] **8.28 Rows came out of a 5.0 result in another order.** With several writers at once, `gbak` mixes them, and an old
      program that reads without ORDER BY shows that. There is one writer now, which costs about a tenth of the time.
      *Seen*
- [x] **8.29 A text of more than 2 GB in one field** stopped the run with an error of the program, because such text was
      read whole to check it. It is checked in pieces now. *Seen*
- [x] **8.30 Dates outside the years 1 to 9999,** which 1.x and 2.0 stored, were called a damaged file. Now the columns
      are named, with the number of rows and a statement that finds them. *Seen*
- [x] **8.31 Reading a server could raise a generator of the original.** A computed column or a CHECK with `GEN_ID`, by
      itself or in a procedure or function, was calculated to compare it, and raising a generator is never undone. Such
      code is found first now and does not run on a server. *Seen*
- [x] **8.32 The functions of ib_udf and fbudf give exactly the old answers.** Compared with the libraries themselves on
      3,500 calls. `LPAD(X, 10, ' ')` added nothing, NULL gave NULL instead of 0 or empty text, and Firebird's own script,
      which was used for fbudf, rounds 0.4999 to 1 and cuts -7 off to -8. *Seen*
- [x] **8.33 Library functions in dialect 1.** Firebird refuses names in quotes and BIGINT there, so most functions stayed
      without a replacement. The database is in dialect 3 for as long as they are written. *Seen*
- [x] **8.34 Firebird programs that do not answer.** Since 3.0 they are all on one list of the computer. One that is frozen, or
      was ended by force, makes others fail after ten seconds, and that was reported as a fault of the database. It is
      named now, and the old `gbak` is no longer ended before it signs off. *Seen*
- [x] **8.35 Accented letters in columns that are in ASCII.** Firebird 2.5 and older store them, and 3.0 and later cannot read
      such a `CHAR`, restore such a blob, or store such a text again. The check said "no problems", and then the upgrade
      failed or was not identical. These columns get no character set now, so every byte stays and programs go on. *Seen*
- [x] **8.36 Text longer than its column in UNICODE_FSS.** Before 4.0 a `VARCHAR(10)` in this character set took 30 letters.
      4.0 and later refuse them, so the restore failed, or cut a `CHAR` off. Such columns are made as long as their longest
      text. For a 3.0 file and for a server the check says which columns to make longer, and to what. Wrongly stored text
      from 2.0 also grows when it is corrected, and stopped the upgrade when its column was full. *Seen*
- [x] **8.37 One name with an account for each login method.** With `--keep-passwords` only the newer account was written,
      so programs that sign in the old way were locked out, and nothing said so. Both are written now. *Seen*
- [x] **8.38 A login with too few rights is told so.** From a 3.0 server it was a bare message of Firebird about a generator,
      and from 2.5 the advice spoke of a damaged file. Both say now which login can do it. *Seen*
- [x] **8.39 Every wording for a file in use.** A virus scanner that opens a database again and again made Firebird fail with
      words that the program did not wait for: when it opens the file for the second time, and when it can only read it.
      Now it waits up to ten seconds in each case. *Seen*
- [x] **8.40 A server that stops during the run.** The run ended without advice, and when it was the new server, only with
      "could not be removed". Now it says what happened, what to do, and which incomplete database is left on the server.
      *Seen*
- [x] **8.41 Rights to create, alter and drop objects are compared.** From 3.0 on, a login can be allowed to create tables,
      for example. An upgrade kept such rights, but the comparison left them out, so a lost one would not have been noticed.
      The same for whether replication is switched on, since 4.0
- [x] **8.42 Text whose column got another character set later.** A domain in UTF8 for a column that holds old text, or a
      change in the system tables, and no version of Firebird reads those rows. They were called damaged. Now the columns
      are named, with the statements that make them readable again. *Seen*
- [x] **8.43 Text corrected in a UTF8 column next to one that had to be longer.** The run stopped with "Malformed string" and
      no more. Now it works, and a text that is too long for its UTF8 column is named. *Seen*
- [x] **8.24 Ship Firebird 5.0.5,** released on 2026-12-25.
- [x] **8.44 A library that is not here is not called damage.** Firebird opens no table with a computed column that calls a
      function of a missing library or plug-in, and the whole database was called "probably damaged". The columns are named
      now, with the way out, also when only the old server has the library.
- [x] **8.45 An index that needs such a library.** Firebird refuses every query for which it looks at the indexes of that
      table, and 2.5 and 3.0 take a minute for each. The check took minutes, or the large table was called damaged. Such an
      index is now found in seconds, also when it reaches the library through a stored function or a package.
- [x] **8.46 A 1.x server as the source.** It was told that "FireUpdater reads Firebird 1.5 to 5.0". Now it says to copy the
      file or make a backup, and `users` reads the accounts of a running 1.5 server.
- [x] **8.47 `verify` with old names.** It said that tables cannot be read, and not that it needs `--names-charset`.
- [x] **8.48 Databases made with another version of the ICU library,** as on many Linux servers. As soon as a table used a
      Unicode collation, it could not be read, and the database was called "probably damaged". Now the working copy is
      adapted, and on a server the message says what to do. Collations with the rules of a language (`LOCALE=`), which
      Firebird 2.5 and 3.0 for Windows do not know, are named, and read through the server they came from. The report says
      when `gfix -icu` may be needed on the new server. Tried by hand with databases, backups and a server of Firebird 3.0
      and 4.0 on Ubuntu, and with the result on a 5.0.5 there.
- [x] **8.49 Two releases of 4.0 side by side,** such as 4.0.0 and 4.0.7. When their programs start and end at the same time,
      Firebird can wait for minutes and then fail, and the run said that Firebird "refuses the structure of this database".
      Now it says that Firebird waited for another program. Beside a server that runs all the time nothing of that happens.
- [x] **8.50 Servers that insist on another login method.** Srp224, Srp384 and Srp512 are offered too, and a server that
      allows none of the known ones is explained, instead of "please check server firebird.log".
- [x] **8.51 Library functions declared as both CEIL and CEILING.** Their replacements called each other, so four functions
      were left as they were, and said to be so.
- [x] **8.52 People who work during the run.** The result was called "not identical", and the reason was only a guess. Now the
      source is read again, and what others changed is named.
- [x] **8.53 An encrypted database on a server.** It arrives identical, but nobody was told that the new one is not
      encrypted. The report says it now.
- [x] **8.54 Rows that break a unique index on an expression,** such as `UPPER(NAME)`. That was only noticed after the whole
      conversion. The check names the rows now.
- [x] **8.55 A database that the new server cannot create,** because something it cannot open is there already, the folder
      does not exist, or the user may not. That was only found after the whole source was read, and then tried 40 times. An
      empty database is made there first and removed again.
- [x] **8.56 A file of the program that is gone.** Windows took one of the same name from another Firebird on the computer, or
      ended the program, and the report blamed the database or the backup. The program knows its own files now, and names
      the one that is missing. A Firebird program that crashes no longer opens a window that waits for a click.
- [x] **8.57 A folder for the result that cannot be written to, with temporary files elsewhere.** That was only found when
      the result was ready. It is tried first now.
- [x] **8.58 The engine's name in old settings.** `fireupdater settings` passed on `Providers = Remote, Engine12, Loopback`,
      with which a server of 4.0 or 5.0 opens no database. It writes the name that the new server has.
- [x] **8.59 A new server without users.** One that was unpacked from a zip has no SYSDBA, and says "Install incomplete".
      The program says what to type.
- [x] **8.60 Programs that use corrected names or text.** A 2.0 server gives a table such as `"País"` only to programs that connect
      without a character set, and the new one only to those that connect with one. Programs that wrote text in the wrong
      character set would show and write it wrongly once it is corrected. Nothing said so. The check does now, and lists
      the names and the columns.
- [x] **8.61 The way through the server is offered.** A file that is encrypted, or locked for `nbackup`, was refused with the
      advice to change that first. Its own server reads it as it is, and the message says how.
- [x] **8.62 Texts that are the same once corrected.** Two programs typed the same name, one of them in the wrong character
      set. Corrected, they broke a unique key, and that was only found at the end. It is found before the work starts now.
- [x] **8.63 A tab before a name in a text.** In compiled code it looks like the length of that name, so the correction of
      accented names changed the text too, and the upgrade stopped with "invalid request BLR".
- [x] **8.64 A connection that is lost while it is made.** One bad moment of a network ended an upgrade of hours. It is
      tried once more now, which is safe, because nothing has happened on that connection yet.
- [x] **8.65 A `gbak` that something ends.** When only the restoring one was ended during the check, the database got the
      blame: "refuses the structure of this database". It says now that the engine stopped, and to run this again.
- [x] **8.66 Shared memory of a Classic server.** When one process of it starts while another is just ending, Firebird can
      answer "sh_mem_length_mapped is 0 failed. The operation completed successfully." It is tried again now, as for a file.

**Done when** every item has a test that failed before the fix and passes after it.

### Phase 9: Test everything (XL)

The full list, with what is covered today, is in [test-plan.md](test-plan.md). The parts that matter most:

- [x] **9.1** Test the comparison itself: change every kind of thing in a result, one at a time, and see it noticed
- [ ] **9.2** Put the generator of random databases in the repository (done), and run new ones every night. The nightly job
      is written, but has not run yet
- [x] **9.3** Every source version, target version and server type against each other: files, backups and servers, from
      1.5, 2.0, 2.1, 2.5, 3.0 and 4.0. A 2.1 server is the only one missing
- [ ] **9.4** Kill the program, a worker or `gbak` at every step (done), and fill the disk at every step (open)
- [ ] **9.5** Databases of 10 GB every week, and one of 100 GB or more before each release. One of 8 GB was upgraded by hand:
      5 min 17 s
- [ ] **9.6** Windows 10, 11 and Server 2016 to 2025, in several languages, beside other Firebird installations
- [x] **9.7** The guided screen from start to end, in a real console (`PseudoTerminal`)

**Done when** every box in the test plan is ticked, or says why it cannot be tested.

### Phase 10: Every old database (XL)

- [x] **10.1 Backups as a source** (`.fbk`, `.gbk`). Often the backup is all that is left. The old engine restores it
      first, and the report says that the comparison starts from there
- [x] **10.2 Firebird 1.0 and 1.5, and InterBase 6.** The trial showed that no 32-bit worker is needed: the `gbak` of
      1.5.6 backs these files up, and that of 2.0.7 restores them. Tested with a 1.5 file. Real files of 1.0 and InterBase 6
      are still wanted
- [ ] **10.3 Well-known third-party UDF libraries,** such as FreeAdhocUDF and rFunc. Collect which functions real
      databases use, replace those in SQL, and compare each with the original library
- [x] **10.4 More than one old character set.** Each table and column can have its own, with samples for each. Text of two
      kinds in one column still gets one answer
- [x] **10.5 Columns with character set NONE that hold accented text.** They arrive byte for byte, and then programs that
      connect with UTF8 show damaged letters. List the columns and say so. Converting them is an open decision
- [x] **10.6 Rows that break a CHECK rule.** They are carried over without a remark. List them
- [x] **10.7 Open every view on both sides and compare its rows,** with a time limit for slow ones: they show that code
      still works. Only between two files, because a view can run code that changes something
- [x] **10.8 Say what will behave differently.** Firebird 4.0 gives `CURRENT_TIMESTAMP` a time zone and calculates with
      larger numbers, which old client programs may not understand. The check lists code that makes text out of the time,
      which now ends with the zone, and the report mentions the `DataTypeCompatibility` setting
- [x] **10.9 Databases split over several files,** without needing their server: from 2.0 on, the working copy is one file.
      For Firebird 1.x their own `gbak` is still needed
- [x] **10.10 Damaged databases:** list every table that cannot be read, not only the first, and explain the engine's
      many words for damage. Repair stays a person's decision
- [x] **10.11 Upgrade tables whose computed columns need a missing library,** without removing the columns first (8.44). On
      request the working copy loses these formulas, and the columns stay, as NULL. All rows are compared, the new database
      opens without the library, and the report has the commands that bring the formulas back. No strange library is ever
      loaded. For files and backups of 2.x, whose system tables can be changed; from 3.0 on the columns still have to go first

**Done when** each has a fixture that upgrades and verifies, or stops with a message that says what to do.

### Phase 11: Large databases (L)

- [x] **11.1** Show a percentage and the time left. `check` estimates the time, so that a night can be planned. While
      reading the source nobody knows how much there is, so only the rows are counted
- [x] **11.2** Share one very large table between several readers, in a file. A million rows, most of them in one table:
      9 seconds for the whole upgrade instead of 13. On a server a table is still read by one, because every reader there
      sees another moment
- [x] **11.3** Parallel backup of 4.0 sources, and parallel restore to a 5.0 server, if measuring shows a gain. The backup
      gains half a second on a million rows, so it stays as it is. The restore to a file was parallel until 8.28;
      now only its indexes are
- [x] **11.4** Keep the computer from going to sleep during a run
- [x] **11.5** Continue after an interruption from the last finished step: before or after the conversion. Between files only
- [x] **11.6** Notice an engine that no longer makes progress, and say so
- [x] **11.7** Need less free space than three and a half times the database. Backup and restore run together now, without a
      file between them: measured 2.2 times at most, announced 2.5

**Done when** a 100 GB database upgrades with a time estimate that is right within a quarter, and survives a restart of the
computer without starting over.

### Phase 12: Seamless (L)

- [x] **12.1** The guided screen can do what the command line can: choose where the result and the temporary files go,
      create the result on a server, and move users
- [x] **12.2** A folder run asks its questions first, all together, and then runs alone. It ends with one report for the
      whole folder
- [x] **12.3** `--json` prints progress and results for other programs, so that FireStudio can offer an upgrade itself
- [x] **12.4** `fireupdater users` reads from a running server, and also moves what it leaves out today: comments, extra
      attributes, mappings, and who may create databases
- [x] **12.5** Help with the new server: aliases (open in Phase 6), the old settings in `firebird.conf` that matter, and
      the files of external tables
- [x] **12.6** `fireupdater test SERVER:ALIAS` signs in as a program would, and explains what is in the way: login
      method, encryption or client version
- [x] **12.7** Remove what a killed run or a power cut left behind. The next run in that folder does it, and says so
- [x] **12.8** Find databases by their content, not by the end of their name

**Done when** someone who has never used Firebird tools moves a database, its users and its alias to a new server without
help.

### Phase 13: The default choice (M)

- [x] **13.1 A licence:** MIT, so that everyone may use, change and share it
- [ ] **13.2** Signing and winget (open in Phase 7), so that Windows does not warn
- [ ] **13.3** A release made by CI from a tag, with SHA-256 hashes and release notes. The job is written, and makes a draft
      that a person publishes. It has not run yet
- [ ] **13.4** A weekly job that reports a new Firebird release, so that a kit is never out of date for long.
      `eng/check-kits.ps1` does it; the job has not run yet
- [x] **13.5** `fireupdater support` makes a file for a bug report: versions, steps and messages, and never rows,
      passwords or names without asking
- [ ] **13.6** A public list of what has been upgraded and verified: versions, sizes, and where it did not work. The forms
      for telling it are on GitHub; the list starts with the first answers
- [ ] **13.7** The guide and the messages in more languages. Which ones is an open decision

**Done when** a stranger can find it, install it without a warning, upgrade, and report a problem.

## Later

- **Firebird 6.** Its roadmap lists the alpha for Q4 2026, the beta for Q2 2027 and the final for Q4 2027. Add
  it as a target when it is final. The on-disk format can still change before then.
- **Linux.** The approach carries over, but the old engines need separate work.
- **Upload through a website.** A different product: it means holding other people's databases, with the
  privacy, security and storage duties that brings.
- **Upgrade with almost no downtime.** Needs replication, which 2.x does not have.

## Difficulty

**Overall: 7 out of 10.** An upgrade that works on clean databases is easy. One that can be trusted with
someone's only copy of 20 years of data is hard.

| Part | Difficulty | Why |
| --- | --- | --- |
| Banner and interactive screen | 2/10 | Known tools, no unknowns |
| Upgrading a clean file | 3/10 | Already works by hand with two commands |
| Shipping several engines together | 4/10 | FireStudio already does it with two |
| Servers | 6/10 | Old and new logins, encryption, live users, many ways to fail |
| Proving nothing was lost | 7/10 | Must be exact for every type, on any size, through a 20-year-old engine |
| Old databases with problems | 9/10 | Every one is different, and the wrong character set damages text without any error |

**What makes it easier**

- Firebird's own tools do the conversion, and the 2.0 to 5.0 path is confirmed.
- FireStudio already has the kit download, the fixture script and the test server script.
- No design system, licensing server or native code is needed for the first version.

**What could go wrong, worst first**

1. **Wrong character set.** The text is changed and everything still looks successful. Needs a preview and a
   person's confirmation.
2. **Too few real test databases.** Made-up ones only contain the problems we already know. Start collecting
   real ones early.
3. **The .NET provider may not talk to the 2.5 engine.** Settled: the C API is used instead.
4. **Third-party UDFs.** They cannot be converted automatically, only reported.
5. **Application behaviour.** The database can be perfect and the customer's old program can still fail on
   Firebird 5, because of logins, drivers or changed SQL rules. The report must say this plainly.

**Where to stop if time is short:** Phases 0 to 2 already make a useful tool for clean files. Phase 3 is what
makes it better than `gbak`.

## Open decisions

Decided on 2026-12-26: free for everyone, under the MIT licence.

| Decision | Suggestion |
| --- | --- |
| Convert NONE columns to a real character set (10.5)? | Only when asked for, never by default: it changes the definition of the columns, not only wrong text |
| Copy a busy server database with `nbackup`? | It would allow an upgrade while people work, but it writes to the source for a moment, against safety rule 1. Leave it out until someone needs it |
| Put the result in place of the original? | No. Show the two commands instead, so that a person does it |
| Languages | English and Spanish first, then Portuguese, German and Russian if users ask |
| Name | "Updater" suggests it updates Firebird itself. Consider a tagline such as "Firebird database upgrades" |

## Sources

- [Firebird 6 roadmap](https://firebirdsql.org/en/roadmap-v6/)
- [Firebird releases](https://github.com/FirebirdSQL/firebird/releases)
- [Firebird 4.0 release notes](https://firebirdsql.org/file/documentation/release_notes/html/en/4_0/rlsnotes40.html)
- [Firebird 5 migration guide](https://ib-aid.com/download/docs/fb5migrationguide.html) (IBSurgeon, 2024, not official)
- [gbak character set switches](https://firebirdsql.org/rlsnotesh/rnfb25-util-gbak.html) (Firebird 2.5 release notes)
- `misc/upgrade/v4.0/udf_replace.txt` in the Firebird 5.0.4 kit
- [.NET provider CI](https://github.com/FirebirdSQL/NETProvider/blob/master/.github/workflows/ci.yml), which
  tests 3.0, 4.0 and 5.0
