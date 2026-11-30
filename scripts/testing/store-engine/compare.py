# compare.py <data.db> <branch> <answers>: check the engine's answers (answers.dark) against what
# the SQLite store answers for <branch>'s view: names, items, dependencies, deprecations, docs.
import sqlite3, sys

db, branch, answers = sys.argv[1], sys.argv[2], sys.argv[3]
c = sqlite3.connect("file:" + db + "?mode=ro", uri=True)


def loc(owner, modules, name):
    return ".".join([owner] + ([modules] if modules else []) + [name])


def chain(b):
    main = c.execute("select branch_id from package_ops limit 1").fetchone()[0]
    out = [b]
    while out[-1] != main:
        row = c.execute("select parent_id from branches where id = ?", (out[-1],)).fetchone()
        out.append(row[0] if row and row[0] else main)
    return out


def view(table, key_cols, cols):
    """The rows <branch>'s view sees in a layered table, by key."""
    layers = []
    for i, b in enumerate(chain(branch)):
        layers += [(b, 1), (b, 0)] if i == 0 else [(b, 0)]
    seen = {}
    q = f"select branch_id, draft, {', '.join(key_cols + cols)} from {table} where live = 1"
    for row in c.execute(q):
        layer = (row[0], row[1])
        if layer not in layers:
            continue
        key = row[2: 2 + len(key_cols)]
        rank = layers.index(layer)
        if key not in seen or rank < seen[key][0]:
            seen[key] = (rank, row[2 + len(key_cols):])
    return {k: v for k, (_, v) in seen.items()}


expected = set()
for (o, m, n), (h, t) in view("locations", ["owner", "modules", "name"], ["item_hash", "item_type"]).items():
    if h:
        expected.add(("name", loc(o, m, n), f"{t}:{h}"))
for table, kind in [("package_functions", "fn"), ("package_types", "type"), ("package_values", "value"),
                    ("package_tests", "test"), ("package_traits", "trait"), ("package_trait_impls", "impl")]:
    try:
        for (h,) in c.execute(f"select hash from {table}"):
            expected.add(("item", h, kind))
    except sqlite3.OperationalError as e:
        print("skip", table, e)
for row in c.execute("select item_hash, depends_on_hash, depends_on_item_type, depends_on_owner, "
                     "depends_on_modules, depends_on_name from package_dependencies"):
    h, d, t, o, m, n = row
    expected.add(("dep", h, d, t, loc(o, m, n) if n else ""))
for (o, m, n, h, k), (state,) in view("deprecations", ["owner", "modules", "name", "item_hash", "item_kind"], ["state"]).items():
    if state == "deprecated":
        expected.add(("deprecated", loc(o, m, n), f"{k}:{h}"))
for (o, m, n, k, w), _ in view("location_docs", ["owner", "modules", "name", "kind", "within"], ["text"]).items():
    expected.add(("doc", loc(o, m, n), k + ("/" + w if w else "")))

got = set(tuple(l.split("\t")) for l in open(answers).read().split("\n") if l)
for kind in ["name", "item", "dep", "deprecated", "doc"]:
    e = {x for x in expected if x[0] == kind}
    g = {x for x in got if x[0] == kind}
    print(f"{kind:10s} sqlite {len(e):6d} engine {len(g):6d} missing {len(e - g):5d} extra {len(g - e):5d}")
    for x in sorted(e - g)[:3]:
        print("   missing", x)
    for x in sorted(g - e)[:3]:
        print("   extra  ", x)
sys.exit(0 if expected == got else 1)
