#!/usr/bin/env python3
"""Time each way of creating an environment on the same customer and build, and check each one works.

    MCP_URL=... MCP_KEY=... scripts/compare.py [--customer Acme] [--build 3.14.1] [--runs 3] [--out out/compare.json]

For every method (fast, attach, clone, baseline): create, open /parts, add a part, reset, confirm it's gone, delete.
Deletes only the environments it created.
"""
import argparse, json, os, statistics, sys, time, urllib.request

sys.path.insert(0, os.path.dirname(__file__))
from timing import call, ok, page  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--customer", default="Acme")
    ap.add_argument("--build", default="3.14.1")
    ap.add_argument("--runs", type=int, default=3)
    ap.add_argument("--methods", default="fast,attach,clone,baseline")
    ap.add_argument("--out", default="out/compare.json")
    a = ap.parse_args()
    log = lambda *m: print(time.strftime("[%H:%M:%S]"), *m, flush=True)
    report = {"customer": a.customer, "build": a.build, "started": time.strftime("%Y-%m-%d %H:%M:%S"), "methods": {}}
    for method in a.methods.split(","):
        runs = []
        for i in range(a.runs if method != "baseline" else 1):
            r = ok(call("create_environment", customer=a.customer, build=a.build, method=method), "create")
            try:
                works = "fixed-label" in page(r["url"]) if a.build >= "3.14.1" else "Parts:" in page(r["url"])
                mark = f"CMP{int(time.time())}"
                ok(call("run_sql", id=r["id"], sql=f"INSERT dbo.parts (partno, descr) VALUES ('{mark}', 'compare')"), "insert")
                seen = mark in page(r["url"])
                rs = ok(call("reset_environment", id=r["id"]), "reset")
                gone = mark not in page(r["url"])
                runs.append({"seconds": r["seconds_taken"], "steps": r["steps"], "works": works, "staged_then_reset": seen and gone,
                             "reset_seconds": rs["seconds_taken"]})
                log(f"{method} run {i + 1}: {r['seconds_taken']} s (works {works}, reset {rs['seconds_taken']} s, reset ok {seen and gone})")
            finally:
                call("delete_environment", id=r["id"])
        secs = [x["seconds"] for x in runs]
        report["methods"][method] = {"runs": runs, "median": statistics.median(secs), "min": min(secs), "max": max(secs)}
    os.makedirs(os.path.dirname(a.out) or ".", exist_ok=True)
    json.dump(report, open(a.out, "w"), indent=1)
    log("saved", a.out)
    for m, v in report["methods"].items():
        print(f"  {m:9} median {v['median']:6.1f} s   (min {v['min']}, max {v['max']})")


if __name__ == "__main__":
    main()
