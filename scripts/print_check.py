#!/usr/bin/env python3
"""The capture-printer spec's "done when" checks, against a live orchestrator.

    eval "$(infra/aws/info.sh --env)"; scripts/print_check.py

Two environments (Acme, Birch) each get an order; then both print an invoice and a label at the same moment.
Checks: each PDF lands within 5 s with no dialog, each label lands as raw ZPL, and the two environments' files stay
separate. Deletes its own environments only.
"""
import json, os, ssl, sys, threading, time, urllib.parse, urllib.request
sys.path.insert(0, os.path.dirname(__file__))
from timing import call, ok  # noqa: E402

CTX = ssl.create_default_context()


def post(url, form):
    req = urllib.request.Request(url, urllib.parse.urlencode(form).encode())
    with urllib.request.urlopen(req, context=CTX, timeout=60) as r:
        return r.geturl(), r.read().decode()


def main():
    envs, report = [], {}
    try:
        for cust in ("Acme", "Birch"):
            e = ok(call("create_environment", customer=cust, build="3.14.1"), "create")
            envs.append(e)
            url, _ = post(e["url"].rstrip("/") + "/orders", {"custid": 1, "ship_state": "", "part1": 1, "qty1": 3, "discount_pct": 0, "shipping": 10})
            e["order_url"] = url.split("?")[0]
            print(f"{cust}: {e['id']} {e['url']} order {e['order_url'].rsplit('/', 1)[1]}", flush=True)

        # Both environments print an invoice and a label at the same moment.
        started = {}
        def fire(e, what):
            started[(e["id"], what)] = time.time()
            post(f"{e['order_url']}/{what}", {})
        threads = [threading.Thread(target=fire, args=(e, w)) for e in envs for w in ("print", "label")]
        for t in threads: t.start()
        for t in threads: t.join()

        # Poll until each environment has one PDF and one ZPL.
        landed = {}
        deadline = time.time() + 30
        while time.time() < deadline and len(landed) < 4:
            for e in envs:
                for f in ok(call("list_print_output", id=e["id"]), "list"):
                    key = (e["id"], "print" if f["kind"] == "pdf" else "label")
                    landed.setdefault(key, (time.time(), f))
            time.sleep(0.5)

        for e in envs:
            for what in ("print", "label"):
                key = (e["id"], what)
                if key not in landed:
                    report[f"{e['customer']} {what}"] = "NOT CAPTURED"
                    continue
                t, f = landed[key]
                body = ok(call("get_print_output", id=e["id"], file=f["file"]), "get")
                if what == "print":
                    import base64
                    data = base64.b64decode(body["pdf_base64"])
                    fmt_ok = data[:5] == b"%PDF-"
                else:
                    data = body["text"].encode()
                    fmt_ok = body["text"].lstrip().startswith("^XA") and e["customer"] in body["text"]
                report[f"{e['customer']} {what}"] = {
                    "file": f["file"], "bytes": f["bytes"], "seconds_to_land_upper_bound": round(t - started[key], 1), "format_ok": fmt_ok,
                    "within_5s": t - started[key] <= 5.5,
                }
        a, b = envs
        report["separate"] = all(
            any(f["kind"] == k for f in ok(call("list_print_output", id=x["id"]), "list")) for x in (a, b) for k in ("pdf", "zpl")
        ) and len(ok(call("list_print_output", id=a["id"]), "list")) == 2 and len(ok(call("list_print_output", id=b["id"]), "list")) == 2
    finally:
        for e in envs:
            call("delete_environment", id=e["id"])
    print(json.dumps(report, indent=1))


if __name__ == "__main__":
    main()
