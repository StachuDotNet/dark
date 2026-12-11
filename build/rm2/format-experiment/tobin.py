# tobin.py <store dir> <items list> <out dir> [baked.dark]: each listed JSON item as a binary
# tree (out dir, same kind/hash paths, .bin), and optionally all of them as a Dark literal.
# Tree: 0 null, 1 false, 2 true, 3 int (zigzag varint), 4 string (varint len + utf8),
# 5 list (varint count + items; a record is its field values in order), 6 enum case
# (varint case number + varint count + fields).
import json, os, sys
store, listf, out = sys.argv[1], sys.argv[2], sys.argv[3]
baked = sys.argv[4] if len(sys.argv) > 4 else None
items = [l.strip() for l in open(listf) if l.strip()]
docs = [(p, json.load(open(os.path.join(store, p)))) for p in items]

def isCase(v):
    return isinstance(v, dict) and len(v) == 1 and next(iter(v))[:1].isupper()

names = set()
def collect(v):
    if isCase(v):
        k = next(iter(v)); names.add(k)
        for x in (v[k] if isinstance(v[k], list) else [v[k]]): collect(x)
    elif isinstance(v, dict):
        for x in v.values(): collect(x)
    elif isinstance(v, list):
        for x in v: collect(x)
for _, d in docs: collect(d)
caseNo = {n: i for i, n in enumerate(sorted(names))}

def varint(n, b):
    while True:
        x = n & 0x7f; n >>= 7
        if n: b.append(x | 0x80)
        else: b.append(x); return

def enc(v, b):
    if v is None: b.append(0)
    elif v is False: b.append(1)
    elif v is True: b.append(2)
    elif isinstance(v, int): b.append(3); varint((v << 1) ^ (v >> 63), b)
    elif isinstance(v, float): enc(repr(v), b)
    elif isinstance(v, str):
        s = v.encode(); b.append(4); varint(len(s), b); b.extend(s)
    elif isCase(v):
        k = next(iter(v)); fs = v[k] if isinstance(v[k], list) else [v[k]]
        b.append(6); varint(caseNo[k], b); varint(len(fs), b)
        for x in fs: enc(x, b)
    elif isinstance(v, dict):
        b.append(5); varint(len(v), b)
        for x in v.values(): enc(x, b)
    else:
        b.append(5); varint(len(v), b)
        for x in v: enc(x, b)

total = 0
for p, d in docs:
    b = bytearray(); enc(d, b); total += len(b)
    dst = os.path.join(out, p[:-5] + ".bin")
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    open(dst, "wb").write(b)
print("items", len(docs), "json bytes", sum(os.path.getsize(os.path.join(store, p)) for p in items), "bin bytes", total, "cases", len(names))

def lit(v):
    if v is None: return "Tree.TNull"
    if v is False: return "Tree.TBool(false)"
    if v is True: return "Tree.TBool(true)"
    if isinstance(v, int): return f"Tree.TInt({v})"
    if isinstance(v, float): return lit(repr(v))
    if isinstance(v, str): return "Tree.TStr(" + json.dumps(v, ensure_ascii=False) + ")"
    if isCase(v):
        k = next(iter(v)); fs = v[k] if isinstance(v[k], list) else [v[k]]
        return f"Tree.TCase({caseNo[k]}, [ " + ", ".join(lit(x) for x in fs) + " ])"
    xs = list(v.values()) if isinstance(v, dict) else v
    return "Tree.TList([ " + ", ".join(lit(x) for x in xs) + " ])"

if baked:
    with open(baked, "w") as f:
        f.write("module Darklang.Rm2.FormatBenchBaked\n\n")
        f.write("type Tree =\n  | TNull\n  | TBool(Bool)\n  | TInt(Int64)\n  | TStr(String)\n  | TList(List<Tree>)\n  | TCase(Int64, List<Tree>)\n\n\n")
        for i, (_, d) in enumerate(docs):
            f.write(f"let item{i}(): Tree =\n  " + lit(d) + "\n\n\n")
        f.write("let items(): List<Tree> =\n  [ " + ", ".join(f"item{i}()" for i in range(len(docs))) + " ]\n")
    print("baked source bytes", os.path.getsize(baked))
