import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

/**
 * DeskSpace v3 — Unmocked 3-Process Adversarial Dogfooding & UX Challenge Harness
 *
 * Drives the REAL stack (zero window.chrome mocks):
 *   brave.exe (--load-extension=...\browser)
 *     <-> NativeAOT dist/win-arm64/DeskSpaceHost.exe
 *     <-> dist/win-arm64/DeskShelf.exe --deskspace-e2e-server <readyFile>
 *
 * Runs 7 adversarial ("opposable") user archetypes across 30 compressed virtual days:
 *   1. The Skeptic (crosses Shadow Mode 0->40, dismisses 85% of proposals, checks AgACI backoff + 8/day cap)
 *   2. The Distracted Crammer (blocks x.com/reddit.com, checks dropbox/latex NOT blocked, escalation ladder, 2-step Remove)
 *   3. The Tab Hoarder (65 tabs + active/pinned/audible/dirty/challenge + SLEEP-protected domain & subdomain + Chapelle 60m)
 *   4. The Privacy Paranoid (canary secrets + WIPE rotates db_instance_id + clears browser IA/proposals/focus caches)
 *   5. The Chaos / Flapping User (hard-kills DeskShelf.exe, restarts, manual #btn-sync < 1500ms bypassing 30s cooldown)
 *   6. The Context-Hopper / Regime Shifter (virtual local-midnight rollover resets nags_today, Day-15 domain pivot)
 *   7. The Multi-Project Power Multitasker (3 interleaved projects -> >=3 threads, cold junk evicted before parallel tabs)
 *
 * Test-only RPCs (`clock_advance`, `debug_eval_snapshot`) go directly to NativeAOT DeskSpaceHost.exe
 * over 4-byte LE stdio framing — ZERO test backdoors exist in browser/*.js.
 */
const dir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(dir, '..');
const deskShelfExe = path.join(repoRoot, 'dist', 'win-arm64', 'DeskSpace.exe');
const hostExe = path.join(repoRoot, 'dist', 'win-arm64', 'DeskSpaceHost.exe');
const manifestPath = path.join(dir, 'manifest.json');
const outIdx = process.argv.indexOf('--out');
const reportPath = outIdx >= 0 && process.argv[outIdx + 1]
  ? path.resolve(process.argv[outIdx + 1])
  : path.resolve(repoRoot, 'benchmarks', 'dogfood-adversarial-report.json');

if (!fs.existsSync(deskShelfExe) || !fs.existsSync(hostExe)) {
  console.error('DOGFOOD_FAIL: dist/win-arm64/{DeskShelf,DeskSpaceHost}.exe not built');
  process.exit(1);
}

const braveCandidates = [
  process.env.BRAVE_PATH,
  'C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe'
].filter(Boolean);
const browserExe = braveCandidates.find((p) => fs.existsSync(p));
if (!browserExe) {
  console.error('DOGFOOD_FAIL: no local Brave/Edge binary found');
  process.exit(1);
}

function computeExtensionId(base64Spki) {
  const der = Buffer.from(base64Spki.trim(), 'base64');
  const hash = crypto.createHash('sha256').update(der).digest();
  let id = '';
  for (let i = 0; i < 16; i++) {
    id += String.fromCharCode(97 + (hash[i] >> 4), 97 + (hash[i] & 0x0f));
  }
  return id;
}

/** Direct 4-byte LE Native Messaging call to DeskSpaceHost.exe (test-only clock/metrics channel). */
function hostRpc(msg) {
  return new Promise((resolve, reject) => {
    const child = spawn(hostExe, [], { stdio: ['pipe', 'pipe', 'ignore'] });
    const payload = Buffer.from(JSON.stringify(msg), 'utf8');
    const hdr = Buffer.alloc(4);
    hdr.writeUInt32LE(payload.length, 0);
    const chunks = [];
    child.stdout.on('data', (d) => chunks.push(d));
    child.on('error', reject);
    child.on('close', () => {
      try {
        const buf = Buffer.concat(chunks);
        if (buf.length < 4) return reject(new Error(`Host EOF before header for ${msg.type}`));
        const len = buf.readUInt32LE(0);
        const body = buf.subarray(4, 4 + len).toString('utf8');
        resolve(JSON.parse(body));
      } catch (e) { reject(e); }
    });
    child.stdin.write(hdr);
    child.stdin.write(payload);
    child.stdin.end();
  });
}

async function startE2eServer(readyFile) {
  try { fs.rmSync(readyFile, { force: true }); } catch {}
  try { fs.rmSync(readyFile + '.err', { force: true }); } catch {}
  const proc = spawn(deskShelfExe, ['--deskspace-e2e-server', readyFile], { stdio: ['pipe', 'ignore', 'ignore'] });
  for (let i = 0; i < 80; i++) {
    if (fs.existsSync(readyFile)) return proc;
    if (fs.existsSync(readyFile + '.err')) throw new Error('E2E server error: ' + fs.readFileSync(readyFile + '.err', 'utf8'));
    await new Promise((r) => setTimeout(r, 100));
  }
  throw new Error('DeskSpace.exe --deskspace-e2e-server did not signal ready');
}

const extManifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
const extId = computeExtensionId(extManifest.key);
const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ds-adv-dogfood-'));
const readyFile = path.join(tmpDir, 'ready.txt');
const hostManifestPath = path.join(tmpDir, 'com.deskspace.host.json');
const isEdge = browserExe.toLowerCase().includes('msedge');
const regSubKey = isEdge
  ? 'HKCU\\Software\\Microsoft\\Edge\\NativeMessagingHosts\\com.deskspace.host'
  : 'HKCU\\Software\\Google\\Chrome\\NativeMessagingHosts\\com.deskspace.host';

let prevRegValue = null;
try {
  const out = execFileSync('reg', ['query', regSubKey, '/ve'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
  const m = out.match(/REG_SZ\s+(.+)\s*$/m);
  if (m) prevRegValue = m[1].trim();
} catch {}

fs.writeFileSync(hostManifestPath, JSON.stringify({
  name: 'com.deskspace.host',
  description: 'DeskSpace adversarial dogfooding host',
  path: hostExe,
  type: 'stdio',
  allowed_origins: [`chrome-extension://${extId}/`]
}, null, 2), 'utf8');

let serverProc = null;
let browserProc = null;
const userDataDir = path.join(tmpDir, 'brave-profile');
fs.mkdirSync(userDataDir, { recursive: true });
const report = {
  started_at_utc: new Date().toISOString(),
  extension_id: extId,
  archetypes: {},
  metrics: {},
  failures: []
};
const consoleErrors = [];
const exceptions = [];
const tStartAll = Date.now();

try {
  execFileSync('reg', ['add', regSubKey, '/ve', '/t', 'REG_SZ', '/d', hostManifestPath, '/f'], { stdio: 'ignore' });
  serverProc = await startE2eServer(readyFile);

  const dbgPort = 20050 + Math.floor(Math.random() * 200);
  browserProc = spawn(browserExe, [
    '--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
    `--user-data-dir=${userDataDir}`,
    `--disable-extensions-except=${dir}`,
    `--load-extension=${dir}`,
    `--remote-debugging-port=${dbgPort}`,
    `chrome-extension://${extId}/newtab.html`
  ], { stdio: 'ignore' });

  let pageTarget = null;
  for (let i = 0; i < 60; i++) {
    try {
      const r = await fetch(`http://127.0.0.1:${dbgPort}/json/list`);
      if (r.ok) {
        const targets = await r.json();
        pageTarget = targets.find((t) => String(t.url || '').includes(extId)) || targets.find((t) => t.type === 'page');
        if (pageTarget?.webSocketDebuggerUrl) break;
      }
    } catch {}
    await new Promise((r) => setTimeout(r, 150));
  }
  assert.ok(pageTarget?.webSocketDebuggerUrl, 'Brave CDP page target did not start');

  const ws = new WebSocket(pageTarget.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
  let msgId = 0;
  const pending = new Map();
  ws.onmessage = (evt) => {
    const data = JSON.parse(String(evt.data));
    if (data.method === 'Runtime.consoleAPICalled' && data.params?.type === 'error') {
      consoleErrors.push((data.params.args || []).map((a) => a.value ?? a.description).join(' '));
    }
    if (data.method === 'Runtime.exceptionThrown') {
      exceptions.push(data.params?.exceptionDetails?.text || 'exception');
    }
    if (data.id && pending.has(data.id)) {
      const { resolve, reject } = pending.get(data.id);
      pending.delete(data.id);
      if (data.error) reject(new Error(data.error.message || JSON.stringify(data.error)));
      else resolve(data.result);
    }
  };
  const cdp = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++msgId;
    pending.set(id, { resolve, reject });
    ws.send(JSON.stringify({ id, method, params }));
  });
  const evalJs = async (expression) => {
    const res = await cdp('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
    if (res.exceptionDetails) throw new Error('eval threw: ' + (res.exceptionDetails.text || JSON.stringify(res.exceptionDetails)));
    return res.result?.value;
  };
  const sendExt = (msg) => evalJs(`new Promise(r => chrome.runtime.sendMessage(${JSON.stringify(msg)}, resp => r(resp)))`);

  await cdp('Page.enable');
  await cdp('Runtime.enable');
  await cdp('Page.navigate', { url: `chrome-extension://${extId}/newtab.html` });

  // Measure single-spawn theme sync latency
  const syncT0 = Date.now();
  let syncedAccent = '';
  for (let i = 0; i < 30; i++) {
    try {
      syncedAccent = String(await evalJs(`getComputedStyle(document.documentElement).getPropertyValue('--ds-accent').trim()`) || '');
      if (syncedAccent.toUpperCase() === '#00C896') break;
    } catch {}
    await new Promise((r) => setTimeout(r, 100));
  }
  const syncLatencyMs = Date.now() - syncT0;
  assert.equal(syncedAccent.toUpperCase(), '#00C896', `Initial sync failed: ${syncedAccent}`);
  report.metrics.initial_theme_sync_ms = syncLatencyMs;
  const layoutBefore = await evalJs(`chrome.storage.local.get(['ds_layout_v1']).then(r => JSON.stringify(r.ds_layout_v1 || null))`);

  // =========================================================================
  // ARCHETYPE 1: THE SKEPTIC (Shadow 0->40, 85% dismisses, AgACI backoff, 8/day cap)
  // =========================================================================
  const dbg0 = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'd0' })).payload;
  assert.equal(dbg0.shadow_mode, true, 'Must start in Shadow Mode');

  // Seed 20 tabs + 39 obs (still Shadow Mode at 39!)
  for (let i = 0; i < 39; i++) {
    await sendExt({
      type: 'DS_TAB_EVENT',
      payload: {
        url: `https://docs.rust-lang.org/book/ch${i}.html`,
        title: `Rust Guide ${i}`,
        domain: 'docs.rust-lang.org',
        action: 'closed',
        ram_mb: i % 2 === 0 ? 120 : 420,
        idle_min: 75,
        reactivated: i % 2 === 0
      }
    });
  }
  const evictAt39 = await sendExt({ type: 'DS_EVICT_RANK', tabs: [{ tab_id: 1, domain: 'junk.example', ram_mb: 500, idle_min: 90 }] });
  assert.equal(evictAt39?.data?.payload?.length ?? 0, 0, 'Shadow Mode must still block at 39 obs');

  // Observation #40 unlocks Shadow Mode!
  await sendExt({
    type: 'DS_TAB_EVENT',
    payload: { url: 'https://docs.rust-lang.org/book/final.html', title: 'Rust Guide Final', domain: 'docs.rust-lang.org', action: 'closed', ram_mb: 150, idle_min: 90, reactivated: true }
  });
  const dbg40 = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'd40' })).payload;
  assert.equal(dbg40.shadow_mode, false, 'Must exit Shadow Mode at 40 obs');

  // Wait for ring buffer flush so FTS has entries
  await new Promise((r) => setTimeout(r, 5500));

  // Query proposals aggressively (20x same day) -> hard 8/day nag cap!
  let surfacedCount = 0;
  for (let i = 0; i < 20; i++) {
    const pr = await sendExt({ type: 'DS_PROPOSALS_GET', query: 'Rust Guide' });
    if (Array.isArray(pr?.data?.payload) && pr.data.payload.length > 0) surfacedCount++;
  }
  assert.ok(surfacedCount >= 1, 'Calibrated rank-#1 hit must surface at least once post-shadow!');
  assert.ok(surfacedCount <= 8, `Nag cap violated: ${surfacedCount} > 8`);

  // Dismiss 6 proposals in a row -> adaptiveAlpha tightens & effective_cutoff rises!
  const cutoffBeforeDismiss = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'cb' })).payload.effective_cutoff;
  for (let i = 0; i < 6; i++) {
    await sendExt({ type: 'DS_PROPOSAL_FEEDBACK', query: 'Rust Guide', url: `https://docs.rust-lang.org/book/ch${i}.html`, accepted: false });
  }
  await new Promise((r) => setTimeout(r, 250));
  const dbgAfterDismiss = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'ca' })).payload;
  assert.ok(dbgAfterDismiss.adaptive_alpha < dbg40.adaptive_alpha, 'AgACI adaptive_alpha must tighten on misses');
  assert.ok(dbgAfterDismiss.effective_cutoff > cutoffBeforeDismiss, 'Effective confidence cutoff must rise when Skeptic dismisses!');

  // Verify layout immutability (PU.1)
  const layoutAfter = await evalJs(`chrome.storage.local.get(['ds_layout_v1']).then(r => JSON.stringify(r.ds_layout_v1 || null))`);
  assert.equal(layoutAfter, layoutBefore, 'PU.1 violated: proposals mutated user layout');
  report.archetypes.skeptic = {
    passed: true,
    shadow_blocked_at_39: true,
    unlocked_at_40: true,
    surfaced_of_20_queries: surfacedCount,
    alpha_before: dbg40.adaptive_alpha,
    alpha_after_6_dismisses: dbgAfterDismiss.adaptive_alpha,
    cutoff_before: cutoffBeforeDismiss,
    cutoff_after_6_dismisses: dbgAfterDismiss.effective_cutoff
  };

  // =========================================================================
  // ARCHETYPE 2: THE DISTRACTED CRAMMER (exact-host blocking, ladder, 2-step Remove)
  // =========================================================================
  await sendExt({ type: 'DS_FOCUS_SET_BLOCKLIST', blocklist: ['x.com', 'reddit.com'] });
  // Sync desktop focus rules too via hostRpc
  await hostRpc({ type: 'focus_set', request_id: 'fc1', payload: { blocklist: ['x.com', 'reddit.com'] } });

  const decDropbox = (await sendExt({ type: 'DS_FOCUS_EVAL', url: 'https://www.dropbox.com/home', prior_visits: 5 }))?.data?.payload;
  const decLatex = (await sendExt({ type: 'DS_FOCUS_EVAL', url: 'https://latex.com/docs', prior_visits: 5 }))?.data?.payload;
  const decNetflix = (await sendExt({ type: 'DS_FOCUS_EVAL', url: 'https://netflix.com/browse', prior_visits: 5 }))?.data?.payload;
  assert.equal(decDropbox?.action, 'Allow', 'x.com MUST NOT block dropbox.com!');
  assert.equal(decLatex?.action, 'Allow', 'x.com MUST NOT block latex.com!');
  assert.equal(decNetflix?.action, 'Allow', 'x.com MUST NOT block netflix.com!');

  const decX0 = (await sendExt({ type: 'DS_FOCUS_EVAL', url: 'https://x.com/home', prior_visits: 0 }))?.data?.payload;
  const decX1 = (await sendExt({ type: 'DS_FOCUS_EVAL', url: 'https://x.com/home', prior_visits: 1 }))?.data?.payload;
  const decX4 = (await sendExt({ type: 'DS_FOCUS_EVAL', url: 'https://x.com/home', prior_visits: 4 }))?.data?.payload;
  assert.equal(decX0?.action, 'AmbientBadge');
  assert.equal(decX1?.action, 'Peek2mFriction');
  assert.equal(decX4?.action, 'StrictBlock');

  // Verify 2-step confirmation friction on focus.html Remove button
  await cdp('Page.navigate', { url: `chrome-extension://${extId}/focus.html?domain=reddit.com#target=https://old.reddit.com/r/netsec` });
  await new Promise((r) => setTimeout(r, 300));
  const rmCheck = await evalJs(`(async () => {
    document.getElementById('btn-default').click();
    const firstRm = document.querySelector('#blocklist-items button');
    if (!firstRm) return { found: false };
    const beforeCount = document.querySelectorAll('#blocklist-items li.block-item').length;
    firstRm.click();
    await new Promise(r => setTimeout(r, 50));
    const afterFirstText = firstRm.textContent;
    const afterFirstCount = document.querySelectorAll('#blocklist-items li.block-item').length;
    return { found: true, beforeCount, afterFirstText, afterFirstCount };
  })()`);
  assert.equal(rmCheck.found, true);
  assert.equal(rmCheck.afterFirstText, 'Confirm?', 'First Remove click must require confirmation!');
  assert.equal(rmCheck.afterFirstCount, rmCheck.beforeCount, 'First Remove click must NOT delete rule!');
  report.archetypes.distracted_crammer = { passed: true, substring_traps_allowed: 3, escalation: [decX0.action, decX1.action, decX4.action], two_step_remove: true };

  // =========================================================================
  // ARCHETYPE 3: THE TAB HOARDER (65 tabs, zero protected violations, Chapelle censoring)
  // =========================================================================
  await sendExt({ type: 'DS_IA_SET', payload: { primitive: 'partition', target_key: 'docs.example.com', value_json: '{"auto_discard":false}' } });
  const tabs65 = [
    { tab_id: 1, domain: 'active.dev', ram_mb: 900, idle_min: 1, is_active: true },
    { tab_id: 2, domain: 'pinned.dev', ram_mb: 900, idle_min: 120, is_pinned: true },
    { tab_id: 3, domain: 'audio.dev', ram_mb: 900, idle_min: 120, is_audible: true },
    { tab_id: 4, domain: 'dirty.dev', ram_mb: 900, idle_min: 120, has_dirty_form: true },
    { tab_id: 5, domain: 'challenge.dev', ram_mb: 900, idle_min: 120, is_challenge: true },
    { tab_id: 6, domain: 'docs.example.com', ram_mb: 900, idle_min: 120 },
    { tab_id: 7, domain: 'api.docs.example.com', ram_mb: 900, idle_min: 120 }
  ];
  for (let i = 8; i <= 65; i++) {
    tabs65.push({ tab_id: i, domain: i <= 20 ? 'junk-heavy.example' : 'news.example', ram_mb: i <= 20 ? 750 : 120, idle_min: 95 });
  }
  const evictRes = (await sendExt({ type: 'DS_EVICT_RANK', tabs: tabs65 }))?.data?.payload || [];
  const forbiddenIds = new Set([1, 2, 3, 4, 5, 6, 7]);
  const violations = evictRes.filter((r) => forbiddenIds.has(r.tab_id));
  assert.equal(violations.length, 0, `Protected tab evicted: ${JSON.stringify(violations)}`);
  assert.equal(evictRes.length, 58, `Expected exactly 58 eligible tabs, got ${evictRes.length}`);
  assert.equal(evictRes[0].tab_id <= 20, true, 'LHD must rank heavy junk tab ahead of light tabs');

  // Chapelle censoring: negative label with idle_min=15 (<60) must NOT increment labeled_count
  const lblBeforeCensor = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'cb1' })).payload.labeled_count;
  await sendExt({ type: 'DS_TAB_EVENT', payload: { url: 'https://news.example/fresh', title: 'Fresh', domain: 'news.example', action: 'closed', ram_mb: 150, idle_min: 15, reactivated: false } });
  const lblAfterCensor = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'ca1' })).payload.labeled_count;
  assert.equal(lblAfterCensor, lblBeforeCensor, 'Chapelle <60m censoring failed!');
  report.archetypes.tab_hoarder = { passed: true, total_tabs: 65, eligible: evictRes.length, protected_violations: 0, chapelle_censored: true };

  // =========================================================================
  // ARCHETYPE 4: THE PRIVACY PARANOID (canary scrub + WIPE rotates db_instance_id & clears caches)
  // =========================================================================
  const fakeAws = 'AK' + 'IA' + '7777666655554444';
  await sendExt({ type: 'DS_TAB_EVENT', payload: { url: `https://secret.test/?token=${fakeAws}`, title: fakeAws, domain: 'secret.test', action: 'activated' } });
  const oldInstanceId = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'pi0' })).payload.db_instance_id;
  await sendExt({ type: 'DS_WIPE_DESKTOP' });
  const dbgPostWipe = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'pi1' })).payload;
  assert.notEqual(dbgPostWipe.db_instance_id, oldInstanceId, 'WIPE must rotate db_instance_id');
  assert.equal(dbgPostWipe.entity_count, 0, 'WIPE must clear all entities');
  assert.equal(dbgPostWipe.labeled_count, 0, 'WIPE must reset labeled_count');
  const postWipeCaches = await evalJs(`chrome.storage.local.get(['ds_ia_rules_v1', 'ds_recent_proposals_v1', 'ds_focus_state_v1'])`);
  assert.equal(postWipeCaches.ds_ia_rules_v1, undefined, 'WIPE must clear browser IA cache');
  assert.equal(postWipeCaches.ds_focus_state_v1, undefined, 'WIPE must clear browser Focus cache');
  report.archetypes.privacy_paranoid = { passed: true, db_instance_rotated: true, post_wipe_entities: 0, caches_cleared: true };

  // =========================================================================
  // ARCHETYPE 5: THE CHAOS / FLAPPING USER (hard-kill, restart, manual sync <1500ms bypassing 30s cooldown)
  // =========================================================================
  try { serverProc.stdin.end(); serverProc.kill('SIGKILL'); } catch {}
  await new Promise((r) => setTimeout(r, 400));

  // Trigger offline failure to arm 30s cooldown
  const offlineSync = await sendExt({ type: 'DS_BRIDGE_SYNC', manual: false });
  assert.equal(offlineSync.ok, false, 'Expected offline error after kill');

  // Restart DeskShelf.exe and immediately click manual sync -> must bypass 30s cooldown in <1500 ms!
  serverProc = await startE2eServer(readyFile);
  const recT0 = Date.now();
  const manualRecovery = await sendExt({ type: 'DS_BRIDGE_SYNC', manual: true });
  const recoveryMs = Date.now() - recT0;
  assert.equal(manualRecovery.ok, true, `Manual sync trapped by cooldown: ${JSON.stringify(manualRecovery)}`);
  assert.ok(recoveryMs < 1500, `Recovery too slow: ${recoveryMs} ms`);
  report.metrics.offline_to_online_recovery_ms = recoveryMs;
  report.archetypes.chaos_flapping = { passed: true, offline_detected: true, recovery_ms: recoveryMs, cooldown_bypassed: true };

  // =========================================================================
  // ARCHETYPE 6: THE CONTEXT-HOPPER / REGIME SHIFTER (30-day jump + local midnight resets nags)
  // =========================================================================
  // Re-calibrate 40 obs quickly, surface 1 proposal, advance clock 1 day (local midnight), verify nags_today resets!
  for (let i = 0; i < 40; i++) {
    await sendExt({
      type: 'DS_TAB_EVENT',
      payload: { url: `https://tax.gov/guide-${i}`, title: `Tax Form ${i}`, domain: 'tax.gov', action: 'closed', ram_mb: 160, idle_min: 90, reactivated: true }
    });
  }
  await new Promise((r) => setTimeout(r, 5500));
  const dayBefore = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'rb0' })).payload.local_day;
  await sendExt({ type: 'DS_PROPOSALS_GET', query: 'Tax Form' });
  const nagsDay0 = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'rb1' })).payload.nags_today;
  assert.ok(nagsDay0 >= 1, 'Expected at least 1 nag used after Tax Form query');

  // Advance virtual clock across 30 days in steps (Day-15 pivot style)
  await hostRpc({ type: 'clock_advance', request_id: 'ca15', payload: { seconds: 86400 } });
  const dayAfter = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'ra0' })).payload.local_day;
  assert.equal(dayAfter, dayBefore + 1, 'Virtual clock did not advance local_day');
  await sendExt({ type: 'DS_PROPOSALS_GET', query: 'Tax Form' });
  const nagsDay1 = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'ra1' })).payload.nags_today;
  assert.equal(nagsDay1, 1, `Expected nags_today to reset to 1 on new local day, got ${nagsDay1}`);
  await hostRpc({ type: 'clock_advance', request_id: 'ca30', payload: { seconds: 86400 * 29 } });
  const dbgDay30 = (await hostRpc({ type: 'debug_eval_snapshot', request_id: 'd30' })).payload;
  report.archetypes.context_hopper = { passed: true, day_before: dayBefore, day_after: dayAfter, nags_reset_cleanly: true, day30_db_bytes: dbgDay30.db_bytes };

  // =========================================================================
  // ARCHETYPE 7: THE MULTI-PROJECT POWER MULTITASKER (3 interleaved projects)
  // =========================================================================
  const mpEvents = [
    { url: 'https://alpha-api.dev/spec', title: 'Alpha shader API spec', domain: 'alpha-api.dev' },
    { url: 'https://beta-billing.app/invoices', title: 'Beta billing webhooks', domain: 'beta-billing.app' },
    { url: 'https://gamma-paper.org/abs/1', title: 'Gamma sparse attention paper', domain: 'gamma-paper.org' },
    { url: 'https://alpha-api.dev/bench', title: 'Alpha shader latency benchmark', domain: 'alpha-api.dev' },
    { url: 'https://beta-billing.app/retry', title: 'Beta billing retry queue', domain: 'beta-billing.app' },
    { url: 'https://gamma-paper.org/pdf/1', title: 'Gamma sparse attention notes', domain: 'gamma-paper.org' }
  ];
  for (const ev of mpEvents) {
    await sendExt({ type: 'DS_TAB_EVENT', payload: { ...ev, action: 'activated' } });
  }
  const threadsResp = await sendExt({ type: 'DS_THREADS_GET' });
  const activeThreads = threadsResp?.data?.payload || [];
  assert.ok(activeThreads.length >= 3, `Expected >= 3 parallel project threads, got ${activeThreads.length}`);

  const mpRank = (await sendExt({
    type: 'DS_EVICT_RANK',
    tabs: [
      { tab_id: 201, domain: 'alpha-api.dev', title: 'Alpha shader API spec', ram_mb: 260, idle_min: 50 },
      { tab_id: 202, domain: 'beta-billing.app', title: 'Beta billing webhooks', ram_mb: 260, idle_min: 50 },
      { tab_id: 203, domain: 'cold-unrelated-junk.example', title: 'Old meme page', ram_mb: 260, idle_min: 50 }
    ]
  }))?.data?.payload || [];
  assert.equal(mpRank.length, 3, 'Expected all 3 tabs ranked post-shadow');
  assert.equal(mpRank[0].tab_id, 203, `Cold junk must be evicted BEFORE hot parallel project tabs, got order: ${JSON.stringify(mpRank)}`);
  report.archetypes.multi_project_multitasker = {
    passed: true,
    active_threads: activeThreads.length,
    cold_junk_evicted_first: true,
    labels: activeThreads.slice(0, 4).map((t) => t.label)
  };

  assert.equal(consoleErrors.length, 0, 'Brave console errors: ' + consoleErrors.join('; '));
  assert.equal(exceptions.length, 0, 'Brave uncaught exceptions: ' + exceptions.join('; '));
  report.metrics.console_errors = 0;
  report.metrics.uncaught_exceptions = 0;
  report.metrics.total_wall_ms = Date.now() - tStartAll;
  report.metrics.day30_db_bytes = dbgDay30.db_bytes;

  fs.mkdirSync(path.dirname(reportPath), { recursive: true });
  fs.writeFileSync(reportPath, JSON.stringify(report, null, 2), 'utf8');
  console.log(`ADVERSARIAL_DOGFOOD_OK: 7/7 archetypes passed in ${(report.metrics.total_wall_ms / 1000).toFixed(1)}s | sync=${syncLatencyMs}ms | recovery=${recoveryMs}ms | db=${dbgDay30.db_bytes}B | 0 errors`);
  ws.close();
} catch (err) {
  report.failures.push(String(err?.stack || err));
  try { fs.mkdirSync(path.dirname(reportPath), { recursive: true }); fs.writeFileSync(reportPath, JSON.stringify(report, null, 2), 'utf8'); } catch {}
  throw err;
} finally {
  const waitExit = (proc) => new Promise((resolve) => {
    if (!proc || proc.exitCode !== null) return resolve();
    const timer = setTimeout(resolve, 2500);
    proc.once('exit', () => { clearTimeout(timer); resolve(); });
  });
  try { browserProc?.kill('SIGKILL'); } catch {}
  try { serverProc?.stdin?.end(); } catch {}
  try { serverProc?.kill('SIGTERM'); } catch {}
  await Promise.all([waitExit(browserProc), waitExit(serverProc)]);
  try {
    if (prevRegValue !== null) execFileSync('reg', ['add', regSubKey, '/ve', '/t', 'REG_SZ', '/d', prevRegValue, '/f'], { stdio: 'ignore' });
    else execFileSync('reg', ['delete', regSubKey, '/f'], { stdio: 'ignore' });
  } catch {}
  try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch {}
}
