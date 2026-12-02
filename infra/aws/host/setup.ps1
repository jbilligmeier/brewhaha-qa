# Install or update the orchestrator: download the published apps from S3, write its settings, load the certificate,
# register the startup tasks, run the boot step and start it. Safe to rerun (that's how a new version is shipped).
$cfg = Get-Config

Step 'firewall: MCP (443) and environments (9000-9100); the security group limits who can reach them'
foreach ($r in @(@{ Name = 'envorch-https'; Port = '443' }, @{ Name = 'envorch-envs'; Port = '9000-9100' })) {
    if (-not (Get-NetFirewallRule -Name $r.Name -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -Name $r.Name -DisplayName $r.Name -Direction Inbound -Protocol TCP -LocalPort $r.Port -Action Allow | Out-Null
    }
}

Step 'printing: Print Spooler and the drivers capture printers use'
Set-Service -Name Spooler -StartupType Automatic
Start-Service -Name Spooler
if (-not (Get-PrinterDriver -Name 'Microsoft Print To PDF' -ErrorAction SilentlyContinue)) {
    Enable-WindowsOptionalFeature -Online -FeatureName Printing-PrintToPDFServices-Features -All -NoRestart | Out-Null
}
if (-not (Get-PrinterDriver -Name 'Generic / Text Only' -ErrorAction SilentlyContinue)) { Add-PrinterDriver -Name 'Generic / Text Only' }

Step 'stop the running orchestrator'
Stop-ScheduledTask -TaskName EnvOrchestrator -ErrorAction SilentlyContinue
Get-Process Orchestrator, Brewhaha -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 2

Step 'download apps from S3'
New-Item -ItemType Directory -Force -Path 'C:\envorch\share', 'C:\envorch\certs', 'C:\envorch\logs' | Out-Null
Get-Artifact $Bucket 'artifacts/orchestrator.zip' 'C:\envorch\orchestrator'
Get-Artifact $Bucket 'artifacts/seeder.zip' 'C:\envorch\seeder'
Get-Artifact $Bucket 'artifacts/builds.zip' 'C:\envorch\share\Builds'

Step 'certificate'
$pfx = Get-SECSecretValue -SecretId 'envorch/pfx'
[IO.File]::WriteAllBytes('C:\envorch\certs\envorch.pfx', $pfx.SecretBinary.ToArray())
icacls 'C:\envorch\certs' /inheritance:r /grant 'SYSTEM:(OI)(CI)F' 'Administrators:(OI)(CI)F' /Q | Out-Null

Step 'settings'
$keys = @{}
$cfg.api_keys.PSObject.Properties | ForEach-Object { $keys[$_.Name] = $_.Value }
$settings = [ordered]@{
    Logging = @{ LogLevel = @{ Default = 'Information'; 'Microsoft.AspNetCore' = 'Warning' } }
    Kestrel = @{ Endpoints = @{ Https = @{
        Url = 'https://0.0.0.0:443'
        Certificate = @{ Path = 'C:\envorch\certs\envorch.pfx'; Password = $cfg.pfx_password }
    } } }
    Orchestrator = [ordered]@{
        HostSqlConnectionString = "Server=localhost;User ID=sa;Password=$($cfg.sql_admin_password);TrustServerCertificate=True;Encrypt=False"
        HostSqlServerForApps    = 'localhost'
        ShareRoot               = 'C:\envorch\share'
        BuildCacheRoot          = 'C:\envorch\buildcache'
        EnvironmentsRoot        = 'C:\envorch\envs'
        SqlDataDirForSql        = 'C:\envorch\sqlsnap'
        GoldenBucket            = $Bucket
        CacheRoot               = 'G:\cache'
        AttachGoldenRoot        = 'G:\cache'
        AttachDataRoot          = 'G:\envdata'
        PrefetchOnStart         = $true
        PublicHost              = $HostName
        AppCertPath             = 'C:\envorch\certs\envorch.pfx'
        AppCertPassword         = $cfg.pfx_password
        PortRangeStart          = 9000
        PortRangeEnd            = 9100
        ExpiryHours             = 8
        ApiKeys                 = $keys
    }
}
$file = 'C:\envorch\orchestrator\appsettings.Production.json'
$settings | ConvertTo-Json -Depth 8 | Set-Content -Path $file -Encoding UTF8
icacls $file /inheritance:r /grant 'SYSTEM:F' 'Administrators:F' /Q | Out-Null

Step 'startup tasks'
Read-S3Object -BucketName $Bucket -Key 'artifacts/boot.ps1' -File 'C:\envorch\boot.ps1' | Out-Null
$settingsAlways = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName EnvOrchestrator -Force -User 'SYSTEM' -RunLevel Highest -Settings $settingsAlways `
    -Action (New-ScheduledTaskAction -Execute 'cmd.exe' -WorkingDirectory 'C:\envorch\orchestrator' `
        -Argument '/c Orchestrator.exe >> C:\envorch\logs\orchestrator.log 2>&1') | Out-Null
Register-ScheduledTask -TaskName EnvorchBoot -Force -User 'SYSTEM' -RunLevel Highest -Trigger (New-ScheduledTaskTrigger -AtStartup) `
    -Action (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\envorch\boot.ps1') | Out-Null

Step 'boot step and start'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File 'C:\envorch\boot.ps1'
for ($i = 0; $i -lt 60; $i++) {
    if (Get-NetTCPConnection -LocalPort 443 -State Listen -ErrorAction SilentlyContinue) { Step 'orchestrator listening on 443'; return }
    Start-Sleep -Seconds 2
}
Get-Content 'C:\envorch\logs\orchestrator.log' -Tail 30 -ErrorAction SilentlyContinue
throw 'orchestrator is not listening on 443'
