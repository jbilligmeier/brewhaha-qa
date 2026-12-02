# Helpers shared by the VM setup scripts (prepended to each one by up.sh). Secrets come from the resource group's
# Key Vault through the VM's own managed identity; downloads come from the artifacts container the same way.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Get-MiToken([string]$Resource) {
    $uri = "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=$([uri]::EscapeDataString($Resource))"
    for ($i = 0; $i -lt 30; $i++) {
        try { return (Invoke-RestMethod -Headers @{ Metadata = 'true' } -Uri $uri).access_token }
        catch { Start-Sleep -Seconds 10 }
    }
    throw "No managed identity token for $Resource"
}

function Get-VaultSecret([string]$Vault, [string]$Name) {
    $token = Get-MiToken 'https://vault.azure.net'
    for ($i = 0; $i -lt 30; $i++) {
        try { return (Invoke-RestMethod -Headers @{ Authorization = "Bearer $token" } -Uri "https://$Vault.vault.azure.net/secrets/$Name`?api-version=7.4").value }
        catch { Start-Sleep -Seconds 10 }   # role assignments can take a few minutes to apply
    }
    throw "Can't read secret $Name from $Vault"
}

function Get-Artifact([string]$Account, [string]$Blob, [string]$OutFile) {
    $token = Get-MiToken 'https://storage.azure.com/'
    for ($i = 0; $i -lt 30; $i++) {
        try {
            Invoke-WebRequest -UseBasicParsing -Uri "https://$Account.blob.core.windows.net/artifacts/$Blob" -OutFile $OutFile `
                -Headers @{ Authorization = "Bearer $token"; 'x-ms-version' = '2023-11-03' }
            return
        }
        catch { Start-Sleep -Seconds 10 }
    }
    throw "Can't download $Blob from $Account"
}

function Expand-Artifact([string]$Account, [string]$Blob, [string]$Destination) {
    $zip = Join-Path $env:TEMP $Blob
    Get-Artifact $Account $Blob $zip
    if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
    Expand-Archive -Path $zip -DestinationPath $Destination -Force
    Remove-Item $zip -Force
}

function Initialize-DataDisk {
    if (Test-Path 'F:\') { return }
    $disk = Get-Disk | Where-Object PartitionStyle -eq 'RAW' | Select-Object -First 1
    if (-not $disk) { throw 'No raw data disk found' }
    $disk | Initialize-Disk -PartitionStyle GPT -PassThru |
        New-Partition -DriveLetter F -UseMaximumSize |
        Format-Volume -FileSystem NTFS -NewFileSystemLabel data -AllocationUnitSize 65536 -Confirm:$false | Out-Null
}

# The second empty disk, formatted ReFS with 64 KB clusters, as G:. Block cloning needs ReFS; integrity streams stay
# off so cloned files share blocks.
function Initialize-RefsDisk {
    if (Test-Path 'G:\') { return }
    $disk = Get-Disk | Where-Object PartitionStyle -eq 'RAW' | Select-Object -First 1
    if (-not $disk) { throw 'No raw disk for G:' }
    $disk | Initialize-Disk -PartitionStyle GPT -PassThru |
        New-Partition -DriveLetter G -UseMaximumSize |
        Format-Volume -FileSystem ReFS -NewFileSystemLabel clones -AllocationUnitSize 65536 -SetIntegrityStreams $false -Confirm:$false | Out-Null
}

# The same local account (name and password) on both VMs: the orchestrator runs as it on sim-envhost and reaches
# the shares on sim-source with it (workgroup pass-through authentication).
function Set-EnvorchUser([string]$Password) {
    $secure = ConvertTo-SecureString $Password -AsPlainText -Force
    if (Get-LocalUser -Name envorch -ErrorAction SilentlyContinue) { Set-LocalUser -Name envorch -Password $secure }
    else { New-LocalUser -Name envorch -Password $secure -PasswordNeverExpires -AccountNeverExpires -Description 'Environment orchestrator' | Out-Null }
    if (-not (Get-LocalGroupMember -Group Administrators | Where-Object Name -like '*\envorch')) { Add-LocalGroupMember -Group Administrators -Member envorch }
}

function Grant-Folder([string]$Path, [string[]]$Principals) {
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    foreach ($p in $Principals) { icacls $Path /grant "${p}:(OI)(CI)F" /T /C /Q | Out-Null }
}

function Step([string]$Message) { Write-Output "[$(Get-Date -Format 'HH:mm:ss')] $Message" }
