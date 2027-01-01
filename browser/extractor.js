/**
 * Opt-in ISOLATED-world bounded Readability snapshot extractor (classic script for chrome.scripting.executeScript).
 * Hard invariants (P1.4, F-S105, F-C01, F-C11):
 * - Zero top-level ES module export (compatible with chrome.scripting.executeScript files: [...]).
 * - Zero MAIN-world scripts, zero DOM mutations, zero web_accessible_resources.
 * - Zero reflow reads (NO innerText, offsetHeight, getBoundingClientRect, getComputedStyle).
 * - Zero cloneNode(true).
 * - Walks SHOW_ELEMENT | SHOW_TEXT so FILTER_REJECT prunes entire nav/header/footer/form/svg subtrees.
 * - Hard budget abort sentinel stops traversal immediately at maxNodes = 2000 or maxWallMs = 5 ms.
 */
(function () {
  function extractBoundedSnapshot(doc = globalThis.document, win = globalThis.window) {
    const t0 = performance.now();
    const MAX_NODES = 2000;
    const MAX_WALL_MS = 5.0;
    const ANCHORS_CAP = 300;
    const EXCERPT_CAP = 1800;

    if (!doc || !doc.body) return null;

    const url = String(win?.location?.href || '');
    const title = String(doc.title || '');
    const lowerUrl = url.toLowerCase();

    // 1. Sensitive URL & focused password guard.
    if (!/^https?:\/\//i.test(url)) return null;
    if (/\/(login|signin|oauth|sso|checkout|banking|password)/i.test(lowerUrl)) return null;
    const active = doc.activeElement;
    if (active && active.tagName === 'INPUT' && String(active.type || '').toLowerCase() === 'password') return null;

    // 2. DOM-only anti-bot challenge bailout (tags tab non_discardable).
    const isChallenge =
      lowerUrl.includes('/cdn-cgi/challenge-platform/') ||
      title === 'Just a moment...' ||
      title.includes('Pardon Our Interruption') ||
      Boolean(doc.querySelector('#challenge-form, #challenge-running, .cf-turnstile, iframe[src*="challenges.cloudflare.com"], iframe[src*="captcha-delivery.com"], [data-dd-captcha], script[src*="bm-verify"], #sec-overlay')) ||
      /\bdatadome=/i.test(String(doc.cookie || ''));

    if (isChallenge) {
      return { bailout: true, reason: 'anti_bot_challenge', non_discardable: true };
    }

    // 3. Slot 1 — Anchors (<= 300 chars).
    const metaDesc = doc.querySelector('meta[name="description"]')?.getAttribute('content') || '';
    const ogTitle = doc.querySelector('meta[property="og:title"]')?.getAttribute('content') || '';
    const h1 = doc.querySelector('h1')?.textContent || '';
    const anchors = [title, ogTitle, h1, metaDesc]
      .map((s) => s.replace(/\s+/g, ' ').trim())
      .filter(Boolean)
      .join(' | ')
      .slice(0, ANCHORS_CAP);

    // 4. Slot 2 — Bounded read-only TreeWalker excerpt (<= 1,800 chars, <= 2000 nodes, <= 5 ms).
    const root = doc.querySelector('article, main, [role="main"]') || doc.body;
    const skipTags = new Set(['SCRIPT', 'STYLE', 'NOSCRIPT', 'SVG', 'NAV', 'ASIDE', 'FOOTER', 'HEADER', 'FORM', 'IFRAME']);
    const chunks = [];
    let excerptLen = 0;
    let visited = 0;
    const BUDGET_ABORT = { __dsAbort: true };

    const walker = doc.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
      acceptNode(node) {
        visited++;
        if (visited > MAX_NODES || performance.now() - t0 >= MAX_WALL_MS) {
          throw BUDGET_ABORT;
        }
        if (node.nodeType === 1 || (node.tagName && !node.textContent)) {
          return skipTags.has(node.tagName) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_SKIP;
        }
        const parent = node.parentElement;
        if (parent && skipTags.has(parent.tagName)) return NodeFilter.FILTER_REJECT;
        const text = node.textContent;
        if (!text || text.trim().length < 2) return NodeFilter.FILTER_SKIP;
        return NodeFilter.FILTER_ACCEPT;
      }
    });

    try {
      while (excerptLen < EXCERPT_CAP && visited <= MAX_NODES && performance.now() - t0 < MAX_WALL_MS) {
        const node = walker.nextNode();
        if (!node) break;
        const cleaned = String(node.textContent || '')
          .replace(/data:[a-z0-9.+-]+\/[a-z0-9.+-]+;base64,[A-Za-z0-9+/=_-]+/gi, '[DATA_URI]')
          .replace(/\s+/g, ' ')
          .trim();
        if (!cleaned) continue;
        chunks.push(cleaned);
        excerptLen += cleaned.length + 1;
      }
    } catch (err) {
      if (err !== BUDGET_ABORT) throw err;
    }

    const excerpt = chunks.join(' ').slice(0, EXCERPT_CAP);

    // 5. Slot 3 — Top-20 local TF keywords.
    const freq = new Map();
    const stop = new Set(['the', 'and', 'for', 'that', 'with', 'this', 'from', 'are', 'was', 'have', 'not', 'you', 'your', 'will', 'can', 'into']);
    const words = (anchors + ' ' + excerpt).toLowerCase().match(/[a-z0-9]{3,}/g) || [];
    for (const w of words) {
      if (stop.has(w)) continue;
      freq.set(w, (freq.get(w) || 0) + 1);
    }
    const keywords = Array.from(freq.entries())
      .sort((a, b) => b[1] - a[1])
      .slice(0, 20)
      .map(([k]) => k);

    return {
      bailout: false,
      non_discardable: false,
      anchors,
      excerpt,
      keywords,
      nodes_visited: visited,
      elapsed_ms: Number((performance.now() - t0).toFixed(3))
    };
  }

  return extractBoundedSnapshot(globalThis.document, globalThis.window);
})();
