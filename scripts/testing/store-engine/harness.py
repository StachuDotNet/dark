#!/usr/bin/env python3
"""Crash harness for Darklang.Store.Engine.

Each round runs writers (and sometimes readers) as separate `dark run` processes on one store,
kills writers with SIGKILL at random moments, sometimes tears a file's tail the way a crash in
the middle of a write would, then checks that the store reopens with every acknowledged op and
whole batches only. A writer acknowledges a batch (a line in its ack file) only after its append
returned, so an acked op that is missing after a reopen is a lost commit.

With --strace, power-loss rounds run the writer under strace, then undo what no fsync covered:
each write after its file's last fsync is kept, lost or torn, and a rename no directory fsync
followed may not have happened.

    harness.py --cli <dark> --store <dir> --rounds N [--seed S] [--base <store>] [--strace <strace>]
"""
import argparse, hashlib, json, os, random, re, shutil, signal, struct, subprocess, sys, time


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
    """The good records of a framed file: (start, end, header lines)."""
    try:
        data = open(path, "rb").read()
    except FileNotFoundError:
        return [], 0
    out, at, prev = [], 0, bytes(8)
    while at + 12 <= len(data):
        (n,) = struct.unpack_from("<I", data, at)
        if n < 4 or at + 12 + n > len(data):
            break
        body = data[at + 12: at + 12 + n]
        check = hashlib.sha256(prev + body).digest()[:8]
        if check != data[at + 4: at + 12]:
            break
        (h,) = struct.unpack_from("<I", body, 0)
        try:
            lines = body[4: 4 + h].decode().split("\n")
        except ValueError:
            lines = []
        out.append((at, at + 12 + n, lines))
        at, prev = at + 12 + n, check
    return out, len(data)


def read_acks(acks):
    got = {}
    for f in os.listdir(acks):
        for line in open(os.path.join(acks, f)).read().split("\n")[:-1]:
            tag, _, last = line.split(" ")
            got[tag] = max(got.get(tag, 0), int(last))
    return got


def crash_names(lines):
    """(tag, k) of each crash name a record binds."""
    out = []
    for line in lines:
        f = line.split("\t")
        if len(f) >= 6 and f[0] == "op" and f[4] == "set-name" and f[5].startswith("Crash."):
            _, tag, n = f[5].split(".")
            out.append((tag, int(n[1:])))
    return out


def tear(a, rng):
    """Leave a torn tail, as a crash mid-write would. Only bytes no acked op depends on."""
    log, pack = os.path.join(a.store, "log"), os.path.join(a.store, "pack")
    if not (os.path.exists(log) and os.path.exists(pack)):
        return "none"
    recs, size = records(log)
    acks = read_acks(a.acks)
    mode = rng.choice(["truncate-last-append", "garbage-log", "torn-pack", "dup-append", "torn-snapshot"])
    if mode in ("truncate-last-append", "dup-append") and recs:
        start, end, lines = recs[-1]
        acked = all(k <= acks.get(tag, 0) for tag, k in crash_names(lines))
        if mode == "truncate-last-append" and not acked:
            cut = rng.randrange(start + 1, end)
            os.truncate(log, cut)
            return f"truncate-last-append(unacked, cut {cut - start}/{end - start} bytes)"
        # acked or asked for: a torn copy of the append past the end; the chain must refuse it
        chunk = open(log, "rb").read()[start:end]
        with open(log, "r+b") as f:
            f.seek(end)
            f.write(chunk[: rng.randrange(1, len(chunk) + 1)])
        return "dup-append(torn copy of the last append past the end)"
    if mode == "garbage-log":
        with open(log, "ab") as f:
            f.write(struct.pack("<I", rng.randrange(4, 400)) + os.urandom(rng.randrange(0, 200)))
        return "garbage-log"
    if mode == "torn-pack":
        with open(pack, "ab") as f:
            f.write(os.urandom(rng.randrange(1, 300)))
        return "torn-pack"
    if mode == "torn-snapshot":
        snap = os.path.join(a.store, "index.snap")
        if os.path.exists(snap) and os.path.getsize(snap) > 1:
            os.truncate(snap, rng.randrange(1, os.path.getsize(snap)))
            return "torn-snapshot"
    return "none"


# -- power loss: what a writer wrote that no fsync covered may be lost -------------------

def start_traced(a, journal, script, *rest):
    """A writer under strace, which records its writes, fsyncs and renames."""
    env = dict(os.environ, LD_LIBRARY_PATH=os.path.dirname(a.strace))
    cmd = [a.strace, "-f", "-qq", "-s", "0", "-o", journal,
           "-e", "trace=openat,open,pwrite64,write,fsync,fdatasync,rename,renameat,renameat2,close",
           *run_args(a, script, *rest)]
    return subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                            start_new_session=True, env=env)


def kill_traced(p):
    """Kill the traced writer, not strace, so the journal is complete up to the kill."""
    try:
        kids = open(f"/proc/{p.pid}/task/{p.pid}/children").read().split()
    except OSError:
        kids = []
    for k in kids:
        try:
            os.kill(int(k), signal.SIGKILL)
        except ProcessLookupError:
            pass
    try:
        p.wait(timeout=20)
    except subprocess.TimeoutExpired:
        kill(p)


CALL = re.compile(r'^(\d+)\s+(\w+)\((.*)\)\s+=\s+(-?\d+)')


def journal_events(path, store):
    """(file, event) in order: ("write", offset, length), ("sync",), ("rename", to), ("dirsync",)."""
    lines, pending = [], {}
    for raw in open(path, errors="replace"):
        pid = raw.split(" ", 1)[0]
        if raw.rstrip().endswith("<unfinished ...>"):
            pending[pid] = raw.rstrip()[: -len("<unfinished ...>")]
            continue
        m = re.match(r"^(\d+)\s+<\.\.\. \w+ resumed>(.*)$", raw.rstrip())
        if m:
            raw = pending.pop(pid, "") + m.group(2)
        lines.append(raw.rstrip())
    fds, events = {}, []

    def resolve(dirfd, name):
        if name.startswith("/"):
            return name
        base = fds.get(int(dirfd), "") if dirfd.strip().lstrip("-").isdigit() else os.getcwd()
        return base.rstrip("/") + "/" + name

    def ours(path):
        return path == store or path.startswith(store.rstrip("/") + "/")

    for line in lines:
        m = CALL.match(line)
        if not m:
            continue
        call, args, ret = m.group(2), m.group(3), int(m.group(4))
        if ret < 0:
            continue
        names = re.findall(r'"([^"]*)"', args)
        parts = [x.strip() for x in args.split(",")]
        if call == "openat" and names:
            fds[ret] = resolve(parts[0], names[0])
        elif call == "open" and names:
            fds[ret] = resolve("AT_FDCWD", names[0])
        elif call == "close":
            fds.pop(int(parts[0]), None)
        elif call == "pwrite64":
            path = fds.get(int(parts[0]), "")
            if ours(path):
                events.append((path, ("write", int(parts[-1]), ret)))
        elif call in ("fsync", "fdatasync"):
            path = fds.get(int(args), "")
            if ours(path):
                kind = ("dirsync",) if path.rstrip("/") == store.rstrip("/") else ("sync",)
                events.append((path, kind))
        elif call == "rename" and len(names) == 2:
            if ours(resolve("AT_FDCWD", names[0])):
                events.append((resolve("AT_FDCWD", names[0]), ("rename", resolve("AT_FDCWD", names[1]))))
        elif call.startswith("renameat") and len(names) == 2:
            old = resolve(parts[0], names[0])
            new = resolve(parts[2], names[1])
            if ours(old):
                events.append((old, ("rename", new)))
    return events


def lose_unsynced(a, journal, sizes, rng):
    """Leave the store as a power loss could: each write no fsync covered is kept, lost or torn,
    and a rename no directory fsync covered may not have happened."""
    events = journal_events(journal, a.store)
    files = {}  # path -> list of events since the file was last synced
    synced_size = dict(sizes)
    renamed = []
    for path, ev in events:
        if ev[0] == "write":
            files.setdefault(path, []).append(ev)
        elif ev[0] == "sync":
            for (_, off, n) in files.get(path, []):
                synced_size[path] = max(synced_size.get(path, 0), off + n)
            files[path] = []
        elif ev[0] == "rename":
            files[ev[1]] = files.pop(path, [])
            synced_size[ev[1]] = synced_size.pop(path, 0)
            renamed.append(ev[1])
        elif ev[0] == "dirsync":
            renamed = []
    lost = 0
    for path, writes in files.items():
        if not writes or not os.path.exists(path):
            continue
        data = bytearray(open(path, "rb").read())
        keep_to = synced_size.get(path, 0)
        for (_, off, n) in writes:
            fate = rng.choice(["keep", "lose", "tear"])
            if fate == "keep":
                keep_to = max(keep_to, off + n)
                continue
            lost += 1
            cut = off + (rng.randrange(0, n) if fate == "tear" else 0)
            if fate == "tear":
                keep_to = max(keep_to, cut)
            for i in range(cut, min(off + n, len(data))):
                data[i] = rng.randrange(256)
        with open(path, "wb") as f:
            f.write(bytes(data[: max(keep_to, 0)]))
    for path in renamed:
        if rng.random() < 0.5 and os.path.exists(path):
            os.remove(path)
            lost += 1
    writes = sum(1 for _, ev in events if ev[0] == "write")
    syncs = sum(1 for _, ev in events if ev[0] != "write")
    return f"power-loss({writes} writes, {syncs} syncs/renames; {lost} unsynced lost or torn)"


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
    ap.add_argument("--strace", help="strace binary: adds power-loss rounds")
    ap.add_argument("--scenario", help="run only this scenario")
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
        scenarios = ["kill-append", "kill-snapshot", "concurrent", "torn-write"]
        scenario = a.scenario or rng.choice(scenarios + (["power-loss", "power-loss"] if a.strace else []))
        journal = a.store + "-journal"
        sizes = {os.path.join(a.store, f): os.path.getsize(os.path.join(a.store, f))
                 for f in ("log", "pack", "index.snap") if os.path.exists(os.path.join(a.store, f))}
        procs, readers = [], []
        nwriters = rng.randint(2, 3) if scenario == "concurrent" else 1
        for w in range(nwriters):
            tag = f"r{r}w{w}"
            every = "1" if scenario == "kill-snapshot" else "3" if scenario == "power-loss" else "5"
            wait = "nowait" if (scenario == "concurrent" and w == nwriters - 1) else "wait"
            torn = []
            if scenario == "torn-write":
                torn = [str(rng.randint(1, 40)), rng.choice(["log", "pack"]), str(rng.randint(1, 999))]
            args = (a.store, tag, os.path.join(a.acks, tag), "400", wait, every, *torn)
            if scenario == "power-loss":
                procs.append((tag, start_traced(a, journal, "writer.dark", *args)))
            else:
                procs.append((tag, start(a, "writer.dark", *args)))
        if scenario == "concurrent":
            readers = [start(a, "verify.dark", a.store, a.acks, "read", "6") for _ in range(2)]
        tally["writers"] += nwriters
        # kill each writer at a random moment; the CLI takes about 2 s to start
        span = 30.0 if scenario in ("torn-write", "power-loss") else 6.0
        deadline = {tag: time.monotonic() + rng.uniform(1.5, span) for tag, _ in procs}
        tmp = os.path.join(a.store, "index.snap.tmp")
        while any(p.poll() is None for _, p in procs):
            now = time.monotonic()
            # in a snapshot scenario, also kill the moment a save is under way
            mid_save = scenario == "kill-snapshot" and os.path.exists(tmp) and rng.random() < 0.05
            for tag, p in procs:
                if p.poll() is None and (now >= deadline[tag] or mid_save):
                    if scenario == "power-loss":
                        kill_traced(p)
                    else:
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
        if scenario == "power-loss":
            torn = lose_unsynced(a, journal, sizes, rng)
            tally["power_losses"] = tally.get("power_losses", 0) + 1
        elif rng.random() < 0.6:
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
