// A link shortener with stats, built in the canvas editor as a person would: the omnibox makes each
// box, Fluid types it, and a step that does not come out as wanted falls back to "Edit as text"
// and says so (ROUGH). Then the app is used over HTTP. Every wait is on the page's state.
//
//   node scripts/canvas/linkapp-e2e.js <editor base, e.g. http://localhost:9090> [canvas name]
//
// Exits 1 if the app does not work (a FAIL); ROUGH steps are reported, not failed.
const fs = require('fs');
const path = require('path');
let puppeteer;
try { puppeteer = require('puppeteer') } catch (e) {
  puppeteer = require(path.join(process.env.HOME, '.npm-global/lib/node_modules/@mermaid-js/mermaid-cli/node_modules/puppeteer'));
}
const [base, name] = process.argv.slice(2);
const C = name || 'links' + Date.now().toString(36);
const out = '/tmp/canvas-linkapp';
fs.mkdirSync(out, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));
let failed = false;
const note = (step, how, detail = '') => { if (how == 'FAIL') failed = true; console.log(how.padEnd(6) + step.padEnd(28) + detail) };
async function http(method, p, body) {
  const r = await fetch(base + '/x/' + C + p, { method, body, redirect: 'manual' });
  return { status: r.status, text: await r.text(), location: r.headers.get('location') };
}

(async () => {
  const chrome = ['/home/stachu/.cache/ms-playwright/chromium-1234/chrome-linux64/chrome'].find(f => fs.existsSync(f));
  const browser = await puppeteer.launch({ executablePath: chrome, args: ['--no-sandbox'], headless: 'new' });
  const page = await browser.newPage();
  await page.setViewport({ width: 1600, height: 1000 });
  page.on('pageerror', e => note('page error', 'FAIL', e.message));
  await page.goto(base + '/a/' + C, { waitUntil: 'networkidle2' });
  const until = async (what, f, ms = 20000) => {
    const t0 = Date.now();
    for (;;) { const v = await f(); if (v) return v; if (Date.now() - t0 > ms) throw new Error('timed out: ' + what); await sleep(150) }
  };
  await until('canvas', () => page.evaluate(() => typeof state != 'undefined' && state && state.name));
  const st = () => page.evaluate(() => state);
  const tl = async id => (await st()).toplevels.find(t => t.id == id);
  const code = async id => (await tl(id)).code;
  // every key sent to the box's editor has come back
  const settled = id => page.evaluate(id => fluid[id] && fluid[id].queue.then(() => !!fluid[id].view), id);
  const typeIn = async (id, text) => { await page.keyboard.type(text); await settled(id) };
  const press = async (id, k, n = 1) => { for (let i = 0; i < n; i++) { await page.keyboard.press(k); await settled(id) } };

  const omni = async (typed, kind, method) => {
    await page.evaluate(() => { closeOmni(); deselect() });
    // a spot on the empty canvas, with room for the box
    const spot = await page.evaluate(() => {
      for (let y = 120; y < innerHeight - 200; y += 40) for (let x = 120; x < innerWidth - 500; x += 60) {
        const clear = [[0, 0], [450, 0], [0, 180], [450, 180]].every(([dx, dy]) => { const e = document.elementFromPoint(x + dx, y + dy); return e && !e.closest('.node, #sidebar-left, .group, .omnibox') });
        if (clear) return [x, y];
      }
      return [innerWidth - 500, innerHeight - 250];
    });
    await page.mouse.click(spot[0], spot[1]);
    await until('omnibox', () => page.evaluate(() => document.querySelector('.omnibox').style.display == 'block'));
    const before = (await st()).toplevels.map(t => t.id);
    await page.keyboard.type(typed);
    await until('choices', () => page.evaluate(([k, m, q]) => omniFor == q && omniChoices.some(c => c.kind == k && (!m || c.method == m)), [kind, method, typed]));
    await page.evaluate(([k, m]) => omniRun(omniChoices.findIndex(c => c.kind == k && (!m || c.method == m))), [kind, method]);
    const id = await until('new ' + kind, async () => { const n = (await st()).toplevels.find(t => !before.includes(t.id)); return n && n.id });
    await until('keyboard in it', () => page.evaluate(id => document.activeElement && document.activeElement.id == 'fluid-' + id, id));
    await settled(id);
    return id;
  };
  const asText = async (id, text) => {
    await page.evaluate(id => toggleText(id), id);
    await page.evaluate(([id, text]) => { const ta = document.getElementById('code-' + id); ta.value = text; ta.classList.add('dirty') }, [id, text]);
    await page.focus('#code-' + id);
    await page.keyboard.down('Control'); await page.keyboard.press('s'); await page.keyboard.up('Control');
    await until('text saved', () => page.evaluate(id => !document.getElementById('code-' + id).classList.contains('dirty') && outputs[id], id));
    const r = await page.evaluate(id => outputs[id], id);
    await page.evaluate(id => toggleText(id), id);
    return r;
  };
  const shown = id => page.evaluate(id => fluid[id] && fluid[id].view && fluid[id].view.runs.map(r => r.text).join('').replace(/\s+/g, ' '), id).catch(() => '');
  // the steps typed in Fluid; kept if the saved code is what was meant, else the same code as text
  const build = async (step, id, steps, want, text) => {
    const t0 = Date.now();
    try {
      for (const s of steps) {
        if (s.token) {
          const at = await page.evaluate(([id, t, n]) => { const e = [...document.querySelectorAll('#fluid-' + id + ' .fluid-entry')].filter(e => e.textContent.trim() == t)[n || 0]; const b = e.getBoundingClientRect(); return [b.right - 2, b.y + b.height / 2] }, [id, s.token, s.nth]);
          await page.mouse.click(at[0], at[1]); await settled(id);
        }
        if (s.type) await typeIn(id, s.type);
        if (s.press) await press(id, s.press, s.n || 1);
      }
      const c = await until('saved as meant', async () => { const c = await code(id); return want.test(c) && c }, 12000);
      note(step, 'FLUID', ((Date.now() - t0) / 1000).toFixed(0) + 's, ' + steps.length + ' steps: ' + c.split('\n').slice(1).join(' ').replace(/\s+/g, ' ').trim().slice(0, 100));
      return;
    } catch (e) {
      note(step, 'ROUGH', e.message + '; box: ' + (await shown(id)).slice(0, 600));
      await page.screenshot({ path: `${out}/${step.replace(/[^a-z0-9]+/gi, '-')}.png` });
    }
    await page.keyboard.press('Escape');
    const r = await asText(id, text);
    note(step, r.ok ? 'TEXT' : 'FAIL', r.ok ? 'saved as text' : r.html.slice(0, 300));
  };
  const fnName = async id => (await tl(id)).fnName;

  // datastores: Enter adds a column, Tab goes to its type
  const db = async (dbName, cols) => {
    const id = await omni(dbName, 'db');
    const steps = cols.flatMap(([n, t]) => [{ press: 'Enter' }, { type: n }, { press: 'Tab' }, { type: t }]).concat([{ press: 'Enter' }]);
    const want = new RegExp(cols.map(([n, t]) => n + ': ' + t).join('\\s+'));
    await build('datastore ' + dbName, id, steps, want,
      `type ${dbName}Row =\n  { ${cols.map(([n, t]) => n + ': ' + t).join('\n    ')} }\n\n[<DB>]\ntype ${dbName} = ${dbName}Row`);
    return id;
  };
  await db('Links', [['url', 'String']]);
  await db('Clicks', [['at', 'String']]);
  await db('Digests', [['total', 'Int64']]);
  const key = async dbName => { const c = await code((await st()).toplevels.find(t => t.kind == 'db' && t.name == dbName).id); return c.match(/\{\s*(\w+):/)[1] };
  const [linkKey, clickKey, digestKey] = [await key('Links'), await key('Clicks'), await key('Digests')];

  const fn = await omni('slugFor', 'function');
  await build('function slugFor', fn,
    [{ token: 'Int64', nth: 1 }, { press: 'Backspace' }, { type: 'String' }, { press: 'Enter' },
     { type: '"s' }, { press: 'ArrowRight' }, { type: ' + display' }, { press: 'Enter' }, { type: 'x' }],
    /String =\s+"s" \+ Stdlib\.display\(x\)/,
    'let slugFor(x: Int64): String =\n  "s" + Stdlib.display(x)');

  const post = await omni('/links', 'http', 'POST');
  await build('POST /links', post,
    [{ type: 'let' }, { press: 'Enter' }, { type: 'url' }, { press: 'Tab' }, { type: 'body' }, { press: 'Enter' }, { type: 'request' }, { press: 'Tab' },
     { type: 'let' }, { press: 'Enter' }, { type: 'slug' }, { press: 'Tab' }, { type: 'slugFor' }, { press: 'Enter' }, { type: 'count' }, { press: 'Enter' }, { type: 'Links' }, { press: 'Enter' }, { press: 'ArrowRight' }, { type: ' + 1' }, { press: 'Tab' },
     { type: 'let' }, { press: 'Enter' }, { type: '_' }, { press: 'Tab' }, { type: 'set' }, { press: 'Enter' }, { type: 'Links' }, { press: 'Tab' }, { type: 'slug' }, { press: 'Tab' }, { type: 'LinksRow' }, { press: 'Enter' }, { type: 'slug' }, { press: 'Tab' }, { type: 'url' }, { press: 'Tab' },
     { type: 'text' }, { press: 'Enter' }, { type: '"/go/' }, { press: 'ArrowRight' }, { type: ' + slug' }],
    /let url = Darklang\.Canvas\.body\(request\)[\s\S]*slugFor\(Stdlib\.DB\.count\(Links\) \+ 1\)[\s\S]*Stdlib\.DB\.set\(\s*Links,\s*slug,[\s\S]*"\/go\/" \+ slug/,
    `let ${await fnName(post)}(request: Stdlib.Http.Request): Stdlib.Http.Response =\n  let url = Darklang.Canvas.body(request)\n  let slug = slugFor(Stdlib.DB.count(Links) + 1)\n  let _ = Stdlib.DB.set(Links, slug, LinksRow { ${linkKey} = slug, url = url })\n  Darklang.Canvas.text("/go/" + slug)`);

  const go = await omni('/go/:slug', 'http', 'GET');
  await build('GET /go/:slug', go,
    [{ type: 'match' }, { press: 'Enter' }, { type: 'get' }, { press: 'Enter' }, { type: 'Links' }, { press: 'Tab' }, { type: 'slug' }, { press: 'Tab' },
     { type: 'Some' }, { press: 'Enter' }, { type: 'link' }, { press: 'Tab' },
     { type: 'let' }, { press: 'Enter' }, { type: '_' }, { press: 'Tab' }, { type: 'emit' }, { press: 'Enter' }, { type: 'canvas' }, { press: 'Tab' }, { type: '"clicked' }, { press: 'Tab' }, { type: 'slug' }, { press: 'Tab' },
     { type: 'redirectTo' }, { press: 'Enter' }, { type: 'link.url' }, { press: 'ArrowRight' }, { press: 'Enter' },
     { type: 'None' }, { press: 'Tab' }, { type: 'notFound' }, { press: 'Enter' }],
    /match Stdlib\.DB\.get\(Links, slug\) with[\s\S]*emit[\s\S]*redirectTo\(link\.url\)[\s\S]*None[\s\S]*notFound\(\)/,
    `let ${await fnName(go)}(request: Stdlib.Http.Request, slug: String): Stdlib.Http.Response =\n  match Stdlib.DB.get(Links, slug) with\n  | Some(link) ->\n    let _ = Darklang.Canvas.emit<String>(canvas, "clicked", slug)\n    Stdlib.Http.redirectTo(link.url)\n  | None -> Stdlib.Http.notFound()`);

  const w = await omni('clicked', 'worker');
  await build('worker clicked', w,
    [{ type: 'add' }, { press: 'Enter' }, { type: 'Clicks' }, { press: 'Tab' }, { type: 'ClicksRow' }, { press: 'Enter' }, { type: 'event' }, { press: 'Tab' }, { type: 'display' }, { press: 'Enter' }, { type: 'now' }, { press: 'Enter' }],
    /Stdlib\.DB\.add\(\s*Clicks,\s*ClicksRow \{[\s\S]*= event,[\s\S]*Stdlib\.DateTime\.now\(\)/,
    `let ${await fnName(w)}(event: String): String =\n  Stdlib.DB.add(Clicks, ClicksRow { ${clickKey} = event, at = Stdlib.display(Stdlib.DateTime.now()) })`);

  const stats = await omni('/stats/:slug', 'http', 'GET');
  await build('GET /stats/:slug', stats,
    [{ type: 'text' }, { press: 'Enter' }, { type: 'display' }, { press: 'Enter' }, { type: 'queryCount' }, { press: 'Enter' }, { type: 'Clicks' }, { press: 'Tab' }, { type: `fun c -> c.${clickKey} == slug` }],
    new RegExp(`queryCount\\(Clicks, fun c -> c\\.${clickKey} == slug\\)`),
    `let ${await fnName(stats)}(request: Stdlib.Http.Request, slug: String): Stdlib.Http.Response =\n  Darklang.Canvas.text(Stdlib.display(Stdlib.DB.queryCount(Clicks, fun c -> c.${clickKey} == slug)))`);

  const cron = await omni('digest', 'cron');
  await build('cron digest', cron,
    [{ type: 'let' }, { press: 'Enter' }, { type: 'total' }, { press: 'Tab' }, { type: 'count' }, { press: 'Enter' }, { type: 'Clicks' }, { press: 'Tab' },
     { type: 'let' }, { press: 'Enter' }, { type: '_' }, { press: 'Tab' }, { type: 'set' }, { press: 'Enter' }, { type: 'Digests' }, { press: 'Tab' }, { type: '"all' }, { press: 'Tab' }, { type: 'DigestsRow' }, { press: 'Enter' }, { type: '"all' }, { press: 'Tab' }, { type: 'total' }, { press: 'Tab' },
     { type: '"clicks so far: ' }, { press: 'ArrowRight' }, { type: ' + display' }, { press: 'Enter' }, { type: 'total' }],
    /let total = Stdlib\.DB\.count\(Clicks\)[\s\S]*Stdlib\.DB\.set\([\s\S]*Digests[\s\S]*"clicks so far: " \+ Stdlib\.display\(total\)/,
    `let ${await fnName(cron)}(): String =\n  let total = Stdlib.DB.count(Clicks)\n  let _ = Stdlib.DB.set(Digests, "all", DigestsRow { ${digestKey} = "all", total = total })\n  "clicks so far: " + Stdlib.display(total)`);

  // use it
  const made = await http('POST', '/links', 'https://darklang.com');
  note('curl POST /links', made.status == 200 ? 'OK' : 'FAIL', made.status + ' ' + made.text);
  const slug = made.text.split('/').pop();
  const go1 = await http('GET', '/go/' + slug);
  note('curl GET /go/' + slug, go1.status == 302 && go1.location == 'https://darklang.com' ? 'OK' : 'FAIL', go1.status + ' -> ' + go1.location);
  await http('GET', '/go/' + slug); await http('GET', '/go/' + slug);
  const s = await until('the worker counted 3', async () => { const s = await http('GET', '/stats/' + slug); return s.text == '3' && s }).catch(async () => http('GET', '/stats/' + slug));
  note('curl GET /stats/' + slug, s.text == '3' ? 'OK' : 'FAIL', s.text);
  const miss = await http('GET', '/go/nope');
  note('curl GET /go/nope', miss.status == 404 ? 'OK' : 'FAIL', '' + miss.status);
  // run the cron now from its box, as the editor's run button does
  await page.evaluate(id => run(id), cron);
  const ran = await until('cron ran', async () => (await st()).traces.filter(x => x.tlid == cron).pop(), 20000).catch(() => null);
  note('cron digest', ran && /clicks so far: 3/.test(ran.result) ? 'OK' : 'FAIL', ran ? ran.result.slice(0, 60) : 'no run');

  await page.evaluate(() => { closeOmni(); deselect() });
  await page.screenshot({ path: `${out}/linkapp.png` });
  console.log(failed ? 'the app does not work' : 'the app works', '- canvas', C);
  await browser.close();
  process.exit(failed ? 1 : 0);
})();
