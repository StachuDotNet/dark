// The canvas editor, driven as a person would in headless Chromium: one fresh canvas, every basic
// scenario in turn, each checked from the page and with plain HTTP calls.
//
//   node scripts/canvas/editor-e2e.js <editor base, e.g. http://localhost:9090> [only-these-scenarios...]
//
// Needs a running `dark canvas --bind 0.0.0.0` and puppeteer (resolved from NODE_PATH or the
// default global install). Screens of each scenario's end go to /tmp/canvas-e2e/.
const fs = require('fs');
const path = require('path');
let puppeteer;
try { puppeteer = require('puppeteer') } catch (e) {
  puppeteer = require(path.join(process.env.HOME, '.npm-global/lib/node_modules/@mermaid-js/mermaid-cli/node_modules/puppeteer'));
}
const [base, ...only] = process.argv.slice(2);
const C = 'e2e' + Date.now().toString(36);
const out = '/tmp/canvas-e2e';
fs.mkdirSync(out, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));
const results = [];

async function http(method, p, body) {
  const r = await fetch(base + '/x/' + C + p, { method, body });
  return { status: r.status, text: await r.text() };
}

(async () => {
  const chrome = process.env.PUPPETEER_EXECUTABLE_PATH || ['/home/stachu/.cache/ms-playwright/chromium-1234/chrome-linux64/chrome'].find(f => fs.existsSync(f));
  const browser = await puppeteer.launch({ executablePath: chrome, args: ['--no-sandbox'], headless: 'new' });
  let page;
  const errors = [];
  const open = async () => {
    page = await browser.newPage();
    await page.setViewport({ width: 1500, height: 950 });
    page.on('pageerror', e => errors.push(e.message));
    page.on('dialog', async d => { await d.accept(dialogs.shift() ?? '') });
    await page.goto(base + '/a/' + C, { waitUntil: 'networkidle2' });
    await sleep(1500);
  };
  let dialogs = [];
  const st = () => page.evaluate(() => state);
  const until = async (what, f, ms = 15000) => {
    const t0 = Date.now();
    for (;;) { const v = await f(); if (v) return v; if (Date.now() - t0 > ms) throw new Error('timed out: ' + what); await sleep(300) }
  };
  const tl = async pred => (await st()).toplevels.find(pred);
  const keys = async (text, delay = 70) => page.keyboard.type(text, { delay });
  const press = async (k, n = 1) => { for (let i = 0; i < n; i++) { await page.keyboard.press(k); await sleep(120) } };
  const saved = async id => until('saved ' + id, () => page.evaluate(id => fluid[id] && fluid[id].view && !fluid[id].view.dirty, id), 20000);
  // the omnibox at a spot on the empty canvas, then the choice of this kind
  const omni = async (typed, kind, method) => {
    await page.evaluate(() => { closeOmni(); deselect() });
    // a spot on the empty canvas, as a person would pick one
    const spot = await page.evaluate(() => {
      for (let y = 120; y < innerHeight - 120; y += 40) for (let x = 200; x < innerWidth - 300; x += 60) {
        const e = document.elementFromPoint(x, y);
        if (e && !e.closest('.node, #sidebar-left, .group, .omnibox') && !document.elementsFromPoint(x + 250, y + 120).some(n => n.closest && n.closest('.node'))) return [x, y];
      }
      return [innerWidth - 400, innerHeight - 200];
    });
    await page.mouse.click(spot[0], spot[1]);
    await until('omnibox', () => page.evaluate(() => document.querySelector('.omnibox').style.display == 'block'));
    const before = (await st()).toplevels.map(t => t.id);
    await keys(typed);
    await until('choices for ' + typed, () => page.evaluate(([k, m, q]) => omniFor == q && omniChoices.findIndex(c => c.kind == k && (!m || c.method == m)) >= 0, [kind, method, typed]));
    await page.evaluate(([k, m]) => omniRun(omniChoices.findIndex(c => c.kind == k && (!m || c.method == m))), [kind, method]);
    // the new box, and the keyboard in it (not in the box made before)
    const t = await until('new ' + kind, async () => { const n = (await st()).toplevels.find(t => !before.includes(t.id)); return n && n.id });
    await until('focused', () => page.evaluate(t => document.activeElement && document.activeElement.id == 'fluid-' + t, t)).catch(async e => { throw new Error(e.message + ' on ' + t + '; keyboard in ' + await page.evaluate(() => document.activeElement.id + ', claim ' + pendingFocus)) });
    const id = t;
    await sleep(800);
    return t;
  };
  // "Edit as text": the box's text area, typed into, Ctrl-S
  const asText = async (id, code) => {
    await page.evaluate(id => toggleText(id), id);
    await sleep(500);
    await page.evaluate(([id, code]) => { const ta = document.getElementById('code-' + id); ta.value = code; ta.classList.add('dirty') }, [id, code]);
    await page.focus('#code-' + id);
    await page.keyboard.down('Control'); await page.keyboard.press('s'); await page.keyboard.up('Control');
    await until('text saved', () => page.evaluate(id => !document.getElementById('code-' + id).classList.contains('dirty'), id));
    await sleep(800);
    const r = await page.evaluate(id => outputs[id], id);
    await page.evaluate(id => toggleText(id), id);
    await sleep(800);
    return r;
  };
  const fnName = async id => (await tl(t => t.id == id)).fnName;
  const result = id => page.evaluate(id => document.querySelector('#ret-' + id + ' .value')?.textContent, id);
  const clickEnd = async (id, text) => {
    const point = await page.evaluate((id, text) => {
      const token = [...document.getElementById('fluid-' + id).querySelectorAll('[data-t]')].find(e => e.dataset.t === text);
      if (!token) throw new Error('missing token ' + text);
      const b = token.getBoundingClientRect();
      return [b.right - 1, b.y + b.height / 2];
    }, id, text);
    await page.mouse.click(...point);
  };
  const hold = endpoint => page.evaluate(endpoint => {
    const original = window.fetch;
    const pause = new Promise(resolve => { window.resumeEditor = resolve });
    window.fetch = async (url, opts) => {
      if (String(url).endsWith('/' + endpoint)) { window.fetch = original; await pause }
      return original(url, opts);
    };
  }, endpoint);
  const resume = id => page.evaluate(async id => { window.resumeEditor(); await fluid[id].queue }, id);

  const scenarios = [
    ['new canvas', async () => {
      const s = await st();
      if (s.name != C || s.toplevels.length != 0) throw new Error('not a fresh canvas');
      if (!(await page.$('#sidebar-left .sidebar-category, #sidebar-left [title], #sidebar-left i'))) throw new Error('no sidebar');
    }],
    ['http handler typed from scratch', async () => {
      const id = await omni('/hello/:name', 'http', 'GET');
      const mode = await page.evaluate(() => document.querySelector('.fl-modebar.show .pill').textContent);
      if (mode != 'INSERT') throw new Error('new handler not in INSERT: ' + mode);
      await keys('text'); await sleep(1500); await press('Enter'); await sleep(800);
      await keys('"hi " + name'); await sleep(500);
      await saved(id);
      const r = await until('answers', async () => { const r = await http('GET', '/hello/ada'); return r.text == 'hi ada' && r });
      await until('trace dot', () => page.evaluate(id => document.querySelectorAll('#dots-' + id + ' li').length > 0, id));
      return 'GET /hello/ada -> ' + r.text;
    }],
    ['unfinished box keeps its code', async () => {
      const id = await omni('/draft', 'http', 'GET');
      await keys('1'); await saved(id);
      await keys(' +'); await sleep(2500);
      const shown = () => page.evaluate(id => document.querySelector('#fluid-' + id + ' .fluid-tokens').textContent, id);
      if (!(await shown()).includes('+')) throw new Error('not typed: ' + await shown());
      // leave it for another new box, and let the canvas redraw
      await omni('/other', 'http', 'GET');
      await sleep(2500);
      const after = await shown();
      if (!after.includes('+')) throw new Error('went back to: ' + after.trim());
    }],
    ['live value at the caret', async () => {
      const t = await tl(t => t.route == '/hello/:name');
      // a click on `name` in `"hi " + name`
      const at = await page.evaluate(id => { const e = [...document.querySelectorAll('#fluid-' + id + ' .fluid-entry')].filter(e => e.textContent == 'name').pop(); const b = e.getBoundingClientRect(); return [b.x + 4, b.y + b.height / 2] }, t.id);
      await page.mouse.click(at[0], at[1]);
      await sleep(1500);
      const live = await until('live value', () => page.evaluate(id => { const lv = document.querySelector('#tl-' + id + ' .live-value'); return lv && lv.style.display != 'none' && lv.textContent }, t.id));
      return 'value shown: ' + live.slice(0, 40);
    }],
    ['rename the route', async () => {
      const t = await tl(t => t.route == '/hello/:name');
      dialogs = [];
      await page.evaluate(id => editSpec(id, 'route'), t.id);
      await page.evaluate(() => { const i = document.querySelector('input.spec-edit'); i.value = '/greet/:name' });
      await page.focus('input.spec-edit'); await press('Enter');
      await until('new route answers', async () => (await http('GET', '/greet/bo')).text == 'hi bo');
      await until('editor shows it', async () => !!(await tl(t => t.route == '/greet/:name')));
      const old = await http('GET', '/hello/ada');
      if (old.status != 404) throw new Error('old route still answers ' + old.status);
    }],
    ['change the method', async () => {
      const t = await tl(t => t.route == '/greet/:name');
      await page.evaluate(id => editSpec(id, 'method'), t.id);
      await page.evaluate(() => { const i = document.querySelector('input.spec-edit'); i.value = 'POST' });
      await page.focus('input.spec-edit'); await press('Enter');
      await until('POST answers', async () => (await http('POST', '/greet/cy')).text == 'hi cy');
    }],
    ['404 becomes a handler', async () => {
      const r = await http('GET', '/missing');
      if (r.status != 404) throw new Error('expected 404, got ' + r.status);
      await until('404 listed', async () => (await st()).notFounds.some(n => n.path == '/missing'));
      await page.evaluate(() => from404('HTTP', 'GET', '/missing'));
      await until('handler made', async () => !!(await tl(t => t.route == '/missing')));
      const ok = await until('answers', async () => { const r = await http('GET', '/missing'); return r.status == 200 && r });
      await until('404 gone', async () => !(await st()).notFounds.some(n => n.path == '/missing'));
      return 'GET /missing -> ' + ok.status + ' ' + ok.text;
    }],
    ['datastore columns typed', async () => {
      const id = await omni('Notes', 'db');
      await press('Enter'); await keys('body'); await press('Tab'); await keys('String'); await sleep(800); await press('Enter');
      await sleep(500);
      await until('row type saved', async () => /body: String/.test((await tl(t => t.id == id)).code), 25000);
    }],
    ['worker gets an emitted event', async () => {
      await omni('noted', 'worker');
      const w = await tl(t => t.kind == 'worker');
      const wName = w.fnName;
      const r1 = await asText(w.id, `let ${wName}(event: NotesRow): String =\n  "noted " + event.note`);
      if (!r1.ok) throw new Error('worker save: ' + r1.html);
      const h = await omni('/notes', 'http', 'POST');
      const hName = await fnName(h);
      const r2 = await asText(h, `let ${hName}(request: Stdlib.Http.Request): Stdlib.Http.Response =\n  match Darklang.Canvas.jsonBody<NotesRow>(request) with\n  | Some(n) ->\n    let key = Stdlib.DB.add(Notes, n)\n    let _ = Darklang.Canvas.emit<NotesRow>(canvas, "noted", n)\n    Darklang.Canvas.text(key)\n  | None -> Stdlib.Http.badRequest("expected {note, body}")`);
      if (!r2.ok) throw new Error('handler save: ' + r2.html);
      const r = await http('POST', '/notes', JSON.stringify({ note: 'ada', body: 'first' }));
      if (r.status != 200) throw new Error('POST /notes ' + r.status + ' ' + r.text);
      await until('worker ran', async () => (await st()).traces.some(x => x.tlid == w.id && /noted ada/.test(x.result)), 20000);
      const db = await tl(t => t.kind == 'db' && t.name == 'Notes');
      const rows = await page.evaluate(id => fetch('/api/c/' + canvasName + '/db', { method: 'POST', body: JSON.stringify(Object.assign({}, defaults, { id })) }).then(r => r.json()), db.id);
      if (rows.rows.length != 1) throw new Error('rows: ' + JSON.stringify(rows));
      return 'row ' + rows.rows[0].value;
    }],
    ['cron fires', async () => {
      const id = await omni('tick', 'cron');
      await page.keyboard.press('Escape');
      await page.evaluate(id => editSpec(id, 'interval'), id);
      await page.evaluate(() => { document.querySelector('input.spec-edit').value = 'Every 1min' });
      await page.focus('input.spec-edit'); await press('Enter');
      await until('every minute', async () => (await tl(t => t.id == id)).interval == 'Every 1min');
      // a new cron starts its clock rather than running what it was made with; it fires a minute later
      await until('cron trace', async () => (await st()).traces.some(x => x.tlid == id), 90000);
    }],
    ['REPL runs', async () => {
      const id = await omni('sum', 'repl');
      await keys('1 + 41'); await sleep(500);
      await saved(id);
      await page.evaluate(id => run(id), id);
      const out = await until('output', () => result(id));
      if (out !== '42') throw new Error('REPL said ' + out);
      return out;
    }],
    ['function with a parameter', async () => {
      const id = await omni('double', 'function');
      await keys('x * 2'); await sleep(700);
      await saved(id);
      const repl = await omni('callDouble', 'repl');
      await keys('double'); await sleep(1500); await press('Enter'); await sleep(500); await keys('21'); await sleep(500);
      await saved(repl);
      await page.evaluate(id => run(id), repl);
      const out = await until('output', () => result(repl));
      if (out !== '42') throw new Error('double(21) said ' + out);
      // its own double, not one in a canvas made before
      const rc = await until('repl code', async () => { const c = (await tl(t => t.id == repl)).code; return /double/.test(c) && c });
      if (!/\n\s*double\(21\)/.test(rc)) throw new Error('called ' + rc);
      return out;
    }],
    ['run before autosave with a trailing blank', async () => {
      const id = await omni('testing', 'function');
      await keys('x + 2');
      await page.keyboard.press('Enter');
      dialogs = ['2'];
      // The box can move while Fluid lays out the last keystroke.
      await page.evaluate(id => document.querySelector('#tl-' + id + ' .execution-button.is-ready').click(), id);
      const out = await until('result after clicking Run', () => result(id));
      if (out !== '4') throw new Error('testing(2) said ' + out);
      const count = await page.evaluate(id => document.querySelectorAll('#ret-' + id + ' .out, #ret-' + id + ' .value').length, id);
      if (count !== 1) throw new Error('expected one result, saw ' + count);
      const t = await tl(t => t.id === id);
      if (!t.code.includes('x + 2')) throw new Error('saved ' + t.code);
    }],
    ['run blocks incomplete edits', async () => {
      const id = await omni('unfinished', 'function');
      await keys('x + ');
      dialogs = ['2'];
      await page.evaluate(id => execFn(id), id);
      if ((await st()).traces.some(t => t.tlid === id)) throw new Error('ran the starter code');
      const error = await page.evaluate(id => document.querySelector('#ret-' + id + ' .err')?.textContent, id);
      if (!error) throw new Error('missing explanation for incomplete edit');
      await keys('2');
      await press('Enter');
      await saved(id);
      await until('autosaved final expression', async () => (await tl(t => t.id === id)).code.includes('x + 2'));
      dialogs = ['3'];
      await page.evaluate(id => execFn(id), id);
      if (await result(id) !== '5') throw new Error('completed edit did not run');
      await page.evaluate(id => {
        toggleText(id);
        const text = document.getElementById('code-' + id);
        text.value = text.value.replace('x + 2', 'x + 7');
        text.dispatchEvent(new Event('input'));
      }, id);
      dialogs = ['3'];
      await page.evaluate(id => execFn(id), id);
      if ((await st()).traces.filter(t => t.tlid === id).length !== 1 || await result(id))
        throw new Error('ran old code behind an unsaved text edit');
      await page.evaluate(id => toggleText(id), id);
    }],
    ['a box cannot save over another function', async () => {
      // Identical starter bodies share a hash. A different name can still be a real binding.
      const other = await omni('alphab', 'function');
      await keys('x + 1', 0);
      await page.evaluate(id => fluid[id].queue, other);
      await saved(other);
      const id = await omni('alpha', 'function');
      await keys('x + 2', 0);
      await page.evaluate(id => fluid[id].queue, id);
      await clickEnd(id, 'alpha');
      await keys('b', 0);
      dialogs = ['3'];
      await page.evaluate(id => execFn(id), id);
      const check = async () => {
        const s = await (await fetch(base + '/api/c/' + C)).json();
        const pair = s.toplevels.filter(t => t.id === id || t.id === other);
        if (pair.length !== 2 || !pair.every(t => t.code.includes('x + 1')) || s.traces.some(t => t.tlid === id))
          throw new Error('saved or ran the wrong code: ' + JSON.stringify(pair.map(t => t.code)));
      };
      await check();
      await page.keyboard.down('Control'); await press('s'); await page.keyboard.up('Control');
      await page.evaluate(id => fluid[id].queue, id);
      const warned = await page.evaluate(id => fluid[id].view.dirty && outputs[id]?.html.includes('header'), id);
      if (!warned) throw new Error('missing rename warning or draft');
      await check();
      await keys('c', 0);
      await page.evaluate(id => fluid[id].queue, id);
      await until('idle save refuses a new name', () => page.evaluate(id =>
        fluid[id].view.dirty && fluid[id].view.output.includes('header'), id));
      await check();
      await page.keyboard.press('Backspace');
      await page.keyboard.press('Backspace');
      dialogs = ['3'];
      await page.evaluate(id => execFn(id), id);
      if (await result(id) !== '5' || !(await tl(t => t.id === other)).code.includes('x + 1'))
        throw new Error('could not safely save after restoring the name');
      const wrong = await page.evaluate(id => api('code', {id, code:'let alphab(x: Int64): Int64 = x + 9'}), id);
      if (wrong.ok) throw new Error('text mode allowed a different declaration');
      await page.evaluate(id => setSpec(id, {name:'renamedAlpha'}), id);
      if (await fnName(id) !== 'renamedAlpha' || !(await tl(t => t.id === id)).code.includes('x + 2'))
        throw new Error('explicit rename failed');
    }],
    ['backspace through a field during rapid typing', async () => {
      const id = await omni('rapid', 'function');
      // Send the next keys while the first request is in flight, as when holding Backspace.
      const burst = keys => page.evaluate(async (id, keys) => {
        const el = document.getElementById('fluid-' + id);
        for (const key of keys) el.dispatchEvent(new KeyboardEvent('keydown', {key, bubbles:true}));
        await fluid[id].queue;
        const v = fluid[id].view;
        return v.runs.filter(r => r.row >= v.bodyRow).map(r => r.text).join('');
      }, id, keys);
      const sent = [];
      const observe = req => {
        if (req.url().endsWith('/typing')) sent.push(JSON.parse(req.postData()));
      };
      page.on('request', observe);
      const field = await burst([...('x.name'), ...Array(4).fill('Backspace')]);
      page.off('request', observe);
      if (!field.includes('x.⟨field⟩')) throw new Error('empty field: ' + field);
      if (!sent.some(r => r.Text?.[0].length > 1) || !sent.some(r => r.Backspaces?.[0] === 4))
        throw new Error('keys were not grouped: ' + JSON.stringify(sent));
      const expression = await burst(['Backspace', ...' + 2']);
      if (!expression.includes('x + 2')) throw new Error('after dot: ' + expression);
      dialogs = ['2'];
      await page.evaluate(id => execFn(id), id);
      if (await result(id) !== '4') throw new Error('run after rapid edit failed');
    }],
    ['typing appears before the server replies', async () => {
      const id = await omni('echoKeys', 'repl');
      const seen = await page.evaluate(async id => {
        const f = fluid[id], el = document.getElementById('fluid-' + id);
        await f.queue;
        const key = key => el.dispatchEvent(new KeyboardEvent('keydown', {key, bubbles:true}));
        const shown = () => el.querySelector('.fl-caret').parentElement.textContent;
        const original = window.fetch, initial = f.view;
        let release;
        const hold = new Promise(resolve => { release = resolve });
        window.fetch = async (url, opts) => {
          if (String(url).endsWith('/typing')) await hold;
          return original(url, opts);
        };
        try {
          key('4');
          const first = f.queue;
          await new Promise(requestAnimationFrame);
          const single = shown();
          key('2'); key('3'); key('Backspace');
          const burst = shown(), unchanged = f.view === initial;
          release();
          await first;
          const partial = shown();
          await f.queue;
          return {single, burst, unchanged, partial, final: shown()};
        } finally { release(); window.fetch = original }
      }, id);
      if (seen.single !== '4' || !seen.unchanged || [seen.burst, seen.partial, seen.final].some(v => v !== '42'))
        throw new Error('pending input changed or repeated: ' + JSON.stringify(seen));
      await page.evaluate(id => run(id), id);
      if (await result(id) !== '42') throw new Error('saved result differs from displayed text');
    }],
    ['click during typing follows the formatted expression', async () => {
      const id = await omni('clickRace', 'repl');
      const burst = async (input, token, expected, value) => {
        await page.evaluate(id => fluid[id].queue, id);
        await hold('typing');
        try {
          await keys(input, 0);
          await clickEnd(id, token);
          await keys('9', 0);
        } finally { await resume(id) }
        await page.evaluate(id => run(id), id);
        const code = (await tl(t => t.id === id)).code;
        if (!code.endsWith(expected) || await result(id) !== value) throw new Error('saved ' + code);
      };
      // First the click is in a single preview token. Then the token before it changes width.
      await burst('12+3456', '12+3456', '12 + 34569', '34581');
      await clickEnd(id, '12');
      await burst('88', '34569', '1288 + 345699', '346987');
    }],
    ['a click on an unmatched preview stops queued edits', async () => {
      const id = await omni('ambiguousClick', 'repl');
      await hold('typing');
      try {
        // Fluid creates an argument hole after the operator. The raw preview has none.
        await keys('12+', 0);
        await clickEnd(id, '12+');
        await keys('9', 0);
      } finally { await resume(id) }
      await page.evaluate(id => run(id), id);
      const stopped = await page.evaluate(id => {
        const f = fluid[id];
        return f.interrupted && f.view.dirty && !f.view.runs.some(r => r.text.includes('9'))
          && outputs[id]?.html.includes('Click again') && !state.traces.some(t => t.tlid === id);
      }, id);
      if (!stopped) throw new Error('unmatched click applied keys or executed code');
    }],
    ['typing during a click and autosave', async () => {
      const id = await omni('clickAndType', 'repl');
      const setup = await asText(id, `let ${await fnName(id)}(): String =\n  "tick"`);
      if (!setup.ok) throw new Error(setup.html);
      // Start with an existing box in NAV. Hold each request until the preview is visible.
      await page.reload({waitUntil:'domcontentloaded'});
      await page.waitForFunction(id => fluid[id]?.view?.mode === 'NAV', {}, id);
      const shown = () => page.evaluate(id => document.getElementById('fluid-' + id).querySelector('.fluid-tokens').textContent, id);
      await hold('click');
      const target = await page.evaluate(id => {
        const token = [...document.getElementById('fluid-' + id).querySelectorAll('.fluid-string')].find(e => e.textContent === 'tick');
        const b = token.getBoundingClientRect();
        return [b.right - 1, b.y + b.height / 2];
      }, id);
      await page.mouse.click(...target);
      await page.keyboard.press('Backspace');
      const deleted = await shown();
      await keys('k!', 0);
      const clicked = await shown();
      await resume(id);
      if (!deleted.includes('"tic"')) throw new Error('Backspace before closing quote: ' + deleted);
      if (!clicked.includes('"tick!"') || !(await shown()).includes('"tick!"')) throw new Error('click and type: ' + clicked);
      await hold('autosave');
      await page.evaluate(id => { send(id, 'autosave', {}) }, id);
      await page.keyboard.press('ArrowLeft');
      await keys('s', 0);
      const duringSave = await shown();
      await resume(id);
      if (!duringSave.includes('"ticks!"') || !(await shown()).includes('"ticks!"')) throw new Error('autosaving: ' + duringSave);
      await page.evaluate(id => run(id), id);
      if (!(await result(id))?.includes('ticks!')) throw new Error('saved result differs from the preview');
    }],
    ['continue a qualified name before a closing parenthesis', async () => {
      const id = await omni('displayTime', 'repl');
      const setup = await asText(id, `let ${await fnName(id)}(): String =\n  ""`);
      if (!setup.ok) throw new Error(setup.html);
      await page.evaluate(id => {
        document.getElementById('fluid-' + id).focus();
        return send(id, 'blank', {});
      }, id);
      await keys('Stdlib.display(Stdlib.Date)', 0);
      await page.evaluate(id => fluid[id].queue, id);
      const target = await page.evaluate(id => {
        const name = [...document.getElementById('fluid-' + id).querySelectorAll('.fluid-variable')].find(e => e.textContent === 'Stdlib.Date');
        const b = name.getBoundingClientRect();
        return [b.right - 1, b.y + b.height / 2];
      }, id);
      await page.mouse.click(...target);
      await keys('Time', 0);
      const confirmed = () => page.evaluate(async id => {
        await fluid[id].queue;
        const v = fluid[id].view;
        return v.runs.filter(r => r.row >= v.bodyRow).map(r => r.text).join('').trim();
      }, id);
      const edited = await confirmed();
      if (edited !== 'Stdlib.display(Stdlib.DateTime)') throw new Error('after Time: ' + edited);
      await keys('.now()', 0);
      const call = await confirmed();
      if (call !== 'Stdlib.display(Stdlib.DateTime.now())') throw new Error('after .now(): ' + call);
      await page.evaluate(id => run(id), id);
      if (!await result(id)) throw new Error('could not run the edited call');
    }],
    ['backspace on an empty function keeps its argument', async () => {
      const id = await omni('unwrapTime', 'repl');
      const setup = await asText(id, `let ${await fnName(id)}(): String =\n  ""`);
      if (!setup.ok) throw new Error(setup.html);
      await page.evaluate(id => {
        document.getElementById('fluid-' + id).focus();
        return send(id, 'blank', {});
      }, id);
      await keys('Stdlib.display(x(Stdlib.DateTime.now()))', 0);
      const clickToken = async text => {
        await page.evaluate(id => fluid[id].queue, id);
        await clickEnd(id, text);
      };
      await clickToken('x');
      await page.keyboard.press('Backspace');
      await clickToken('⟨fn⟩');
      await page.keyboard.press('Backspace');
      await page.evaluate(id => run(id), id);
      const stored = (await tl(t => t.id === id)).code;
      if (!stored.includes('Stdlib.display(Stdlib.DateTime.now())') || !await result(id))
        throw new Error('failed to unwrap the call: ' + stored);
    }],
    ['typing recovers after a disconnect', async () => {
      const id = await omni('recover', 'repl');
      // Lose one request before delivery, then lose a reply after the edit was stored.
      const edit = (char, loss) => page.evaluate(async (id, char, loss) => {
        const original = window.fetch;
        if (loss) window.fetch = async (url, opts) => {
          if (!String(url).endsWith('/typing')) return original(url, opts);
          if (loss === 'reply') await original(url, opts);
          throw new TypeError('simulated disconnect');
        };
        try {
          send(id, 'key', {key:char, char, ctrl:false, alt:false, shift:false});
          if (loss) send(id, 'key', {key:'s', char:'', ctrl:true, alt:false, shift:false});
          await fluid[id].queue;
          const v = fluid[id].view;
          return v.runs.filter(r => r.row >= v.bodyRow).map(r => r.text).join('').trim();
        } finally { window.fetch = original }
      }, id, char, loss);
      const saves = [];
      const observe = req => { if (req.url().endsWith('/key')) saves.push(req.postData()) };
      page.on('request', observe);
      await edit('9', 'request');
      if (await edit('4', 'reply') !== '4') throw new Error('lost reply did not recover the draft');
      page.off('request', observe);
      if (saves.length) throw new Error('accepted a save queued before the warning');
      if (await edit('2') !== '42') throw new Error('queue stalled or repeated a key');
      await page.evaluate(id => run(id), id);
      if ((await st()).traces.some(t => t.tlid === id)) throw new Error('ran unconfirmed code');
      await page.keyboard.down('Control'); await press('s'); await page.keyboard.up('Control');
      await saved(id);
      await page.evaluate(id => run(id), id);
      if (await result(id) !== '42') throw new Error('could not run after saving');
    }],
    ['change a return type, then a body using it', async () => {
      const id = await omni('label', 'function');
      // a click at the end of the return type `Int64`, Backspace, the new type
      const at = await page.evaluate(id => { const e = [...document.querySelectorAll('#fluid-' + id + ' .fluid-entry')].filter(e => e.textContent == 'Int64')[1]; const b = e.getBoundingClientRect(); return [b.right - 2, b.y + b.height / 2] }, id);
      await page.mouse.click(at[0], at[1]); await sleep(800);
      await press('Backspace'); await keys('String'); await sleep(1200); await press('Enter'); await sleep(800);
      await keys('"n'); await press('ArrowRight'); await keys(' + display'); await sleep(1500); await press('Enter'); await keys('x'); await sleep(600);
      await saved(id);
      const code = await until('saved code', async () => { const c = (await tl(t => t.id == id)).code; return /: String =/.test(c) && c });
      if (!/: String =\s+"n" \+ Stdlib\.display\(x\)/.test(code)) throw new Error(code);
    }],
    ['secret', async () => {
      dialogs = ['MY_KEY', 'abc123'];
      await page.evaluate(() => addSecret());
      await until('secret listed', async () => (await st()).secrets.includes('MY_KEY'));
      const h = await omni('/key', 'http', 'GET');
      const r = await asText(h, `let ${await fnName(h)}(request: Stdlib.Http.Request): Stdlib.Http.Response =\n  Darklang.Canvas.text(Stdlib.display(Stdlib.String.length(Darklang.Canvas.secret(canvas, "MY_KEY"))))`);
      if (!r.ok) throw new Error(r.html);
      await until('reads it', async () => (await http('GET', '/key')).text == '6');
    }],
    ['delete and restore', async () => {
      const t = await tl(t => t.route == '/missing');
      await page.evaluate(id => del(id), t.id);
      await until('gone', async () => !(await tl(x => x.id == t.id)));
      await until('404 after delete', async () => (await http('GET', '/missing')).status == 404);
      await page.evaluate(id => restore(id), t.id);
      await until('back', async () => !!(await tl(x => x.id == t.id)));
      await until('answers again', async () => (await http('GET', '/missing')).status == 200);
    }],
    ['reload mid-edit', async () => {
      const t = await tl(t => t.route == '/greet/:name');
      await page.evaluate(id => { document.getElementById('fluid-' + id).focus(); send(id, 'click', { x: 0, y: -1 }) }, t.id);
      await sleep(1000);
      await keys(' + "!"', 60);
      await page.reload({ waitUntil: 'networkidle2' });
      await sleep(2000);
      const after = await tl(x => x.id == t.id);
      if (!after) throw new Error('handler gone after reload');
      const r = await http('POST', '/greet/dee');
      if (r.status != 200) throw new Error('after reload: ' + r.status);
      return 'after reload: ' + r.text;
    }],
    ['browse the package tree', async () => {
      for (const m of ['Darklang', 'Darklang.Stdlib', 'Darklang.Stdlib.Option']) await page.evaluate(m => pkgToggle(m), m);
      await page.evaluate(() => [...document.querySelectorAll('#pkg-tree .pkg-row')].find(e => e.textContent == 'fnmap').click());
      const head = await until('item open', () => page.evaluate(() => { const d = document.querySelector('#docs'); return d.style.display == 'block' && d.textContent.includes('Used by') && d.querySelector('.pkg-head').textContent }));
      if (!head.includes('Darklang.Stdlib.Option.map')) throw new Error('opened ' + head);
      // from what it uses, to that
      await page.evaluate(() => [...document.querySelectorAll('#docs a')].find(e => e.textContent.endsWith('Option.Option')).click());
      await until('followed a link', () => page.evaluate(() => document.querySelector('#docs .pkg-head').textContent.includes('Option.Option')));
      await page.keyboard.press('Escape');
      return head;
    }],
    ['pin a package item to the canvas', async () => {
      const pins = async () => (await (await fetch(base + '/api/c/' + C)).json()).pins;
      const box = name => page.evaluate(name => { const b = [...document.querySelectorAll('#canvas .pinned')].find(b => b.dataset.pin == name); return b && { text: b.querySelector('.fluid-tokens').textContent, fluid: b.querySelectorAll('.fluid-entry').length, x: parseInt(b.style.left), y: parseInt(b.style.top) } }, name);
      await page.evaluate(() => docs('Darklang.Stdlib.Option.map'));
      await until('pin link', () => page.evaluate(() => document.querySelector('#docs .pkg-pin')));
      await page.evaluate(() => document.querySelector('#docs .pkg-pin').click());
      const fn = 'Darklang.Stdlib.Option.map';
      const drawn = await until('pinned box drawn by Fluid', async () => { const b = await box(fn); return b && b.fluid > 5 && b });
      if (!drawn.text.includes('let map(')) throw new Error('box shows ' + drawn.text.slice(0, 80));
      // a value has no Fluid document: its source
      const val = 'Darklang.Cli.Canvas.Model.Stored.valName';
      await page.evaluate(() => docs('Darklang.Cli.Canvas.Model.Stored.valName'));
      await until('pin link', () => page.evaluate(() => document.querySelector('#docs .pkg-pin')));
      await page.evaluate(() => document.querySelector('#docs .pkg-pin').click());
      await until('value box', async () => { const b = await box(val); return b && b.text.includes('canvasToplevels') });
      // dragged by its header, and still there after a reload
      const h = await page.evaluate(name => { const r = [...document.querySelectorAll('#canvas .pinned')].find(b => b.dataset.pin == name).querySelector('.spec-header').getBoundingClientRect(); return [r.left + 20, r.top + 8] }, fn);
      await page.mouse.move(h[0], h[1]); await page.mouse.down(); await page.mouse.move(h[0] + 120, h[1] + 80, { steps: 5 }); await page.mouse.up();
      const moved = await until('moved', async () => { const p = (await pins()).find(p => p.name == fn); return p && p.x == drawn.x + 120 && p.y == drawn.y + 80 && p });
      await page.reload({ waitUntil: 'networkidle2' }); await sleep(1500);
      const again = await until('pinned after reload', async () => { const b = await box(fn); return b && b.fluid > 5 && b });
      if (again.x != moved.x || again.y != moved.y) throw new Error('reloaded at ' + again.x + ',' + again.y);
      // read-only: typing over it changes nothing
      await page.mouse.click(h[0] + 140, h[1] + 120); await keys('xyz');
      if ((await box(fn)).text != again.text) throw new Error('box text changed');
      for (const name of [fn, val]) await page.evaluate(name => [...document.querySelectorAll('#canvas .pinned')].find(b => b.dataset.pin == name).querySelector('.pkg-close').click(), name);
      await until('unpinned', async () => (await pins()).length == 0 && !(await page.evaluate(() => document.querySelector('#canvas .pinned'))));
      return 'fn + value pinned, moved to ' + moved.x + ',' + moved.y + ', kept over a reload, unpinned';
    }],
    ['search the store from the omnibox', async () => {
      await page.evaluate(() => { closeOmni(); deselect() });
      await page.mouse.click(700, 800); await sleep(300);
      await until('omnibox', () => page.evaluate(() => document.querySelector('.omnibox').style.display == 'block'));
      await keys('Option.map');
      const i = await until('store hit', () => page.evaluate(() => { const i = omniChoices.findIndex(c => c.label == 'Open fn Darklang.Stdlib.Option.map'); return omniFor == 'Option.map' && i >= 0 ? i + 1 : 0 }));
      await page.evaluate(i => omniRun(i), i - 1);
      await until('opened', () => page.evaluate(() => document.querySelector('#docs').style.display == 'block' && document.querySelector('#docs .pkg-head').textContent.includes('Option.map')));
      await page.keyboard.press('Escape');
    }],
    ['import a Classic canvas', async () => {
      const fixture = path.join(__dirname, 'fixtures', 'sample-gettingstarted.json');
      const name = C + '-imp';
      const r = await page.evaluate(async ([name, text]) => (await fetch('/api/import', { method: 'POST', body: JSON.stringify(Object.assign({}, defaults, { name, value: text })) })).json(), [name, fs.readFileSync(fixture, 'utf8')]);
      const v = await (await fetch(base + '/api/c/' + name)).json();
      if (v.toplevels.length < 3) throw new Error('imported ' + v.toplevels.length + ': ' + r.output);
      return v.toplevels.length + ' toplevels';
    }],
  ];

  await open();
  for (const [name, f] of scenarios) {
    if (only.length && !only.some(o => name.includes(o))) continue;
    const t0 = Date.now();
    let ok = true, note = '';
    try { note = (await f()) || '' } catch (e) { ok = false; note = e.message }
    const shot = name.replace(/[^a-z0-9]+/gi, '-');
    await page.screenshot({ path: `${out}/${shot}.png` }).catch(() => {});
    results.push({ name, ok, note, s: ((Date.now() - t0) / 1000).toFixed(1) });
    console.log((ok ? 'PASS' : 'FAIL') + '  ' + name.padEnd(32) + ' ' + results[results.length - 1].s + 's  ' + note);
  }
  if (errors.length) console.log('page errors: ' + errors.join(' | '));
  console.log(`${results.filter(r => r.ok).length}/${results.length} passed, canvas ${C}`);
  await browser.close();
  process.exit(results.every(r => r.ok) && !errors.length ? 0 : 1);
})();
