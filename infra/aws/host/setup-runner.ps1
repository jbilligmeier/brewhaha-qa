# Install or update the Ticket Runner (web app + Claude tester) on the host, at https://<host>:8443. Safe to rerun.
# Its tickets and runs live in C:\envorch\runner-data, which an update never touches.
$cfg = Get-Config
$node = 'C:\Program Files\nodejs\node.exe'
$npm = 'C:\Program Files\nodejs\npm.cmd'
$env:PLAYWRIGHT_BROWSERS_PATH = 'C:\envorch\ms-playwright'

# Windows PowerShell 5 turns a program's stderr lines (npm notices, progress) into errors under 'Stop';
# run programs with that relaxed and judge them by exit code only.
function Invoke-Program([string]$Exe, [string[]]$Arguments, [string]$What) {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { & $Exe @Arguments 2>&1 | ForEach-Object { "$_" } | Select-Object -Last 3; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = $old }
    if ($code -ne 0) { throw "$What failed ($code)" }
}

if (-not (Test-Path $node)) {
    Step 'Node.js 26.13.0 (LTS)'
    $msi = Join-Path $env:TEMP 'node.msi'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://nodejs.org/dist/v26.13.0/node-v26.13.0-x64.msi' -OutFile $msi
    $p = Start-Process msiexec.exe -ArgumentList '/i', $msi, '/qn', '/norestart' -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Node.js install failed ($($p.ExitCode))" }
    Remove-Item $msi -Force
}
$env:Path = "C:\Program Files\nodejs;$env:Path"

Step 'stop the running Ticket Runner'
Stop-ScheduledTask -TaskName TicketRunner -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object CommandLine -like '*runner*server.js*' | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2

Step 'app'
Get-Artifact $Bucket 'artifacts/runner.zip' 'C:\envorch\runner'
Push-Location 'C:\envorch\runner'
Invoke-Program $npm @('ci', '--omit=dev', '--no-audit', '--no-fund') 'npm ci'
Step 'browser (Chromium for Playwright)'
Invoke-Program $node @('node_modules\playwright\cli.js', 'install', 'chromium') 'playwright install'
Pop-Location

Step 'settings'
New-Item -ItemType Directory -Force -Path 'C:\envorch\runner-data', 'C:\envorch\logs' | Out-Null
$runnerKey = ($cfg.api_keys.PSObject.Properties | Where-Object Value -eq 'ticket-runner' | Select-Object -First 1).Name
$settings = [ordered]@{
    port         = 8443
    pfx          = 'C:\envorch\certs\envorch.pfx'
    pfxPassword  = $cfg.pfx_password
    dataDir      = 'C:\envorch\runner-data'
    mcpUrl       = 'https://localhost/mcp'
    mcpInsecure  = $true
    mcpKey       = $runnerKey
    anthropicKey = (Get-SECSecretValue -SecretId 'envorch/anthropic').SecretString
    model        = 'claude-opus-5-5'
    effort       = 'medium'
    rewriteHost  = $HostName
    reviewer     = $Reviewer
    password     = $cfg.runner_password
}
$file = 'C:\envorch\runner-config.json'
[IO.File]::WriteAllText($file, ($settings | ConvertTo-Json), (New-Object System.Text.UTF8Encoding $false))   # no BOM
icacls $file /inheritance:r /grant 'SYSTEM:F' 'Administrators:F' /Q | Out-Null

Step 'firewall and startup task'
if (-not (Get-NetFirewallRule -Name 'envorch-runner' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -Name 'envorch-runner' -DisplayName 'envorch-runner' -Direction Inbound -Protocol TCP -LocalPort 8443 -Action Allow | Out-Null
}
$settingsAlways = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1)
$cmd = '/c set PLAYWRIGHT_BROWSERS_PATH=C:\envorch\ms-playwright&& "C:\Program Files\nodejs\node.exe" src\server.js C:\envorch\runner-config.json >> C:\envorch\logs\runner.log 2>&1'
Register-ScheduledTask -TaskName TicketRunner -Force -User 'SYSTEM' -RunLevel Highest -Settings $settingsAlways `
    -Action (New-ScheduledTaskAction -Execute 'cmd.exe' -WorkingDirectory 'C:\envorch\runner' -Argument $cmd) | Out-Null
Start-ScheduledTask -TaskName TicketRunner
for ($i = 0; $i -lt 30; $i++) {
    if (Get-NetTCPConnection -LocalPort 8443 -State Listen -ErrorAction SilentlyContinue) { Step 'Ticket Runner listening on 8443'; return }
    Start-Sleep -Seconds 2
}
Get-Content 'C:\envorch\logs\runner.log' -Tail 30 -ErrorAction SilentlyContinue
throw 'Ticket Runner is not listening on 8443'
