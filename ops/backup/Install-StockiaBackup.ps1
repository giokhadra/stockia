<#
.SYNOPSIS
    Item 23 (SR-37): sets up the automatic daily backup on the machine that runs SQL Server. Run it once.
.DESCRIPTION
    SQL Server Express has no SQL Agent, so the schedule is a Windows scheduled task.
    1. Creates the backup folder and lets the SQL Server service write to it (BACKUP runs as the service account).
    2. Registers the task "Stockia daily backup": every day at $At it runs Backup-Stockia.ps1 as the current user.
       If the computer is off at that time, the task runs as soon as it is back on (StartWhenAvailable).
    3. Runs one backup now, to prove it works.
.EXAMPLE
    .\Install-StockiaBackup.ps1
    .\Install-StockiaBackup.ps1 -Server localhost -At 22:00
#>
param(
    [string]$Server = "localhost\SQLEXPRESS",
    [string]$Folder = "C:\StockiaBackups",
    [string]$At = "23:30"
)
$ErrorActionPreference = "Stop"

# 1. the folder, writable by the SQL Server service
if (-not (Test-Path $Folder)) { New-Item -ItemType Directory -Path $Folder | Out-Null }
$instance = if ($Server -match '\\(.+)$') { $Matches[1] } else { "MSSQLSERVER" }
$service = if ($instance -eq "MSSQLSERVER") { "NT Service\MSSQLSERVER" } else { "NT Service\MSSQL`$$instance" }
icacls $Folder /grant "${service}:(OI)(CI)M" | Out-Null
Write-Host "Folder $Folder is writable by $service"

# 2. the daily task
$script = Join-Path $PSScriptRoot "Backup-Stockia.ps1"
$action = New-ScheduledTaskAction -Execute "powershell.exe" `
    -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$script`" -Server `"$Server`" -Folder `"$Folder`""
$trigger = New-ScheduledTaskTrigger -Daily -At $At
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive
Register-ScheduledTask -TaskName "Stockia daily backup" -Action $action -Trigger $trigger -Settings $settings `
    -Principal $principal -Description "SR-37: daily backup of StockiaDb (Backup-Stockia.ps1)" -Force | Out-Null
Write-Host "Task 'Stockia daily backup' runs every day at $At"

# 3. a first backup now
& $script -Server $Server -Folder $Folder