# Helpers for the host scripts (prepended to each by ssm_run). Runs as SYSTEM through SSM Run Command.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-DefaultAWSRegion -Region us-east-1

function Step([string]$Message) { Write-Output "[$(Get-Date -Format 'HH:mm:ss')] $Message" }

function Get-Config { (Get-SECSecretValue -SecretId 'envorch/config').SecretString | ConvertFrom-Json }

function Get-Artifact([string]$Bucket, [string]$Key, [string]$Destination) {
    $zip = Join-Path $env:TEMP ([IO.Path]::GetFileName($Key))
    Read-S3Object -BucketName $Bucket -Key $Key -File $zip | Out-Null
    if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
    Expand-Archive -Path $zip -DestinationPath $Destination -Force
    Remove-Item $zip -Force
}

function Grant-Folder([string]$Path, [string[]]$Principals) {
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    foreach ($p in $Principals) { icacls $Path /grant "${p}:(OI)(CI)F" /T /C /Q | Out-Null }
}

function Invoke-Sql([string]$Password, [string]$Sql) {
    $c = New-Object System.Data.SqlClient.SqlConnection "Server=localhost;User ID=sa;Password=$Password;TrustServerCertificate=True"
    $c.Open()
    try { $cmd = $c.CreateCommand(); $cmd.CommandTimeout = 0; $cmd.CommandText = $Sql; $cmd.ExecuteNonQuery() | Out-Null }
    finally { $c.Close() }
}
