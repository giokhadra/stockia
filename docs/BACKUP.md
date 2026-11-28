# Backup and restore (SR-37, item 23)

**Requirement (BRD SR-37, Must):** data shall be backed up and recoverable. Automatic daily backup; restore tested;
data loss of 24 hours or less; records kept for 10 years.

## How it is met

| BRD measure | How |
|---|---|
| Automatic daily backup | Windows scheduled task **Stockia daily backup** runs `ops/backup/Backup-Stockia.ps1` every day (SQL Server Express has no SQL Agent). If the computer is off at the scheduled time, the task runs as soon as it is back on. |
| Data loss ≤ 24 h | One full backup a day: at most one day of work is lost. |
| Restore tested | `ops/backup/Test-StockiaRestore.ps1` restores the newest backup as a separate database and checks it (record below). The CI test `BackupRestoreSqlServerTests` backs up and restores on SQL Server at every push. |
| Records kept 10 years | Posted entries are never deleted (SR-6: reversal, not deletion). Backups: every daily backup for 35 days, then the first backup of each month for 10 years (about 120 files). |

Every backup is taken `WITH CHECKSUM` and checked with `RESTORE VERIFYONLY`. Each run writes a line to
`C:\StockiaBackups\backup.log`; each restore test writes PASS or FAIL to `C:\StockiaBackups\restore-test.log`.

**Limit:** the backups are on the same computer as the database. A copy of `C:\StockiaBackups` must also be kept
on another disk or in cloud storage, or a disk failure loses both.

## Set it up (once, on the machine that runs SQL Server)

In PowerShell, in the repository folder:

```powershell
cd ops\backup
powershell -ExecutionPolicy Bypass -File .\Install-StockiaBackup.ps1
```

Defaults: server `localhost\SQLEXPRESS`, folder `C:\StockiaBackups`, every day at 23:30. Other values:
`-Server localhost -Folder D:\Backups -At 22:00`. The script runs one backup at once; check the `OK` line.

## Test a restore (at least once a month, and before each release)

```powershell
powershell -ExecutionPolicy Bypass -File .\Test-StockiaRestore.ps1
```

It restores the newest backup as `StockiaDb_RestoreTest` (never over `StockiaDb`), runs `DBCC CHECKDB`, checks that
the journal balances and compares the row counts with the live database, then drops the copy and logs the result.

## Recover after a failure (real restore)

1. Stop the application.
2. In SSMS: right-click **Databases** > **Restore Database...** > *Device* > choose the newest `.bak` in
   `C:\StockiaBackups` > *Options*: tick **Overwrite the existing database** > OK.
3. Start the application, log in, open the ledgers and the financial statements: the trial balance must balance.
4. Work typed after that backup (at most one day) must be entered again.

## Restore test record

| Date | Backup file | Result | Who |
|---|---|---|---|
| 28/11/2026 | StockiaDb_20261128_1854.bak (6.8 MB) | PASS: CHECKDB clean, journal balanced (1800.00), all table counts equal | Joy |