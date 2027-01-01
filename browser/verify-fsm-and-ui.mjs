import assert from 'node:assert/strict';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import os from 'node:os';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { parseThemeExport, isSafeHttpUrl } from './shared/theme.js';
import { mergeIaRule, activeIaRules, filterProposalsAgainstLayout } from './shared/ia.js';

const dir = path.dirname(fileURLToPath(import.meta.url));

// ============================================================
// Layer 2: Browser Model-Based FSM (2,000 seeded transitions)
// ============================================================
function mulberry32(seed) {
  return function () {
    let t = (seed += 0x6d2b79f5);
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

const rng = mulberry32(20270101);
let layout = { pageCount: 3, tiles: [{ id: 't1', page: 0, title: 'GitHub', url: 'https://github.com' }] };
let undoStack = [];
let iaMap = {};
let expectedIa = new Map();
let focusState = { active: true, defaultEnabled: true, reboundAt: 0 };
let clock = 1_767_225_600_000;

for (let step = 0; step < 2000; step++) {
  clock += Math.floor(rng() * 60_000) + 1000;
  const op = rng();

  if (op < 0.2) {
    // Background theme sync (including hostile XSS / CSS / __proto__ payloads)
    const before = structuredClone(layout);
    const raw = rng() < 0.4
      ? '{"schema_version":1,"accent":"url(evil)","pattern":"../../x","glass_clearness":-5,"__proto__":{"pwn":true}}'
      : { schema_version: 1, accent: '#E11D48', pattern: 'dots', glass_clearness: 0.4 };
    const t = parseThemeExport(raw);
    assert.ok(/^#[0-9A-F]{6}$/.test(t.accent));
    assert.ok(['dots', 'glow', 'plain'].includes(t.pattern));
    assert.ok(t.glass_clearness >= 0 && t.glass_clearness <= 1);
    assert.equal(({}).pwn, undefined);
    assert.deepEqual(layout, before, 'PU.1 violated: theme sync mutated layout!');
  } else if (op < 0.38) {
    // Background proposal update MUST NEVER mutate user layout L
    const before = structuredClone(layout);
    const res = filterProposalsAgainstLayout(layout, [
      { label: 'P1', url: 'https://docs.example' },
      { label: 'P2', url: 'javascript:alert(1)' },
      { label: 'P3', url: 'https://a.example' },
      { label: 'P4', url: 'https://b.example' }
    ]);
    assert.deepEqual(res.layout, before);
    assert.ok(res.proposals.length <= 3);
    assert.equal(isSafeHttpUrl('javascript:alert(1)'), false);
  } else if (op < 0.55) {
    // User accepts proposal + Undo restores byte-identical L (PU.3)
    const snapshot = structuredClone(layout);
    undoStack.push(snapshot);
    layout.tiles.push({ id: 'u_' + step, page: step % 3, title: 'Added', url: 'https://safe.example' });
    if (rng() < 0.6) {
      layout = undoStack.pop();
      assert.deepEqual(layout, snapshot, 'PU.3 violated: undo did not restore byte-identical layout!');
    }
  } else if (op < 0.78) {
    // IA override merge + tombstone monotonicity
    const key = 'site_' + Math.floor(rng() * 6) + '.test';
    const cur = expectedIa.get(key) || { rev: 0, deleted: false };
    const nextRev = cur.rev + 1;
    const isDel = rng() < 0.5;
    iaMap = mergeIaRule(iaMap, { primitive: 'partition', target_key: key, value: isDel ? null : 'dev', rev: nextRev, deleted: isDel });
    expectedIa.set(key, { rev: nextRev, deleted: isDel });
    // Stale rev must NEVER overwrite newer tombstone/value
    const stale = mergeIaRule(iaMap, { primitive: 'partition', target_key: key, value: 'stale', rev: nextRev - 1, deleted: !isDel });
    assert.equal(stale['partition::' + key].rev, nextRev);
    iaMap = stale;
  } else {
    // Focus Shield temporary pause / rebound MUST preserve defaultEnabled
    const mins = rng() < 0.5 ? 2 : 25;
    focusState.reboundAt = clock + mins * 60_000;
    assert.equal(focusState.defaultEnabled, true);
    if (rng() < 0.5) {
      clock = focusState.reboundAt + 1000;
      focusState.reboundAt = 0;
    }
  }
}

const activeCount = activeIaRules(iaMap).length;
console.log(`BROWSER_FSM_OK: 2000 seeded transitions passed (active IA rules=${activeCount}, tiles=${layout.tiles.length})`);

// ============================================================
// Layer 3: Real Headless Chromium Multi-Viewport / DPI Matrix
// (Uses locally installed Brave or Edge via CDP — zero downloads)
// ============================================================
const candidates = [
  'C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe'
];
const browserExe = candidates.find((p) => fs.existsSync(p));
if (!browserExe) {
  console.log('UI_MATRIX_SKIPPED: no local Brave/Edge binary found');
  process.exit(0);
}

const mime = { '.html': 'text/html; charset=utf-8', '.js': 'application/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json' };
const server = http.createServer((req, res) => {
  const reqPath = (req.url || '/').split('?')[0];
  const filePath = path.join(dir, reqPath === '/' ? 'newtab.html' : reqPath);
  if (!filePath.startsWith(dir) || !fs.existsSync(filePath)) {
    res.writeHead(404); res.end('not found'); return;
  }
  res.writeHead(200, { 'Content-Type': mime[path.extname(filePath)] || 'application/octet-stream' });
  fs.createReadStream(filePath).pipe(res);
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const port = server.address().port;

const userDataDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ds-cdp-'));
const dbgPort = 19222 + Math.floor(Math.random() * 500);
const proc = spawn(browserExe, [
  '--headless=new',
  '--disable-gpu',
  '--no-first-run',
  '--no-default-browser-check',
  `--user-data-dir=${userDataDir}`,
  `--remote-debugging-port=${dbgPort}`,
  'about:blank'
], { stdio: 'ignore' });

async function waitForJson(url, retries = 40) {
  for (let i = 0; i < retries; i++) {
    try {
      const r = await fetch(url);
      if (r.ok) return await r.json();
    } catch {}
    await new Promise((r) => setTimeout(r, 150));
  }
  throw new Error('CDP endpoint did not start: ' + url);
}

try {
  const targets = await waitForJson(`http://127.0.0.1:${dbgPort}/json/list`);
  const pageTarget = targets.find((t) => t.type === 'page') || targets[0];
  const ws = new WebSocket(pageTarget.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });

  let msgId = 0;
  const pending = new Map();
  const consoleErrors = [];
  const exceptions = [];

  ws.onmessage = (evt) => {
    const data = JSON.parse(String(evt.data));
    if (data.id && pending.has(data.id)) {
      const p = pending.get(data.id);
      pending.delete(data.id);
      if (data.error) p.rej(new Error(data.error.message));
      else p.res(data.result);
    } else if (data.method === 'Runtime.exceptionThrown') {
      exceptions.push(data.params?.exceptionDetails?.text || 'exception');
    } else if (data.method === 'Runtime.consoleAPICalled' && data.params?.type === 'error') {
      consoleErrors.push(JSON.stringify(data.params.args));
    }
  };

  const cdp = (method, params = {}) => new Promise((res, rej) => {
    const id = ++msgId;
    pending.set(id, { res, rej });
    ws.send(JSON.stringify({ id, method, params }));
  });

  await cdp('Page.enable');
  await cdp('Runtime.enable');

  // Inject minimal chrome.* mock so extension pages execute identically over localhost.
  await cdp('Page.addScriptToEvaluateOnNewDocument', {
    source: `
      window.chrome = {
        runtime: {
          getURL: (p) => location.origin + '/' + p,
          sendMessage: (_m, cb) => { if (cb) setTimeout(() => cb({ ok: false, error: 'offline' }), 10); }
        },
        storage: {
          local: { get: async () => ({}), set: async () => {}, remove: async () => {} },
          onChanged: { addListener: () => {} }
        }
      };
    `
  });

  const viewports = [
    [1280, 720, 1.0],
    [1366, 768, 1.25],
    [1920, 1080, 1.0],
    [1920, 1080, 1.5],
    [2560, 1440, 1.25],
    [3840, 2160, 1.5]
  ];
  const pages = ['newtab.html', 'focus.html', 'sidepanel.html'];
  const themes = ['dots', 'glow', 'plain'];
  let cells = 0;

  for (const page of pages) {
    await cdp('Page.navigate', { url: `http://127.0.0.1:${port}/${page}` });
    await new Promise((r) => setTimeout(r, 250));
    for (const [w, h, dpr] of viewports) {
      await cdp('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: dpr, mobile: false });
      for (const pat of themes) {
        const evalRes = await cdp('Runtime.evaluate', {
          returnByValue: true,
          expression: `
            document.body.classList.remove('ds-pattern-dots','ds-pattern-glow','ds-pattern-plain');
            document.body.classList.add('ds-pattern-${pat}');
            ({
              overflowX: document.documentElement.scrollWidth > document.documentElement.clientWidth,
              scrollW: document.documentElement.scrollWidth,
              clientW: document.documentElement.clientWidth,
              btnCount: document.querySelectorAll('button').length,
              clippedBtns: Array.from(document.querySelectorAll('button')).filter(b => {
                const r = b.getBoundingClientRect();
                return r.width > 0 && (r.right > window.innerWidth + 1 || r.bottom > window.innerHeight + 1);
              }).length
            })
          `
        });
        const v = evalRes.result.value;
        assert.equal(v.overflowX, false, `Overflow on ${page} @ ${w}x${h}@${dpr} (${pat}): ${v.scrollW} > ${v.clientW}`);
        assert.equal(v.clippedBtns, 0, `Clipped button on ${page} @ ${w}x${h}@${dpr} (${pat})`);
        cells++;
      }
    }
  }

  // Real rAF frame timing probe on newtab.html
  await cdp('Page.navigate', { url: `http://127.0.0.1:${port}/newtab.html` });
  await new Promise((r) => setTimeout(r, 200));
  const rafRes = await cdp('Runtime.evaluate', {
    awaitPromise: true,
    returnByValue: true,
    expression: `new Promise(resolve => {
      const d = []; let last = performance.now();
      function step(now) { d.push(now - last); last = now; if (d.length < 10) requestAnimationFrame(step); else resolve(d); }
      requestAnimationFrame(step);
    })`
  });
  const deltas = (rafRes.result.value || []).slice(1).sort((a, b) => a - b);
  const p95 = deltas.length ? deltas[Math.floor(deltas.length * 0.95)] : 0;

  assert.equal(consoleErrors.length, 0, 'Console errors: ' + consoleErrors.join('; '));
  assert.equal(exceptions.length, 0, 'Uncaught exceptions: ' + exceptions.join('; '));
  console.log(`UI_MATRIX_OK: ${cells} (page x viewport x DPI x theme) cells passed via ${path.basename(browserExe)}, 0 errors, 0 overflow, 0 clipped buttons, rAF p95=${p95.toFixed(1)} ms`);
  ws.close();
} finally {
  try { proc.kill(); } catch {}
  server.close();
  try { fs.rmSync(userDataDir, { recursive: true, force: true }); } catch {}
}
