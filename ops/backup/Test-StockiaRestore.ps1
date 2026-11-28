<#
.SYNOPSIS
    Item 23 (SR-37): proves a backup can be restored. Restores it into a separate database, never over StockiaDb.
.DESCRIPTION
    1. Takes the newest backup in <Folder> (or -BackupFile)
    2. Restores it as StockiaDb_RestoreTest, next to the live database
    3. Checks it: DBCC CHECKDB, the journal still balances (debits = credits), and each table of the copy has
       rows and no more rows than the live database (the live one may have grown since the backup)
    4. Drops the copy (unless -Keep) and writes PASS or FAIL to <Folder>\restore-test.log
.EXAMPLE
    .\Test-StockiaRestore.ps1
    .\Test-StockiaRestore.ps1 -BackupFile C:\StockiaBackups\StockiaDb_20261127_2330.bak -Keep
#>
param(
    [string]$Server = "localhost\SQLEXPRESS",
    [string]$Database = "StockiaDb",
    [string]$Folder = "C:\StockiaBackups",
    [string]$BackupFile,
    [string]$Target = "StockiaDb_RestoreTest",
    [switch]$Keep
)
$ErrorActionPreference = "Stop"
if ($Target -eq $Database) { throw "The restore test never restores over the live database. Choose another -Target." }
$log = Join-Path $Folder "restore-test.log"

function Write-Log([string]$message) {
    $line = "{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), $message
    Add-Content -Path $log -Value $line
    Write-Host $line
}

function Invoke-Sql([string]$sql) {
    $connection = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=master;Integrated Security=True;TrustServerCertificate=True"
    $connection.Open()
    try {
        $command = $connection.CreateCommand()
        $command.CommandText = $sql
        $command.CommandTimeout = 0
        [void]$command.ExecuteNonQuery()
    } finally { $connection.Close() }
}

function Invoke-Query([string]$sql) {
    $connection = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=master;Integrated Security=True;TrustServerCertificate=True"
    $connection.Open()
    try {
        $command = $connection.CreateCommand()
        $command.CommandText = $sql
        $command.CommandTimeout = 0
        $table = New-Object System.Data.DataTable
        $table.Load($command.ExecuteReader())
        return ,$table
    } finally { $connection.Close() }
}

if (-not $BackupFile) {
    $newest = Get-ChildItem -Path $Folder -Filter "${Database}_*.bak" | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $newest) { throw "No backup found in $Folder. Run Backup-Stockia.ps1 first." }
    $BackupFile = $newest.FullName
}

try {
    # 2. restore as a separate database, with its own files
    $files = Invoke-Query "RESTORE FILELISTONLY FROM DISK = N'$BackupFile';"
    $dataPath = (Invoke-Query "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(400)) AS P").Rows[0].P
    $moves = foreach ($f in $files.Rows) {
        $suffix = if ($f.Type -eq "L") { "_log.ldf" } else { ".mdf" }
        "MOVE N'$($f.LogicalName)' TO N'$dataPath$Target$suffix'"
    }
    Invoke-Sql "RESTORE DATABASE [$Target] FROM DISK = N'$BackupFile' WITH $($moves -join ', '), REPLACE, CHECKSUM, RECOVERY;"

    # 3. check it
    Invoke-Sql "DBCC CHECKDB ([$Target]) WITH NO_INFOMSGS;"
    $journal = (Invoke-Query "SELECT ISNULL(SUM(Debit),0) AS D, ISNULL(SUM(Credit),0) AS C FROM [$Target].dbo.JournalLine").Rows[0]
    if ($journal.D -ne $journal.C) { throw "The restored journal does not balance: debits $($journal.D), credits $($journal.C)." }

    $problems = @()
    foreach ($t in "Company", "AppUser", "Account", "JournalEntry", "JournalLine", "AuditLog", "Item", "Warehouse", "Invoice", "StockMovement") {
        $copy = (Invoke-Query "SELECT COUNT(*) AS N FROM [$Target].dbo.[$t]").Rows[0].N
        $live = (Invoke-Query "SELECT COUNT(*) AS N FROM [$Database].dbo.[$t]").Rows[0].N
        Write-Host ("  {0,-14} backup {1,6}   live {2,6}" -f $t, $copy, $live)
        if ($copy -gt $live) { $problems += "$t has more rows in the backup than in the live database" }
    }
    if ((Invoke-Query "SELECT COUNT(*) AS N FROM [$Target].dbo.Company").Rows[0].N -eq 0) { $problems += "the backup holds no company" }
    if ($problems.Count -gt 0) { throw ($problems -join "; ") }

    Write-Log "PASS    $BackupFile restored as $Target; CHECKDB clean; journal balanced ($($journal.D))"
    $result = 0
} catch {
    Write-Log "FAIL    $BackupFile : $($_.Exception.Message)"
    $result = 1
} finally {
    if (-not $Keep) {
        Invoke-Sql "IF DB_ID(N'$Target') IS NOT NULL BEGIN ALTER DATABASE [$Target] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$Target]; END"
    }
}
exit $result