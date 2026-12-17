// The small runtime TypeScript ported out of Dark runs on: Dark's equality, its errors, and the
// builtins. Integers are bigints; a Char is a string holding one grapheme cluster.

export class DarkError extends Error {}

type Enum = { tag: string; fields: unknown[] };

export class Dict<V> {
  readonly entries: ReadonlyArray<readonly [unknown, V]>;
  constructor(entries: ReadonlyArray<readonly [unknown, V]>) {
    this.entries = entries;
  }
}

export class Decimal {
  readonly text: string;
  constructor(text: string) {
    this.text = text;
  }
}

const segmenter = new Intl.Segmenter(undefined, { granularity: "grapheme" });
const graphemes = (s: string): string[] => Array.from(segmenter.segment(s), (g) => g.segment);

const isEnum = (v: unknown): v is Enum =>
  typeof v === "object" && v !== null && "tag" in v && "fields" in v && Array.isArray((v as Enum).fields);

const some = (v: unknown): Enum => ({ tag: "Some", fields: [v] });
const none: Enum = { tag: "None", fields: [] };
const ok = (v: unknown): Enum => ({ tag: "Ok", fields: [v] });
const error = (v: unknown): Enum => ({ tag: "Error", fields: [v] });

const fail = (message: string): never => {
  throw new DarkError(message);
};

const ranges: Record<string, [bigint, bigint]> = {
  int8: [-(2n ** 7n), 2n ** 7n - 1n],
  uint8: [0n, 2n ** 8n - 1n],
  int16: [-(2n ** 15n), 2n ** 15n - 1n],
  uint16: [0n, 2n ** 16n - 1n],
  int32: [-(2n ** 31n), 2n ** 31n - 1n],
  uint32: [0n, 2n ** 32n - 1n],
  int64: [-(2n ** 63n), 2n ** 63n - 1n],
  uint64: [0n, 2n ** 64n - 1n],
  int128: [-(2n ** 127n), 2n ** 127n - 1n],
  uint128: [0n, 2n ** 128n - 1n],
};

const checked = (kind: string, v: bigint): bigint => {
  const r = ranges[kind];
  if (r && (v < r[0] || v > r[1])) fail("Encountered out-of-range value for type of Int");
  return v;
};

const eq = (a: unknown, b: unknown): boolean => {
  if (a === b) return true;
  if (Array.isArray(a) && Array.isArray(b)) return a.length === b.length && a.every((x, i) => eq(x, b[i]));
  if (a instanceof Dict && b instanceof Dict) {
    if (a.entries.length !== b.entries.length) return false;
    return a.entries.every(([k, v]) => b.entries.some(([k2, v2]) => eq(k, k2) && eq(v, v2)));
  }
  if (a instanceof Decimal && b instanceof Decimal) return a.text === b.text;
  if (typeof a === "object" && typeof b === "object" && a !== null && b !== null) {
    const ka = Object.keys(a);
    const kb = Object.keys(b);
    return ka.length === kb.length && ka.every((k) => eq((a as any)[k], (b as any)[k]));
  }
  return false;
};

const showFloat = (n: number): string => {
  if (Number.isNaN(n)) return "NaN";
  if (!Number.isFinite(n)) return n > 0 ? "Infinity" : "-Infinity";
  return Number.isInteger(n) ? n.toFixed(1) : String(n);
};

const inspect = (v: unknown): string => {
  if (v === undefined) return "()";
  if (typeof v === "bigint") return v.toString();
  if (typeof v === "number") return showFloat(v);
  if (typeof v === "string") return JSON.stringify(v);
  if (typeof v === "boolean") return String(v);
  if (Array.isArray(v)) return "[" + v.map(inspect).join(", ") + "]";
  if (v instanceof Dict) return "Dict { " + v.entries.map(([k, x]) => inspect(k) + ": " + inspect(x)).join(", ") + " }";
  if (v instanceof Decimal) return v.text + "dec";
  if (isEnum(v)) return v.fields.length === 0 ? v.tag : v.tag + "(" + v.fields.map(inspect).join(", ") + ")";
  if (typeof v === "function") return "<fn>";
  if (typeof v === "object" && v !== null)
    return "{ " + Object.entries(v).map(([k, x]) => k + " = " + inspect(x)).join(", ") + " }";
  return String(v);
};

const show = (v: unknown): string => (typeof v === "string" ? v : inspect(v));

const compare = (a: any, b: any): number => {
  if (typeof a === "function" || typeof b === "function") fail("Cannot compare functions");
  if (typeof a === "bigint" || typeof a === "number") return a < b ? -1 : a > b ? 1 : 0;
  if (typeof a === "string") return cpCompareStr(a, b);
  if (typeof a === "boolean") return Number(a) - Number(b);
  if (Array.isArray(a)) {
    for (let i = 0; i < Math.min(a.length, b.length); i++) {
      const c = compare(a[i], b[i]);
      if (c !== 0) return c;
    }
    return a.length - b.length;
  }
  if (isEnum(a)) return fail("compare: enum not supported");
  return 0;
};

const cpCompareStr = (a: string, b: string): number => {
  const x = [...a];
  const y = [...b];
  for (let i = 0; i < Math.min(x.length, y.length); i++) {
    const d = x[i].codePointAt(0)! - y[i].codePointAt(0)!;
    if (d !== 0) return Math.sign(d);
  }
  return Math.sign(x.length - y.length);
};

const op = (name: string, a: any, b: any): unknown => {
  switch (name) {
    case "+": return typeof a === "string" ? a + b : a + b;
    case "-": return a - b;
    case "*": return a * b;
    case "<": return compare(a, b) < 0;
    case "<=": return compare(a, b) <= 0;
    case ">": return compare(a, b) > 0;
    case ">=": return compare(a, b) >= 0;
    case "++": return a + b;
    default: return fail("operator " + name + " not in the runtime");
  }
};

export const R = {
  eq,
  op,
  show,
  inspect,
  nfc: (s: string) => s.normalize("NFC"),
  dict: <V>(entries: Array<[unknown, V]>) => new Dict(entries),
  decimal: (text: string) => new Decimal(text),
  lazy: <T>(f: () => T): (() => T) => {
    let done = false;
    let value: T;
    return () => {
      if (!done) {
        value = f();
        done = true;
      }
      return value;
    };
  },
  noMatch: (v: unknown): never => fail("No pattern matched " + inspect(v)),
  unsupported: (what: string): never => fail("not ported: " + what),
  unwrap: (_v: unknown): never => fail("not ported: ?"),
  trait: (method: string) => (...args: unknown[]): unknown => {
    if (method === "display") return show(args[0]);
    if (method === "compare") return compare(args[0], args[1]);
    return fail("trait method " + method + " not in the runtime");
  },
  runTests: (tests: Array<[string, () => unknown, boolean]>, passed: ((r: any) => boolean) | undefined) => {
    for (const [name, run, expectsError] of tests) {
      let status: string;
      let message = "";
      try {
        counter = 0n;
        const result = run();
        status = expectsError ? "failed" : passed && passed(result) ? "passed" : "failed";
        if (status === "failed") message = (expectsError ? "expected an error, got " : "") + inspect(result);
      } catch (e) {
        if (expectsError && e instanceof DarkError) status = "passed";
        else {
          status = "error";
          message = e instanceof Error ? e.message : String(e);
        }
      }
      console.log(JSON.stringify({ name, status, message }));
    }
  },
};

// Builtins by name, as the interpreter calls them.
const builtins: Record<string, Function> = {};
const def = (name: string, f: Function) => (builtins[name] = f);

const kinds = ["Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Int128", "UInt128"];
const wrap = (kind: string, v: bigint): bigint => {
  const bits = Number(kind.replace(/\D/g, ""));
  return kind.startsWith("U") ? BigInt.asUintN(bits, v) : BigInt.asIntN(bits, v);
};
const arith = (name: string, f: (a: any, b: any) => any) => {
  def(name, f);
  for (const k of kinds) def(name + "_" + k, (a: bigint, b: bigint) => wrap(k, f(a, b)));
};
const nonZero = (b: any) => {
  if (b === 0n) fail("Cannot divide by 0");
  return b;
};
arith("add", (a, b) => a + b);
arith("subtract", (a, b) => a - b);
arith("multiply", (a, b) => a * b);
arith("divide", (a, b) => (typeof a === "bigint" ? a / nonZero(b) : a / b));
arith("modulo", (a, b) => (typeof a === "bigint" ? a % nonZero(b) : a % b));
arith("power", (a, b) => {
  if (typeof b === "bigint" && b < 0n) fail("Negative exponent");
  return a ** b;
});
def("negate", (a: any) => -a);
for (const k of kinds) def("negate_" + k, (a: bigint) => wrap(k, -a));
def("bitwiseAnd", (a: bigint, b: bigint) => a & b);
def("bitwiseOr", (a: bigint, b: bigint) => a | b);
def("bitwiseXor", (a: bigint, b: bigint) => a ^ b);
def("lessThan", (a: any, b: any) => compare(a, b) < 0);
def("lessThanOrEqualTo", (a: any, b: any) => compare(a, b) <= 0);
def("greaterThan", (a: any, b: any) => compare(a, b) > 0);
def("greaterThanOrEqualTo", (a: any, b: any) => compare(a, b) >= 0);
def("equals", (a: any, b: any) => eq(a, b));
def("notEquals", (a: any, b: any) => !eq(a, b));
def("boolNot", (a: boolean) => !a);
def("unwrap", (v: Enum) => {
  if (v.tag === "Some" || v.tag === "Ok") return v.fields[0];
  return fail("Unwrap: got " + inspect(v));
});
def("toRepr", (v: unknown) => inspect(v));

let counter = 0n;
def("testCounter", (increment: boolean) => (increment ? ++counter : counter));
def("pmTestRaiseRuntimeError", (message: string) => fail(message));
def("syscallGetentropy", (n: bigint) => {
  const bytes = new Uint8Array(Number(n));
  crypto.getRandomValues(bytes);
  return ok(bytes);
});

// integers
def("int64ToString", (n: bigint) => n.toString());
def("int64FromUInt8", (n: bigint) => n);
for (const k of ["Int64", "UInt64"]) {
  def("bigIntFrom" + k, (n: bigint) => n);
  def("bigIntTo" + k, (n: bigint) => (wrap(k, n) === n ? some(n) : none));
}
def("float64ToString", (n: number) => {
  if (Number.isNaN(n) || !Number.isFinite(n)) return showFloat(n);
  const a = Math.abs(n);
  if (a !== 0 && (a >= 1e16 || a < 1e-4)) return n.toExponential();
  return String(n);
});

// lists
const opt = (v: unknown) => (v === undefined ? none : some(v));
def("listLength", (l: unknown[]) => BigInt(l.length));
def("listIsEmpty", (l: unknown[]) => l.length === 0);
def("listMap", (l: unknown[], f: Function) => l.map((x) => f(x)));
def("listIndexedMap", (l: unknown[], f: Function) => l.map((x, i) => f(BigInt(i), x)));
def("listFilter", (l: unknown[], f: Function) => l.filter((x) => f(x)));
def("listFilterMap", (l: unknown[], f: Function) =>
  l.flatMap((x) => {
    const r = f(x) as Enum;
    return r.tag === "Some" ? [r.fields[0]] : [];
  }),
);
def("listMap2shortest", (a: unknown[], b: unknown[], f: Function) =>
  a.slice(0, Math.min(a.length, b.length)).map((x, i) => f(x, b[i])),
);
def("listFold", (l: unknown[], init: unknown, f: Function) => l.reduce((acc, x) => f(acc, x), init));
def("listAny", (l: unknown[], f: Function) => l.some((x) => f(x)));
def("listFindFirst", (l: unknown[], f: Function) => {
  for (const x of l) if (f(x)) return some(x);
  return none;
});
def("listContains", (l: unknown[], v: unknown) => l.some((x) => eq(x, v)));
def("listConcat", (a: unknown[], b: unknown[]) => [...a, ...b]);
def("listPrepend", (l: unknown[], v: unknown) => [v, ...l]);
def("listAppend", (l: unknown[], v: unknown) => [...l, v]);
def("listReverse", (l: unknown[]) => [...l].reverse());
def("listFlatten", (l: unknown[][]) => l.flat(1));
def("listTake", (l: unknown[], n: bigint) => (n <= 0n ? [] : l.slice(0, Number(n))));
def("listDrop", (l: unknown[], n: bigint) => (n <= 0n ? l : l.slice(Number(n))));
def("listGetAt", (l: unknown[], i: bigint) => (i < 0n || i >= BigInt(l.length) ? none : some(l[Number(i)])));
def("listSetAt", (l: unknown[], i: bigint, v: unknown) => {
  if (i < 0n || i >= BigInt(l.length)) return l;
  const c = [...l];
  c[Number(i)] = v;
  return c;
});
def("listRange", (lo: bigint, hi: bigint) => {
  const out: bigint[] = [];
  for (let i = lo; i <= hi; i++) out.push(i);
  return out;
});
def("listSort", (l: unknown[]) => [...l].sort(compare));
def("listSortBy", (l: unknown[], f: Function) =>
  l.map((x) => [f(x), x] as const).sort((a, b) => compare(a[0], b[0])).map((p) => p[1]),
);
def("listUnique", (l: unknown[]) => l.filter((x, i) => !l.slice(0, i).some((y) => eq(x, y))));
const dictKey = (k: unknown) => {
  if (typeof k === "function") fail("Cannot use a function as a dict key");
  if (typeof k === "number" && Number.isNaN(k))
    fail("Cannot use NaN as a dict key. NaN is not equal to itself, so a key holding it could never be found.");
  return k;
};
def("listUniqueBy", (l: unknown[], f: Function) => {
  const keys = l.map((x) => dictKey(f(x)));
  return l.filter((_, i) => keys.findIndex((k) => eq(k, keys[i])) === i);
});

// dicts
const dictGet = (d: Dict<unknown>, k: unknown) => d.entries.find(([k2]) => eq(k, k2));
def("dictFromEntries", (entries: [unknown, unknown][]) =>
  entries.reduce((d: Dict<unknown>, [k, v]) => builtins.dictSet(d, k, v), new Dict([])),
);
def("dictGet", (d: Dict<unknown>, k: unknown) => {
  const e = dictGet(d, k);
  return e ? some(e[1]) : none;
});
def("dictContainsKey", (d: Dict<unknown>, k: unknown) => dictGet(d, k) !== undefined);
def("dictSet", (d: Dict<unknown>, k: unknown, v: unknown) =>
  dictKey(k) === undefined ? d : new Dict([...d.entries.filter(([k2]) => !eq(k, k2)), [k, v]]),
);

// strings: lengths and indices count grapheme clusters
const nfc = (s: string) => s.normalize("NFC");
const indexIn = (hay: string[], needle: string[], from: number, step: number): number => {
  for (let i = from; i >= 0 && i + needle.length <= hay.length; i += step)
    if (needle.every((g, j) => hay[i + j] === g)) return i;
  return -1;
};
def("stringLength", (s: string) => BigInt(graphemes(s).length));
def("stringCodepointLength", (s: string) => BigInt([...s].length));
def("stringToCodepoints", (s: string) => [...s].map((c) => BigInt(c.codePointAt(0)!)));
def("stringToList", (s: string) => graphemes(s));
def("stringFromList", (l: string[]) => nfc(l.join("")));
def("stringAppend", (a: string, b: string) => nfc(a + b));
def("stringJoin", (l: string[], sep: string) => nfc(l.join(sep)));
def("stringRepeat", (s: string, n: bigint) => {
  if (n <= 0n) return "";
  if (BigInt(s.length) * n > 2n ** 31n - 1n) fail("String.repeat: the result would be too long");
  return s.repeat(Number(n));
});
def("stringReverse", (s: string) => graphemes(s).reverse().join(""));
def("stringToUppercase", (s: string) => nfc(s.toUpperCase()));
def("stringToLowercase", (s: string) => nfc(s.toLowerCase()));
def("stringTrimStart", (s: string) => s.replace(/^\p{White_Space}+/u, ""));
def("stringTrimEnd", (s: string) => s.replace(/\p{White_Space}+$/u, ""));
def("stringStartsWith", (s: string, p: string) => indexIn(graphemes(s), graphemes(p), 0, 1) === 0);
def("stringEndsWith", (s: string, p: string) => {
  const h = graphemes(s);
  const n = graphemes(p);
  return n.length <= h.length && indexIn(h, n, h.length - n.length, 1) === h.length - n.length;
});
def("stringIndexOf", (s: string, p: string) => BigInt(indexIn(graphemes(s), graphemes(p), 0, 1)));
def("stringLastIndexOf", (s: string, p: string) => {
  const h = graphemes(s);
  const n = graphemes(p);
  return BigInt(indexIn(h, n, h.length - n.length, -1));
});
def("stringDropFirst", (s: string, n: bigint) => (n <= 0n ? s : graphemes(s).slice(Number(n)).join("")));
def("stringSlice", (s: string, from: bigint, to: bigint) => {
  const g = graphemes(s);
  if (from < 0n || from > to || to > BigInt(g.length)) return none;
  return some(g.slice(Number(from), Number(to)).join(""));
});
def("stringSplit", (s: string, sep: string) => {
  if (sep === "") return graphemes(s);
  const h = graphemes(s);
  const n = graphemes(sep);
  const out: string[] = [];
  let start = 0;
  for (let i = indexIn(h, n, 0, 1); i !== -1; i = indexIn(h, n, start, 1)) {
    out.push(h.slice(start, i).join(""));
    start = i + n.length;
  }
  out.push(h.slice(start).join(""));
  return out;
});
def("stringReplaceAll", (s: string, find: string, repl: string) => {
  if (find === "") return [""].concat(graphemes(s), [""]).join(repl);
  return builtins.stringSplit(s, find).join(repl);
});
const cpCompare = (a: string, b: string): number => {
  const x = [...a];
  const y = [...b];
  for (let i = 0; i < Math.min(x.length, y.length); i++) {
    const d = x[i].codePointAt(0)! - y[i].codePointAt(0)!;
    if (d !== 0) return d;
  }
  return x.length - y.length;
};
def("stringCompare", (a: string, b: string) => BigInt(Math.sign(cpCompare(a, b))));

// chars
def("charToString", (c: string) => c);
def("charToUppercase", (c: string) => {
  const u = c.toUpperCase();
  return graphemes(u).length === 1 && [...u].length === [...c].length ? u : c;
});
def("charIsLessThanOrEqualTo", (a: string, b: string) => cpCompare(a, b) <= 0);
def("charIsGreaterThanOrEqualTo", (a: string, b: string) => cpCompare(a, b) >= 0);
def("codepointIsWhitespace", (c: bigint | string) =>
  /^\p{White_Space}$/u.test(typeof c === "bigint" ? String.fromCodePoint(Number(c)) : c),
);

// bytes
def("bytesLength", (b: Uint8Array) => BigInt(b.length));
def("bytesToList", (b: Uint8Array) => Array.from(b, (x) => BigInt(x)));
def("bytesFromList", (l: bigint[]) => Uint8Array.from(l, (x) => Number(x)));
def("bytesGetAt", (b: Uint8Array, i: bigint) => (i < 0n || i >= BigInt(b.length) ? none : some(BigInt(b[Number(i)]))));
def("utf8Encode", (s: string) => new TextEncoder().encode(s));
def("utf8DecodeWithReplacement", (b: Uint8Array) => nfc(new TextDecoder().decode(b)));
def("base64Encode", (b: Uint8Array) => Buffer.from(b).toString("base64"));

export const B: Record<string, any> = new Proxy(builtins, {
  get: (target, name: string) => {
    if (name in target) return target[name];
    return (..._args: unknown[]) => fail("builtin " + name + " not in the runtime");
  },
});

export { some, none, ok, error, fail, checked, graphemes, compare, inspect };
