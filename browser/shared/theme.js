export const DEFAULT_THEME = Object.freeze({
  schema_version: 1,
  name: 'Nothing',
  accent: '#D71921',
  surface: '#0B0B0C',
  text: '#F4F4F4',
  pattern: 'dots',
  glass_clearness: 0.34,
  recolor_icons: true
});

const HEX6_RE = /^#[0-9a-fA-F]{6}$/;
const ALLOWED_PATTERNS = new Set(['dots', 'glow', 'plain']);
const BLOCKED_KEYS = new Set(['__proto__', 'constructor', 'prototype']);

/**
 * Validates and sanitizes ThemeExport v1 JSON using strict allowlists (zero raw CSS injection,
 * zero prototype pollution).
 */
export function parseThemeExport(raw) {
  let obj = raw;
  if (typeof raw === 'string') {
    try { obj = JSON.parse(raw); } catch { return { ...DEFAULT_THEME }; }
  }
  if (!obj || typeof obj !== 'object' || Array.isArray(obj)) return { ...DEFAULT_THEME };

  // Own-key copy blocking prototype pollution keys.
  const safe = Object.create(null);
  for (const key of Object.keys(obj)) {
    if (BLOCKED_KEYS.has(key)) continue;
    safe[key] = obj[key];
  }

  if (safe.schema_version !== 1) return { ...DEFAULT_THEME };

  const hex = (val, fallback) => (typeof val === 'string' && HEX6_RE.test(val) ? val.toUpperCase() : fallback);
  const pattern = typeof safe.pattern === 'string' && ALLOWED_PATTERNS.has(safe.pattern.toLowerCase())
    ? safe.pattern.toLowerCase()
    : DEFAULT_THEME.pattern;
  const glassNum = Number(safe.glass_clearness);
  const glass = Number.isFinite(glassNum) ? Math.min(1, Math.max(0, glassNum)) : DEFAULT_THEME.glass_clearness;
  const name = typeof safe.name === 'string' ? safe.name.slice(0, 48) : DEFAULT_THEME.name;

  return {
    schema_version: 1,
    name,
    accent: hex(safe.accent, DEFAULT_THEME.accent),
    surface: hex(safe.surface, DEFAULT_THEME.surface),
    text: hex(safe.text, DEFAULT_THEME.text),
    back1: hex(safe.back1, ''),
    back2: hex(safe.back2, ''),
    taskbar: hex(safe.taskbar, ''),
    pattern,
    source_pattern: typeof safe.source_pattern === 'string' ? safe.source_pattern.slice(0, 24) : pattern,
    glass_clearness: glass,
    recolor_icons: Boolean(safe.recolor_icons)
  };
}

function hexLuminance(hex) {
  const r = parseInt(hex.slice(1, 3), 16);
  const g = parseInt(hex.slice(3, 5), 16);
  const b = parseInt(hex.slice(5, 7), 16);
  return (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255;
}

/** Applies sanitized theme tokens strictly via CSSStyleDeclaration.setProperty (no cssText/<style>). */
export function applyThemeToDocument(themeInput, doc = globalThis.document) {
  const t = parseThemeExport(themeInput);
  if (!doc || !doc.documentElement) return t;
  const style = doc.documentElement.style;
  const isLight = hexLuminance(t.surface) > 0.5;
  const alpha = Math.max(0.65, Math.min(0.96, 1 - t.glass_clearness * 0.45)).toFixed(2);

  style.setProperty('--ds-accent', t.accent);
  style.setProperty('--ds-surface', t.surface);
  style.setProperty('--ds-text', t.text);
  style.setProperty('--ds-glass', String(t.glass_clearness));
  style.setProperty('--ds-card', isLight ? `rgba(255, 255, 255, ${alpha})` : `rgba(22, 22, 26, ${alpha})`);
  style.setProperty('--ds-border', isLight ? 'rgba(0, 0, 0, 0.12)' : 'rgba(255, 255, 255, 0.10)');
  style.setProperty('--ds-muted', isLight ? '#52525b' : '#a1a1aa');
  style.setProperty('--ds-dot', isLight ? 'rgba(0, 0, 0, 0.10)' : 'rgba(255, 255, 255, 0.09)');
  if (t.back1) style.setProperty('--ds-back1', t.back1);
  else style.removeProperty('--ds-back1');
  if (t.back2) style.setProperty('--ds-back2', t.back2);
  else style.removeProperty('--ds-back2');
  if (doc.body && doc.body.classList) {
    doc.body.classList.remove('ds-pattern-dots', 'ds-pattern-glow', 'ds-pattern-plain');
    doc.body.classList.add('ds-pattern-' + t.pattern);
  }
  return t;
}

export function isSafeHttpUrl(url) {
  if (typeof url !== 'string') return false;
  try {
    const parsed = new URL(url);
    return parsed.protocol === 'https:' || parsed.protocol === 'http:';
  } catch {
    return false;
  }
}
