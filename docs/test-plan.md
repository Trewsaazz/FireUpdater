# Test plan

Every case FireUpdater has to handle, for [Phase 9](roadmap.md#phase-9-test-everything-xl) of the roadmap.
**[x]** means that a test in `tests/` covers it today. **[ ]** means that none does, even when it was tried by hand.
A number such as 8.1 points to the roadmap.

**Contents:** [What every test checks](#what-every-test-checks) · [Versions](#1-versions) · [Data](#2-data) ·
[Text](#3-text) · [Structure](#4-structure) · [Old code and functions](#5-old-code-and-functions) ·
[Broken and unusual databases](#6-broken-and-unusual-databases) · [The comparison itself](#7-the-comparison-itself) ·
[Random databases](#8-random-databases) · [Interruptions](#9-interruptions) · [Files and disks](#10-files-and-disks) ·
[Servers](#11-servers) · [Users](#12-users) · [Commands and screen](#13-commands-and-screen) ·
[Windows](#14-windows) · [Size and speed](#15-size-and-speed) · [Real databases](#16-real-databases) ·
[When each test runs](#when-each-test-runs)

## What every test checks

A test that upgrades a database checks all of this, in one shared method, so that no test forgets a part:

- [ ] The result is verified, or the run stopped with the expected message
- [x] The source has the same SHA-256 as before
- [x] Nothing unfinished is left behind
- [x] `check` said beforehand what would happen. A problem that only shows up later is a failure of the check. With
      `FIREUPDATER_CHECK_FIRST=1` every upgrade in the tests is checked first, and has to end as the check said, also
      when it ends with an error. The nightly tests do this
- [x] The result passes `gfix -validate -full`
- [ ] The result can be backed up and restored again with its own version. `LimitsTests` does it
- [ ] A second, independent comparison agrees: both databases exported as text with `isql` and compared. A mistake in our
      own reader would otherwise be on both sides and stay hidden. The random databases have this and `gfix`

## 1. Versions

| From | To 3.0 | To 4.0 | To 5.0 |
| --- | --- | --- | --- |
| 2.0 | [x] | [x] | [x] |
| 2.1 | [x] | [x] | [x] |
| 2.5 | [x] | [x] | [x] |
| 3.0 | | [x] | [x] |
| 4.0 | | | [x] |

These pass with small databases: six from 2.0, two from 2.1, and one with a few tables from each later version. Two more
from 2.0 are refused, as they should be.

- [ ] The complete structure and data of sections 2 to 5 from **every** source version, each with what that version added
- [ ] Files made by the first and the last release of each version. By hand: 15 random databases each made by
      2.5.0, 3.0.0 and 4.0.0, with `FIREUPDATER_MADE_BY`. The first releases of 2.0 and 2.1 are no longer offered
- [x] Files whose header says that they come from Linux, macOS, ARM or a 32-bit server; and one with the bytes the other way
      round, which is explained
- [ ] Files really made by such servers. By hand: 3.0 and 4.0 on 64-bit Ubuntu, as file and as backup, 20,000 rows
- [x] Databases whose Unicode collations were made with another version of ICU, from 2.5, 3.0 and 4.0 (8.48)
- [x] Two steps give the same as one: 2.0 to 3.0 to 5.0 against 2.0 to 5.0
- [x] A version that is not newer is refused
- [ ] Every new kit runs the whole plan before it is shipped (8.24)

## 2. Data

- [x] Every type of 2.0: whole numbers, NUMERIC, floating point, dates and times, CHAR and VARCHAR, text and binary blobs
- [x] BOOLEAN; INT128, DECFLOAT and time zones
- [x] NULL, empty text and trailing spaces
- [x] Array columns, in Firebird's own sample database only
- [x] For every type: the smallest and largest value, zero and NULL (`LimitsTests`, which also compares text exports of
      `isql`, runs `gfix`, and backs the result up and restores it once more)
- [x] NUMERIC and DECIMAL in every precision and scale, up to 18 in dialects 1 and 3, and up to 38 from 4.0
- [x] Floating point: infinity and NaN, which old libraries could store, -0, the smallest numbers, and all of them in
      DECFLOAT
- [x] Dates outside the years 1 to 9999: the run stops and names the columns
- [x] 29 February, and every time zone 4.0 and 5.0 know, around clock changes and in the first and last year
- [x] CHAR and VARCHAR with a zero byte, only spaces, one character, and the full length
- [ ] Blobs of 0, 1, 32,767, 32,768, 65,535 and 65,536 bytes are covered. Open: 100 MB, over 2 GB, streams, and
      subtypes a program made up
- [x] Arrays of every type, with several dimensions, negative bounds, and accented text, from 2.5. From 3.0 and 4.0 they were
      tried by hand
- [x] A row of 32,000 characters, a table with 1,000 columns, and a table with one column
- [x] Tables with no rows, one row, and rows that are all the same
- [x] Tables changed while they held rows: columns added, dropped and given another type, 245 times over. Firebird allows
      255 changes before a restore
- [x] A column added as NOT NULL with a default, which 2.x and 3.0 treat differently
- [x] The counters of identity columns (8.1)
- [x] Generators at both ends of their range

## 3. Text

- [x] Names, comments and code typed in WIN1252, with some that were right already
- [x] Wrong text in UTF8 and UNICODE_FSS columns, in keys, indexes and long values, without starting triggers
- [x] A character set that cannot read the text is refused, and a second answer works
- [x] A name that is too long once corrected
- [x] Each of the 42 character sets the program offers, with every byte or pair of bytes it has, against the tables of the
      engine (`CharsetTests`)
- [x] Every Firebird character set as a column, with each of its collations, from 2.5, 3.0 and 4.0
- [x] Accented letters in columns that are in ASCII (8.35)
- [x] Text longer than its column in UNICODE_FSS, from 2.5 and 3.0, and corrected text that outgrows it, from 2.0 (8.36)
- [x] Malformed text in SJIS_0208, EUCJ_0208, KSC_5601, BIG_5 and GB_2312: every pair of bytes, against the engine (8.9)
- [ ] Text in two old character sets in one database, one table, and one column (10.4)
- [x] Accented text in columns of character set NONE (10.5)
- [x] Rows that break a CHECK of a table or a domain, in dialect 1 and 3 (10.6)
- [x] Unique indexes that ignore case or accents, where the new Firebird finds duplicates that the old one did not
- [ ] Text that is valid UTF-8 by chance and was typed in another character set
- [x] Malformed text in arrays, from 2.5, also accented text in ASCII and text that is too long: every byte is the same
- [x] Malformed text in defaults, exception messages and the source of views, from 2.0: how it reads, and what it does
- [x] Letters of four bytes in every kind of Unicode column, from 2.5, 3.0 and 4.0, and in names
- [x] Combined letters, and text from right to left, also in names and comments
- [x] A repair of 20,000 values, while they are read (8.16)
- [ ] A repair of a million values, with a limit on memory. By hand: two million texts in a million rows took 87 seconds, and
      the largest process 428 MB, as with 100,000 rows

## 4. Structure

- [x] Domains, tables, keys, checks, indexes, views, triggers, procedures, exceptions, roles, comments, computed columns
- [x] Foreign keys with every action, descending, calculated and inactive indexes, a view with CHECK OPTION
- [x] Functions, packages and identity columns; temporary tables; a trigger on connect; a collation of one's own
- [x] A database with another owner
- [x] Permissions given on by someone else. Tables of several owners were tried by hand
- [x] Every kind of trigger: each event and moment, positions, on connect, disconnect and transactions, and on changes of
      structure
- [x] Keys that refer to their own table or to each other, procedures that call each other, views on views and procedures
- [x] Every kind of permission, for every kind of object and holder, from 2.5, 3.0 and 4.0, and one on a system table (8.4)
- [x] What 4.0 added: publication, SQL SECURITY, rights of the system for roles, default roles, identity ALWAYS
- [x] A mapping, a blob filter and an external function (8.19)
- [x] Names with spaces, quotes, dots and `|`, in lower case, that differ only in case, and of more than 31 letters
- [x] Names with line ends and tabs, and in Japanese, Greek, Russian and Arabic
- [x] A table whose name begins with `RDB$` (8.3), and code without source (8.2)
- [ ] Code of 1 MB. 60 KB is covered, 1 MB was tried by hand from 3.0; 2.5 itself takes no more than 64 KB
- [x] Settings of the database: sweep, page buffers, forced writes, reserved space, linger, default character set and collation
- [ ] 10,000 tables, 50,000 columns and 5,000 procedures. 3,000 tables with 3,000 triggers were tried by hand: 152 s
- [x] The rows come in the same order as before when nobody asks for one

## 5. Old code and functions

- [x] Functions of ib_udf and fbudf in indexes, views and computed columns
- [x] A function of another vendor, also when it has the name of a standard one
- [x] Reserved words in tables, views, triggers, procedures and checks
- [x] Every function of ib_udf and fbudf under its usual and another name, with NULL, limits and invalid values, against
      the old library. Not the mathematics that is built in today, and the names of days
- [x] The same functions called from every kind of code, including code without source
- [x] A text in code or data that looks like a call of such a function stays as it is, also in comments and texts of a
      procedure, a view, a rule and a default
- [x] Every word that became reserved since 2.5 and 3.0, as table, procedure, column, parameter, sequence, exception, role and
      trigger, and in all code
- [x] A file of 4.0 that a 5.0 server used, with code that only 5.0 understands
- [x] Syntax that a later version refuses: whatever it is, the new version compiles all code in a trial and names it. About
      50 old constructs were tried by hand, of which 4.0 and 5.0 refuse three, and those are in a test
- [x] Every view gives the same rows before and after; slow ones and ones that run code (10.7)
- [ ] The same for every procedure that returns rows
- [ ] The functions of FreeAdhocUDF and rFunc (10.3)
- [x] A library or plug-in that is missing: in a computed column and in an index, called directly, by a stored function and
      in a package, with a large table, and when only the old server has it (8.44, 8.45)

## 6. Broken and unusual databases

- [x] NULL in a NOT NULL column, with the rows named
- [x] Duplicates in a unique index are never called identical
- [x] Damaged data and blob pages stop the run, and every such table is named (10.10)
- [x] Dialect 1, read-only, and left in shutdown
- [x] Refused with a reason: shadow files, locked for nbackup, encrypted, older than 2.0
- [x] Split over several files, full and nearly empty, moved to another folder, with a part missing, cut or of another
      database (10.9)
- [x] Duplicate keys and broken foreign keys, with the rows named by `check` (8.6)
- [x] Rows that break a check or the rule of a domain (10.6)
- [x] Each type of page damaged, at random: pointer, data, index, blob, transactions, generators. The header is below
- [x] A file cut short, or with random bytes changed, databases and backups. It never hangs, crashes or says "identical"
- [x] A header with impossible values. The header is read by our own code, so thousands of random ones were tried
- [x] A transaction in limbo (8.20)
- [x] A database whose server crashed in the middle of work
- [x] InterBase refused by its name (8.21)
- [x] A Firebird 1.5 database and its backup, checked against what 1.5 itself reads (10.2)
- [x] Backups of 2.0, 2.5, 3.0 and 4.0, read-only ones, and backups that end too early (10.1)
- [ ] Files of InterBase 6 and Firebird 1.0 (10.2)
- [x] A database that has a shadow, whose file is there or gone, also when names are repaired
- [x] A shadow that is in use
- [x] A backup file with the name of a database, and the other way round

## 7. The comparison itself

"Identical" is only worth something when every difference is noticed. So change one thing in a result, and expect it to
be found.

- [x] 29 changes to values, rows, a generator, permissions, an index, comments, columns, procedures and tables
- [x] One test that goes through **every column of every system table** that is compared, changes it, and expects an
      error. Written as a loop, so that a new Firebird column is included without work
- [x] The smallest change in every type of section 2, in the first, a middle and the last row
- [x] Two values swapped between rows, two rows swapped between tables, one row twice and another missing
- [x] Each difference that `Comparer` lets pass, next to a real one that looks like it
- [x] A comment that is only `0`
- [x] The settings around the data, and one letter in an array
- [x] Mistakes put into our own code, in `Verify/`, `HeaderPage` and the repairs. Each one that no test notices is a missing
      test. 32 in `Verify/` were tried by script: ten of them were missing tests, which exist now and notice all ten. Of
      15 in `HeaderPage` four were missing tests, which exist now, and of 26 in `LegacyFunctions` six; one of those tests
      found a mistake (8.51). Of 32 in the repairs ten were missing tests, which exist now, and two were in lines that did
      nothing, which are gone. Five make no difference to the result: they only cost speed, or spoil a precaution

## 8. Random databases

- [x] A generator in `tests/` that makes any structure, data and code from one number, so that a failure can be repeated
      (`RandomDatabase`). For 2.0, 2.1, 2.5, 3.0 and 4.0, with names and text in random character sets
- [x] Random pages of sample databases damaged: a run stops with advice, or everything is there. about 700 tried once, 6 for
      each version with every run, and the same with backups
- [x] Compared with plain `gbak` on clean databases: a backup of both results is the same, byte for byte
- [ ] 200 new ones every night: the job is written and has not run yet. One that fails is made as small as possible and becomes a fixture

## 9. Interruptions

- [x] Ctrl+C in each step leaves nothing behind, and the source as it was
- [x] Ctrl+C removes the unfinished database from a server
- [x] Ended by force in each step: the program, a worker, `gbak`. No file may look finished
- [ ] A power cut, in a virtual machine that is switched off, in each step and while the result gets its name (8.8)
- [ ] The disk full in each step: written (`DiskFullTests`), and only runs where it may make a small disk, as on GitHub.
      It has not run yet. The report and %TEMP% are open
- [ ] Closing the window, signing out, a restart for Windows updates, sleep and hibernation (11.4)
- [ ] The disk or the network share disappears
- [x] An engine that does nothing is mentioned (11.6)
- [x] An engine that writes nonsense to its output, or is cut off in the middle of a line
- [x] After a kill the next run works, and says what it removed (12.7)
- [ ] The same after each of the others

## 10. Files and disks

- [x] A file in use is refused, and one that a virus scanner holds for a moment is waited for
- [x] Names with accents, spaces, quotes and `&`; an existing result is never replaced; pages of 1 to 16 KB
- [x] Names in other scripts, also for the folder and the result; paths of 230 and 300 characters (8.12); a network
      folder (8.11); `\\?\` paths
- [x] Names with emoji, also of the folder for temporary files
- [ ] Mapped drives. Tried by hand
- [x] The source without permission, and a result or a temporary folder where writing is not allowed
- [x] A source that is write-protected, whose copy has to be repaired
- [x] The source on a read-only disk. By hand, a mounted ISO file with two databases: one, and the whole disk. A folder that
      cannot be written to is covered
- [x] `--work` on another disk (8.8)
- [ ] `--work` on a disk mounted as a folder, and with a disk quota
- [ ] OneDrive files that are not downloaded, and encrypted folders. Links, compressed files and a read-only source were
      tried by hand
- [ ] FAT32, exFAT and ReFS, and an external disk
- [x] Runs at once: on the same source, to the same result, in the same folder
- [x] With `FIREBIRD` and `ISC_*` variables of another installation set. Beside running servers: the server tests
- [x] An antivirus that removed `gbak.exe` or the engine (8.15)
- [ ] Windows' protection of folders against ransomware

## 11. Servers

- [x] From 2.0 and 2.5 to a file; from 2.0 to 5.0; from a file to 5.0
- [x] A change during the run is noticed; a database that appears meanwhile survives
- [x] Wrong password and wrong version are explained; a user who does not own the database can compare it
- [x] From 3.0 and 4.0, and to 3.0 and 4.0
- [x] From 2.1
- [x] A 1.5 server says what to do instead, and gives its accounts (8.46)
- [x] SuperServer, Classic and SuperClassic on Windows, as source and as target, with 2.0 and 2.1 in 32 bits
- [ ] The same on Linux. By hand, on Ubuntu: SuperServer 3.0 as source and 5.0.5 as target, and the result of a file run
      copied there
- [ ] A server of another release on the same computer. By hand, a running 4.0.0 beside our 4.0.7
- [x] A password with letters outside Western Europe (8.17)
- [x] Every login method (Srp, Srp224 to Srp512, Legacy_Auth), and encryption required, allowed and off. A server that allows
      none of them is explained
- [x] Without SYSDBA: as owner, and with too few rights. With RDB$ADMIN alone it is refused with the same advice, by hand
- [x] By alias, as source and as target, and with another port
- [ ] By IPv6 and by name. By hand: to a 5.0.5 server over IPv6 that requires encryption, in both ways of
      writing the address. Open: behind a firewall, and a server that does not answer
- [x] A server that stops in each step: it is said, no result is left here, and one that is left there is named
- [ ] A connection that is slow, or loses packets. Seen by hand: Firebird gives up after a while, and that is said
- [x] A change during the run is noticed, and named as the reason
- [ ] Heavy work on the source during the run, by 50 users. The source must not notice more than a normal backup. By hand,
      with 4.0: 50 connections kept writing without an error, and the run said what they changed
- [x] A computed column or a rule that raises a generator does not change the source
- [x] A server that cannot create the new database: a file is there that it cannot open, no such folder, too few rights. Known
      before the source is read, and what is there stays as it is
- [x] An encrypted database read through its server, with the sample plug-in of Firebird; the report says that the new one is
      not encrypted. As a file it is refused
- [x] A database locked for nbackup, read through its server, with the changes that are in the second file

## 12. Users

- [x] From 2.5 and 3.0 to 5.0, with new and with old passwords, an administrator, and names with accents
- [x] From 2.0, 2.5, 3.0 and 4.0, to 3.0, 4.0 and 5.0, in every combination with files (9.3)
- [x] From 2.1
- [x] Inactive users, the same name in both login methods (8.37), quotes and other scripts in names, no names filled in
- [x] Comments, attributes, mappings and who may create databases, from files and running servers of 3.0 and 4.0; accounts
      from running 2.0 and 2.5 servers (12.4)
- [x] A database that is its own security database. By hand, from 3.0 and 4.0: its users sign in at a 5.0.5 server with their
      old passwords
- [x] The settings of the old server, every one of them, on a new server: it starts, and takes a database (8.58)
- [x] Passwords never appear in the command line of a process, a log, a report or a file that stays behind

## 13. Commands and screen

- [x] Exit codes, the report as page and JSON, no colour codes in files, no question in a script
- [x] A folder goes on after a refused database, and skips what is done
- [x] Names in a report cannot run as code
- [x] A folder with an unreadable file, results of other versions, leftovers (8.13, 8.14)
- [ ] A folder with 1,000 databases. By hand: 800 identical, 200 stopped with the question they must have, nothing left
      over, and the memory the same in the last hour as in the first, at most 123 MB
- [x] A folder asks everything first, and saying no creates nothing (12.2); databases are found by content (12.8)
- [x] JSON for other programs: every line can be read, with questions, errors and folders (12.3)
- [x] The guided screen from start to end, for a file, a folder and a server, with wrong answers, "no" and Ctrl+C (9.7)
- [x] Windows of 40, 80 and 200 columns (9.7)
- [ ] Without Unicode, without colour, and with a screen reader
- [x] Every command and option in the user guide exists, and every command is in the guide
- [ ] Every message of the program appears in a test, and says what happened, where, and what to do. A script lists those
      that no test shows. Left are only messages for what should never happen, such as a copy that differs from its file
- [x] The JSON report keeps its form between versions, because scripts read it

## 14. Windows

- [ ] Windows 10 and 11, Server 2016, 2019, 2022 and 2025, freshly installed, with nothing else on them
- [ ] Windows on ARM
- [ ] Windows in Spanish, German, Russian, Japanese and Turkish, and with UTF-8 as its system code page
- [ ] A user without administrator rights, and a server without a desktop. By hand: all tests ran without such rights
- [ ] The zip as it is downloaded: unpacked to a path with spaces, on a USB stick, and with SmartScreen on. By hand: a path
      with spaces and accents, and every file with the mark that Windows gives to downloads, started from a terminal

## 15. Size and speed

- [ ] 1, 10 and 100 GB, and once 1 TB: time, memory and disk space noted for each release. By hand, 10 million rows and
      200,000 blobs from 2.5 to 5.0 (8.0 GB, 16 processors, SSD): 5 min 17 s, at most 515 MB for all processes together, and
      2.14 times the size of the database on the disk
- [ ] One table with 1 billion rows, one with 100 million small blobs, and 100 GB in one table
- [ ] Memory stays under a fixed limit whatever the size. The test fails when it does not
- [ ] Free space needed is never more than announced, also with many large indexes
- [ ] A release that is more than 10% slower than the last one fails
- [ ] A slow hard disk, a computer with 4 GB of memory, and one with 64 processors

## 16. Real databases

Made-up databases only have the problems we already know. The aim is 100 real ones, at least 30 of them from 2.0 or 2.1,
in different languages and from different programs.

- [ ] Ask owners for permission in writing. Data stays on their computer or on one machine of ours, and is deleted after
- [ ] Owners who cannot share data can send only the structure (`gbak -b -m`). It has names and code, which cause most
      problems
- [ ] For each: the original program is started with the result, and someone uses it for an hour
- [ ] Every problem found becomes a fixture without any customer data
- [x] Firebird's own sample databases: 1.5 (file and backup), 2.5, 3.0 and 4.0 by hand, 2.1 as a fixture. The 2.0 kit has none

## When each test runs

| When | What | Limit |
| --- | --- | --- |
| While working | The tests of the change | 1 minute |
| Every push | Everything marked [x], and each fast new test | 10 minutes, split over several machines |
| Every night | All versions, 200 random databases, everything once more with the check first, interruptions, servers on Linux | 3 hours |
| Every week | 10 GB, all Windows versions, mistakes put into our code | A machine of our own: GitHub's have too little disk |
| Before a release | Everything, 100 GB, a power cut, and the real databases we may keep | Nothing is released with a failure |

A test that fails now and then is a fault to be found, not a test to be run again.
