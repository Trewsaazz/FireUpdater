# FireUpdater roadmap

FireUpdater takes a Firebird database made by version 2.0 or later, upgrades it to the version you pick,
and proves that the data arrived intact. You give it a file or a server, and you get back a new database.
The original is never changed.

**Contents:** [Where things stand](#where-things-stand) · [What it looks like](#what-it-looks-like) ·
[What lossless means](#what-lossless-means) · [Already tested](#already-tested) ·
[Technical decisions](#technical-decisions) · [Safety rules](#safety-rules) · [Phases](#phases) ·
[After 1.0](#after-10) · [Difficulty](#difficulty) · [Open decisions](#open-decisions)

## Where things stand

- Planning. No code yet.
- The riskiest assumption was tested by hand on 2026-12-23 and holds: a Firebird 2.0 file can reach 5.0 in
  one backup and restore ([Already tested](#already-tested)).
- **Next up:** the open decisions, then Phase 0.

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
  Back up       done
  Restore       done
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
| Firebird 4.0, 5.0 | ODS 13.0, 13.1 | 5.0.4 |

Targets for 1.0 are 3.0, 4.0 and 5.0 (decided 2026-12-23). The 4.0.7 kit is there only to create 4.0 targets. Upgrades only, no downgrades.
Files older than ODS 11.0 (InterBase, Firebird 1.x) are refused with a clear message.

**One engine per process.** Two Firebird client libraries in one process clash over configuration and
support files. The tool starts a copy of itself as a worker for each engine and reads the results back.

**Verification does not depend on row order.** The source worker and the target worker each read every row as
raw bytes, hash it, and add the hashes up per table. Equal row counts and equal sums mean equal tables,
without needing a primary key or a sort. Structure is compared from the system tables.

**Database access inside the workers is a Phase 0 question.** The official .NET provider is tested only
against Firebird 3.0 and later, so it may not work with the 2.5 engine. If it does not, the fallback is a
small wrapper over Firebird's classic C API, which all these versions have.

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

- [ ] Solution, tests, CI on Windows, and `architecture.md`, `project-layout.md`, `adding-a-feature.md`
- [ ] Firebird kits downloaded by pinned hash (adapt FireStudio's `eng/Firebird.props` and `.targets`)
- [ ] Script that builds fixture databases with real 2.0, 2.1, 2.5, 3.0, 4.0 and 5.0 engines (extend
      FireStudio's `make-test-databases.ps1`)
- [ ] Trial: read a 2.0 file through the 2.5.9 engine from C#, with the .NET provider, else the C API
- [ ] Trial: back up from a running 2.0 and 2.5 server over the network

**Done when** CI builds every fixture, and a C# worker prints every row of the 2.0 fixture.

### Phase 1: Upgrade a file (M)

- [ ] Detect the version, dialect, page size and character set of a file
- [ ] `fireupdater upgrade FILE --to VERSION`: copy, back up, restore, rename
- [ ] Disk space check, file-in-use check, progress, Ctrl+C with cleanup, clear exit codes
- [ ] The banner

**Done when** every clean fixture upgrades to every target above its own version, the source file's hash is
unchanged, and cancelling at any step leaves no output file.

### Phase 2: Prove it is lossless (L)

- [ ] Row, blob and generator comparison for every table
- [ ] Structure comparison: every object type listed under [What lossless means](#what-lossless-means)
- [ ] `fireupdater verify A B`, and an HTML and JSON report
- [ ] Upgrade fails if verification fails

**Done when** changing one byte, one NULL, one grant or one generator in a result is caught, and a table far
larger than memory verifies without memory growing.

### Phase 3: Survive real old databases (XL)

The hardest phase, and the reason to use this tool instead of `gbak`.

- [ ] `fireupdater check`: list every problem before touching anything, without changing anything
- [ ] Character sets: detect malformed text, suggest a character set, show a preview of the repaired text
      and let the user confirm. Never guess silently
- [ ] Old UDFs: replace the standard ones with Firebird's script, list third-party ones with every object
      that uses them
- [ ] Reserved words: compile all stored code on an empty copy of the target and list what no longer compiles
- [ ] Data that breaks its own rules (NULLs in NOT NULL columns, duplicate keys, broken foreign keys): list
      the exact rows
- [ ] Damaged databases: detect, explain and stop. Repair stays a manual decision
- [ ] SQL dialect 1: keep the dialect, and warn about what changes
- [ ] A fixture for every problem above

**Done when** each broken fixture either upgrades and verifies, or stops with a message that names the object
and says what to do.

### Phase 4: The interactive screen (M)

- [ ] Guided flow: choose source, choose version, review the check, confirm, watch progress, see the result
- [ ] Drag a file onto the window or the `.exe`
- [ ] Banner entrance, narrow and non-Unicode fallbacks, `NO_COLOR`

**Done when** someone who has never used Firebird tools can upgrade a file without reading documentation.

### Phase 5: Servers (L)

- [ ] Back up from a remote server, version 2.0 and later, with the matching client
- [ ] Restore to a local file, or to a new database on a target server
- [ ] Warn when other users are connected. Changes made after the backup starts are not in the result, and
      verification needs the source to be quiet
- [ ] Old and new logins, wire encryption, and clear messages for each connection failure

**Done when** a 2.0 server and a 2.5 server upgrade to a 5.0 server in CI, and a source that changes during
the run is reported as not verified.

### Phase 6: Whole folders and users (M)

- [ ] Upgrade a folder: one summary, one failure does not stop the rest, and a rerun skips finished files
- [ ] Copy users from the old security database. Old passwords cannot become modern (SRP) passwords, so new
      ones are generated, or the old login method is kept if the user chooses it
- [ ] List external table files and `aliases.conf` entries that need moving

**Done when** a folder of mixed versions with one broken database finishes and reports all of them correctly.

### Phase 7: Release 1.0 (M)

- [ ] Trial runs on real old databases, with their owners' permission
- [ ] Speed: parallel restore where the target supports it, and measured times for large files
- [ ] Signed zip, winget package, licence notices for the Firebird kits
- [ ] User guide, and a page on the EASystems site

**Done when** at least ten real databases, including three from 2.0 or 2.1, have upgraded and verified.

## After 1.0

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
3. **The .NET provider may not talk to the 2.5 engine.** The fallback is known but is more work. Phase 0
   settles it.
4. **Third-party UDFs.** They cannot be converted automatically, only reported.
5. **Application behaviour.** The database can be perfect and the customer's old program can still fail on
   Firebird 5, because of logins, drivers or changed SQL rules. The report must say this plainly.

**Where to stop if time is short:** Phases 0 to 2 already make a useful tool for clean files. Phase 3 is what
makes it worth paying for.

## Open decisions

| Decision | Suggestion |
| --- | --- |
| Free, paid, or free check with paid upgrade? | Free `check`, paid `upgrade`: the check shows people why they need it |
| Licence | None added yet. FireStudio uses PolyForm Noncommercial, which would suit this too |
| Name | "Updater" suggests it updates Firebird itself. Consider a tagline such as "Firebird database upgrades" |

## Sources

- [Firebird 6 roadmap](https://firebirdsql.org/en/roadmap-v6/)
- [Firebird releases](https://github.com/FirebirdSQL/firebird/releases)
- [Firebird 5 migration guide](https://ib-aid.com/download/docs/fb5migrationguide.html) (IBSurgeon, 2024, not official)
- [gbak character set switches](https://firebirdsql.org/rlsnotesh/rnfb25-util-gbak.html) (Firebird 2.5 release notes)
- `misc/upgrade/v4.0/udf_replace.txt` in the Firebird 5.0.4 kit
- [.NET provider CI](https://github.com/FirebirdSQL/NETProvider/blob/master/.github/workflows/ci.yml), which
  tests 3.0, 4.0 and 5.0
