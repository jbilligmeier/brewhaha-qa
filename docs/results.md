# Environment Orchestrator proof of concept: results

Measured 2026-11-19 on Azure (East US 2): two Standard_D2s_v7 VMs (2 vCPU, 8 GB), Premium SSD data disks, SQL Server
2022 Developer. 6 fake customers, each company database padded to 1.5 GB. Raw numbers:
[results-2026-11-19.json](results-2026-11-19.json). Caller: Claude through the MCP server over HTTPS.

## Answer

**A tester's Claude gets a working environment in about 30 seconds.** That's well under the 5-minute goal and the
3-minute target, and about 3.4 times faster than the baseline (copy from source) on the same customer and hardware (102 seconds). Every
"done means" check passed.

## Timing

| | Fast path (golden store) | Baseline (copy from source) |
| --- | --- | --- |
| Acme at 3.14.0, 5 runs | 30.6, 30.1, 30.6, 30.0, 29.9 s (median **30.1 s**) | **101.7 s** |
| Acme at 3.14.1 | **30.0 s**, no updater wait | **104.3 s**, including FakeUpdater |

Where the time goes (seconds; fast path is the average of 5 runs):

| Step | Fast path | Baseline 3.14.0 | Baseline 3.14.1 |
| --- | --- | --- | --- |
| Back up on sim-source | – | 33.4 | 33.0 |
| Copy backups across | – | 16.2 | 16.2 |
| Restore | 27.7 (from local golden store) | 39.4 | 39.2 |
| Copy test system folder | – | 8.9 | 5.6 |
| Copy new build from share | – | – | 5.5 |
| FakeUpdater | – (done the night before) | – | 2.0 |
| Login, companies, ini, snapshots | 0.3 | 0.3 | 0.3 |
| Start app, wait for /health | 2.3 | 3.5 | 2.5 |
| **Total** | **30.1** | **101.7** | **104.3** |

The nightly golden job (run on demand) took 70 s per customer: compressed backup on sim-source, copy across,
restore, upgrade, compressed backup at 3.14.1. Other operations: reset 6.6 s, delete under 1 s.

**What's left in the fast path is the restore itself** (28 of 30 seconds), on a 2-vCPU VM. Ways to cut it further,
not tried here: a bigger VM (the plan was 4 vCPU; the Free Trial caps the subscription at 4 vCPUs in all), faster
disks, or a warm pool of pre-restored copies.

**Caveat on the baseline:** both VMs sit on the same Azure network with fast disks and no other load, so the
baseline here is a best case.

## Checks

| Check | Result |
| --- | --- |
| Fast create under 5 minutes over 5 runs, with per-step timings | Pass: 29.9–30.6 s |
| Baseline timed on the same customer | Pass: 101.7 s (3.14.0), 104.3 s (3.14.1) |
| 3.14.0 and 3.14.1 side by side from golden sets, no updater wait | Pass: the "fixed" label shows only on 3.14.1; neither create ran FakeUpdater |
| Three environments at once without interfering | Pass: Acme 3.14.0, Acme 3.14.1 and Birch running together, each showing its own data; a part added in one appeared only there |
| run_sql can't reach another environment or sim-source | Pass: another environment's database: "not able to access the database"; sim-source by OPENROWSET: blocked |
| From Claude: create, add a part with run_sql, see it in Chrome, reset, see it gone | Pass: screenshots below |
| Version mismatch fails clearly | Pass: "VERSION MISMATCH: this is Brewhaha build 3.14.0 but system database AcmeSystem_… is at build 3.14.1. Run build 3.14.1, or run FakeUpdater on the databases first." The half-made environment was cleaned up. |
| Cleanup | Pass: nothing left after deleting (databases, logins, folders, apps) |

From Claude in Chrome: after `run_sql` added CHROME-1 (left), and after `reset_environment` (right).

(Screenshots from this run were removed when the fake app was renamed.)

## Isolation

One resource group with its own virtual network: no peering, gateway or VPN. Inbound is allowed
only from the tester's IP, on 443 (MCP) and 9000–9100 (environments). Port 80 opened to the internet only for about a
minute while Let's Encrypt checked the domain. sim-source has no public IP. Nothing here knows any real host name,
build, database or key.

## Learned along the way

- **Free Trial limits shaped the hardware.** 4 vCPUs in all, and in East US 2 only v7 VM sizes had capacity (they
  need NVMe disks). A pay-as-you-go subscription would allow the planned 4 vCPU / 16 GB VMs.
- **win-acme waits for an email address on first run.** In a script with no console, it waited until Azure's
  90-minute limit. Feeding it empty input fixed it; Let's Encrypt doesn't require an email.
- **Azure runs one command at a time per VM.** A stuck setup command blocks restarts and other commands until it
  times out. Setup steps now have their own time limits.
- **Restore time is the floor.** Everything else in the fast path takes under 3 seconds.

## Cost

About $0.50/hour with both VMs running. They shut down each night at 7 PM Central. With the VMs stopped, the
disks, IP and vault cost about $1.50/day. All of it comes out of the Free Trial credit. `infra/down.sh` deletes
everything.

## Rerun 2026-11-20: sales orders and the tax bug

After the order pages and the 3.14.0 tax bug were added, the data reseeded and the golden store refreshed for all
6 customers (about 59 s each). Raw numbers: [results-2026-11-20.json](results-2026-11-20.json).

- Fast creates: 30.8, 29.9, 46.6, 31.6, 29.7 s (median 30.8 s). The 46.6 s run and one 54.7 s create later were
  Azure disk variance on the 2-vCPU VMs; every run stayed well under 5 minutes.
- Baseline: 84.3 s (3.14.0), 105.2 s (3.14.1).
- Tax bug, same order on both builds (Acme, customer C100 in Texas, 10 x ACM-001 + 4 x ACM-002, 10% discount,
  40.00 shipping): 3.14.0 taxes 282.50 for 23.31; 3.14.1 taxes 258.25 for 21.31 (correct). With no
  discount both builds agree. A discounted Birch order to Arizona (shipping not taxed) is correct on 3.14.0.
- Every other check passed again: side-by-side builds, three at once, isolation, reset, version mismatch, cleanup.

## 2026-11-23: restore vs attach vs clone

Same customer (Acme), build 3.14.1, 3 runs each (baseline once). Every environment worked, took a staged part and
reset cleanly. Raw numbers: [results-2026-11-23-methods.json](results-2026-11-23-methods.json).

| Method | How | Median |
| --- | --- | --- |
| clone | Block-clone ready-made database files on a ReFS disk, attach | **2.8 s** |
| fast | Restore compressed backups from the golden store | 29.6 s |
| attach | Copy ready-made database files on the same disk, attach | 35.8 s |
| baseline | Copy from source: back up on sim-source, copy, restore, copy test system folder, update | 91.5 s |

- **clone**: cloning the files took 0.01 s and attaching 0.31 s; the rest is starting the app (2.1 s). Cloning
  shares the golden files' blocks until an environment writes, so its time doesn't grow with database size and each
  environment only uses disk for what it changes.
- **attach** is slower than restore here: a straight 1.6 GB copy to the same disk (22 s) costs more than restoring a
  compressed backup, because the disk's throughput is the limit either way. It would win only with faster disks.
- The golden job now also prepares attach files for each build, about 25 s per build per customer.
- Needs ReFS for the clone files (a second 256 GB disk on sim-envhost, G:). Snapshots for reset stay on the NTFS disk.

## 2026-11-23: AWS prototype (S3 + local ReFS cache + block clone)

One `m6id.xlarge` Windows host (4 vCPU, 16 GB, local 221 GB NVMe formatted ReFS), SQL Server 2019 Developer,
customer databases in S3 as cleanly detached files. Raw numbers: [results-2026-11-23-aws.json](results-2026-11-23-aws.json).

| Create | Acme (2.2 GB of files) | Grove (11.8 GB) |
| --- | --- | --- |
| First use: download from S3, then clone | 27.6 s (download 4.2 s, clone 10.7 s) | 90.5 s (download 58.3 s, clone 21.9 s) |
| Cached: clone only | **2.6–2.9 s** | **2.6 s** |

- Downloads ran at 520 MB/s for 2.2 GB and 200 MB/s sustained for 11.8 GB: the instance's steady network limit
  (about 1.5 Gbit/s); bursts are faster. A larger instance raises it.
- On first use the clone step also waits for Windows to write the just-downloaded data to the NVMe drive; cached
  clones take 0.02–0.06 s whatever the size.
- The cache is wiped when the host stops; on start the orchestrator refills it from S3 in the background, so the
  first create after a start is usually already cached.
- Every check passed: 5 creates (first one cold, then 2.6 s each), 3.14.0 and 3.14.1 side by side (the "fixed"
  label only on 3.14.1), three at once with their own data, run_sql refused outside its environment and to other
  servers, reset in 7 s, the version mismatch error, cleanup. Tax bug: the discounted Texas order is taxed 23.31 on
  3.14.0 and 21.31 (correct) on 3.14.1; with no discount both builds agree.
- Publishing 7 customers (both builds, Grove at 10 GB) to S3 took 12.6 minutes, once.
