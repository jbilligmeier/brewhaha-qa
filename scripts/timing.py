#!/usr/bin/env python3
"""Run the proof of concept's "done means" checks against an orchestrator and save the results as JSON.

    MCP_URL=https://<host>/mcp MCP_KEY=<key> scripts/timing.py [--customer Acme] [--runs 5] [--out out/timings.json]

Checks: golden refresh time, N fast creates, baseline at both builds, 3.14.0 vs 3.14.1 side by side ("fixed" label),
three environments at once (own data, no cross-access), the version mismatch error, and cleanup.
"""
import argparse, json, os, re, sys, time, urllib.parse, urllib.request, urllib.error

URL, KEY = os.environ["MCP_URL"], os.environ["MCP_KEY"]


def call(tool, **args):
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": tool, "arguments": args}}).encode()
    req = urllib.request.Request(URL, body, {"X-Api-Key": KEY, "Content-Type": "application/json",
                                             "Accept": "application/json, text/event-stream"})
    started = time.time()
    with urllib.request.urlopen(req, timeout=3600) as r:
        raw = r.read().decode()
    wall = round(time.time() - started, 2)
    msgs = [l[5:].strip() for l in raw.splitlines() if l.startswith("data:")] or [raw]
    d = json.loads(msgs[-1])
    if "error" in d:
        raise RuntimeError(f"{tool}: {d['error']}")
    res = d["result"]
    text = " ".join(c.get("text", "") for c in res.get("content", []))
    if res.get("isError"):
        return {"error": text, "wall_seconds": wall}
    out = res.get("structuredContent")
    if out is None:
        out = json.loads(text)
    if isinstance(out, dict) and set(out) == {"result"}:
        out = out["result"]
    return {"result": out, "wall_seconds": wall}


def page(url, path="/parts"):
    with urllib.request.urlopen(url.rstrip("/") + path, timeout=30) as r:
        return r.read().decode()


def place_order(url, custid, lines, discount_pct, shipping):
    """Submit the New order form the way a browser would; return the totals shown on the saved order's page."""
    form = {"custid": custid, "ship_state": "", "discount_pct": discount_pct, "shipping": shipping}
    for i, (part, qty) in enumerate(lines, 1):
        form[f"part{i}"], form[f"qty{i}"] = part, qty
    data = urllib.parse.urlencode(form).encode()
    with urllib.request.urlopen(urllib.request.Request(url.rstrip("/") + "/orders", data), timeout=30) as r:
        html = r.read().decode()
    return {k: re.search(rf'id="{k}">(?:<strong>)?-?([0-9.%]+)', html).group(1) for k in ("subtotal", "discount", "taxable", "tax", "total")}


CREATED = set()   # only environments this run made; other people's are never touched


def ok(r, what):
    if "error" in r:
        raise RuntimeError(f"{what} failed: {r['error']}")
    res = r["result"]
    if isinstance(res, dict) and "id" in res and "url" in res and what.startswith("create"):
        CREATED.add(res["id"])
    return res


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--customer", default="Acme")
    ap.add_argument("--other", default="Birch")
    ap.add_argument("--runs", type=int, default=5)
    ap.add_argument("--out", default="out/timings.json")
    ap.add_argument("--skip-golden", action="store_true")
    ap.add_argument("--skip-baseline", action="store_true", help="hosts without a baseline path (S3)")
    a = ap.parse_args()
    report = {"started": time.strftime("%Y-%m-%d %H:%M:%S"), "customer": a.customer}
    log = lambda *m: print(time.strftime("[%H:%M:%S]"), *m, flush=True)

    if not a.skip_golden:
        log("golden refresh for", a.customer, "and", a.other)
        report["golden"] = [ok(call("refresh_golden_store", customer=c), "golden") for c in (a.customer, a.other)]

    log(f"{a.runs} fast creates")
    report["fast"] = []
    for i in range(a.runs):
        r = ok(call("create_environment", customer=a.customer, build="3.14.0"), "create fast")
        assert a.customer.lower() in page(r["url"]).lower() or "Parts:" in page(r["url"])
        report["fast"].append({"seconds": r["seconds_taken"], "steps": r["steps"]})
        log("  run", i + 1, r["seconds_taken"], "s")
        ok(call("delete_environment", id=r["id"]), "delete")

    report["baseline"] = {}
    for build in ([] if a.skip_baseline else ["3.14.0", "3.14.1"]):
        r = ok(call("create_environment", customer=a.customer, build=build, method="baseline"), "create baseline")
        report["baseline"][build] = {"seconds": r["seconds_taken"], "steps": r["steps"]}
        log("  baseline", build, r["seconds_taken"], "s")
        ok(call("delete_environment", id=r["id"]), "delete")

    log("3.14.0 and 3.14.1 side by side, plus a third customer")
    e10 = ok(call("create_environment", customer=a.customer, build="3.14.0"), "create 3.14.0")
    e11 = ok(call("create_environment", customer=a.customer, build="3.14.1"), "create 3.14.1")
    e3 = ok(call("create_environment", customer=a.other, build="3.14.0"), "create other")
    p10, p11, p3 = page(e10["url"]), page(e11["url"]), page(e3["url"])
    report["versions"] = {
        "010_seconds": e10["seconds_taken"], "011_seconds": e11["seconds_taken"],
        "010_has_fixed_label": 'id="fixed-label"' in p10, "011_has_fixed_label": 'id="fixed-label"' in p11,
        "updater_in_011_steps": any("FakeUpdater" in s["step"] for s in e11["steps"]),
    }
    titles = {k: (re.search(r"<h1>Parts: ([^<]*)", p) or [None, None])[1] for k, p in (("a10", p10), ("a11", p11), ("other", p3))}
    mark = f"T{int(time.time())}"
    ok(call("run_sql", id=e10["id"], sql=f"INSERT dbo.parts (partno, descr) VALUES ('{mark}', 'concurrency check')"), "insert")
    cross = call("run_sql", id=e10["id"], sql=f"SELECT COUNT(*) FROM [{e3['databases'][a.other]}].dbo.parts")
    source = call("run_sql", id=e10["id"], sql="SELECT * FROM OPENROWSET('SQLNCLI', 'Server=sim-source;Trusted_Connection=yes;', 'SELECT 1')")
    report["concurrent"] = {
        "titles": titles,
        "mark_only_in_its_env": mark in page(e10["url"]) and mark not in page(e11["url"]) and mark not in page(e3["url"]),
        "cross_env_blocked": "error" in cross, "cross_env_error": cross.get("error", "")[:300],
        "source_blocked": "error" in source, "source_error": source.get("error", "")[:300],
        "listed": len([e for e in ok(call("list_environments"), "list") if e["id"] in CREATED]),
    }
    log("  ", report["concurrent"])

    log("tax bug: discounted Acme order to Texas (shipping taxable), and a Birch order to Arizona")
    order = dict(custid=1, lines=[(1, 10), (2, 4)], discount_pct=10, shipping=40)
    report["tax"] = {
        "acme_tx_discounted_010": place_order(e10["url"], **order),
        "acme_tx_discounted_011": place_order(e11["url"], **order),
        "acme_tx_no_discount_010": place_order(e10["url"], **{**order, "discount_pct": 0}),
        "acme_tx_no_discount_011": place_order(e11["url"], **{**order, "discount_pct": 0}),
        "birch_az_discounted_010": place_order(e3["url"], **{**order, "custid": 2}),
    }
    t = report["tax"]
    report["tax"]["bug_on_010"] = t["acme_tx_discounted_010"]["tax"] != t["acme_tx_discounted_011"]["tax"]
    report["tax"]["no_discount_agrees"] = t["acme_tx_no_discount_010"]["tax"] == t["acme_tx_no_discount_011"]["tax"]
    log("  ", {k: v for k, v in t.items()})

    log("reset")
    rs = ok(call("reset_environment", id=e10["id"]), "reset")
    report["reset"] = {"seconds": rs["seconds_taken"], "mark_gone": mark not in page(e10["url"])}

    log("version mismatch")
    mm = call("create_environment", customer=a.customer, build="3.14.1", app_build="3.14.0")
    report["mismatch"] = {"failed": "error" in mm, "message": mm.get("error", "")[:500]}

    for env_id in sorted(CREATED):
        call("delete_environment", id=env_id)   # some were already deleted along the way
    report["left_after_cleanup"] = len([e for e in ok(call("list_environments"), "list") if e["id"] in CREATED])
    report["finished"] = time.strftime("%Y-%m-%d %H:%M:%S")
    os.makedirs(os.path.dirname(a.out) or ".", exist_ok=True)
    json.dump(report, open(a.out, "w"), indent=1)
    log("saved", a.out)


if __name__ == "__main__":
    main()
