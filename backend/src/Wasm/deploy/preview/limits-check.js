// For headless-check.mjs, on a preview's cli.html?panel=0: what code in the tab can reach.
// `test` runs it, and puts limits-probe.js in the site.
if (!window.limits) {
  window.limits = { state: "running" };
  const other = location.origin.replace("localhost", "127.0.0.1") + "/";
  const blocked = (scope) => new Promise((res) => {
    scope.addEventListener("securitypolicyviolation", (e) => res(e.effectiveDirective), { once: true });
    setTimeout(() => res("not blocked"), 3000);
  });
  const ev = async (expr) => dark.stripAnsi((await dark.run(["eval", expr])).output).trim();
  (async () => {
    const wrong = [];
    const expect = (what, got, want) => { window.limits.state = "checked " + what; if (!String(got).includes(want)) wrong.push(`${what}: expected ${want}, got ${got}`); };
    for (let i = 0; status.textContent !== "running"; i++) {
      if (i > 240 || /^(exited|failed|crashed)/.test(status.textContent)) throw new Error("the CLI never came up: " + status.textContent);
      await new Promise((r) => setTimeout(r, 500));
    }
    expect("eval", await ev("1L + 2L"), "3");
    const get = (url) => ev(`match Stdlib.HttpClient.get("${url}", []) with | Ok(_) -> "sent" | Error(e) -> Stdlib.HttpClient.toString(e)`);
    expect("HTTP from Dark", await get(other), "can't make HTTP requests");
    expect("HTTP to the page's own site", await get(location.origin + "/"), "can't make HTTP requests");
    const file = `match Stdlib.Cli.File.writeText("/tmp/limits", "kept in the tab") with | Ok(_) -> Stdlib.Cli.File.readText("/tmp/limits") | Error(e) -> Error(e)`;
    expect("a file of the tab's own", await ev(file), "kept in the tab");
    expect("a file of the visitor's", await ev(`Stdlib.Cli.File.readText("/etc/passwd")`), "Error");
    const page = blocked(document);
    expect("fetch in the page", await fetch(other, { mode: "no-cors" }).then(() => "sent", () => "refused"), "refused");
    expect("fetch in the page, why", await page, "connect-src");
    const worker = new Worker("limits-probe.js");
    worker.postMessage(other);
    expect("fetch in a worker", await new Promise((r) => { worker.onmessage = (e) => r(e.data); }), "connect-src");
    window.limits = { state: wrong.length ? "FAIL: " + wrong.join("; ") : "DONE: no HTTP from Dark, the page, or a worker" };
  })().catch((e) => { window.limits = { state: "FAIL: " + e.message }; });
}
return window.limits.state;
