# dump.py <data.db> <out>: every package op of a SQLite store, in seq order, as length-prefixed
# fields: id, branch, origin_ts, commit hash ("" for a draft), kind, op blob; its branches,
# `id parent name created merged archived` a line (tab-separated), to <out>.branches; and the
# branches' name bases, `branch location hash` a line, to <out>.bases
import sqlite3, struct, sys

c = sqlite3.connect("file:" + sys.argv[1] + "?mode=ro", uri=True)
with open(sys.argv[2], "wb") as f:
    q = "select id, branch_id, origin_ts, coalesce(commit_hash, ''), op_kind, op_blob from package_ops order by seq"
    for row in c.execute(q):
        for x in row:
            b = x if isinstance(x, bytes) else x.encode()
            f.write(struct.pack("<I", len(b)) + b)
with open(sys.argv[2] + ".branches", "w") as f:
    q = ("select id, coalesce(parent_id, ''), name, created_at, coalesce(merged_at, ''), "
         "coalesce(archived_at, '') from branches order by created_at, rowid")
    for row in c.execute(q):
        f.write("\t".join(row) + "\n")
with open(sys.argv[2] + ".bases", "w") as f:
    q = "select branch_id, owner, modules, name, base_hash from branch_name_bases order by rowid"
    for (b, o, m, n, h) in c.execute(q):
        f.write(b + "\t" + ".".join([o] + ([m] if m else []) + [n]) + "\t" + h + "\n")
