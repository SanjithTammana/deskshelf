import assert from 'node:assert/strict';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import os from 'node:os';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const dir = path.dirname(fileURLToPath(import.meta.url));
const extractorSrc = fs.readFileSync(path.join(dir, 'extractor.js'), 'utf8');

const candidates = [
  'C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe'
];
const browserExe = candidates.find((p) => fs.existsSync(p));
if (!browserExe) {
  console.log('UI_CHAINS_SKIPPED: no local Brave/Edge binary found');
  process.exit(0);
}

// All 6 DeskShelf Theme presets exported in ThemeExport v1 format (mirrors src/Look/Theme.cs).
const DESKSHELF_PRESETS = [
  { schema_version: 1, name: 'Nothing', accent: '#D71921', surface: '#0B0B0C', text: '#F4F4F4', pattern: 'dots', glass_clearness: 0.34, recolor_icons: true },
  { schema_version: 1, name: 'Graphite', accent: '#D71921', surface: '#101012', text: '#F2F2F2', pattern: 'glow', glass_clearness: 0.38, recolor_icons: true },
  { schema_version: 1, name: 'Ivory & Gold', accent: '#6E5316', surface: '#FBF8F1', text: '#9C7A2A', pattern: 'glow', glass_clearness: 0.42, recolor_icons: true },
  { schema_version: 1, name: 'Obsidian & Gold', accent: '#F4DC9C', surface: '#0D0C09', text: '#DDB95E', pattern: 'glow', glass_clearness: 0.34, recolor_icons: true },
  { schema_version: 1, name: 'Paper', accent: '#D71921', surface: '#FFFFFF', text: '#141414', pattern: 'dots', glass_clearness: 0.38, recolor_icons: true },
  { schema_version: 1, name: 'Moss', accent: '#A7C785', surface: '#111912', text: '#E7EEDD', pattern: 'glow', glass_clearness: 0.38, recolor_icons: true }
];

const VIEWPORTS = [
  { width: 1280, height: 720, dpr: 1 },
  { width: 1920, height: 1080, dpr: 1 },
  { width: 1920, height: 1080, dpr: 1.5 },
  { width: 2560, height: 1440, dpr: 2 },
  { width: 360, height: 740, dpr: 2 },
  { width: 1024, height: 768, dpr: 1.25 }
];

// ScrapingHub-AEB-style 12-page curated multi-template corpus (10 content pages + 2 guard pages).
const AEB_CORPUS = [
  {
    id: 'news_1', type: 'content', url: 'https://news.example/story-1',
    title: 'Local Transit Opens Rail Extension',
    body: 'Regional transit officials inaugurated a fourteen-kilometer rail extension connecting suburban campuses with downtown hospitals. Commuters reported twenty-minute travel reductions during peak morning departures. Maintenance crews completed signaling tests ahead of schedule.',
    boilerplate: 'Subscribe Newsletter Breaking Alerts Cookie Preferences Follow Us On Social Copyright All Rights Reserved'
  },
  {
    id: 'docs_1', type: 'content', url: 'https://docs.example/sqlite-wal',
    title: 'SQLite Write Ahead Logging Guide',
    body: 'Write ahead logging improves concurrency by allowing simultaneous readers during a writer transaction. Incremental auto vacuum reclaims freed pages in bounded chunks without rebuilding the entire database file. Memory temp store prevents temporary spill files.',
    boilerplate: 'Sidebar Navigation Edit This Page Sponsor Us Terms Privacy Footer Links Menu Toggle'
  },
  {
    id: 'docs_2', type: 'content', url: 'https://docs.example/mv3-service-workers',
    title: 'Manifest V3 Service Worker Lifecycle',
    body: 'Extension service workers terminate after idle intervals to conserve memory across browser windows. Persistent state belongs inside storage local rather than module globals. Declarative net request rules run inside the browser network stack efficiently.',
    boilerplate: 'Top Menu Table Of Contents Sign In Register Footer Credits Related Articles Sidebar Ads'
  },
  {
    id: 'blog_1', type: 'content', url: 'https://blog.example/arm64-neon-simd',
    title: 'Vectorized Dot Products on ARM64 NEON',
    body: 'Contiguous single precision arrays eliminate per vector float16 conversion stalls during similarity scans. Hardware NEON instructions process four floating point lanes per cycle with predictable cache prefetch behavior. Idle eviction frees hot slabs cleanly.',
    boilerplate: 'Share Tweet Like Comment Form Submit Email Subscribe Banner Promo Navigation Drawer'
  },
  {
    id: 'forum_1', type: 'content', url: 'https://forum.example/thread-442',
    title: 'Comparing Tab Eviction Heuristics',
    body: 'Weighted hit density accounts for both memory footprint and predicted reactivation probability. Simple least recently used rules frequently discard tiny active documentation tabs while keeping heavy idle feeds resident. Censoring adjustment avoids selection bias.',
    boilerplate: 'Forum Rules Login To Reply Advertisement Sponsored Links Sidebar Categories Footer Sitemap'
  },
  {
    id: 'research_1', type: 'content', url: 'https://arxiv.example/abs/2601.001',
    title: 'Episode Segmentation Under Micro Interruptions',
    body: 'Bayesian online changepoint detection identifies task boundaries from temporal switch features. Folding transient interruptions shorter than ninety seconds reduces spurious episode fragmentation. Pause actions seal active episodes immediately without buffering.',
    boilerplate: 'Navigation Header Download Banner Donate Link Social Buttons Cookie Notice Legal Footer'
  },
  {
    id: 'spa_1', type: 'content', url: 'https://app.example/dashboard',
    title: 'Cluster Telemetry Summary',
    body: 'Primary compute nodes averaged eighteen percent utilization across morning workloads. Memory pressure remained well below alert thresholds after deploying incremental compaction. Latency percentiles stabilized below twelve milliseconds throughout testing.',
    boilerplate: 'Dashboard Sidebar Settings Menu Logout Button Notification Bell Footer Version Info'
  },
  {
    id: 'wiki_1', type: 'content', url: 'https://wiki.example/cholesky',
    title: 'Cholesky Decomposition Overview',
    body: 'Symmetric positive definite matrices factor uniquely into lower triangular products for stable linear solves. Updating discounted ridge regression via triangular solves avoids explicit matrix inversion drift. Numerical regularization guarantees invertibility.',
    boilerplate: 'Navigation Sidebar Languages Toolbox Donation Banner Privacy Policy Disclaimers Mobile View'
  },
  {
    id: 'guide_1', type: 'content', url: 'https://guides.example/named-pipe-security',
    title: 'Hardening Windows Named Pipes',
    body: 'Restricting pipe creation with first instance flags prevents local squatting attacks at startup. Mandatory integrity control labels with no read up and no write up block low integrity sandbox processes. Remote client rejection closes network exposure.',
    boilerplate: 'Header Navigation Breadcrumbs Related Posts Newsletter Signup Form Copyright Footer'
  },
  {
    id: 'release_1', type: 'content', url: 'https://releases.example/deskspace-v3',
    title: 'DeskSpace Release Notes',
    body: 'Dedicated native messaging relay processes launch faster and consume less resident memory than full desktop hosts. Optional encrypted storage uses per user protection keys with incremental page reclamation. Every policy remains inspectable locally.',
    boilerplate: 'Navigation Bar Star On GitHub Feedback Form Cookie Banner Footer Links Social Icons'
  },
  {
    id: 'login_guard', type: 'skip', url: 'https://secure.example/login',
    title: 'Sign In',
    body: 'Enter your account credentials to continue.',
    boilerplate: 'Password Reset Terms'
  },
  {
    id: 'challenge_guard', type: 'challenge', url: 'https://protected.example/cdn-cgi/challenge-platform/h/b',
    title: 'Just a moment...',
    body: 'Checking your browser before accessing the website.',
    boilerplate: ''
  }
];

function buildAebHtml(page) {
  return `<!doctype html><html><head><title>${page.title}</title></head><body>
    <header><nav><a href="/">${page.boilerplate}</a></nav></header>
    <aside><div>${page.boilerplate}</div></aside>
    <main><article><h1>${page.title}</h1><p>${page.body}</p></article></main>
    <form><label><span>${page.boilerplate}</span><input type="text" /></label></form>
    <footer><div>${page.boilerplate}</div></footer>
  </body></html>`;
}

function tokenize(text) {
  const stop = new Set(['the', 'and', 'for', 'that', 'with', 'this', 'from', 'are', 'was', 'have', 'not', 'you', 'your', 'will', 'can', 'into']);
  return new Set((text.toLowerCase().match(/[a-z0-9]{3,}/g) || []).filter((w) => !stop.has(w)));
}

const mime = { '.html': 'text/html; charset=utf-8', '.js': 'application/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json' };
const server = http.createServer((req, res) => {
  const reqPath = (req.url || '/').split('?')[0];
  if (reqPath === '/fixture-blank.html') {
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    res.end('<!doctype html><html><head><title>Fixture</title></head><body></body></html>');
    return;
  }
  const filePath = path.join(dir, reqPath === '/' ? 'newtab.html' : reqPath);
  if (!filePath.startsWith(dir) || !fs.existsSync(filePath)) {
    res.writeHead(404); res.end('not found'); return;
  }
  res.writeHead(200, { 'Content-Type': mime[path.extname(filePath)] || 'application/octet-stream' });
  fs.createReadStream(filePath).pipe(res);
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const port = server.address().port;

const userDataDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ds-chains-'));
const dbgPort = 19722 + Math.floor(Math.random() * 400);
const proc = spawn(browserExe, [
  '--headless=new',
  '--disable-gpu',
  '--no-first-run',
  '--no-default-browser-check',
  `--user-data-dir=${userDataDir}`,
  `--remote-debugging-port=${dbgPort}`,
  'about:blank'
], { stdio: 'ignore' });

async function waitForJson(url, retries = 50) {
  for (let i = 0; i < retries; i++) {
    try {
      const r = await fetch(url);
      if (r.ok) return await r.json();
    } catch {}
    await new Promise((r) => setTimeout(r, 150));
  }
  throw new Error('CDP endpoint did not start: ' + url);
}

// Inject lightweight chrome.* extension mock before page scripts execute.
const chromeMockScript = `
(() => {
  const store = window.__dsStore || (window.__dsStore = {
    ds_theme_v1: null,
    ds_layout_v1: {
      pageCount: 2,
      tiles: [
        { id: 't1', page: 0, title: 'GitHub', url: 'https://github.com' },
        { id: 't2', page: 0, title: 'Docs', url: 'https://developer.mozilla.org' },
        { id: 't3', page: 1, title: 'Mail', url: 'https://mail.google.com' }
      ]
    },
    ds_recent_proposals_v1: [
      { label: 'Pin Safe Doc', url: 'https://docs.example/safe' },
      { label: 'Bad JS Prop', url: 'javascript:window.__xss=1' }
    ]
  });
  const listeners = [];
  window.chrome = {
    storage: {
      local: {
        get: async (keys) => {
          const out = {};
          for (const k of keys) if (k in store && store[k] != null) out[k] = structuredClone(store[k]);
          return out;
        },
        set: async (obj) => {
          const changes = {};
          for (const [k, v] of Object.entries(obj)) {
            changes[k] = { oldValue: store[k], newValue: v };
            store[k] = structuredClone(v);
          }
          listeners.forEach((fn) => fn(changes, 'local'));
        }
      },
      onChanged: { addListener: (fn) => listeners.push(fn) }
    },
    runtime: {
      getURL: (p) => location.origin + '/' + p,
      sendMessage: (msg, cb) => {
        if (msg?.type === 'DS_BRIDGE_SYNC') {
          setTimeout(() => cb?.({ ok: false, error: 'deskspace_offline' }), 5);
        } else if (msg?.type === 'DS_FOCUS_PAUSE') {
          setTimeout(() => cb?.({ ok: true, rebound_at: Date.now() + (msg.minutes || 2) * 60000 }), 5);
        } else {
          setTimeout(() => cb?.({ ok: true }), 5);
        }
      }
    }
  };
})();
`;

try {
  const targets = await waitForJson(`http://127.0.0.1:${dbgPort}/json/list`);
  const pageTarget = targets.find((t) => t.type === 'page') || targets[0];
  const ws = new WebSocket(pageTarget.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });

  let msgId = 0;
  const pending = new Map();
  let consoleErrors = [];
  let exceptions = [];

  ws.onmessage = (evt) => {
    const data = JSON.parse(String(evt.data));
    if (data.id && pending.has(data.id)) {
      const { resolve, reject } = pending.get(data.id);
      pending.delete(data.id);
      if (data.error) reject(new Error(data.error.message || JSON.stringify(data.error)));
      else resolve(data.result);
    } else if (data.method === 'Runtime.exceptionThrown') {
      exceptions.push(data.params.exceptionDetails?.text || 'exception');
    } else if (data.method === 'Console.messageAdded' && data.params.message?.level === 'error') {
      consoleErrors.push(data.params.message.text);
    }
  };

  const cdp = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++msgId;
    pending.set(id, { resolve, reject });
    ws.send(JSON.stringify({ id, method, params }));
  });

  const evalJs = async (expression) => {
    const res = await cdp('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
    if (res.exceptionDetails) {
      throw new Error('Page eval threw: ' + (res.exceptionDetails.text || JSON.stringify(res.exceptionDetails)));
    }
    return res.result?.value;
  };

  const waitLoad = async (url) => {
    await cdp('Page.navigate', { url });
    await new Promise((r) => setTimeout(r, 260));
  };

  const clickCenter = async (selector) => {
    const box = await evalJs(`(() => {
      const el = document.querySelector(${JSON.stringify(selector)});
      if (!el) return null;
      const r = el.getBoundingClientRect();
      return { x: r.left + r.width / 2, y: r.top + r.height / 2, w: r.width, h: r.height };
    })()`);
    assert.ok(box && box.w > 0 && box.h > 0, 'Clickable element missing/hidden: ' + selector);
    await cdp('Input.dispatchMouseEvent', { type: 'mousePressed', x: box.x, y: box.y, button: 'left', clickCount: 1 });
    await cdp('Input.dispatchMouseEvent', { type: 'mouseReleased', x: box.x, y: box.y, button: 'left', clickCount: 1 });
    await new Promise((r) => setTimeout(r, 80));
  };

  await cdp('Page.enable');
  await cdp('Runtime.enable');
  await cdp('Console.enable');
  await cdp('Emulation.setDeviceMetricsOverride', { width: 1280, height: 720, deviceScaleFactor: 1, mobile: false });
  await cdp('Page.addScriptToEvaluateOnNewDocument', { source: chromeMockScript });

  // ============================================================
  // Chain 1: New Tab Interactive Wheel / Dots / Sync / Proposal / Undo / Hostile Theme
  // ============================================================
  consoleErrors = []; exceptions = [];
  await waitLoad(`http://127.0.0.1:${port}/newtab.html`);
  assert.equal(await evalJs(`document.querySelectorAll('#pages .page').length`), 2);

  // Real wheel horizontal swipe right -> page 1
  await cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', x: 640, y: 360, deltaX: 80, deltaY: 0 });
  await new Promise((r) => setTimeout(r, 80));
  assert.equal(await evalJs(`document.querySelector('#dots .dot.active')?.getAttribute('aria-label')`), 'Page 2', 'Wheel swipe did not advance to page 2');

  // Immediate reverse swipe during 280 ms cooldown MUST be ignored
  await cdp('Input.dispatchMouseEvent', { type: 'mouseWheel', x: 640, y: 360, deltaX: -80, deltaY: 0 });
  await new Promise((r) => setTimeout(r, 60));
  assert.equal(await evalJs(`document.querySelector('#dots .dot.active')?.getAttribute('aria-label')`), 'Page 2', 'Cooldown failed to ignore jitter swipe');

  // Dot click returns to page 1 (index 0)
  await clickCenter('#dots .dot:first-child');
  assert.equal(await evalJs(`document.querySelector('#dots .dot.active')?.getAttribute('aria-label')`), 'Page 1');

  // Click Sync while offline -> graceful status text
  await clickCenter('#btn-sync');
  await new Promise((r) => setTimeout(r, 80));
  const syncStatus = await evalJs(`document.getElementById('status').textContent`);
  assert.match(syncStatus, /offline/i);

  // Verify javascript: proposal was filtered out (only 1 safe proposal chip rendered, with Accept + Dismiss buttons)
  const propCount = await evalJs(`document.querySelectorAll('#proposal-strip .proposal-chip').length`);
  assert.equal(propCount, 1, 'Hostile javascript: proposal was not filtered out!');

  // Accept safe proposal -> tile count increments & Undo appears -> click Undo restores byte-identical layout
  const beforeLayout = await evalJs(`JSON.stringify(window.__dsStore.ds_layout_v1)`);
  await clickCenter('#proposal-strip .proposal-chip button');
  assert.equal(await evalJs(`document.querySelectorAll('#pages .tile').length`), 4);
  assert.equal(await evalJs(`document.getElementById('btn-undo').hidden`), false);
  await clickCenter('#btn-undo');
  assert.equal(await evalJs(`document.querySelectorAll('#pages .tile').length`), 3);
  const afterUndo = await evalJs(`JSON.stringify(window.__dsStore.ds_layout_v1)`);
  assert.equal(afterUndo, beforeLayout, 'Undo did not restore byte-identical layout');

  // Hostile theme update via storage MUST NOT throw or mutate layout
  await evalJs(`chrome.storage.local.set({ ds_theme_v1: '{"schema_version":1,"accent":"url(evil)","pattern":"../../x","glass_clearness":99}' })`);
  await new Promise((r) => setTimeout(r, 60));
  assert.equal(await evalJs(`JSON.stringify(window.__dsStore.ds_layout_v1)`), beforeLayout);
  assert.equal(consoleErrors.length, 0, 'Chain 1 console errors: ' + consoleErrors.join('; '));
  assert.equal(exceptions.length, 0, 'Chain 1 exceptions: ' + exceptions.join('; '));
  console.log('CHAIN_1_OK: New Tab wheel/cooldown/dots/offline-sync/proposal/undo/hostile-theme passed');

  // ============================================================
  // Chain 2: Focus Shield XSS + javascript: target guard + 2m Peek / Pause 25m
  // ============================================================
  consoleErrors = []; exceptions = [];
  const xssDomain = encodeURIComponent('<img src=x onerror=window.__xss=1>');
  const badTarget = encodeURIComponent('javascript:window.__xss=2');
  await waitLoad(`http://127.0.0.1:${port}/focus.html?domain=${xssDomain}#target=${badTarget}`);
  assert.equal(await evalJs(`window.__xss`), undefined, 'Focus Shield XSS executed!');
  const rationale = await evalJs(`document.getElementById('rationale').textContent`);
  assert.ok(!rationale.includes('<img'), 'Untrusted domain must not be echoed in rationale!');
  assert.match(rationale, /Focus Shield is active/i, 'Expected neutral rationale for non-blocklisted domain');

  await clickCenter('#btn-peek');
  await new Promise((r) => setTimeout(r, 80));
  const reboundPeek = await evalJs(`document.getElementById('rebound-note').textContent`);
  assert.match(reboundPeek, /auto-rebounds/i);
  assert.ok((await evalJs(`location.pathname`)).endsWith('/focus.html'), 'javascript: target navigated!');

  await clickCenter('#btn-pause');
  await new Promise((r) => setTimeout(r, 80));
  assert.match(await evalJs(`document.getElementById('rebound-note').textContent`), /auto-rebounds/i);
  assert.equal(await evalJs(`window.__xss`), undefined);
  assert.equal(consoleErrors.length, 0, 'Chain 2 console errors: ' + consoleErrors.join('; '));
  assert.equal(exceptions.length, 0, 'Chain 2 exceptions: ' + exceptions.join('; '));
  console.log('CHAIN_2_OK: Focus Shield XSS immunity, javascript: block, 2m Peek & Pause 25m passed');

  // ============================================================
  // Chain 3: Real Chromium extractor.js Purity (0 Mutations, 0 Reflows) & Anti-Bot Traps
  // ============================================================
  consoleErrors = []; exceptions = [];
  await waitLoad(`http://127.0.0.1:${port}/fixture-blank.html`);

  const trapResults = await evalJs(`(() => {
    const runExtractorWithSpy = (setupFn, opts = {}) => {
      document.title = opts.title || 'Test Article';
      document.body.innerHTML = '';
      setupFn(document.body);
      let mutations = 0;
      const obs = new MutationObserver((recs) => { mutations += recs.length; });
      obs.observe(document.documentElement, { subtree: true, childList: true, attributes: true, characterData: true });

      const reflowHits = [];
      const origInnerText = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'innerText');
      const origOffsetH = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'offsetHeight');
      const origBcr = Element.prototype.getBoundingClientRect;
      const origGcs = window.getComputedStyle;
      if (origInnerText) Object.defineProperty(HTMLElement.prototype, 'innerText', { configurable: true, get() { reflowHits.push('innerText'); return origInnerText.get.call(this); } });
      if (origOffsetH) Object.defineProperty(HTMLElement.prototype, 'offsetHeight', { configurable: true, get() { reflowHits.push('offsetHeight'); return origOffsetH.get.call(this); } });
      Element.prototype.getBoundingClientRect = function() { reflowHits.push('getBoundingClientRect'); return origBcr.apply(this, arguments); };
      window.getComputedStyle = function() { reflowHits.push('getComputedStyle'); return origGcs.apply(this, arguments); };

      let out;
      try {
        out = eval(${JSON.stringify(extractorSrc)});
      } finally {
        if (origInnerText) Object.defineProperty(HTMLElement.prototype, 'innerText', origInnerText);
        if (origOffsetH) Object.defineProperty(HTMLElement.prototype, 'offsetHeight', origOffsetH);
        Element.prototype.getBoundingClientRect = origBcr;
        window.getComputedStyle = origGcs;
        mutations += obs.takeRecords().length;
        obs.disconnect();
      }
      return { out, mutations, reflowHits };
    };

    const clean = runExtractorWithSpy((b) => {
      b.innerHTML = '<nav>SkipNav</nav><article><h1>Clean Heading</h1><p>Useful technical paragraph about local memory safety.</p></article><footer>SkipFooter</footer>';
    });
    const spa = runExtractorWithSpy((b) => {
      const m = document.createElement('main');
      let html = '';
      for (let i = 0; i < 15000; i++) html += '<span>w' + i + ' </span>';
      m.innerHTML = html;
      b.appendChild(m);
    });
    const cf = runExtractorWithSpy((b) => { b.innerHTML = '<div class="cf-turnstile"></div>'; }, { title: 'Just a moment...' });
    const dd = runExtractorWithSpy((b) => { b.innerHTML = '<iframe src="https://geo.captcha-delivery.com/captcha/"></iframe>'; });
    const ak = runExtractorWithSpy((b) => { b.innerHTML = '<script src="https://site.example/bm-verify.js"></script>'; });
    const formSkip = runExtractorWithSpy((b) => {
      b.innerHTML = '<main><form><label><span>NEVER_EXTRACT_FORM_SECRET</span></label></form><p>Real body content stays visible.</p></main>';
    });
    const pw = runExtractorWithSpy((b) => {
      b.innerHTML = '<input id="pw" type="password"><p>Private content</p>';
      document.getElementById('pw').focus();
    });
    return { clean, spa, cf, dd, ak, formSkip, pw };
  })()`);

  for (const [name, r] of Object.entries(trapResults)) {
    assert.equal(r.mutations, 0, `extractor.js mutated DOM in ${name}: ${r.mutations}`);
    assert.equal(r.reflowHits.length, 0, `extractor.js triggered reflow in ${name}: ${r.reflowHits.join(',')}`);
  }
  assert.equal(trapResults.clean.out.bailout, false);
  assert.ok(!trapResults.clean.out.excerpt.includes('SkipNav'));
  assert.ok(!trapResults.clean.out.excerpt.includes('SkipFooter'));
  assert.ok(trapResults.spa.out.nodes_visited <= 2001, `SPA exceeded node budget: ${trapResults.spa.out.nodes_visited}`);
  assert.ok(trapResults.spa.out.elapsed_ms <= 20.0, `SPA exceeded wall budget: ${trapResults.spa.out.elapsed_ms} ms`);
  assert.equal(trapResults.cf.out.bailout, true);
  assert.equal(trapResults.dd.out.bailout, true);
  assert.equal(trapResults.ak.out.bailout, true);
  assert.ok(!trapResults.formSkip.out.excerpt.includes('NEVER_EXTRACT_FORM_SECRET'), 'Nested form subtree leaked!');
  assert.equal(trapResults.pw.out, null, 'Focused password input did not bail out!');
  console.log(`CHAIN_3_OK: extractor.js 0 mutations, 0 reflows across all 7 traps (15k-node SPA visited=${trapResults.spa.out.nodes_visited} in ${trapResults.spa.out.elapsed_ms} ms)`);

  // ============================================================
  // C3: ScrapingHub-AEB-style 12-Page Extraction Precision / Recall / F1
  // ============================================================
  let tp = 0, fp = 0, fn = 0;
  let guardOk = 0, guardTotal = 0;
  const latMs = [];

  for (const page of AEB_CORPUS) {
    const html = buildAebHtml(page);
    const res = await evalJs(`(() => {
      document.title = ${JSON.stringify(page.title)};
      document.body.innerHTML = ${JSON.stringify(html)}.match(/<body>([\\s\\S]*)<\\/body>/i)[1];
      const fakeWin = { location: { href: ${JSON.stringify(page.url)} } };
      const origWin = globalThis.window;
      // Evaluate extractor directly against page url via small wrapper
      const src = ${JSON.stringify(extractorSrc.replace('return extractBoundedSnapshot(globalThis.document, globalThis.window);', 'return extractBoundedSnapshot(globalThis.document, __dsFakeWin);'))};
      const __dsFakeWin = fakeWin;
      return eval(src);
    })()`);

    if (page.type === 'skip') {
      guardTotal++;
      if (res === null) guardOk++;
      continue;
    }
    if (page.type === 'challenge') {
      guardTotal++;
      if (res && res.bailout === true && res.non_discardable === true) guardOk++;
      continue;
    }

    assert.ok(res && !res.bailout, `Unexpected bailout on content page ${page.id}`);
    latMs.push(res.elapsed_ms);
    const expected = tokenize(page.title + ' ' + page.body);
    const boiler = tokenize(page.boilerplate);
    const extracted = tokenize(res.excerpt);
    for (const tok of extracted) {
      if (expected.has(tok)) tp++;
      else fp++;
    }
    for (const tok of expected) {
      if (!extracted.has(tok)) fn++;
    }
  }
  latMs.sort((a, b) => a - b);
  const precision = tp / Math.max(1, tp + fp);
  const recall = tp / Math.max(1, tp + fn);
  const f1 = (2 * precision * recall) / Math.max(1e-9, precision + recall);
  const p95Lat = latMs[Math.ceil(latMs.length * 0.95) - 1] || 0;
  assert.equal(guardOk, guardTotal, `Guard bailouts failed: ${guardOk}/${guardTotal}`);
  assert.ok(f1 >= 0.95, `AEB F1 below 0.95: ${f1.toFixed(3)}`);
  assert.ok(p95Lat < 5.0, `AEB extraction p95 >= 5 ms: ${p95Lat.toFixed(3)} ms`);
  console.log(`AEB_BENCH_OK: 12-page corpus | P=${precision.toFixed(3)} R=${recall.toFixed(3)} F1=${f1.toFixed(3)} | guards=${guardOk}/${guardTotal} | p95=${p95Lat.toFixed(3)} ms`);

  // ============================================================
  // Chain 4: All 6 DeskShelf Presets x 6 Viewports/DPI + Keyboard Tab A11y
  // ============================================================
  consoleErrors = []; exceptions = [];
  await waitLoad(`http://127.0.0.1:${port}/newtab.html`);
  let cells = 0;
  let maxRafP95 = 0;

  for (const preset of DESKSHELF_PRESETS) {
    await evalJs(`chrome.storage.local.set({ ds_theme_v1: ${JSON.stringify(preset)} })`);
    for (const vp of VIEWPORTS) {
      await cdp('Emulation.setDeviceMetricsOverride', {
        width: vp.width, height: vp.height, deviceScaleFactor: vp.dpr, mobile: vp.width < 500
      });
      await new Promise((r) => setTimeout(r, 35));

      const metrics = await evalJs(`(async () => {
        const overflowX = document.documentElement.scrollWidth > window.innerWidth + 1;
        const clipped = [];
        const activePage = document.querySelectorAll('#pages .page')[0];
        const controls = [...document.querySelectorAll('button'), ...(activePage ? activePage.querySelectorAll('a.tile') : [])];
        for (const btn of controls) {
          const r = btn.getBoundingClientRect();
          if (r.width === 0 || r.height === 0) continue;
          if (r.right > window.innerWidth + 2 || r.left < -2) clipped.push(btn.textContent?.trim() || btn.id);
        }
        const stamps = [];
        await new Promise((resolve) => {
          let n = 0;
          const step = (t) => { stamps.push(t); if (++n < 8) requestAnimationFrame(step); else resolve(); };
          requestAnimationFrame(step);
        });
        const deltas = [];
        for (let i = 1; i < stamps.length; i++) deltas.push(stamps[i] - stamps[i - 1]);
        deltas.sort((a, b) => a - b);
        const p95Idx = Math.max(0, Math.ceil(deltas.length * 0.95) - 1);
        return { overflowX, clipped, rafP95: deltas[p95Idx] || 0 };
      })()`);

      assert.equal(metrics.overflowX, false, `Overflow in ${preset.name} @ ${vp.width}x${vp.height}@${vp.dpr}`);
      assert.equal(metrics.clipped.length, 0, `Clipped controls in ${preset.name} @ ${vp.width}x${vp.height}: ${metrics.clipped.join(',')}`);
      maxRafP95 = Math.max(maxRafP95, metrics.rafP95);
      cells++;
    }
  }

  // Keyboard Tab traversal check across interactive controls
  await cdp('Emulation.setDeviceMetricsOverride', { width: 1280, height: 720, deviceScaleFactor: 1, mobile: false });
  const focusTags = new Set();
  for (let i = 0; i < 6; i++) {
    await cdp('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Tab', code: 'Tab', windowsVirtualKeyCode: 9 });
    await cdp('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Tab', code: 'Tab', windowsVirtualKeyCode: 9 });
    await new Promise((r) => setTimeout(r, 20));
    const tag = await evalJs(`document.activeElement?.tagName + ':' + (document.activeElement?.id || document.activeElement?.className || '')`);
    if (tag) focusTags.add(tag);
  }
  assert.ok(focusTags.size >= 3, 'Keyboard Tab traversal reached too few elements: ' + [...focusTags].join(','));
  assert.equal(consoleErrors.length, 0, 'Chain 4 console errors: ' + consoleErrors.join('; '));
  assert.equal(exceptions.length, 0, 'Chain 4 exceptions: ' + exceptions.join('; '));
  console.log(`CHAIN_4_OK: ${cells} cells (6 presets x 6 viewports/DPI) | 0 errors | 0 overflow | 0 clipped | max rAF p95=${maxRafP95.toFixed(1)} ms | tab stops=${focusTags.size}`);

  ws.close();
} finally {
  try { proc.kill('SIGKILL'); } catch {}
  server.close();
  setTimeout(() => { try { fs.rmSync(userDataDir, { recursive: true, force: true }); } catch {} }, 400);
}
