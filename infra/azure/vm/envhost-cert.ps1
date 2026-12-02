param([string]$Vault, [string]$Account, [string]$Fqdn)
# Let's Encrypt certificate for the VM's Azure DNS name, via win-acme's self-hosted HTTP check on port 80.
# up.sh opens port 80 in the NSG only while this runs. Then the orchestrator starts on 443 with it.

$wacs = 'C:\envorch\win-acme\wacs.exe'
if (-not (Test-Path $wacs)) {
    Step 'win-acme'
    Expand-Artifact $Account 'win-acme.zip' 'C:\envorch\win-acme'
}

$target = 'F:\certs\envorch.pfx'
if (Test-Path $target) {
    $cert = Get-PfxData -FilePath $target -Password (ConvertTo-SecureString (Get-VaultSecret $Vault 'pfx-password') -AsPlainText -Force) -ErrorAction SilentlyContinue
    $leaf = $cert.EndEntityCertificates | Select-Object -First 1
    if ($leaf -and $leaf.NotAfter -gt (Get-Date).AddDays(20) -and $leaf.Subject -like "*$Fqdn*") { Step "certificate valid until $($leaf.NotAfter)"; $skip = $true }
}

if (-not $skip) {
    Get-Process wacs -ErrorAction SilentlyContinue | Stop-Process -Force   # a leftover run would block this one
    Step "requesting a certificate for $Fqdn"
    $out = 'F:\certs\issue'
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    $recent = Get-ChildItem $out -Filter *.pfx -ErrorAction SilentlyContinue | Where-Object LastWriteTime -gt (Get-Date).AddDays(-60)
    if ($recent) { Copy-Item ($recent | Sort-Object LastWriteTime | Select-Object -Last 1).FullName $target -Force; Step 'reused the certificate issued earlier' }
}
if (-not (Test-Path $target)) {
    Get-ChildItem $out -Filter *.pfx -ErrorAction SilentlyContinue | Remove-Item -Force
    # No console here: stdin comes from an empty file so any question fails instead of waiting forever,
    # and the whole run is capped at 5 minutes.
    $empty = Join-Path $env:TEMP 'wacs-empty.txt'; Set-Content $empty ''
    $log = Join-Path $env:TEMP 'wacs-out.txt'
    $wacsArgs = @('--source', 'manual', '--host', $Fqdn, '--validation', 'selfhosting', '--store', 'pfxfile',
        '--pfxfilepath', $out, '--pfxpassword', (Get-VaultSecret $Vault 'pfx-password'), '--installation', 'none',
        '--accepttos', '--usedefaulttaskuser', '--closeonfinish', '--nocache')
    $p = Start-Process -FilePath $wacs -ArgumentList $wacsArgs -NoNewWindow -PassThru `
        -RedirectStandardInput $empty -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    if (-not $p.WaitForExit(300000)) { $p.Kill(); Get-Content $log -Tail 40; throw 'win-acme took over 5 minutes' }
    Get-Content $log -Tail 15
    $pfx = Get-ChildItem $out -Filter *.pfx | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $pfx) { Get-Content "$log.err" -ErrorAction SilentlyContinue; throw 'win-acme produced no .pfx' }
    Copy-Item $pfx.FullName $target -Force
    Step "certificate saved to $target"
}

Step 'starting the orchestrator'
Stop-ScheduledTask -TaskName EnvOrchestrator -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName EnvOrchestrator
for ($i = 0; $i -lt 30; $i++) {
    if ((Get-NetTCPConnection -LocalPort 443 -State Listen -ErrorAction SilentlyContinue)) { Step 'orchestrator listening on 443'; break }
    Start-Sleep -Seconds 2
}
if (-not (Get-NetTCPConnection -LocalPort 443 -State Listen -ErrorAction SilentlyContinue)) {
    Get-Content 'F:\logs\orchestrator.log' -Tail 30 -ErrorAction SilentlyContinue
    throw 'orchestrator is not listening on 443'
}
