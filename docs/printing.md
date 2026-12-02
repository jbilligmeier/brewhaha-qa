# Capture printers: what was built and what changed from the spec

Built 2026-11-24 from the capture-printer spec.

## How it works here
- On create, each environment gets two Windows printers on the host: `ENV-<id>-PDF` (Microsoft Print To PDF) and
  `ENV-<id>-ZPL` (Generic / Text Only, raw). Its copied company database is repointed: the default printer setting
  goes to the PDF printer and every row in `print_destinations` to the ZPL printer, so a print can't reach a real printer name
  from the customer's data.
- Each printer sends its jobs over TCP to a listener the orchestrator runs on `127.0.0.1` (ports 20000+ and 21000+ the
  environment's app port). Every job is saved as its own file in `C:\envorch\envs\<id>\print\captured\`.
- MCP tools: `list_print_output(id)` and `get_print_output(id, file)` (a PDF as base64, a label as ZPL text). Prints
  are kept until the environment is deleted.
- Delete removes both printers and ports. Leftover `ENV-*` printers and `ENVTCP_*` ports (after a crash or the
  nightly stop) are removed at startup and every 10 minutes.
- The Ticket Runner gives Claude the two tools, shows each PDF to it as a document, and keeps every print each
  environment made with the run's evidence.

## Changes from the spec, and why
1. **TCP ports instead of file ports.** On this Windows Server 2022 host the spooler refused to write to local file
   ports (`C:\...\out.pdf`): every job ended in "Error, Printing, Retained" with 0-byte files and print processor
   error 0x3F, for both drivers, in any folder, after a spooler restart too. Printing to a Standard TCP/IP port
   pointed at a local listener worked first time. Bonus: one connection per job, so quick prints can't overwrite each
   other and no folder watcher is needed.
2. **Non-destructive reads.** `get_print_output` doesn't clear the file; evidence stays until delete.
3. **Concurrent PDF rendering fails in Windows.** Two invoices rendering at the same instant made Microsoft Print to
   PDF kill one job (0x88985006, "print filter pipeline process was terminated"); Windows deletes the job, so it can't
   be restarted. Brewhaha now takes a machine-wide lock while its invoice renders. Other options: a different PDF
   driver, XPS capture, or serialising at the capture side.

## Results (scripts/print_check.py, 4 runs, two environments printing an invoice and a label at the same moment)
- Every PDF and label captured in 1.1 to 1.4 s (spec: under 5 s), no dialog.
- Labels land as raw ZPL starting `^XA`; PDFs start `%PDF-`.
- Each environment's files stayed separate in all 4 runs.

## Ticket Runner
- QA-105 (printed invoice missing the sales tax line on 3.14.0): pass, 59 s, $0.21; both PDFs kept.
- QA-106 (labels go to the label printer with the right content, both builds): pass, 57 s, $0.20; three labels kept.

## Not covered
Physical printers. ZPL labels are rendered to images on the host (nothing is sent to an outside renderer).
