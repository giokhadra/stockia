<#
.SYNOPSIS
    Item 23 (SR-37): full backup of the Stockia database, verified, with retention.
.DESCRIPTION
    Run every day by the scheduled task that Install-StockiaBackup.ps1 creates (data loss <= 24 h).
    1. BACKUP DATABASE with CHECKSUM to <Folder>\StockiaDb_yyyyMMdd_HHmm.bak
    2. RESTORE VERIFYONLY: the file is complete and readable
    3. Retention: every backup of the last 35 days, then the first backup of each month for 10 years
    Every run writes one line to <Folder>\backup.log. Exit code 1 when the backup fails.
.EXAMPLE
    .\Backup-Stockia.ps1                                  # localhost\SQLEXPRESS, C:\StockiaBackups
    .\Backup-Stockia.ps1 -Server localhost -Folder D:\Backups
#>
param(
    [string]$Server = "localhost\SQLEXPRESS",
    [string]$Database = "StockiaDb",
    [string]$Folder = "C:\StockiaBackups",
    [int]$KeepDailyDays = 35,
    [int]$KeepMonthlyYears = 10
)
$ErrorActionPreference = "Stop"
if (-not (Test-Path $Folder)) { New-Item -ItemType Directory -Path $Folder | Out-Null }
$log = Join-Path $Folder "backup.log"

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

# ---- 1 and 2: back up and verify ----
$file = Join-Path $Folder ("{0}_{1:yyyyMMdd_HHmm}.bak" -f $Database, (Get-Date))
try {
    Invoke-Sql "BACKUP DATABASE [$Database] TO DISK = N'$file' WITH CHECKSUM, INIT, NAME = N'$Database daily backup';"
    Invoke-Sql "RESTORE VERIFYONLY FROM DISK = N'$file' WITH CHECKSUM;"
    $size = [math]::Round((Get-Item $file).Length / 1MB, 2)
    Write-Log "OK      $file ($size MB, verified)"
} catch {
    Write-Log "FAILED  $($_.Exception.Message)"
    exit 1
}

# ---- 3: retention (daily for $KeepDailyDays days, then monthly for $KeepMonthlyYears years) ----
$now = Get-Date
$backups = Get-ChildItem -Path $Folder -Filter "${Database}_*.bak" | ForEach-Object {
    $stamp = $_.BaseName.Substring($Database.Length + 1)
    $taken = [datetime]::MinValue
    if ([datetime]::TryParseExact($stamp, "yyyyMMdd_HHmm", $null, [Globalization.DateTimeStyles]::None, [ref]$taken)) {
        [pscustomobject]@{ File = $_; Taken = $taken }
    }
} | Sort-Object Taken

$firstOfMonth = @{}
foreach ($b in $backups) {
    $month = $b.Taken.ToString("yyyyMM")
    if (-not $firstOfMonth.ContainsKey($month)) { $firstOfMonth[$month] = $b.File.FullName }
}

foreach ($b in $backups) {
    $daily = $b.Taken -ge $now.AddDays(-$KeepDailyDays)
    $monthly = ($firstOfMonth[$b.Taken.ToString("yyyyMM")] -eq $b.File.FullName) -and ($b.Taken -ge $now.AddYears(-$KeepMonthlyYears))
    if (-not ($daily -or $monthly)) {
        Remove-Item $b.File.FullName
        Write-Log "REMOVED $($b.File.Name) (older than the retention rule)"
    }
}
exit 0