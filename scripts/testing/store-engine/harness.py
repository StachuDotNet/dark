#!/usr/bin/env python3
"""Crash harness for Darklang.Store.Engine.

Each round runs writers (and sometimes readers) as separate `dark run` processes on one store,
kills writers with SIGKILL at random moments, sometimes tears a file's tail the way a crash in
the middle of a write would, then checks that the store reopens with every acknowledged op and
whole batches only. A writer acknowledges a batch (a line in its ack file) only after its append
returned, so an acked op that is missing after a reopen is a lost commit.

    harness.py --cli <dark> --store <dir> --rounds N [--seed S] [--base <store>]
"""
import argparse, hashlib, json, os, random, shutil, signal, struct, subprocess, sys, time


def run_args(a, script, *rest):
    allow = "; ".join(f"file {m} {p}" for p in (a.store, a.acks) for m in ("read", "write"))
    return [a.cli, "run", "--allow", allow, os.path.join(a.scripts, script), *rest]


def start(a, script, *rest):
    return subprocess.Popen(run_args(a, script, *rest), stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT, text=True, start_new_session=True)


def kill(p):
    try:
        os.killpg(p.pid, signal.SIGKILL)
    except ProcessLookupError:
        pass
    p.wait()


# -- the file format, read independently of the Dark code --------------------------------

def records(path):
    """The good records of a framed file: (start, end, header dict, check)."""
    try:
        data = open(path, "rb").read()
    except FileNotFoundError:
        return [], 0
    out, at, prev = [], 0, "0" * 16
    while at + 12 <= len(data):
        (n,) = struct.unpack_from("<I", data, at)
        if n < 4 or at + 12 + n > len(data):
            break
        body = data[at + 12: at + 12 + n]
        check = hashlib.sha256(prev.encode() + body).digest()[:8].hex().upper()
        if check != data[at + 4: at + 12].hex().upper():
            break
        (h,) = struct.unpack_from("<I", body, 0)
        try:
            header = json.loads(body[4: 4 + h]) if h else {}
        except ValueError:
            header = {}
        out.append((at, at + 12 + n, header, check))
        at, prev = at + 12 + n, check
    return out, len(data)


def read_acks(acks):
    got = {}
    for f in os.listdir(acks):
        for line in open(os.path.join(acks, f)).read().split("\n")[:-1]:
            tag, _, last = line.split(" ")
            got[tag] = max(got.get(tag, 0), int(last))
    return got


def tear(a, rng):
    """Leave a torn tail, as a crash mid-write would. Only bytes no acked op depends on."""
    log, pack = os.path.join(a.store, "log"), os.path.join(a.store, "pack")
    if not (os.path.exists(log) and os.path.exists(pack)):
        return "none"
    recs, size = records(log)
    acks = read_acks(a.acks)
    mode = rng.choice(["truncate-last-batch", "garbage-log", "torn-pack", "dup-batch", "torn-snapshot"])
    if mode in ("truncate-last-batch", "dup-batch") and recs:
        # the last committed batch: the records after the last-but-one `last` marker
        ends = [i for i, r in enumerate(recs) if r[2].get("last")]
        if not ends:
            return "none"
        lo = ends[-2] + 1 if len(ends) > 1 else 0
        batch = recs[lo: ends[-1] + 1]
        acked = all(
            int(r[2]["location"].rsplit(".n", 1)[1]) <= acks.get(r[2]["location"].split(".")[1], 0)
            for r in batch if r[2].get("kind") == "set-name" and r[2]["location"].startswith("Crash."))
        start, end = batch[0][0], batch[-1][1]
        if mode == "truncate-last-batch" and not acked:
            cut = rng.randrange(start + 1, end)
            os.truncate(log, cut)
            return f"truncate-last-batch(unacked, cut {cut - start}/{end - start} bytes)"
        # acked or asked for: a torn copy of the batch past the end; the chain must refuse it
        chunk = open(log, "rb").read()[start:end]
        with open(log, "r+b") as f:
            f.seek(recs[-1][1])
            f.write(chunk[: rng.randrange(1, len(chunk) + 1)])
        return "dup-batch(torn copy of the last batch past the end)"
    if mode == "garbage-log":
        with open(log, "ab") as f:
            f.write(struct.pack("<I", rng.randrange(4, 400)) + os.urandom(rng.randrange(0, 200)))
        return "garbage-log"
    if mode == "torn-pack":
        precs, _ = records(pack)
        if not precs:
            return "none"
        s, e, _, _ = precs[-1]
        chunk = open(pack, "rb").read()[s:e]
        with open(pack, "r+b") as f:
            f.seek(precs[-1][1])
            f.write(chunk[: rng.randrange(1, len(chunk))])
        return "torn-pack"
    if mode == "torn-snapshot":
        snap = os.path.join(a.store, "index.snap")
        if os.path.exists(snap) and os.path.getsize(snap) > 1:
            os.truncate(snap, rng.randrange(1, os.path.getsize(snap)))
            return "torn-snapshot"
    return "none"


def verify(a):
    p = subprocess.run(run_args(a, "verify.dark", a.store, a.acks, "full", "0"),
                       capture_output=True, text=True)
    out = (p.stdout + p.stderr).strip().splitlines()
    return p.returncode == 0, (out[-1] if out else f"rc {p.returncode}")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cli", required=True)
    ap.add_argument("--scripts", default=os.path.dirname(os.path.abspath(__file__)))
    ap.add_argument("--store", required=True)
    ap.add_argument("--rounds", type=int, default=20)
    ap.add_argument("--seed", type=int, default=1)
    ap.add_argument("--base", help="start from a copy of this store dir")
    a = ap.parse_args()
    a.acks = a.store + "-acks"
    rng = random.Random(a.seed)
    shutil.rmtree(a.store, ignore_errors=True)
    shutil.rmtree(a.acks, ignore_errors=True)
    if a.base:
        shutil.copytree(a.base, a.store)
    os.makedirs(a.acks)

    tally = {"rounds": 0, "kills": 0, "kills_mid_snapshot": 0, "torn": 0, "verify_ok": 0,
             "verify_fail": 0, "reader_views": 0, "reader_fail": 0, "lock_refused": 0,
             "writers": 0, "torn_writes": 0}
    t0 = time.monotonic()
    for r in range(1, a.rounds + 1):
        scenario = rng.choice(["kill-append", "kill-snapshot", "concurrent", "torn-write"])
        procs, readers = [], []
        nwriters = rng.randint(2, 3) if scenario == "concurrent" else 1
        for w in range(nwriters):
            tag = f"r{r}w{w}"
            every = "1" if scenario == "kill-snapshot" else "5"
            wait = "nowait" if (scenario == "concurrent" and w == nwriters - 1) else "wait"
            torn = []
            if scenario == "torn-write":
                torn = [str(rng.randint(1, 40)), rng.choice(["log", "pack"]), str(rng.randint(1, 999))]
            procs.append((tag, start(a, "writer.dark", a.store, tag,
                                     os.path.join(a.acks, tag), "400", wait, every, *torn)))
        if scenario == "concurrent":
            readers = [start(a, "verify.dark", a.store, a.acks, "read", "6") for _ in range(2)]
        tally["writers"] += nwriters
        # kill each writer at a random moment; the CLI takes about 2 s to start
        span = 30.0 if scenario == "torn-write" else 6.0
        deadline = {tag: time.monotonic() + rng.uniform(1.5, span) for tag, _ in procs}
        tmp = os.path.join(a.store, "index.snap.tmp")
        while any(p.poll() is None for _, p in procs):
            now = time.monotonic()
            # in a snapshot scenario, also kill the moment a save is under way
            mid_save = scenario == "kill-snapshot" and os.path.exists(tmp) and rng.random() < 0.05
            for tag, p in procs:
                if p.poll() is None and (now >= deadline[tag] or mid_save):
                    kill(p)
                    tally["kills"] += 1
                    if os.path.exists(tmp):
                        tally["kills_mid_snapshot"] += 1
            time.sleep(0.002)
        for tag, p in procs:
            out = p.stdout.read()
            if p.returncode == 3:
                tally["lock_refused"] += 1
            if p.returncode == 4:
                tally["torn_writes"] += 1
        for rp in readers:
            out = rp.communicate()[0].strip().splitlines()
            last = out[-1] if out else ""
            if last.startswith("READER OK"):
                tally["reader_views"] += 6
            else:
                tally["reader_fail"] += 1
                print(f"  round {r}: reader: {last}", flush=True)
        torn = "none"
        if rng.random() < 0.6:
            torn = tear(a, rng)
            if torn != "none":
                tally["torn"] += 1
        ok, line = verify(a)
        tally["rounds"] += 1
        tally["verify_ok" if ok else "verify_fail"] += 1
        print(f"round {r:3d} {scenario:13s} torn={torn:60s} {line}", flush=True)
    tally["acked_ops"] = 2 * sum(read_acks(a.acks).values())
    tally["minutes"] = round((time.monotonic() - t0) / 60, 1)
    print(json.dumps(tally), flush=True)
    sys.exit(0 if tally["verify_fail"] == 0 and tally["reader_fail"] == 0 else 1)


if __name__ == "__main__":
    main()
