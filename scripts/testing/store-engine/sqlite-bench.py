# sqlbench.py <db> <names-out>: SQLite side of the measurements, on a read-only copy
import sqlite3, sys, random, time
db, out = sys.argv[1], sys.argv[2]
t = time.monotonic()
c = sqlite3.connect("file:" + db + "?mode=ro", uri=True)
c.execute("select count(*) from locations").fetchall()
print(f"sqlite open+first query ms {1000*(time.monotonic()-t):.1f}")
rows = c.execute("select branch_id, owner, modules, name, item_type from locations where live=1").fetchall()
random.seed(7)
pick = random.sample(rows, 1000)
with open(out, "w") as f:
    for (b, o, m, n, _) in pick:
        f.write(b + "\t" + ".".join([o] + ([m] if m else []) + [n]) + "\n")
table = {"fn": "package_functions", "type": "package_types", "value": "package_values", "test": "package_tests"}
t = time.monotonic(); hs = []
for (b, o, m, n, k) in pick:
    r = c.execute("select item_hash, item_type from locations where branch_id=? and owner=? and modules=? and name=? and live=1", (b, o, m, n)).fetchone()
    hs.append(r)
t1 = time.monotonic()
got = 0
for (h, k) in hs:
    if k in table:
        r = c.execute(f"select pt_def from {table[k]} where hash=?", (h,)).fetchone()
        got += r is not None
t2 = time.monotonic()
print(f"sqlite lookups 1000: name->hash ms {1000*(t1-t):.1f}; name->item ms {1000*(t2-t):.1f} (items {got})")
try:
    sizes = c.execute("select name, sum(pgsize) from dbstat group by name order by 2 desc").fetchall()
    pk = sum(s for (n, s) in sizes if n.startswith(("package_", "locations", "idx_package", "idx_locations", "sqlite_autoindex_package", "sqlite_autoindex_locations")))
    print("sqlite package tables+indexes bytes", pk)
    print(sizes[:12])
except Exception as e:
    print("dbstat:", e)
