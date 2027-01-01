import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';
import { parseThemeExport, isSafeHttpUrl } from './shared/theme.js';
import { mergeIaRule, activeIaRules, filterProposalsAgainstLayout } from './shared/ia.js';

const dir = path.dirname(fileURLToPath(import.meta.url));

// 1. T-PU3-04: Manifest MV3 hygiene
const manifest = JSON.parse(fs.readFileSync(path.join(dir, 'manifest.json'), 'utf8'));
assert.equal(manifest.manifest_version, 3);
assert.equal(manifest.background.type, 'module');
assert.equal(manifest.omnibox.keyword, 'ds');
assert.ok(manifest.key && manifest.key.length > 200, 'pinned key required');
assert.equal(manifest.content_scripts, undefined, 'zero content_scripts');
assert.equal(manifest.web_accessible_resources, undefined, 'zero web_accessible_resources');
assert.equal(manifest.host_permissions, undefined, 'zero unconditional host_permissions');
// Store-compliant PNG icons (magic bytes + exact IHDR dimensions)
for (const size of [16, 48, 128]) {
  const rel = manifest.icons && manifest.icons[String(size)];
  assert.ok(rel, `manifest.icons["${size}"] required`);
  assert.equal(manifest.action?.default_icon?.[String(size)], rel, `action.default_icon["${size}"] must match`);
  const buf = fs.readFileSync(path.join(dir, rel));
  assert.ok(buf.length >= 24 && buf[0] === 0x89 && buf[1] === 0x50 && buf[2] === 0x4E && buf[3] === 0x47, `invalid PNG magic in ${rel}`);
  assert.equal(buf.readUInt32BE(16), size, `${rel} width must be ${size}`);
  assert.equal(buf.readUInt32BE(20), size, `${rel} height must be ${size}`);
}

// 2. T-PU3-03: Single connectNative & zero keepalive loops across browser/**/*.js
function walkJs(root) {
  const out = [];
  for (const ent of fs.readdirSync(root, { withFileTypes: true })) {
    const full = path.join(root, ent.name);
    if (ent.isDirectory()) out.push(...walkJs(full));
    else if (ent.name.endsWith('.js')) out.push(full);
  }
  return out;
}
const jsFiles = walkJs(dir);
const connectNativeHits = [];
for (const f of jsFiles) {
  const src = fs.readFileSync(f, 'utf8');
  if (/connectNative\s*\(|\[['"]connectNative['"]\]/.test(src)) connectNativeHits.push(path.basename(f));
  assert.ok(!/setInterval\s*\(/.test(src), `setInterval forbidden in ${path.basename(f)}`);
  assert.ok(!/innerHTML\s*=/.test(src), `innerHTML forbidden in ${path.basename(f)}`);
  if (path.basename(f) === 'extractor.js') {
    assert.ok(!/\b(innerText|cloneNode|offsetHeight|getBoundingClientRect|getComputedStyle)\b/.test(src.replace(/\/\*[\s\S]*?\*\//g, '')), 'reflow API forbidden in extractor.js');
  }
}
assert.deepEqual(connectNativeHits, ['bridge.js'], 'connectNative must exist ONLY in bridge.js');

// 3. T-PU1-04: Theme XSS/CSS/prototype-pollution & redirect URL validation
const evil = JSON.parse('{"schema_version":1,"accent":"red; background:url(x)","pattern":"evil","glass_clearness":99,"__proto__":{"polluted":true}}');
const cleaned = parseThemeExport(evil);
assert.equal(cleaned.accent, '#D71921');
assert.equal(cleaned.pattern, 'dots');
assert.equal(cleaned.glass_clearness, 1);
assert.equal(({}).polluted, undefined);
assert.equal(isSafeHttpUrl('https://github.com'), true);
assert.equal(isSafeHttpUrl('javascript:alert(1)'), false);
assert.equal(isSafeHttpUrl('data:text/html,<h1>x</h1>'), false);
assert.equal(isSafeHttpUrl('file:///C:/Windows/win.ini'), false);

// 4. T-PU1-01/03: Spatial invariance & IA tombstone merge
const layout = { pageCount: 2, tiles: [{ id: 't1', page: 0, title: 'GitHub', url: 'https://github.com' }] };
const { layout: after, proposals } = filterProposalsAgainstLayout(layout, [
  { label: 'NoUrl' },
  { label: 'Evil', url: 'javascript:alert(1)' },
  { label: 'A', url: 'https://a.example' },
  { label: 'B', url: 'https://b.example' },
  { label: 'C', url: 'https://c.example' },
  { label: 'D', url: 'https://d.example' }
]);
assert.deepEqual(after, layout);
assert.equal(proposals.length, 3);
assert.equal(proposals[0].label, 'A');

let rules = mergeIaRule({}, { primitive: 'partition', target_key: 'a.com', value: 'dev', rev: 1, deleted: false });
rules = mergeIaRule(rules, { primitive: 'partition', target_key: 'a.com', value: null, rev: 2, deleted: true });
rules = mergeIaRule(rules, { primitive: 'partition', target_key: 'a.com', value: 'dev', rev: 1, deleted: false });
assert.equal(activeIaRules(rules).length, 0, 'stale rev must not resurrect tombstone');

// 5. T-P14-05/06/07: Classic-script executeScript semantics (F-C01) + hard budget abort (F-C11)
const extractorSrc = fs.readFileSync(path.join(dir, 'extractor.js'), 'utf8');
assert.ok(!/^\s*export\s/m.test(extractorSrc), 'extractor.js must have ZERO ES exports for classic executeScript');
function runExtractorInSandbox(doc, win) {
  return vm.runInNewContext(extractorSrc, {
    document: doc,
    window: win,
    performance: globalThis.performance,
    NodeFilter: { SHOW_ELEMENT: 1, SHOW_TEXT: 4, FILTER_ACCEPT: 1, FILTER_REJECT: 2, FILTER_SKIP: 3 }
  });
}
function makeFakeDoc({ title = 'Article', challenge = false, nodeCount = 50 } = {}) {
  const nodes = Array.from({ length: nodeCount }, (_, i) => ({
    nodeType: 3,
    parentElement: { tagName: 'P' },
    textContent: `DeskSpace research paragraph number ${i} discussing online learning and memory efficiency.`
  }));
  let idx = 0;
  return {
    title,
    cookie: challenge ? 'datadome=abc' : '',
    activeElement: null,
    body: { tagName: 'BODY' },
    querySelector(sel) {
      if (challenge && sel.includes('challenge-form')) return {};
      if (sel.startsWith('meta')) return null;
      if (sel === 'h1') return { textContent: title };
      return null;
    },
    createTreeWalker(_root, _what, filter) {
      return {
        nextNode() {
          while (idx < nodes.length) {
            const n = nodes[idx++];
            const res = filter.acceptNode(n);
            if (res === 1) return n;
          }
          return null;
        }
      };
    }
  };
}
const cf = runExtractorInSandbox(makeFakeDoc({ title: 'Just a moment...', challenge: true }), { location: { href: 'https://example.com/' } });
assert.equal(cf.bailout, true);
assert.equal(cf.non_discardable, true);

const spa = runExtractorInSandbox(makeFakeDoc({ title: 'Huge SPA', nodeCount: 15000 }), { location: { href: 'https://example.com/docs' } });
assert.equal(spa.bailout, false);
assert.ok(spa.nodes_visited <= 2001, `visited ${spa.nodes_visited}`);
assert.ok(spa.excerpt.length <= 1800);
assert.ok(spa.anchors.length <= 300);
assert.ok(spa.elapsed_ms < 50, `elapsed ${spa.elapsed_ms} ms`);

console.log('ALL TRACK U + EXTRACTOR CHECKS PASSED');
