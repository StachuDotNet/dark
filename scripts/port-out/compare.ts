// Compares a module's package tests run by Dark with the same tests ported out and run here.
// usage: node compare.ts <dark --json output> <ported run, one JSON line per test>
import { readFileSync } from "node:fs";

const dark: Array<{ name: string; status: string }> = JSON.parse(readFileSync(process.argv[2], "utf8")).tests;
const ported = new Map<string, { status: string; message: string }>(
  readFileSync(process.argv[3], "utf8")
    .split("\n")
    .filter((l) => l.startsWith("{"))
    .map((l) => JSON.parse(l))
    .map((r) => [r.name, r]),
);

let same = 0;
const differ: string[] = [];
for (const t of dark.sort((a, b) => a.name.localeCompare(b.name))) {
  const p = ported.get(t.name);
  const status = p ? p.status : "missing";
  if (status === t.status) same++;
  else differ.push(`${t.name}\tdark ${t.status}\tported ${status}\t${(p?.message ?? "").slice(0, 160)}`);
}
for (const line of differ) console.log(line);
const passed = dark.filter((t) => t.status === "passed").length;
const bothPass = dark.filter((t) => t.status === "passed" && ported.get(t.name)?.status === "passed").length;
console.log(`${same}/${dark.length} agree; ${bothPass}/${passed} of Dark's passing tests pass when ported`);
