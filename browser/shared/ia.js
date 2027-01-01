import { isSafeHttpUrl } from './theme.js';

export const IA_STORAGE_KEY = 'ds_ia_overrides_v1';
export const ALLOWED_PRIMITIVES = new Set(['partition', 'hierarchy', 'order', 'vocabulary']);

function ruleKey(primitive, targetKey) {
  return primitive + '::' + targetKey;
}

/**
 * Merges incoming remote IA override rule using monotonic rev + tombstone semantics
 * so offline deletes never resurrect on reconnect (F-U05).
 */
export function mergeIaRule(localMap, incoming) {
  const next = Object.create(null);
  if (localMap && typeof localMap === 'object') {
    for (const k of Object.keys(localMap)) next[k] = localMap[k];
  }
  if (!incoming || !ALLOWED_PRIMITIVES.has(incoming.primitive) || typeof incoming.target_key !== 'string') {
    return next;
  }
  const id = ruleKey(incoming.primitive, incoming.target_key);
  const existing = next[id];
  const inRev = Number(incoming.rev);
  if (!Number.isSafeInteger(inRev) || inRev < 0) return next;
  const exRev = existing && Number.isSafeInteger(Number(existing.rev)) ? Number(existing.rev) : -1;
  const rawUpdated = Number(incoming.updated_at);
  const inDeleted = Boolean(incoming.deleted);
  const exDeleted = existing ? Boolean(existing.deleted) : false;
  if (inRev > exRev || (inRev === exRev && inDeleted && !exDeleted)) {
    next[id] = {
      primitive: incoming.primitive,
      target_key: incoming.target_key,
      value: incoming.value === undefined ? null : incoming.value,
      rev: inRev,
      deleted: inDeleted,
      updated_at: Number.isFinite(rawUpdated) ? rawUpdated : Date.now()
    };
  }
  return next;
}

export function activeIaRules(ruleMap) {
  if (!ruleMap || typeof ruleMap !== 'object') return [];
  const out = [];
  for (const k of Object.keys(ruleMap)) {
    const r = ruleMap[k];
    if (r && !r.deleted) out.push(r);
  }
  return out;
}

/**
 * Ensures background proposals NEVER mutate user layout L (PU.1).
 * Returns a fresh copy of layout unchanged alongside the proposal strip list.
 */
export function filterProposalsAgainstLayout(layout, proposals) {
  let frozenLayout;
  try {
    frozenLayout = structuredClone(layout || { tiles: [], pageCount: 1 });
  } catch {
    frozenLayout = { tiles: [], pageCount: 1 };
  }
  const safe = [];
  if (Array.isArray(proposals)) {
    for (const p of proposals) {
      if (!p || typeof p !== 'object') continue;
      const rawUrl = String(p.url ?? '');
      if (!isSafeHttpUrl(rawUrl)) continue;
      safe.push({ label: String(p.label ?? 'Suggestion').slice(0, 64), url: new URL(rawUrl).href });
      if (safe.length >= 3) break;
    }
  }
  return { layout: frozenLayout, proposals: safe };
}
