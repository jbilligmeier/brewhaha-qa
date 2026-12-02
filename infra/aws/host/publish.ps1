# One-time: seed the fake customers into this host's SQL Server on the local NVMe drive, and publish each one to S3
# as cleanly detached database files at every build (golden/<customer>/<build>/). Grove is the 10 GB customer.
$cfg = Get-Config
Step "seed and publish to s3://$Bucket/golden/"
& 'C:\envorch\seeder\Seeder.exe' --sql "Server=localhost;User ID=sa;Password=$($cfg.sql_admin_password);TrustServerCertificate=True;Encrypt=False" `
    --data-dir 'G:\pubdata' --publish-bucket $Bucket --staging 'G:\publish' --size-gb $SizeGb --big "Grove=$BigGb"
if ($LASTEXITCODE -ne 0) { throw "Seeder failed ($LASTEXITCODE)" }
Step 'done'
