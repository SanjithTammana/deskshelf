import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import crypto from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

/**
 * Real unmocked 3-process MV3 E2E proof:
 *   brave.exe (--load-extension=...\browser)
 *     <-> NativeAOT dist/win-arm64/DeskSpaceHost.exe
 *     <-> dist/win-arm64/DeskShelf.exe --deskspace-e2e-server <readyFile>
 * ZERO mocked window.chrome APIs. Always restores any pre-existing Brave HKCU key in finally.
 */
const dir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(dir, '..');
const deskShelfExe = path.join(repoRoot, 'dist', 'win-arm64', 'DeskShelf.exe');
const hostExe = path.join(repoRoot, 'dist', 'win-arm64', 'DeskSpaceHost.exe');
const manifestPath = path.join(dir, 'manifest.json');

const allowSkip = process.env.ALLOW_SKIP === '1';
if (!fs.existsSync(deskShelfExe) || !fs.existsSync(hostExe)) {
  const msg = 'dist/win-arm64/{DeskShelf,DeskSpaceHost}.exe not built yet';
  if (allowSkip) { console.log(`LIVE_E2E_SKIPPED: ${msg}`); process.exit(0); }
  console.error(`LIVE_E2E_FAIL: ${msg}`);
  process.exit(1);
}

const braveCandidates = [
  process.env.BRAVE_PATH,
  'C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe',
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe'
].filter(Boolean);
const browserExe = braveCandidates.find((p) => fs.existsSync(p));
if (!browserExe) {
  const msg = 'no local Brave/Edge binary found';
  if (allowSkip) { console.log(`LIVE_E2E_SKIPPED: ${msg}`); process.exit(0); }
  console.error(`LIVE_E2E_FAIL: ${msg}`);
  process.exit(1);
}

function computeExtensionId(base64Spki) {
  const der = Buffer.from(base64Spki.trim(), 'base64');
  const hash = crypto.createHash('sha256').update(der).digest();
  let id = '';
  for (let i = 0; i < 16; i++) {
    id += String.fromCharCode(97 + (hash[i] >> 4));
    id += String.fromCharCode(97 + (hash[i] & 0x0f));
  }
  return id;
}

const extManifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
const extId = computeExtensionId(extManifest.key);
const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ds-live-e2e-'));
const readyFile = path.join(tmpDir, 'ready.txt');
const hostManifestPath = path.join(tmpDir, 'com.deskspace.host.json');
const isEdge = browserExe.toLowerCase().includes('msedge');
// On Windows, Brave reads Chromium's HKCU\Software\Google\Chrome\NativeMessagingHosts (confirmed by diag-e2e).
const regSubKey = isEdge
  ? 'HKCU\\Software\\Microsoft\\Edge\\NativeMessagingHosts\\com.deskspace.host'
  : 'HKCU\\Software\\Google\\Chrome\\NativeMessagingHosts\\com.deskspace.host';

// Back up any pre-existing Brave Native Messaging HKCU entry
let prevRegValue = null;
try {
  const out = execFileSync('reg', ['query', regSubKey, '/ve'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
  const m = out.match(/REG_SZ\s+(.+)\s*$/m);
  if (m) prevRegValue = m[1].trim();
} catch {}

// Write temporary BOM-less Native Messaging manifest pointing to real DeskSpaceHost.exe
fs.writeFileSync(hostManifestPath, JSON.stringify({
  name: 'com.deskspace.host',
  description: 'DeskSpace live E2E test host',
  path: hostExe,
  type: 'stdio',
  allowed_origins: [`chrome-extension://${extId}/`]
}, null, 2), 'utf8');

let serverProc = null;
let browserProc = null;
const userDataDir = path.join(tmpDir, 'brave-profile');
fs.mkdirSync(userDataDir, { recursive: true });

try {
  // 1. Register temporary HKCU Native Messaging key for Brave
  execFileSync('reg', ['add', regSubKey, '/ve', '/t', 'REG_SZ', '/d', hostManifestPath, '/f'], { stdio: 'ignore' });

  // 2. Start real DeskShelf.exe --deskspace-e2e-server (serves Accent #00C896 theme over real PipeServer!)
  serverProc = spawn(deskShelfExe, ['--deskspace-e2e-server', readyFile], { stdio: ['pipe', 'ignore', 'ignore'] });
  let ready = false;
  for (let i = 0; i < 60; i++) {
    if (fs.existsSync(readyFile)) { ready = true; break; }
    if (fs.existsSync(readyFile + '.err')) throw new Error('E2E server error: ' + fs.readFileSync(readyFile + '.err', 'utf8'));
    await new Promise((r) => setTimeout(r, 150));
  }
  assert.ok(ready, 'DeskShelf.exe --deskspace-e2e-server did not signal ready in time');

  // 3. Launch real Brave with unpacked extension (NO mocked window.chrome!)
  const dbgPort = 19950 + Math.floor(Math.random() * 200);
  browserProc = spawn(browserExe, [
    '--headless=new',
    '--disable-gpu',
    '--no-first-run',
    '--no-default-browser-check',
    `--user-data-dir=${userDataDir}`,
    `--disable-extensions-except=${dir}`,
    `--load-extension=${dir}`,
    `--remote-debugging-port=${dbgPort}`,
    `chrome-extension://${extId}/newtab.html`
  ], { stdio: 'ignore' });

  let targets = null;
  for (let i = 0; i < 50; i++) {
    try {
      const r = await fetch(`http://127.0.0.1:${dbgPort}/json/list`);
      if (r.ok) { targets = await r.json(); break; }
    } catch {}
    await new Promise((r) => setTimeout(r, 150));
  }
  assert.ok(targets, 'Brave CDP endpoint did not start');

  let pageTarget = targets.find((t) => String(t.url || '').includes(extId));
  if (!pageTarget) pageTarget = targets.find((t) => t.type === 'page') || targets[0];

  const ws = new WebSocket(pageTarget.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
  let msgId = 0;
  const pending = new Map();
  ws.onmessage = (evt) => {
    const data = JSON.parse(String(evt.data));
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
    if (res.exceptionDetails) throw new Error('E2E eval threw: ' + (res.exceptionDetails.text || JSON.stringify(res.exceptionDetails)));
    return res.result?.value;
  };

  await cdp('Page.enable');
  await cdp('Runtime.enable');
  await cdp('Page.navigate', { url: `chrome-extension://${extId}/newtab.html` });

  // Wait for silent zero-click auto-sync (Brave SW -> DeskSpaceHost.exe -> DeskShelf.exe PipeServer -> storage -> CSS!)
  let syncedAccent = '';
  for (let i = 0; i < 25; i++) {
    syncedAccent = String(await evalJs(`getComputedStyle(document.documentElement).getPropertyValue('--ds-accent').trim()`) || '');
    if (syncedAccent.toUpperCase() === '#00C896') break;
    await new Promise((r) => setTimeout(r, 200));
  }

  const realRuntimeId = await evalJs(`globalThis.chrome?.runtime?.id || ''`);
  if (!realRuntimeId) {
    if (allowSkip) {
      console.log('LIVE_E2E_SKIPPED: headless browser blocked --load-extension in this build');
    } else {
      throw new Error('Headless browser did not load the unpacked extension (set ALLOW_SKIP=1 to permit skip).');
    }
  } else {
    assert.equal(realRuntimeId, extId, 'Loaded extension ID does not match pinned SPKI ID!');
    assert.equal(syncedAccent.toUpperCase(), '#00C896', `Expected live 3-process synced accent #00C896, got "${syncedAccent}"`);

    // Verify Focus Shield DNR redirect preserves full URL including & and + via #target=\0 (Pass2-#4/#5/#8).
    const setBlResp = await evalJs(`new Promise(r => chrome.runtime.sendMessage({ type: 'DS_FOCUS_SET_BLOCKLIST', blocklist: ['example.invalid'] }, r))`);
    assert.equal(setBlResp?.ok, true, 'DS_FOCUS_SET_BLOCKLIST failed');

    // Navigate to a blocked http URL with & and + query parameters (intercepted before network by DNR!).
    const blockedUrl = 'https://example.invalid/watch?v=abc+def&t=42';
    await cdp('Page.navigate', { url: blockedUrl });
    let redirectedHref = '';
    for (let i = 0; i < 20; i++) {
      try {
        redirectedHref = String(await evalJs('location.href') || '');
        if (redirectedHref.startsWith(`chrome-extension://${extId}/focus.html`)) break;
      } catch { /* Normal while tab is mid-navigation from tabs.onUpdated redirect. */ }
      await new Promise((r) => setTimeout(r, 100));
    }
    assert.ok(
      redirectedHref.startsWith(`chrome-extension://${extId}/focus.html?domain=example.invalid#target=`),
      `Expected DNR fragment redirect for blocked URL, got "${redirectedHref}"`
    );
    const fragmentTarget = redirectedHref.slice(redirectedHref.indexOf('#target=') + 8);
    assert.equal(fragmentTarget, blockedUrl, 'DNR #target= fragment truncated & or + characters!');

    // Verify P-RT-4 safe return URL blocking on real extension page
    const safeCheck = await evalJs(`(async () => {
      const m = await import('./focus.js');
      const bl = ['reddit.com'];
      return {
        openRedirect: m.resolveSafeReturnUrl('reddit.com', 'https://evil.example', bl),
        suffixSpoof: m.resolveSafeReturnUrl('reddit.com', 'https://reddit.com.evil.example', bl),
        userinfoSpoof: m.resolveSafeReturnUrl('reddit.com', 'https://reddit.com@evil.example', bl),
        jsScheme: m.resolveSafeReturnUrl('reddit.com', 'javascript:alert(1)', bl),
        validSub: m.resolveSafeReturnUrl('reddit.com', 'https://old.reddit.com/r/netsec?a=1&b=2+3', bl)
      };
    })()`);
    assert.equal(safeCheck.openRedirect, '');
    assert.equal(safeCheck.suffixSpoof, '');
    assert.equal(safeCheck.userinfoSpoof, '');
    assert.equal(safeCheck.jsScheme, '');
    assert.equal(safeCheck.validSub, 'https://old.reddit.com/r/netsec?a=1&b=2+3');
    console.log(`LIVE_E2E_OK: real 3-process Brave(${extId}) <-> DeskSpaceHost.exe <-> DeskShelf.exe synced accent=${syncedAccent}, DNR #target= preserved &/+, P-RT-4 suite passed`);
  }

  ws.close();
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
  // Always restore previous HKCU Native Messaging key
  try {
    if (prevRegValue !== null) {
      execFileSync('reg', ['add', regSubKey, '/ve', '/t', 'REG_SZ', '/d', prevRegValue, '/f'], { stdio: 'ignore' });
    } else {
      execFileSync('reg', ['delete', regSubKey, '/f'], { stdio: 'ignore' });
    }
  } catch {}
  try { fs.rmSync(tmpDir, { recursive: true, force: true }); } catch {}
}
