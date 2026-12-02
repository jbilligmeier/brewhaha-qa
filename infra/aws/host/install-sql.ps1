# SQL Server 2019 Developer (free; AWS has no image with it). Attached database
# files work on the same version or newer. Engine only, SQL logins on, TCP on. Safe to rerun.
if (Get-Service MSSQLSERVER -ErrorAction SilentlyContinue) { Step 'SQL Server already installed'; return }

$cfg = Get-Config
$media = 'C:\sqlmedia'
New-Item -ItemType Directory -Force -Path $media | Out-Null
Step 'downloading SQL Server 2019 Developer'
Invoke-WebRequest -UseBasicParsing -Uri 'https://go.microsoft.com/fwlink/?linkid=866662' -OutFile "$media\SQL2019-SSEI-Dev.exe"
$p = Start-Process "$media\SQL2019-SSEI-Dev.exe" -ArgumentList '/ACTION=Download', "/MEDIAPATH=$media", '/MEDIATYPE=CAB', '/QUIET' -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "SQL download failed ($($p.ExitCode))" }
$cab = Get-ChildItem $media -Filter 'SQLServer2019-DEV-x64-*.exe' | Select-Object -First 1
if (-not $cab) { throw 'SQL setup package not found after download' }
Step "extracting $($cab.Name)"
$p = Start-Process $cab.FullName -ArgumentList '/q', "/x:$media\setup" -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "SQL extract failed ($($p.ExitCode))" }

Step 'installing (about 10 minutes)'
$args = @('/Q', '/ACTION=Install', '/FEATURES=SQLENGINE', '/INSTANCENAME=MSSQLSERVER',
    '/SQLSVCACCOUNT="NT Service\MSSQLSERVER"', '/SQLSYSADMINACCOUNTS="BUILTIN\Administrators"',
    '/SECURITYMODE=SQL', "/SAPWD=`"$($cfg.sql_admin_password)`"", '/TCPENABLED=1', '/UPDATEENABLED=False',
    '/IACCEPTSQLSERVERLICENSETERMS', '/SUPPRESSPRIVACYSTATEMENTNOTICE')
$p = Start-Process "$media\setup\setup.exe" -ArgumentList $args -Wait -PassThru
if ($p.ExitCode -ne 0) {
    Get-Content "C:\Program Files\Microsoft SQL Server\150\Setup Bootstrap\Log\Summary.txt" -Tail 40 -ErrorAction SilentlyContinue
    throw "SQL setup failed ($($p.ExitCode))"
}
Invoke-Sql $cfg.sql_admin_password 'SELECT 1'
Step "installed: $((Get-Item 'C:\Program Files\Microsoft SQL Server\MSSQL15.MSSQLSERVER\MSSQL\Binn\sqlservr.exe').VersionInfo.ProductVersion)"
Remove-Item $media -Recurse -Force
