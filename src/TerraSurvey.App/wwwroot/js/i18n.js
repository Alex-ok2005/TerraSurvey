// Localization (gettext-style): the Russian source text is the key, translations live in i18n/<lang>.json.
// Keys may contain placeholders {0}, {1}… — such keys also act as patterns, so composed strings
// ("Точек: 1 234") and messages produced by the server are translated too. Captured parts are
// translated recursively. The same dictionary is used by the server (Services/Localizer.cs).

const CYR = /[А-Яа-яЁё]/;
const KEY = 'terrasurvey.lang';
let current = 'ru';
let exact = new Map();
let patterns = [];

export const LANGS = [['ru', 'RU', 'Русский'], ['en', 'EN', 'English']];

export function lang() { return current; }
export function locale() { return current === 'ru' ? 'ru-RU' : 'en-US'; }

function initialLang() {
  try { const s = localStorage.getItem(KEY); if (s && LANGS.some(l => l[0] === s)) return s; } catch { /* storage unavailable */ }
  return (navigator.language || 'ru').toLowerCase().startsWith('ru') ? 'ru' : 'en';
}

export async function setLang(code) {
  current = code;
  try { localStorage.setItem(KEY, code); } catch { /* ignore */ }
  exact = new Map(); patterns = [];
  document.documentElement.lang = code;
  if (code === 'ru') return;
  const r = await fetch(`i18n/${code}.json`);
  const dict = await r.json();
  for (const [k, v] of Object.entries(dict)) {
    if (k.startsWith('//')) continue;
    exact.set(k, v);
    if (/\{\d+\}/.test(k)) {
      const order = [];
      const src = k.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\\?\{(\d+)\\?\}/g, (_, n) => { order.push(+n); return '([\\s\\S]+?)'; });
      patterns.push({ re: new RegExp('^' + src + '$'), order, to: v, weight: k.replace(/\{\d+\}/g, '').length });
    }
  }
  patterns.sort((a, b) => b.weight - a.weight); // most specific first
}

export async function loadLang() { await setLang(initialLang()); }

/** Translate a whole string (exact key or pattern). Text without Cyrillic is returned as is. */
export function tr(s, depth = 0) {
  if (current === 'ru' || typeof s !== 'string' || !CYR.test(s)) return s;
  const e = exact.get(s);
  if (e !== undefined) return e;
  const trimmed = s.trim();
  if (trimmed !== s) {
    const inner = tr(trimmed, depth);
    if (inner !== trimmed) return s.replace(trimmed, inner);
  }
  if (depth > 4) return s;
  for (const p of patterns) {
    const m = p.re.exec(s);
    if (!m) continue;
    const vals = [];
    p.order.forEach((n, i) => { vals[n] = tr(m[i + 1], depth + 1); });
    return p.to.replace(/\{(\d+)\}/g, (_, n) => vals[+n] ?? '');
  }
  return s;
}

/** t('Текст') — translate; t('Точек: {0}', n) — translate the template, then substitute arguments. */
export function t(s, ...args) {
  if (!args.length) return tr(s);
  const tpl = current === 'ru' ? s : (exact.get(s) ?? s);
  return tpl.replace(/\{(\d+)\}/g, (_, n) => String(tr(String(args[+n] ?? '')) ?? ''));
}

/** Translate static markup once: text nodes and title/placeholder attributes; originals are kept for switching back. */
export function translateStatic(root) {
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    n.__src ??= n.nodeValue;
    n.nodeValue = tr(n.__src);
  }
  for (const el of [root, ...root.querySelectorAll('[title], [placeholder]')]) {
    for (const a of ['title', 'placeholder']) {
      if (!el.hasAttribute(a)) continue;
      const key = '__src_' + a;
      el[key] ??= el.getAttribute(a);
      el.setAttribute(a, tr(el[key]));
    }
  }
}
