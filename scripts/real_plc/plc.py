#!/usr/bin/env python3
"""Claude-side client for PlcBridge v2 (file mailbox).
  plc.py status
  plc.py read TAG[@type[@count]] ...
  plc.py write TAG[@type]=VALUE ...        (VALUE is JSON: 1, 2.5, true, "txt", [1,2])
  plc.py list [all|controller|Program:X] [--filter RX] [--refresh] [--limit N]
  plc.py watch --ms 100 --s 10 TAG[@type] ...      (blocks until done)
  plc.py watchget WATCH_ID [--rows N]
  plc.py revert REQUEST_ID | --all
  plc.py lease [--ttl S] [--holder NAME]   take the lease (heartbeat starts); then a person sets LLM_Enable
  plc.py renew | release
  plc.py journal [N] [--kind K]
  plc.py note TEXT [--kind finding]
  plc.py raw '{"op":"read","tags":["X"]}'
Writes and reverts need a lease. The lease id is kept in state/cli_lease.json and sent with every request,
which renews it. If it lapses (default 120 s without a call) the PLC disarms and a person must re-arm.
"""
import json, os, sys, time, datetime
EX = os.environ.get("PLCBRIDGE_DIR", os.path.expanduser("~/mnt/Projects/_plc_bridge"))
LEASE_FILE = os.path.join(EX, "state", "cli_lease.json")

def spec(s):
    p = s.split("@")
    d = {"name": p[0]}
    if len(p) > 1 and p[1]: d["type"] = p[1]
    if len(p) > 2: d["count"] = int(p[2])
    return d

def saved_lease():
    try:
        with open(LEASE_FILE) as f: return json.load(f).get("lease")
    except (OSError, ValueError):
        return None

def forget_lease():
    try: os.remove(LEASE_FILE)
    except OSError: pass

def send(req, timeout=15, attach=True):
    if attach and "lease" not in req:
        l = saved_lease()
        if l: req["lease"] = l
    rid = "r" + datetime.datetime.now().strftime("%Y%m%d_%H%M%S_%f")
    tmp = os.path.join(EX, "in", rid + ".tmp")
    with open(tmp, "w") as f: json.dump(req, f)
    os.replace(tmp, os.path.join(EX, "in", rid + ".json"))
    out = os.path.join(EX, "out", rid + ".json")
    t0 = time.time()
    while time.time() - t0 < timeout:
        if os.path.exists(out):
            time.sleep(0.05)
            with open(out) as f: r = json.load(f)
            if not r.get("ok") and "is not valid" in str(r.get("error", "")) and req.get("lease"):
                forget_lease()
                r["hint"] = "saved lease dropped - run: plc.py lease, then have a person set LLM_Enable"
            return r
        time.sleep(0.05)
    sys.exit(f"timeout: no reply for {rid} - is PlcBridge running? (plc.py status)")

def wait_file(name, timeout):
    p = os.path.join(EX, "out", name)
    t0 = time.time()
    while time.time() - t0 < timeout:
        if os.path.exists(p):
            time.sleep(0.05)
            with open(p) as f: return json.load(f)
        time.sleep(0.2)
    sys.exit(f"timeout waiting for {name}")

def opt(rest, flag, cast=str, default=None):
    if flag in rest:
        i = rest.index(flag); v = cast(rest[i + 1]); del rest[i:i + 2]
        return v
    return default

def main(a):
    if not a: sys.exit(__doc__)
    cmd, rest = a[0], a[1:]
    if cmd == "status":
        p = os.path.join(EX, "out", "status.json")
        if not os.path.exists(p): sys.exit("no status.json - bridge never ran")
        age = time.time() - os.path.getmtime(p)
        with open(p) as f: st = json.load(f)
        st["status_age_s"] = round(age, 1)
        if age > 10: st["WARNING"] = "status stale - bridge probably not running"
        st["cli_lease"] = saved_lease()
        r = st
    elif cmd == "read":
        r = send({"op": "read", "tags": [spec(s) for s in rest]})
    elif cmd == "write":
        ws = []
        for s in rest:
            k, v = s.split("=", 1)
            d = spec(k)
            try: d["value"] = json.loads(v)
            except ValueError: d["value"] = v
            ws.append(d)
        r = send({"op": "write", "writes": ws})
    elif cmd == "list":
        req = {"op": "list"}
        if "--refresh" in rest: req["refresh"] = True; rest.remove("--refresh")
        f = opt(rest, "--filter")
        if f: req["filter"] = f
        n = opt(rest, "--limit", int)
        if n: req["limit"] = n
        if rest: req["scope"] = rest[0]
        r = send(req, 60)
    elif cmd == "watch":
        ms = opt(rest, "--ms", int, 100)
        s = opt(rest, "--s", float, 10.0)
        r0 = send({"op": "watch", "tags": [spec(x) for x in rest], "interval_ms": ms, "duration_s": s})
        if not r0.get("ok"): r = r0
        else:
            r = wait_file(r0["id"] + "_done.json", s + 30)
            r["csv_local"] = os.path.join(EX, "out", r0["id"] + ".csv")
    elif cmd == "watchget":
        rows = opt(rest, "--rows", int, 0)
        r = send({"op": "watch_get", "watch": rest[0], "rows": rows})
    elif cmd == "revert":
        r = send({"op": "revert", "all": True} if rest == ["--all"] else {"op": "revert", "request": rest[0]})
    elif cmd == "lease":
        req = {"op": "lease_acquire", "holder": opt(rest, "--holder", str, "claude-cli")}
        ttl = opt(rest, "--ttl", int)
        if ttl: req["ttl_s"] = ttl
        r = send(req, attach=False)
        if r.get("ok"):
            os.makedirs(os.path.dirname(LEASE_FILE), exist_ok=True)
            with open(LEASE_FILE, "w") as f: json.dump({"lease": r["lease"], "holder": r["holder"]}, f)
    elif cmd == "renew":
        r = send({"op": "lease_renew"})
    elif cmd == "release":
        l = saved_lease()
        if not l: sys.exit("no saved lease")
        r = send({"op": "lease_release", "lease": l}, attach=False)
        if r.get("ok") or "does not match" in str(r.get("error", "")): forget_lease()
    elif cmd == "journal":
        req = {"op": "journal_read"}
        k = opt(rest, "--kind")
        if k: req["kind"] = k
        if rest: req["n"] = int(rest[0])
        r = send(req)
    elif cmd == "note":
        req = {"op": "journal_add", "kind": opt(rest, "--kind", str, "note")}
        req["text"] = " ".join(rest)
        r = send(req)
    elif cmd == "raw":
        r = send(json.loads(rest[0]), 60)
    else:
        sys.exit(__doc__)
    print(json.dumps(r, indent=1))

if __name__ == "__main__":
    main(sys.argv[1:])
