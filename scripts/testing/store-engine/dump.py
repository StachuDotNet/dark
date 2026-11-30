# dump.py <data.db> <out>: every package op of a SQLite store, in seq order, as length-prefixed
# fields: id, branch, origin_ts, commit hash ("" for a draft), kind, op blob; and its branches,
# `id<TAB>parent` a line, to <out>.branches
import sqlite3, struct, sys

c = sqlite3.connect("file:" + sys.argv[1] + "?mode=ro", uri=True)
with open(sys.argv[2], "wb") as f:
    q = "select id, branch_id, origin_ts, coalesce(commit_hash, ''), op_kind, op_blob from package_ops order by seq"
    for row in c.execute(q):
        for x in row:
            b = x if isinstance(x, bytes) else x.encode()
            f.write(struct.pack("<I", len(b)) + b)
with open(sys.argv[2] + ".branches", "w") as f:
    for (i, p) in c.execute("select id, coalesce(parent_id, '') from branches order by created_at"):
        f.write(i + "\t" + p + "\n")
