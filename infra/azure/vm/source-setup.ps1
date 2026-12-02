# sim-source: the share (Builds\, Test Systems\) and the source SQL Server with the fake customers.
param([string]$Vault, [string]$Account, [string]$SizeGb = '1.5', [string]$Customers = '6', [string]$Reseed = 'false')

Step 'data disk and folders'
Initialize-DataDisk
Set-EnvorchUser (Get-VaultSecret $Vault 'envorch-password')
Grant-Folder 'F:\simfiles' @('envorch')
Grant-Folder 'F:\backups' @('envorch', 'NT Service\MSSQLSERVER')
Grant-Folder 'F:\sqldata' @('NT Service\MSSQLSERVER')

Step 'shares'
foreach ($s in @(@{ Name = 'simfiles'; Path = 'F:\simfiles' }, @{ Name = 'backups'; Path = 'F:\backups' })) {
    if (-not (Get-SmbShare -Name $s.Name -ErrorAction SilentlyContinue)) {
        New-SmbShare -Name $s.Name -Path $s.Path -FullAccess 'envorch', 'Administrators' | Out-Null
    }
}

Step 'firewall: SMB and SQL from the virtual network only'
Enable-NetFirewallRule -DisplayGroup 'File and Printer Sharing' | Out-Null
if (-not (Get-NetFirewallRule -Name 'envorch-sql' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -Name 'envorch-sql' -DisplayName 'SQL Server from the sim network' -Direction Inbound -Protocol TCP `
        -LocalPort 1433 -RemoteAddress '10.40.0.0/16' -Action Allow | Out-Null
}

Step 'download seeder and builds'
Expand-Artifact $Account 'seeder.zip' 'C:\envorch\seeder'
Expand-Artifact $Account 'builds.zip' 'C:\envorch\builds'

$seeded = Test-Path 'F:\simfiles\Test Systems'
if (-not $seeded -or $Reseed -eq 'true') {
    Step "seed $Customers customers at $SizeGb GB each"
    $pw = Get-VaultSecret $Vault 'sql-admin-password'
    $conn = "Server=localhost;User ID=sqladmin;Password=$pw;TrustServerCertificate=True;Encrypt=False"
    & 'C:\envorch\seeder\Seeder.exe' --sql $conn --share 'F:\simfiles' --builds 'C:\envorch\builds' `
        --ini-server 'sim-source' --data-dir 'F:\sqldata' --size-gb $SizeGb --customers $Customers
    if ($LASTEXITCODE -ne 0) { throw "Seeder failed ($LASTEXITCODE)" }
} else {
    Step 'already seeded (pass Reseed=true to redo); refreshing builds on the share'
    foreach ($b in Get-ChildItem 'C:\envorch\builds' -Directory) {
        $to = Join-Path 'F:\simfiles\Builds' $b.Name
        if (Test-Path $to) { Remove-Item $to -Recurse -Force }
        Copy-Item $b.FullName $to -Recurse
    }
}
Step 'done'
