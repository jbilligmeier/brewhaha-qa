# Runs at every start (scheduled task) and from setup. The local NVMe drive comes back empty after a stop, so format it
# ReFS as G: (block cloning needs ReFS; integrity streams off so clones share blocks), make the folders, then start the
# orchestrator, which deletes environments whose files were on the old drive and refills the cache from S3.
$ErrorActionPreference = 'Stop'
if (-not (Test-Path 'G:\')) {
    $disk = Get-Disk | Where-Object { $_.PartitionStyle -eq 'RAW' -and -not $_.IsBoot -and $_.FriendlyName -notlike '*Elastic*' } | Select-Object -First 1
    if (-not $disk) { throw 'No empty instance storage disk found' }
    $disk | Initialize-Disk -PartitionStyle GPT -PassThru |
        New-Partition -DriveLetter G -UseMaximumSize |
        Format-Volume -FileSystem ReFS -NewFileSystemLabel cache -AllocationUnitSize 65536 -SetIntegrityStreams $false -Confirm:$false | Out-Null
}
foreach ($d in 'G:\cache', 'G:\envdata', 'G:\publish', 'G:\pubdata', 'C:\envorch\sqlsnap') {
    New-Item -ItemType Directory -Force -Path $d | Out-Null
    icacls $d /grant 'NT Service\MSSQLSERVER:(OI)(CI)F' /T /C /Q | Out-Null
}
Start-ScheduledTask -TaskName EnvOrchestrator -ErrorAction SilentlyContinue
Start-ScheduledTask -TaskName TicketRunner -ErrorAction SilentlyContinue
