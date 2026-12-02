param([string]$Vault, [string]$Account, [string]$Fqdn)
# sim-envhost: folders, firewall, the orchestrator and its settings, and the startup task that runs it.
# The HTTPS certificate comes from envhost-cert.ps1; the task starts once the certificate exists.

Step 'data disk and folders'
Initialize-DataDisk
$envorchPw = Get-VaultSecret $Vault 'envorch-password'
Set-EnvorchUser $envorchPw
Initialize-RefsDisk
foreach ($d in 'F:\golden', 'F:\staging', 'F:\sqldata', 'G:\attach-golden', 'G:\envdata') { Grant-Folder $d @('envorch', 'NT Service\MSSQLSERVER') }
foreach ($d in 'F:\buildcache', 'F:\envs', 'F:\certs', 'F:\logs', 'C:\envorch') { Grant-Folder $d @('envorch') }

Step 'firewall: MCP (443), environments (9000-9100), certificate check (80)'
$rules = @(
    @{ Name = 'envorch-https'; Port = '443' },
    @{ Name = 'envorch-envs'; Port = '9000-9100' },
    @{ Name = 'envorch-acme'; Port = '80' }
)
foreach ($r in $rules) {
    if (-not (Get-NetFirewallRule -Name $r.Name -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -Name $r.Name -DisplayName $r.Name -Direction Inbound -Protocol TCP -LocalPort $r.Port -Action Allow | Out-Null
    }
}

Step 'orchestrator'
$task = Get-ScheduledTask -TaskName EnvOrchestrator -ErrorAction SilentlyContinue
if ($task) { Stop-ScheduledTask -TaskName EnvOrchestrator; Start-Sleep -Seconds 3 }
Get-Process Brewhaha -ErrorAction SilentlyContinue | Stop-Process -Force
Expand-Artifact $Account 'orchestrator.zip' 'C:\envorch\orchestrator'

$sqlPw = Get-VaultSecret $Vault 'sql-admin-password'
$settings = [ordered]@{
    Logging = @{ LogLevel = @{ Default = 'Information'; 'Microsoft.AspNetCore' = 'Warning' } }
    Kestrel = @{ Endpoints = @{ Https = @{
        Url = 'https://0.0.0.0:443'
        Certificate = @{ Path = 'F:\certs\envorch.pfx'; Password = (Get-VaultSecret $Vault 'pfx-password') }
    } } }
    Orchestrator = [ordered]@{
        HostSqlConnectionString   = "Server=localhost;User ID=sqladmin;Password=$sqlPw;TrustServerCertificate=True;Encrypt=False"
        HostSqlServerForApps      = 'localhost'
        SourceSqlConnectionString = "Server=sim-source;User ID=sqladmin;Password=$sqlPw;TrustServerCertificate=True;Encrypt=False"
        ShareRoot                 = '\\sim-source\simfiles'
        SourceBackupDirForSql     = 'F:\backups'
        SourceBackupShare         = '\\sim-source\backups'
        GoldenRoot                = 'F:\golden'
        BuildCacheRoot            = 'F:\buildcache'
        EnvironmentsRoot          = 'F:\envs'
        StagingRoot               = 'F:\staging'
        SqlDataDirForSql          = 'F:\sqldata'
        AttachGoldenRoot          = 'G:\attach-golden'
        AttachDataRoot            = 'G:\envdata'
        PublicHost                = $Fqdn
        PortRangeStart            = 9000
        PortRangeEnd              = 9100
        ExpiryHours               = 8
        ApiKeys                   = @{
            (Get-VaultSecret $Vault 'api-key-tester') = 'tester'
            (Get-VaultSecret $Vault 'api-key-claude') = 'claude'
        }
    }
}
$cfg = 'C:\envorch\orchestrator\appsettings.Production.json'
$settings | ConvertTo-Json -Depth 8 | Set-Content -Path $cfg -Encoding UTF8
icacls $cfg /inheritance:r /grant 'envorch:F' 'Administrators:F' 'SYSTEM:F' /Q | Out-Null

Step 'startup task (runs as envorch, restarts on failure)'
$action = New-ScheduledTaskAction -Execute 'cmd.exe' -WorkingDirectory 'C:\envorch\orchestrator' `
    -Argument '/c Orchestrator.exe >> F:\logs\orchestrator.log 2>&1'
$trigger = New-ScheduledTaskTrigger -AtStartup
$taskSettings = New-ScheduledTaskSettingsSet -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
Register-ScheduledTask -TaskName EnvOrchestrator -Action $action -Trigger $trigger -Settings $taskSettings `
    -User 'envorch' -Password $envorchPw -RunLevel Highest -Force | Out-Null

if (Test-Path 'F:\certs\envorch.pfx') {
    Start-ScheduledTask -TaskName EnvOrchestrator
    Step 'started'
} else { Step 'waiting for the certificate (envhost-cert.ps1) before starting' }
