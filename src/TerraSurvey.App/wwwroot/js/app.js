// TerraSurvey UI
import { Viewer, CLASS_COLORS, cutFillColor, CUTFILL_STEPS } from './viewer.js';
import { t, tr, lang, setLang, loadLang, locale, translateStatic, LANGS } from './i18n.js';

await loadLang();

const $ = id => document.getElementById(id);
function h(tag, attrs = {}, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2).toLowerCase(), v);
    else if (k === 'class') el.className = v;
    else if (k === 'style' && typeof v === 'object') Object.assign(el.style, v);
    else if (k === 'value') el.value = v;
    else if (k === 'title' || k === 'placeholder') el.setAttribute(k, tr(String(v)));
    else if (k === 'checked') el.checked = !!v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat(Infinity)) {
    if (c === null || c === undefined || c === false) continue;
    el.append(c instanceof Node ? c : document.createTextNode(tr(String(c))));
  }
  return el;
}
const fmt = (v, d = 2) => (v === null || v === undefined || Number.isNaN(v)) ? '—' : Number(v).toLocaleString(locale(), { minimumFractionDigits: d, maximumFractionDigits: d });
const fmtInt = v => Number(v).toLocaleString(locale());

// ------------------------------------------------------------------ API
const api = {
  async req(method, url, body) {
    const headers = { 'X-Lang': lang() };
    if (body) headers['Content-Type'] = 'application/json';
    const r = await fetch(url, { method, headers, body: body ? JSON.stringify(body) : undefined });
    const txt = await r.text();
    const data = txt ? JSON.parse(txt) : null;
    if (!r.ok) throw new Error(tr(data?.error) || t('Ошибка {0}', r.status));
    return data;
  },
  get: url => api.req('GET', url),
  post: (url, body = {}) => api.req('POST', url, body),
  del: url => api.req('DELETE', url),
  async bin(url) { const r = await fetch(url); if (!r.ok) throw new Error((await r.json().catch(() => ({}))).error || `Ошибка ${r.status}`); return r.arrayBuffer(); },
  async upload(files, opts) {
    const fd = new FormData();
    for (const f of files) fd.append('files', f, f.name);
    for (const [k, v] of Object.entries(opts)) fd.append(k, String(v));
    const r = await fetch('/api/import', { method: 'POST', body: fd, headers: { 'X-Lang': lang() } });
    const data = await r.json();
    if (!r.ok) throw new Error(tr(data?.error) || t('Ошибка импорта'));
    return data;
  },
  download(url) { url += (url.includes('?') ? '&' : '?') + 'lang=' + lang(); const a = h('a', { href: url, download: '' }); document.body.append(a); a.click(); a.remove(); }
};

// ------------------------------------------------------------------ state
const S = {
  project: null,
  selected: null,           // {type, id}
  tool: 'welcome',
  mode: null,               // lasso | draw | pick
  clip: { enabled: true, boxEnabled: false, boxMin: [0, 0, 0], boxMax: [0, 0, 0], boxInvert: false, planeEnabled: false, planeNormal: [0, 0, 1], planeD: 0, sectionEnabled: false, sectionOrigin: [0, 0, 0], sectionNormal: [1, 0, 0], sectionThickness: 1 },
  clipUi: { planeAxis: 'z', planePos: 0.5, planeFlip: false, sectionAxis: 'x', sectionPos: 0.5 },
  filter: { visibleClasses: null, zMin: null, zMax: null, intensityMin: null, intensityMax: null, firstReturnOnly: false },
  colorMode: 'rgb',
  loadedClouds: new Map(), loadedSurfaces: new Map(), loadedMaps: new Map(),
  contours: new Map(),      // surfaceId -> {interval, major, labels}
  volumes: [],
  draft: [],
  pickCallback: null,
  fitted: false,
  groupColors: {}
};
const PALETTE = ['#4fc3f7', '#ffb74d', '#81c784', '#e57373', '#ba68c8', '#fff176', '#4db6ac', '#f06292'];
const KIND_NAMES = { Tin: 'Обычная (TIN)', Mesh3D: 'По 3D-модели', Interpolated: 'Интерполированная', Dsm: 'ЦММ (верх)', Dtm: 'ЦМР (земля)' };
const KIND_SHORT = { Tin: 'TIN', Mesh3D: '3D-модель', Interpolated: 'IDW', Dsm: 'ЦММ', Dtm: 'ЦМР' };
const EDIT_NAMES = { Trim: 'Обрезка по границе', Cutout: 'Вырезка объекта', CutoutAndFill: 'Вырезка с заполнением', DeleteInside: 'Удаление в полигоне', DeleteLongEdges: 'Удаление длинных рёбер', FillHoles: 'Заполнение пустот' };

const viewer = new Viewer($('viewport'));
window.terra = { viewer, S, api, openTool: (n) => openTool(n), select: (kind, id) => select(kind, id) };

// ------------------------------------------------------------------ helpers
const origin = () => S.project?.origin || [0, 0, 0];
const toWorld = p => [p[0] + origin()[0], p[1] + origin()[1], p[2] + origin()[2]];
const groups = () => S.project?.groups || [];
const surfaces = () => S.project?.surfaces || [];
const polylines = () => S.project?.polylines || [];
const maps = () => S.project?.maps || [];
const closedPolys = () => polylines().filter(p => p.closed && p.points.length >= 3);
const findGroup = id => groups().find(g => g.id === id);
const findSurface = id => surfaces().find(s => s.id === id);

function msg(text, kind = '') {
  const el = $('stMsg');
  el.textContent = tr(text);
  el.className = 'msg ' + kind;
}

let busyDepth = 0;
async function run(text, fn) {
  busyDepth++;
  $('busyText').textContent = tr(text);
  $('busy').classList.remove('hidden');
  try {
    const r = await fn();
    return r;
  } catch (e) {
    console.error(e);
    msg(e.message, 'err');
    alertBox('Ошибка', e.message);
    return undefined;
  } finally {
    if (--busyDepth === 0) $('busy').classList.add('hidden');
  }
}

function alertBox(title, text) {
  modal(title, h('div', {}, text), [{ label: 'OK', primary: true }]);
}

function modal(title, body, buttons) {
  return new Promise(resolve => {
    const box = $('modalBox');
    box.innerHTML = '';
    const close = v => { $('modal').classList.add('hidden'); resolve(v); };
    box.append(h('div', { class: 'mh' }, title), h('div', { class: 'mb' }, body),
      h('div', { class: 'mf' }, buttons.map(b => h('button', { class: 'btn' + (b.primary ? ' primary' : ''), onclick: () => close(b.value ?? b.label) }, b.label))));
    $('modal').classList.remove('hidden');
    const input = box.querySelector('input[type=text]');
    if (input) { input.focus(); input.select(); input.addEventListener('keydown', e => { if (e.key === 'Enter') close('ok'); }); }
  });
}

async function prompt(title, label, value) {
  const input = h('input', { type: 'text', value, style: { width: '100%' } });
  const r = await modal(title, h('div', {}, h('div', { class: 'note' }, label), input), [{ label: 'Отмена', value: null }, { label: 'OK', value: 'ok', primary: true }]);
  return r === 'ok' ? input.value.trim() : null;
}

async function confirmBox(title, text) {
  return (await modal(title, h('div', {}, text), [{ label: 'Отмена', value: false }, { label: 'Да', value: true, primary: true }])) === true;
}

// ------------------------------------------------------------------ sync project -> viewer
async function refresh(project) {
  if (!project) project = await api.get('/api/project');
  S.project = project;
  $('projectName').textContent = tr(project.name) + (project.hasOrigin ? t('  ·  начало: {0}, {1}, {2}', fmt(project.origin[0], 0), fmt(project.origin[1], 0), fmt(project.origin[2], 0)) : '');
  if (project.bounds) viewer.bounds = project.bounds;

  // clouds
  const gids = new Set(project.groups.map(g => g.id));
  for (const id of [...S.loadedClouds.keys()]) if (!gids.has(id)) { viewer.removeCloud(id); S.loadedClouds.delete(id); }
  for (const g of project.groups) {
    S.groupColors[g.id] ??= PALETTE[Object.keys(S.groupColors).length % PALETTE.length];
    const key = `${g.version}:${g.count}`;
    if (S.loadedClouds.get(g.id) !== key) {
      const buf = await api.bin(`/api/clouds/${g.id}/data`);
      viewer.setCloud(g.id, buf, g);
      S.loadedClouds.set(g.id, key);
      if (g.hasDeviation) viewer.setDeviation(g.id, new Float32Array(await api.bin(`/api/clouds/${g.id}/deviation`)));
    }
    viewer.setVisible('cloud', g.id, g.visible);
    viewer.setSelection(g.id, g.selected > 0 ? new Uint8Array(await api.bin(`/api/clouds/${g.id}/selection`)) : null);
  }
  viewer.setUniformColors(S.groupColors);

  // surfaces
  const sids = new Set(project.surfaces.map(s => s.id));
  for (const id of [...S.loadedSurfaces.keys()]) if (!sids.has(id)) { viewer.removeSurface(id); S.loadedSurfaces.delete(id); S.contours.delete(id); }
  for (const s of project.surfaces) {
    const key = `${s.triangles}:${s.vertices}:${s.area2D.toFixed(3)}:${s.zRange.join(',')}:${s.edits.length}:${s.members.length}`;
    if (S.loadedSurfaces.get(s.id) !== key) {
      viewer.setSurface(s.id, await api.bin(`/api/surfaces/${s.id}/mesh`), s);
      S.loadedSurfaces.set(s.id, key);
      const c = S.contours.get(s.id);
      if (c) await loadContours(s.id, c.interval, c.major, c.labels);
    }
    viewer.setVisible('surface', s.id, s.visible);
  }

  // polylines
  for (const id of [...viewer.polylines.keys()]) viewer.removePolyline(id);
  for (const p of project.polylines) viewer.setPolyline(p.id, p.points, p.closed, { visible: p.visible, selected: S.selected?.id === p.id });

  // maps
  const mids = new Set(project.maps.map(m => m.id));
  for (const id of [...S.loadedMaps.keys()]) if (!mids.has(id)) { viewer.removeMap(id); S.loadedMaps.delete(id); }
  for (const m of project.maps) {
    if (!S.loadedMaps.has(m.id)) {
      const maxAbs = Math.max(Math.abs(m.volume.minDz), Math.abs(m.volume.maxDz), 0.05);
      const opts = { tolerance: 0.05, maxAbs, visible: m.visible };
      if (m.labels > 0) { opts.labels = await api.get(`/api/maps/${m.id}/labels`); opts.labelSpacing = labelSpacingOf(opts.labels, m.cell); }
      viewer.setMap(m.id, await api.bin(`/api/maps/${m.id}/grid`), opts);
      S.loadedMaps.set(m.id, opts);
    }
    viewer.setVisible('map', m.id, m.visible);
  }

  if (!S.fitted && project.bounds) { viewer.fit(project.bounds); S.fitted = true; resetClipBox(); }
  if (!project.bounds) S.fitted = false;
  applyColorMode();
  renderTree();
  updateInfo();
  if (S.tool) openTool(S.tool, true);
}

function updateInfo() {
  const pts = groups().reduce((a, g) => a + g.count, 0);
  const tris = surfaces().reduce((a, s) => a + s.triangles, 0);
  $('stInfo').textContent = t('Точек: {0} · Треугольников: {1}', fmtInt(pts), fmtInt(tris));
}

async function loadContours(surfaceId, interval, major, labels = true) {
  const r = await api.get(`/api/surfaces/${surfaceId}/contours?interval=${interval}&major=${major}`);
  viewer.setContours(surfaceId, r.lines, labels);
  S.contours.set(surfaceId, { interval, major, labels, count: r.count });
  return r;
}

// ------------------------------------------------------------------ color & legend
function visibleZRange() {
  let mn = Infinity, mx = -Infinity;
  for (const g of groups()) if (g.visible && g.count) { mn = Math.min(mn, g.zRange[0]); mx = Math.max(mx, g.zRange[1]); }
  if (!Number.isFinite(mn)) { mn = 0; mx = 10; }
  return [mn, mx];
}

function applyColorMode() {
  const [zMin, zMax] = visibleZRange();
  viewer.setPointColorMode(S.colorMode, { zMin, zMax, iMin: 0, iMax: 3500, devRange: S.devRange ?? 0.5 });
  viewer.setFilter(S.filter);
  viewer.setClip(S.clip);
  updateLegend();
}

function updateLegend() {
  const el = $('legend');
  el.innerHTML = '';
  const visMaps = maps().filter(m => m.visible);
  if (visMaps.length) {
    const m = visMaps[visMaps.length - 1];
    const opts = S.loadedMaps.get(m.id);
    if (opts) {
      el.append(h('div', { class: 'lt' }, m.kind === 'compare' ? 'Сравнение, dz (м)' : 'Выемка / насыпь, dz (м)'));
      const step = opts.maxAbs / CUTFILL_STEPS;
      for (let k = CUTFILL_STEPS; k >= 1; k--) {
        const c = cutFillColor(k * step, opts.tolerance, opts.maxAbs);
        el.append(h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: rgb(c) } }), `+${fmt(Math.max((k - 1) * step, opts.tolerance))} … +${fmt(k * step)}`));
      }
      el.append(h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: rgb(cutFillColor(0, opts.tolerance, opts.maxAbs)) } }), `±${fmt(opts.tolerance)} (допуск)`));
      for (let k = 1; k <= CUTFILL_STEPS; k++) {
        const c = cutFillColor(-k * step, opts.tolerance, opts.maxAbs);
        el.append(h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: rgb(c) } }), `−${fmt(Math.max((k - 1) * step, opts.tolerance))} … −${fmt(k * step)}`));
      }
      el.append(h('div', { class: 'note' }, 'Синий — насыпь, красный — выемка'));
      el.classList.remove('hidden');
      return;
    }
  }
  const anyCloud = groups().some(g => g.visible);
  if (!anyCloud) { el.classList.add('hidden'); return; }
  if (S.colorMode === 'elevation' || (S.colorMode === 'rgb' && !groups().some(g => g.visible && g.hasColor))) {
    const [a, b] = visibleZRange();
    el.append(h('div', { class: 'lt' }, 'Высота, м'), h('div', { class: 'bar', style: { background: 'linear-gradient(90deg,#1f40d9,#1accE6,#33cc40,#fae026,#e6331a)' } }),
      h('div', { class: 'ticks' }, h('span', {}, fmt(a + origin()[2], 1)), h('span', {}, fmt((a + b) / 2 + origin()[2], 1)), h('span', {}, fmt(b + origin()[2], 1))));
  } else if (S.colorMode === 'classification') {
    el.append(h('div', { class: 'lt' }, 'Классы'));
    const present = new Set(groups().filter(g => g.visible).flatMap(g => Object.keys(g.classes).map(Number)));
    for (const c of [...present].sort((a, b) => a - b))
      el.append(h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: rgb(CLASS_COLORS[c] || [0.7, 0.7, 0.7]) } }), S.project.classNames[c] || `Класс ${c}`));
  } else if (S.colorMode === 'deviation') {
    const r = S.devRange ?? 0.5;
    el.append(h('div', { class: 'lt' }, 'Отклонение от поверхности, м'), h('div', { class: 'bar', style: { background: 'linear-gradient(90deg,#264cf2,#f2f2f2,#f2261a)' } }),
      h('div', { class: 'ticks' }, h('span', {}, '−' + fmt(r)), h('span', {}, '0'), h('span', {}, '+' + fmt(r))), h('div', { class: 'note' }, 'Серый — вне поверхности'));
  } else if (S.colorMode === 'intensity') {
    el.append(h('div', { class: 'lt' }, 'Интенсивность'), h('div', { class: 'bar', style: { background: 'linear-gradient(90deg,#000,#fff)' } }), h('div', { class: 'ticks' }, h('span', {}, '0'), h('span', {}, '3500+')));
  } else if (S.colorMode === 'returns') {
    el.append(h('div', { class: 'lt' }, 'Номер отражения'),
      h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: '#f2cc33' } }), '1-е'),
      h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: '#33bff2' } }), '2-е'),
      h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: '#d94dd9' } }), '3-е и далее'));
  } else if (S.colorMode === 'uniform') {
    el.append(h('div', { class: 'lt' }, 'Группы'));
    for (const g of groups().filter(g => g.visible)) el.append(h('div', { class: 'li' }, h('span', { class: 'sw', style: { background: S.groupColors[g.id] } }), g.name));
  } else { el.classList.add('hidden'); return; }
  el.classList.remove('hidden');
}
const rgb = c => `rgb(${Math.round(c[0] * 255)},${Math.round(c[1] * 255)},${Math.round(c[2] * 255)})`;

// ------------------------------------------------------------------ tree
function renderTree() {
  const root = $('tree');
  root.innerHTML = '';
  const section = (title, items, render, addAction) => {
    const sec = h('div', { class: 'tree-section' },
      h('div', { class: 'tree-head' }, h('span', {}, title, ' ', h('span', { class: 'count' }, `(${items.length})`)),
        addAction ? h('button', { title: addAction.title, onclick: addAction.fn }, addAction.label) : null));
    if (!items.length) sec.append(h('div', { class: 'tree-empty' }, 'пусто'));
    for (const it of items) sec.append(render(it));
    root.append(sec);
  };
  const item = (type, obj, swatch, meta) => h('div', {
    class: 'tree-item' + (S.selected?.id === obj.id ? ' selected' : ''),
    onclick: () => select(type, obj.id),
    ondblclick: () => { if (type !== 'map') rename(type, obj); }
  },
    h('input', { type: 'checkbox', checked: obj.visible, onclick: e => e.stopPropagation(), onchange: e => setVisible(type, obj, e.target.checked) }),
    swatch ? h('span', { class: 'swatch', style: { background: swatch } }) : null,
    h('span', { class: 'name', title: obj.name }, obj.name),
    h('span', { class: 'meta' }, meta));
  section('Облака точек', groups(), g => item('cloud', g, S.groupColors[g.id], fmtCompact(g.count) + (g.selected ? ` · ✓${fmtCompact(g.selected)}` : '')),
    { label: '+ импорт', title: 'Импорт файлов', fn: () => importDialog() });
  section('Поверхности', surfaces(), s => item('surface', s, null, t('{0} · {1}', KIND_SHORT[s.kind], fmtCompact(s.triangles))),
    { label: '+ создать', title: 'Создать поверхность', fn: () => openTool('createSurface') });
  section('Полилинии и границы', polylines(), p => item('polyline', p, '#ffd23f', `${p.points.length} верш.`),
    { label: '+ рисовать', title: 'Нарисовать полигон', fn: () => setMode('draw') });
  section('Карты', maps(), m => item('map', m, m.kind === 'compare' ? '#82b1ff' : '#ff8a80', m.kind === 'compare' ? 'сравн.' : 'выем./нас.'), null);
}
const fmtCompact = n => n >= 1e6 ? t('{0} млн', (n / 1e6).toLocaleString(locale(), { maximumFractionDigits: 1 })) : n >= 1e3 ? t('{0} тыс', Math.round(n / 1e3)) : String(n);

function select(type, id) {
  S.selected = { type, id };
  renderTree();
  for (const p of polylines()) viewer.setPolyline(p.id, p.points, p.closed, { visible: p.visible, selected: p.id === id });
  openTool('properties');
}

async function setVisible(type, obj, v) {
  obj.visible = v;
  viewer.setVisible(type, obj.id, v);
  const ep = { cloud: 'clouds', surface: 'surfaces', polyline: 'polylines', map: 'maps' }[type];
  await api.post(`/api/${ep}/${obj.id}/visible`, { visible: v });
  updateLegend();
}

async function rename(type, obj) {
  const name = await prompt('Переименовать', 'Новое имя:', obj.name);
  if (!name) return;
  const ep = { cloud: 'clouds', surface: 'surfaces', polyline: 'polylines' }[type];
  await run('Переименование…', async () => refresh(await api.post(`/api/${ep}/${obj.id}/rename`, { name })));
}

// ------------------------------------------------------------------ panels
const panelHost = $('panel');
function panel(title, ...content) {
  panelHost.innerHTML = '';
  panelHost.append(h('div', { class: 'panel-head' }, h('h2', {}, title), h('button', { class: 'close', title: 'Закрыть', onclick: () => openTool('welcome') }, '✕')),
    h('div', { class: 'panel-body' }, ...content));
}

const field = (label, input) => h('div', { class: 'field' }, h('label', {}, label), input);
const num = (value, step = 'any', attrs = {}) => h('input', { type: 'number', value, step, ...attrs });
const sel = (options, value) => h('select', {}, options.map(([v, l]) => h('option', { value: v, selected: v === value ? true : undefined }, l)));
const check = (label, checked, onchange) => h('label', { class: 'check' }, h('input', { type: 'checkbox', checked, onchange }), label);
const surfaceOptions = (filter = () => true) => surfaces().filter(filter).map(s => [s.id, s.name]);
const polyOptions = (withNone = true) => [...(withNone ? [['', '— нет —']] : []), ...closedPolys().map(p => [p.id, p.name])];
const tabs = (items, active, onpick) => h('div', { class: 'tabs' }, items.map(([k, l]) => h('button', { class: 'btn small' + (k === active ? ' active' : ''), onclick: () => onpick(k) }, l)));

const TOOLS = {};
function openTool(name, keep = false) {
  if (!keep && S.selected?.type === 'surface' && findSurface(S.selected.id)) {
    S.editSurface = S.contourSurface = S.volSurface = S.selected.id;
  }
  S.tool = name;
  const fn = TOOLS[name] || TOOLS.welcome;
  const scroll = panelHost.scrollTop;
  fn();
  if (keep) panelHost.scrollTop = scroll;
}

TOOLS.welcome = () => {
  panel('TerraSurvey',
    h('div', { class: 'welcome' },
      h('h2', {}, 'Поверхности, объёмы и облака точек'),
      h('p', { class: 'note' }, 'Импортируйте LAS/LAZ, XYZ/CSV/TXT, PLY, OBJ или LandXML (меню «Файл» или перетащите файлы в окно), либо откройте демо-проект.'),
      h('button', { class: 'btn primary wide', onclick: openDemo }, 'Открыть демо-проект'),
      h('button', { class: 'btn wide', onclick: () => importDialog() }, 'Импорт файлов…'),
      h('h3', {}, 'Управление'),
      h('ul', {},
        h('li', {}, 'ЛКМ — вращение, ПКМ/Shift+ЛКМ — сдвиг, колесо — масштаб'),
        h('li', {}, '1–4 — виды, O — орто, F — показать всё'),
        h('li', {}, 'L — лассо (Shift — добавить, Ctrl — вычесть)'),
        h('li', {}, 'P — полигон (двойной клик/Enter — завершить)'),
        h('li', {}, 'C — обрезка вкл/выкл, R — сброс обрезки, Esc — отмена'))));
};

TOOLS.properties = () => {
  const s = S.selected;
  if (!s) return TOOLS.welcome();
  if (s.type === 'cloud') {
    const g = findGroup(s.id); if (!g) return TOOLS.welcome();
    const o = origin();
    panel('Группа облака точек',
      h('div', { class: 'big' }, g.name),
      h('div', { class: 'kv' },
        h('span', {}, 'Точек'), h('span', {}, fmtInt(g.count)),
        h('span', {}, 'Выделено'), h('span', {}, fmtInt(g.selected)),
        h('span', {}, 'Отметки'), h('span', {}, `${fmt(g.zRange[0] + o[2])} … ${fmt(g.zRange[1] + o[2])}`),
        h('span', {}, 'RGB / интенсивность'), h('span', {}, `${g.hasColor ? 'да' : 'нет'} / ${g.hasIntensity ? 'да' : 'нет'}`),
        g.hasDeviation ? [h('span', {}, 'Сравнение с'), h('span', {}, g.deviationSurface)] : null,
        g.source ? [h('span', {}, 'Источник'), h('span', { title: g.source }, g.source.split(/[\\/]/).pop())] : null),
      h('h3', {}, 'Классы'),
      h('table', { class: 't' }, h('tr', {}, h('th', {}, 'Класс'), h('th', {}, 'Точек')),
        Object.entries(g.classes).map(([c, n]) => h('tr', {}, h('td', {}, S.project.classNames[c] || c), h('td', {}, fmtInt(n))))),
      h('h3', {}, 'Действия'),
      h('div', { class: 'row' },
        h('button', { class: 'btn', onclick: () => rename('cloud', g) }, 'Переименовать'),
        h('button', { class: 'btn', onclick: () => openTool('clean') }, 'Очистка'),
        h('button', { class: 'btn', onclick: () => openTool('newGroup') }, 'Новая группа')),
      h('div', { class: 'row' },
        h('span', { class: 'note' }, 'Экспорт:'),
        ['las', 'ply', 'xyz'].map(f => h('button', { class: 'btn small', onclick: () => api.download(`/api/clouds/${g.id}/export?format=${f}`) }, f.toUpperCase()))),
      h('button', { class: 'btn danger wide', onclick: () => deleteItem('cloud', g) }, 'Удалить группу'));
  } else if (s.type === 'surface') {
    const sf = findSurface(s.id); if (!sf) return TOOLS.welcome();
    const o = origin();
    panel('Поверхность',
      h('div', { class: 'big' }, sf.name),
      h('div', { class: 'kv' },
        h('span', {}, 'Тип'), h('span', {}, KIND_NAMES[sf.kind]),
        h('span', {}, 'Треугольников'), h('span', {}, fmtInt(sf.triangles)),
        h('span', {}, 'Вершин'), h('span', {}, fmtInt(sf.vertices)),
        h('span', {}, 'Площадь в плане'), h('span', {}, t('{0} м²', fmt(sf.area2D))),
        h('span', {}, 'Площадь поверхности'), h('span', {}, t('{0} м²', fmt(sf.area3D))),
        h('span', {}, 'Отметки'), h('span', {}, `${fmt(sf.zRange[0] + o[2])} … ${fmt(sf.zRange[1] + o[2])}`),
        h('span', {}, 'Объектов / операций'), h('span', {}, `${sf.members.length} / ${sf.edits.length}`)),
      h('h3', {}, 'Действия'),
      h('div', { class: 'row' },
        h('button', { class: 'btn', onclick: () => { S.editSurface = sf.id; openTool('editSurface'); } }, 'Редактировать'),
        h('button', { class: 'btn', onclick: () => { S.contourSurface = sf.id; openTool('contours'); } }, 'Контуры'),
        h('button', { class: 'btn', onclick: () => { S.volSurface = sf.id; openTool('volumes'); } }, 'Объём')),
      h('div', { class: 'row' }, h('button', { class: 'btn', onclick: () => rename('surface', sf) }, 'Переименовать')),
      h('div', { class: 'row' },
        h('span', { class: 'note' }, 'Экспорт:'),
        [['landxml', 'LandXML'], ['obj', 'OBJ'], ['ply', 'PLY'], ['dxf', 'DXF']].map(([f, l]) => h('button', { class: 'btn small', onclick: () => api.download(`/api/surfaces/${sf.id}/export?format=${f}`) }, l))),
      h('button', { class: 'btn danger wide', onclick: () => deleteItem('surface', sf) }, 'Удалить поверхность'));
  } else if (s.type === 'polyline') {
    const p = polylines().find(x => x.id === s.id); if (!p) return TOOLS.welcome();
    const pts = p.points.map(toWorld);
    let per = 0; for (let i = 0; i < pts.length - (p.closed ? 0 : 1); i++) { const a = pts[i], b = pts[(i + 1) % pts.length]; per += Math.hypot(b[0] - a[0], b[1] - a[1]); }
    let area = 0; for (let i = 0, j = pts.length - 1; i < pts.length; j = i++) area += pts[j][0] * pts[i][1] - pts[i][0] * pts[j][1];
    panel('Полилиния',
      h('div', { class: 'big' }, p.name),
      h('div', { class: 'kv' }, h('span', {}, 'Вершин'), h('span', {}, p.points.length), h('span', {}, p.closed ? 'Периметр' : 'Длина'), h('span', {}, t('{0} м', fmt(per))),
        p.closed ? [h('span', {}, 'Площадь'), h('span', {}, t('{0} м²', fmt(Math.abs(area / 2))))] : null),
      h('h3', {}, 'Вершины (мировые координаты)'),
      h('div', { class: 'list' }, h('table', { class: 't' }, pts.map((v, i) => h('tr', {}, h('td', {}, i + 1), h('td', {}, fmt(v[0], 3)), h('td', {}, fmt(v[1], 3)), h('td', {}, fmt(v[2], 3)))))),
      h('div', { class: 'row' }, h('button', { class: 'btn', onclick: () => rename('polyline', p) }, 'Переименовать')),
      h('button', { class: 'btn danger wide', onclick: () => deleteItem('polyline', p) }, 'Удалить полилинию'));
  } else if (s.type === 'map') {
    const m = maps().find(x => x.id === s.id); if (!m) return TOOLS.welcome();
    panel('Карта', h('div', { class: 'big' }, m.name), volumeCard(m.name, m.volume),
      h('div', { class: 'kv' }, h('span', {}, 'Сетка'), h('span', {}, `${m.nx} × ${m.ny}, ячейка ${fmt(m.cell)} м`), m.labels ? [h('span', {}, 'Подписей'), h('span', {}, m.labels)] : null),
      h('button', { class: 'btn danger wide', onclick: () => deleteItem('map', m) }, 'Удалить карту'));
  }
};

async function deleteItem(type, obj) {
  if (!await confirmBox('Удаление', `Удалить «${obj.name}»?`)) return;
  const ep = { cloud: 'clouds', surface: 'surfaces', polyline: 'polylines', map: 'maps' }[type];
  await run('Удаление…', async () => { const p = await api.del(`/api/${ep}/${obj.id}`); S.selected = null; S.tool = 'welcome'; await refresh(p); });
}

// ---------- Surfaces: create
TOOLS.createSurface = () => {
  const st = S.createSurface ??= { kind: 'Tin' };
  const kindSel = sel(Object.entries(KIND_NAMES), st.kind);
  kindSel.onchange = () => { st.kind = kindSel.value; openTool('createSurface', true); };
  const name = h('input', { type: 'text', value: st.name || t(KIND_NAMES[st.kind]) });
  const groupChecks = groups().map(g => ({ g, cb: h('input', { type: 'checkbox', checked: g.visible }) }));
  const lineChecks = polylines().map(p => ({ p, cb: h('input', { type: 'checkbox' }) }));
  const meshSel = sel((S.project?.meshes || []).map(m => [m.id, m.name]), null);
  const o = { cell: num(st.kind === 'Tin' ? 0.5 : st.kind === 'Dsm' ? 0.5 : 1, 0.05), power: num(2, 0.5), neigh: num(8, 1), radius: num(5, 0.5),
    useCls: h('input', { type: 'checkbox', checked: true }), gCell: num(1, 0.1), gWin: num(24, 1), gSlope: num(0.25, 0.05), gTol: num(0.35, 0.05),
    retri: h('input', { type: 'checkbox' }), step: num(1, 0.1) };
  const isMesh = st.kind === 'Mesh3D';
  panel('Создание поверхности',
    field('Тип', kindSel),
    field('Имя', name),
    h('p', { class: 'note' }, {
      Tin: 'TIN (триангуляция Делоне) по точкам облака и линиям. Ячейка прореживания оставляет самую низкую точку в ячейке (0 — все точки).',
      Interpolated: 'Регулярная сетка, значения по обратным расстояниям (IDW) из ближайших точек.',
      Mesh3D: 'Поверхность из импортированной 3D-модели (OBJ, PLY с гранями, LandXML).',
      Dsm: 'ЦММ — верхняя поверхность местности с объектами (максимум в ячейке).',
      Dtm: 'ЦМР — рельеф без объектов: точки земли по классу 2 или морфологический фильтр.'
    }[st.kind]),
    isMesh ? [h('h3', {}, '3D-модель'), (S.project?.meshes?.length ? meshSel : h('div', { class: 'note' }, 'Нет импортированных моделей')), field('Ретриангуляция 2.5D', o.retri)]
      : [h('h3', {}, 'Объекты: группы облаков'), h('div', { class: 'list' }, groupChecks.length ? groupChecks.map(({ g, cb }) => h('label', { class: 'check' }, cb, g.name, h('span', { class: 'note' }, ' ' + fmtCompact(g.count)))) : h('div', { class: 'note' }, 'нет групп')),
        h('h3', {}, 'Структурные линии'), h('div', { class: 'list' }, lineChecks.length ? lineChecks.map(({ p, cb }) => h('label', { class: 'check' }, cb, p.name)) : h('div', { class: 'note' }, 'нет полилиний')),
        h('h3', {}, 'Параметры'),
        field(st.kind === 'Tin' || st.kind === 'Dtm' ? 'Прореживание, м' : 'Размер ячейки, м', o.cell),
        st.kind === 'Interpolated' ? [field('Степень IDW', o.power), field('Соседей', o.neigh), field('Радиус поиска, м', o.radius)] : null,
        st.kind === 'Dtm' ? [field('По классу 2 (если есть)', o.useCls), field('Ячейка фильтра, м', o.gCell), field('Макс. окно, м', o.gWin), field('Уклон', o.gSlope), field('Допуск, м', o.gTol)] : null,
        field('Шаг по линиям, м', o.step)],
    h('button', {
      class: 'btn primary wide', onclick: () => run('Построение поверхности…', async () => {
        const members = isMesh ? (meshSel.value ? [{ kind: 'Mesh', refId: meshSel.value }] : [])
          : [...groupChecks.filter(x => x.cb.checked).map(x => ({ kind: 'PointGroup', refId: x.g.id })), ...lineChecks.filter(x => x.cb.checked).map(x => ({ kind: 'Breakline', refId: x.p.id }))];
        if (!members.length) throw new Error('Выберите хотя бы один объект');
        const options = { cellSize: +o.cell.value, idwPower: +o.power.value, idwNeighbours: +o.neigh.value, idwRadius: +o.radius.value, useClassification: o.useCls.checked, excludeNoise: true,
          breaklineStep: +o.step.value, retriangulateMesh: o.retri.checked, ground: { cell: +o.gCell.value, maxWindow: +o.gWin.value, slope: +o.gSlope.value, initialDh: 0.3, maxDh: 4, finalTolerance: +o.gTol.value } };
        const r = await api.post('/api/surfaces', { name: name.value || t(KIND_NAMES[st.kind]), kind: st.kind, members, options });
        await refresh(r.project);
        msg('Поверхность построена', 'ok');
        select('surface', r.id);
      })
    }, 'Создать поверхность'));
};

// ---------- Surfaces: edit (objects, cutout, trim, delete, fill)
TOOLS.editSurface = () => {
  if (!surfaces().length) return panel('Редактирование поверхности', h('p', { class: 'note' }, 'Сначала создайте поверхность.'));
  S.editSurface = findSurface(S.editSurface)?.id || surfaces()[0].id;
  const sf = findSurface(S.editSurface);
  const sSel = sel(surfaceOptions(), sf.id);
  sSel.onchange = () => { S.editSurface = sSel.value; openTool('editSurface'); };
  const nameOf = m => m.kind === 'PointGroup' ? findGroup(m.refId)?.name : m.kind === 'Breakline' ? polylines().find(p => p.id === m.refId)?.name : (S.project.meshes.find(x => x.id === m.refId)?.name);
  const kindOf = { PointGroup: 'облако', Breakline: 'линия', Mesh: 'модель' };
  const addables = [...groups().filter(g => !sf.members.some(m => m.refId === g.id)).map(g => ['PointGroup:' + g.id, t('Облако: {0}', g.name)]),
    ...polylines().filter(p => !sf.members.some(m => m.refId === p.id)).map(p => ['Breakline:' + p.id, t('Линия: {0}', p.name)])];
  const addSel = sel(addables, null);
  const polySel = () => sel(polyOptions(false), null);
  const cutSel = polySel(), trimSel = polySel(), delSel = polySel();
  const cutFill = h('input', { type: 'checkbox' });
  const maxEdge = num(10, 0.5), maxHole = num(0, 1);
  const edit = (body, text) => run(text, async () => { await refresh(await api.post(`/api/surfaces/${sf.id}/edits`, body)); msg('Готово', 'ok'); });
  const needPoly = s => { if (!s.value) throw new Error('Нет замкнутых полигонов — нарисуйте границу (P)'); return s.value; };
  panel('Редактирование поверхности',
    field('Поверхность', sSel),
    h('div', { class: 'note' }, `${KIND_NAMES[sf.kind]} · ${fmtInt(sf.triangles)} треугольников`),
    h('h3', {}, 'Объекты поверхности (добавление / удаление)'),
    h('ul', { class: 'edits' }, sf.members.map(m => h('li', {}, h('span', {}, `${nameOf(m) ?? m.refId} `, h('span', { class: 'note' }, kindOf[m.kind])),
      h('button', { class: 'btn small danger', onclick: () => run('Перестроение…', async () => refresh(await api.post(`/api/surfaces/${sf.id}/members/remove`, { kind: m.kind, refId: m.refId }))) }, 'Удалить')))),
    sf.kind !== 'Mesh3D' ? h('div', { class: 'row' }, addSel, h('button', {
      class: 'btn', onclick: () => run('Перестроение…', async () => {
        if (!addSel.value) throw new Error('Нечего добавить');
        const [kind, refId] = addSel.value.split(':');
        await refresh(await api.post(`/api/surfaces/${sf.id}/members/add`, { kind, refId }));
      })
    }, 'Добавить')) : null,
    h('h3', {}, 'Вырезка объектов'),
    h('div', { class: 'row' }, cutSel, h('label', { class: 'check' }, cutFill, 'с заполнением'),
      h('button', { class: 'btn', onclick: () => edit({ kind: cutFill.checked ? 'CutoutAndFill' : 'Cutout', polylineId: needPoly(cutSel) }, 'Вырезка…') }, 'Вырезать')),
    h('div', { class: 'note' }, 'Удаляет треугольники внутри полигона (здания, техника). «С заполнением» — перекрывает дыру по краю.'),
    h('h3', {}, 'Обрезка'),
    h('div', { class: 'row' }, trimSel, h('button', { class: 'btn', onclick: () => edit({ kind: 'Trim', polylineId: needPoly(trimSel) }, 'Обрезка…') }, 'Обрезать по границе')),
    h('h3', {}, 'Удаление'),
    h('div', { class: 'row' }, h('span', { class: 'note' }, 'Рёбра длиннее, м'), maxEdge, h('button', { class: 'btn', onclick: () => edit({ kind: 'DeleteLongEdges', value: +maxEdge.value }, 'Удаление…') }, 'Удалить по краю')),
    h('div', { class: 'row' }, delSel, h('button', { class: 'btn', onclick: () => edit({ kind: 'DeleteInside', polylineId: needPoly(delSel) }, 'Удаление…') }, 'Удалить в полигоне')),
    h('h3', {}, 'Заполнение пустот'),
    h('div', { class: 'row' }, h('span', { class: 'note' }, 'Макс. площадь, м² (0 — все)'), maxHole, h('button', { class: 'btn', onclick: () => edit({ kind: 'FillHoles', value: +maxHole.value }, 'Заполнение…') }, 'Заполнить')),
    h('h3', {}, 'История операций'),
    sf.edits.length ? h('ul', { class: 'edits' }, sf.edits.map((e, i) => h('li', {},
      h('span', {}, `${i + 1}. ${EDIT_NAMES[e.kind]}${e.polylineId ? ' — ' + (polylines().find(p => p.id === e.polylineId)?.name ?? '?') : e.value ? ' — ' + e.value : ''}`),
      h('button', { class: 'btn small', title: 'Отменить операцию', onclick: () => run('Перестроение…', async () => refresh(await api.del(`/api/surfaces/${sf.id}/edits/${i}`))) }, '↶')))) : h('div', { class: 'note' }, 'операций нет'));
};

// ---------- Contours
TOOLS.contours = () => {
  if (!surfaces().length) return panel('Контуры', h('p', { class: 'note' }, 'Сначала создайте поверхность.'));
  S.contourSurface = findSurface(S.contourSurface)?.id || surfaces()[0].id;
  const cur = S.contours.get(S.contourSurface);
  const sSel = sel(surfaceOptions(), S.contourSurface);
  sSel.onchange = () => { S.contourSurface = sSel.value; openTool('contours'); };
  const interval = num(cur?.interval ?? 0.5, 0.1), major = num(cur?.major ?? 5, 1), labels = h('input', { type: 'checkbox', checked: cur?.labels ?? true });
  panel('Контуры (горизонтали)',
    field('Поверхность', sSel), field('Интервал, м', interval), field('Утолщённая — каждая', major), field('Подписи', labels),
    cur ? h('div', { class: 'note' }, `Построено линий: ${cur.count}`) : null,
    h('button', { class: 'btn primary wide', onclick: () => run('Построение горизонталей…', async () => { const r = await loadContours(S.contourSurface, +interval.value, +major.value, labels.checked); msg(`Горизонталей: ${r.count}`, 'ok'); openTool('contours', true); }) }, 'Построить'),
    h('div', { class: 'row' },
      h('button', { class: 'btn', onclick: () => { viewer.clearContours(S.contourSurface); S.contours.delete(S.contourSurface); openTool('contours', true); } }, 'Скрыть'),
      h('button', { class: 'btn', onclick: () => api.download(`/api/surfaces/${S.contourSurface}/export?format=contours-dxf&interval=${interval.value}&major=${major.value}`) }, 'Экспорт DXF')));
};

// ---------- Volumes
function volumeCard(title, r) {
  return h('div', { class: 'result' }, h('div', { class: 'title' }, title),
    h('div', { class: 'kv' },
      h('span', {}, 'Выемка'), h('span', { class: 'cut big' }, t('{0} м³', fmt(r.cut))),
      h('span', {}, 'Насыпь'), h('span', { class: 'fill big' }, t('{0} м³', fmt(r.fill))),
      h('span', {}, 'Баланс (насыпь − выемка)'), h('span', {}, t('{0} м³', fmt(r.net))),
      h('span', {}, 'Площадь выемки / насыпи'), h('span', {}, `${fmt(r.cutArea, 1)} / ${fmt(r.fillArea, 1)} м²`),
      h('span', {}, 'Площадь расчёта'), h('span', {}, t('{0} м²', fmt(r.area, 1))),
      r.baseElevation != null ? [h('span', {}, 'Отметка основания'), h('span', {}, fmt(r.baseElevation, 3))] : null,
      h('span', {}, 'dz мин / макс'), h('span', {}, `${fmt(r.minDz)} / ${fmt(r.maxDz)}`),
      h('span', {}, 'Метод'), h('span', {}, r.method)),
    r.description ? h('div', { class: 'note' }, r.description) : null);
}

TOOLS.volumes = () => {
  if (!surfaces().length) return panel('Вычисление объёмов', h('p', { class: 'note' }, 'Сначала создайте поверхность.'));
  const st = S.vol ??= { type: 'stockpile' };
  S.volSurface = findSurface(S.volSurface)?.id || surfaces()[0].id;
  const sSel = sel(surfaceOptions(), S.volSurface); sSel.onchange = () => S.volSurface = sSel.value;
  const s2Sel = sel(surfaceOptions(), st.s2 && findSurface(st.s2) ? st.s2 : surfaces()[surfaces().length > 1 ? 1 : 0].id); s2Sel.onchange = () => st.s2 = s2Sel.value;
  const bSel = sel(polyOptions(), st.boundary || ''); bSel.onchange = () => st.boundary = bSel.value;
  const base = sel([['PerimeterPlane', 'Плоскость по периметру (МНК)'], ['PerimeterMin', 'Минимальная отметка периметра'], ['PerimeterMean', 'Средняя отметка периметра']], st.base || 'PerimeterPlane');
  base.onchange = () => st.base = base.value;
  const zmid = findSurface(S.volSurface) ? (findSurface(S.volSurface).zRange[0] + findSurface(S.volSurface).zRange[1]) / 2 + origin()[2] : 0;
  const elev = num(st.elev ?? zmid.toFixed(2), 0.01); elev.onchange = () => st.elev = elev.value;
  const cell = num(st.cell ?? 0.5, 0.1); cell.onchange = () => st.cell = cell.value;
  const pickInfo = h('div', { class: 'note' }, st.point ? `Точка: ${toWorld(st.point).map(v => fmt(v, 3)).join('; ')}` : 'Точка не выбрана');
  panel('Вычисление объёмов',
    tabs([['stockpile', 'Насыпь'], ['point', 'К точке'], ['elevation', 'К высоте'], ['surfaces', 'Между пов.']], st.type, k => { st.type = k; openTool('volumes', true); }),
    field(st.type === 'surfaces' ? 'Исходная (до)' : 'Поверхность', sSel),
    st.type === 'surfaces' ? [field('Конечная (после)', s2Sel), field('Ячейка сетки, м', cell)] : null,
    st.type === 'stockpile' ? field('Основание', base) : null,
    st.type === 'elevation' ? field('Отметка, м', elev) : null,
    st.type === 'point' ? [pickInfo, h('button', {
      class: 'btn', onclick: () => startPick(p => { st.point = p; openTool('volumes', true); }, 'Щёлкните точку на поверхности')
    }, '⌖ Выбрать точку в сцене')] : null,
    field('Граница (необяз.)', bSel),
    h('button', {
      class: 'btn primary wide', onclick: () => run('Вычисление объёма…', async () => {
        const body = { type: st.type, surfaceId: sSel.value, boundaryId: bSel.value || null, baseMode: base.value, elevation: +elev.value, cellSize: +cell.value, surface2Id: s2Sel.value };
        if (st.type === 'point') { if (!st.point) throw new Error('Выберите точку'); body.point = st.point; }
        const r = await api.post('/api/volumes', body);
        S.volumes.unshift({ ...r, at: new Date().toLocaleTimeString(locale()) });
        openTool('volumes', true);
      })
    }, 'Вычислить'),
    S.volumes.length ? [h('h3', {}, 'Результаты'), S.volumes.map(v => volumeCard(`${v.title} · ${v.at}`, v.result)),
      h('div', { class: 'row' }, h('button', { class: 'btn', onclick: exportVolumesCsv }, 'Экспорт CSV'), h('button', { class: 'btn', onclick: () => { S.volumes = []; openTool('volumes', true); } }, 'Очистить'))] : null);
};

function exportVolumesCsv() {
  const ru = lang() === 'ru', sep = ru ? ';' : ',';
  const rows = [['Расчёт', 'Время', 'Метод', 'Выемка, м3', 'Насыпь, м3', 'Баланс, м3', 'Площадь выемки, м2', 'Площадь насыпи, м2', 'Площадь, м2', 'Отметка основания'].map(x => t(x))];
  for (const v of S.volumes) { const r = v.result; rows.push([tr(v.title), v.at, tr(r.method), r.cut, r.fill, r.net, r.cutArea, r.fillArea, r.area, r.baseElevation ?? '']); }
  const cell = c => typeof c === 'number' ? (ru ? c.toFixed(3).replace('.', ',') : c.toFixed(3)) : `"${String(c).replace(/"/g, '""')}"`;
  const csv = '\ufeff' + rows.map(r => r.map(cell).join(sep)).join('\r\n');
  const a = h('a', { href: URL.createObjectURL(new Blob([csv], { type: 'text/csv' })), download: t('Объёмы.csv') });
  document.body.append(a); a.click(); a.remove();
}

// ---------- Cut/fill maps & comparison maps
function mapPanel(kind) {
  const isCompare = kind === 'compare';
  const st = S[kind] ??= { mode: 'surfaces' };
  if (!surfaces().length && !isCompare) return panel('Карта выемок и насыпей', h('p', { class: 'note' }, 'Сначала создайте поверхность.'));
  const sA = sel(surfaceOptions(), st.a && findSurface(st.a) ? st.a : surfaces()[0]?.id); sA.onchange = () => st.a = sA.value;
  const sB = sel(surfaceOptions(), st.b && findSurface(st.b) ? st.b : surfaces()[surfaces().length > 1 ? 1 : 0]?.id); sB.onchange = () => st.b = sB.value;
  const bSel = sel(polyOptions(), st.boundary || ''); bSel.onchange = () => st.boundary = bSel.value;
  const elev = num(st.elev ?? (surfaces()[0] ? ((surfaces()[0].zRange[0] + surfaces()[0].zRange[1]) / 2 + origin()[2]).toFixed(2) : 0), 0.01); elev.onchange = () => st.elev = elev.value;
  const cell = num(st.cell ?? 1, 0.1), spacing = num(st.spacing ?? 10, 1), tol = num(st.tol ?? 0.05, 0.01);
  const gSel = sel(groups().map(g => [g.id, g.name]), st.g && findGroup(st.g) ? st.g : groups()[0]?.id); gSel.onchange = () => st.g = gSel.value;
  const devR = num(S.devRange ?? 0.5, 0.05), devTol = num(st.devTol ?? 0.05, 0.01);
  const lastMap = maps().filter(m => m.kind === (isCompare ? 'compare' : 'cutfill')).slice(-1)[0];
  const modes = isCompare ? [['surfaces', 'Поверхность ↔ поверхность'], ['cloud', 'Облако ↔ поверхность']] : [['surfaces', 'Между поверхностями'], ['elevation', 'К проектной отметке']];
  const build = () => run('Построение карты…', async () => {
    st.cell = cell.value; st.spacing = spacing.value; st.tol = tol.value;
    if (st.mode === 'cloud') {
      st.devTol = devTol.value; S.devRange = +devR.value;
      const r = await api.post('/api/compare/cloud', { groupId: gSel.value, surfaceId: sA.value, tolerance: +devTol.value });
      S.lastDevStats = r.stats;
      S.loadedClouds.delete(gSel.value);
      S.colorMode = 'deviation'; $('colorMode').value = 'deviation';
      await refresh(r.project);
      openTool(kind, true);
      return;
    }
    const r = await api.post('/api/maps/cutfill', { mode: st.mode, initialId: sA.value, finalId: sB.value, elevation: +elev.value, boundaryId: bSel.value || null, cellSize: +cell.value, labels: isCompare, labelSpacing: +spacing.value });
    for (const m of maps()) if (m.visible) { m.visible = false; viewer.setVisible('map', m.id, false); api.post(`/api/maps/${m.id}/visible`, { visible: false }); }
    await refresh(r.project);
    const opts = S.loadedMaps.get(r.id);
    if (opts && +tol.value !== opts.tolerance) { S.loadedMaps.delete(r.id); viewer.removeMap(r.id); }
    S.mapTolerance = +tol.value;
    await reloadMapWithTolerance(r.id, +tol.value);
    msg('Карта построена', 'ok');
    openTool(kind, true);
  });
  panel(isCompare ? 'Сравнительная карта' : 'Карта выемок и насыпей',
    tabs(modes, st.mode, m => { st.mode = m; openTool(kind, true); }),
    st.mode === 'cloud' ? [field('Облако', gSel), field('Поверхность', sA), field('Допуск, м', devTol), field('Диапазон цвета ±, м', devR)]
      : [field(st.mode === 'elevation' ? 'Поверхность' : 'Исходная (до)', sA),
        st.mode === 'elevation' ? field('Проектная отметка', elev) : field('Конечная (после)', sB),
        field('Граница', bSel), field('Ячейка, м', cell), field('Допуск (нейтр.), м', tol),
        isCompare ? field('Шаг подписей, м', spacing) : null],
    h('button', { class: 'btn primary wide', onclick: build }, isCompare ? 'Построить сравнение' : 'Построить карту'),
    st.mode === 'cloud' && S.lastDevStats ? devStatsView(S.lastDevStats) : null,
    st.mode !== 'cloud' && lastMap ? volumeCard(lastMap.name, lastMap.volume) : null,
    h('p', { class: 'note' }, isCompare ? 'Сравнение показывает разность высот dz = конечная − исходная цветом и подписями по сетке; для облака — отклонение каждой точки от поверхности.'
      : 'Синий — насыпь (поверхность ниже проекта / выросла), красный — выемка. Легенда — в левом нижнем углу.'));
}

function devStatsView(s) {
  const mx = Math.max(...s.histogram, 1);
  return h('div', { class: 'result' }, h('div', { class: 'title' }, 'Статистика отклонений'),
    h('div', { class: 'kv' },
      h('span', {}, 'Точек на поверхности'), h('span', {}, fmtInt(s.count)), h('span', {}, 'Вне поверхности'), h('span', {}, fmtInt(s.outside)),
      h('span', {}, 'Среднее'), h('span', {}, t('{0} м', fmt(s.mean, 3))), h('span', {}, 'СКО'), h('span', {}, t('{0} м', fmt(s.std, 3))),
      h('span', {}, 'RMS'), h('span', {}, t('{0} м', fmt(s.rms, 3))), h('span', {}, 'Мин / макс'), h('span', {}, `${fmt(s.min)} / ${fmt(s.max)}`),
      h('span', {}, `В допуске ±${fmt(s.tolerance)}`), h('span', {}, fmt(s.withinTolerancePct, 1) + ' %')),
    h('div', { class: 'hist' }, s.histogram.map(v => h('div', { style: { height: (v / mx * 100) + '%' }, title: v }))),
    h('div', { class: 'ticks', style: { display: 'flex', justifyContent: 'space-between' } }, h('span', { class: 'note' }, fmt(s.histMin)), h('span', { class: 'note' }, fmt(s.histMin + s.histStep * s.histogram.length))));
}

async function reloadMapWithTolerance(id, tol) {
  const m = maps().find(x => x.id === id);
  if (!m) return;
  viewer.removeMap(id);
  const maxAbs = Math.max(Math.abs(m.volume.minDz), Math.abs(m.volume.maxDz), 0.05);
  const opts = { tolerance: tol, maxAbs, visible: m.visible };
  if (m.labels > 0) { opts.labels = await api.get(`/api/maps/${m.id}/labels`); opts.labelSpacing = labelSpacingOf(opts.labels, m.cell); }
  viewer.setMap(id, await api.bin(`/api/maps/${id}/grid`), opts);
  S.loadedMaps.set(id, opts);
  updateLegend();
}

function labelSpacingOf(labels, cell) {
  // smallest distance between neighbouring labels along X
  let best = Infinity;
  for (let i = 1; i < Math.min(labels.length, 200); i++) {
    const d = Math.abs(labels[i][0] - labels[i - 1][0]);
    if (d > cell * 0.5 && d < best && Math.abs(labels[i][1] - labels[i - 1][1]) < 1e-6) best = d;
  }
  return Number.isFinite(best) ? best : 10;
}

TOOLS.cutfill = () => mapPanel('cutfill');
TOOLS.compare = () => mapPanel('compare');

// ---------- Point clouds: new group
TOOLS.newGroup = () => {
  const st = S.ng ??= { mode: 'selection' };
  const checks = groups().map(g => ({ g, cb: h('input', { type: 'checkbox', checked: g.visible }) }));
  const name = h('input', { type: 'text', value: st.name || t('Новая группа') });
  const move = h('input', { type: 'checkbox', checked: st.move ?? true });
  const classSet = [...new Set(groups().flatMap(g => Object.keys(g.classes).map(Number)))].sort((a, b) => a - b);
  const classChecks = classSet.map(c => ({ c, cb: h('input', { type: 'checkbox' }) }));
  const selCount = groups().reduce((a, g) => a + g.selected, 0);
  panel('Новая группа облаков точек',
    field('Имя', name),
    h('h3', {}, 'Источник'),
    tabs([['selection', 'Выделение'], ['clip', 'Обрезка'], ['filter', 'Фильтр'], ['class', 'Классы'], ['all', 'Копия']], st.mode, m => { st.mode = m; st.name = name.value; openTool('newGroup', true); }),
    h('div', { class: 'note' }, {
      selection: `Точки, выделенные лассо (L). Сейчас выделено: ${fmtInt(selCount)}.`,
      clip: 'Точки внутри текущей зоны ограничения / плоскости / сечения.',
      filter: 'Точки, видимые с учётом обрезки и фильтров (классы, высоты, интенсивность).',
      class: 'Точки выбранных классов.',
      all: 'Полная копия выбранных групп (объединение).'
    }[st.mode]),
    st.mode === 'class' ? h('div', { class: 'list' }, classChecks.map(({ c, cb }) => h('label', { class: 'check' }, cb, S.project.classNames[c] || `Класс ${c}`))) : null,
    h('h3', {}, 'Из групп'),
    h('div', { class: 'list' }, checks.map(({ g, cb }) => h('label', { class: 'check' }, cb, g.name))),
    st.mode !== 'all' ? h('label', { class: 'check' }, move, 'Перенести точки (удалить из исходной группы)') : null,
    h('button', {
      class: 'btn primary wide', onclick: () => run('Создание группы…', async () => {
        const sourceIds = checks.filter(x => x.cb.checked).map(x => x.g.id);
        if (!sourceIds.length) throw new Error('Выберите исходные группы');
        const r = await api.post('/api/clouds/group', { name: name.value, sourceIds, mode: st.mode, move: move.checked, classes: classChecks.filter(x => x.cb.checked).map(x => x.c), clip: S.clip, filter: filterDto() });
        st.move = move.checked;
        await refresh(r.project);
        msg(`Создана группа: ${fmtInt(r.count)} точек`, 'ok');
      })
    }, 'Создать группу'));
};

// ---------- Point clouds: add / remove
TOOLS.addRemove = () => {
  const srcSel = sel(groups().map(g => [g.id, g.name]), null), dstSel = sel(groups().map(g => [g.id, g.name]), groups()[1]?.id);
  const delSel = sel(groups().map(g => [g.id, g.name]), null);
  panel('Добавление и удаление',
    h('h3', {}, 'Добавление'),
    h('button', { class: 'btn wide', onclick: () => importDialog() }, 'Импортировать облако (LAS/LAZ/XYZ/PLY…)'),
    h('div', { class: 'note' }, 'Добавить точки одной группы в другую (объединение):'),
    field('Группа', srcSel), field('Добавить в', dstSel),
    h('button', { class: 'btn wide', onclick: () => run('Объединение…', async () => { await refresh(await api.post(`/api/clouds/${srcSel.value}/merge`, { intoId: dstSel.value })); msg('Группы объединены', 'ok'); }) }, 'Объединить'),
    h('h3', {}, 'Удаление'),
    field('Группа', delSel),
    h('button', { class: 'btn danger wide', onclick: () => { const g = findGroup(delSel.value); if (g) deleteItem('cloud', g); } }, 'Удалить группу из проекта'));
};

// ---------- Point clouds: clean & reduce
TOOLS.clean = () => {
  const st = S.cl ??= { method: 'sor', red: 'voxel' };
  const gSel = sel(groups().map(g => [g.id, `${g.name} (${fmtCompact(g.count)})`]), S.selected?.type === 'cloud' ? S.selected.id : groups()[0]?.id);
  const k = num(10, 1), std = num(3, 0.1), radius = num(1, 0.1), minN = num(4, 1);
  const action = sel([['delete', 'Удалить'], ['classify', 'Присвоить класс 7 (шум)'], ['group', 'Вынести в отдельную группу']], 'delete');
  const voxel = num(0.25, 0.05), nth = num(2, 1), frac = num(0.5, 0.05), newGroup = h('input', { type: 'checkbox' });
  panel('Очистка и сокращение',
    field('Группа', gSel),
    h('h3', {}, 'Очистка (выбросы)'),
    tabs([['sor', 'Статистический (SOR)'], ['radius', 'Изолированные точки']], st.method, m => { st.method = m; openTool('clean', true); }),
    st.method === 'sor' ? [field('Соседей k', k), field('Порог, σ', std)] : [field('Радиус, м', radius), field('Мин. соседей', minN)],
    field('Действие', action),
    h('button', {
      class: 'btn primary wide', onclick: () => run('Поиск выбросов…', async () => {
        const r = await api.post(`/api/clouds/${gSel.value}/clean`, { method: st.method, k: +k.value, std: +std.value, radius: +radius.value, minNeighbors: +minN.value, action: action.value });
        await refresh(r.project); msg(`Найдено выбросов: ${fmtInt(r.outliers)}`, 'ok');
      })
    }, 'Очистить'),
    h('h3', {}, 'Сокращение (прореживание)'),
    tabs([['voxel', 'Воксели'], ['nth', 'Каждая N-я'], ['random', 'Случайно']], st.red, m => { st.red = m; openTool('clean', true); }),
    st.red === 'voxel' ? field('Размер вокселя, м', voxel) : st.red === 'nth' ? field('Шаг N', nth) : field('Оставить долю', frac),
    h('label', { class: 'check' }, newGroup, 'Результат — в новую группу'),
    h('button', {
      class: 'btn primary wide', onclick: () => run('Прореживание…', async () => {
        const r = await api.post(`/api/clouds/${gSel.value}/reduce`, { method: st.red, voxel: +voxel.value, n: +nth.value, fraction: +frac.value, newGroup: newGroup.checked });
        await refresh(r.project); msg(`Точек: ${fmtInt(r.before)} → ${fmtInt(r.after)}`, 'ok');
      })
    }, 'Сократить'),
    h('h3', {}, 'Классификация земли'),
    h('div', { class: 'note' }, 'Прогрессивный морфологический фильтр: класс 2 — земля, 1 — прочее.'),
    h('button', {
      class: 'btn wide', onclick: () => run('Классификация земли…', async () => {
        const r = await api.post(`/api/clouds/${gSel.value}/classify-ground`, {});
        S.loadedClouds.delete(gSel.value); await refresh(r.project); msg(`Точек земли: ${fmtInt(r.ground)}`, 'ok');
      })
    }, 'Классифицировать землю'));
};

// ---------- Point clouds: delete points
TOOLS.deletePoints = () => {
  const vis = groups().filter(g => g.visible);
  const selCount = groups().reduce((a, g) => a + g.selected, 0);
  const classSet = [...new Set(groups().flatMap(g => Object.keys(g.classes).map(Number)))].sort((a, b) => a - b);
  const classChecks = classSet.map(c => ({ c, cb: h('input', { type: 'checkbox', checked: c === 7 || c === 18 }) }));
  const del = (mode, extra = {}) => run('Удаление точек…', async () => {
    let total = 0, last = null;
    const targets = mode === 'selection' ? groups().filter(g => g.selected > 0) : vis;
    if (!targets.length) throw new Error(mode === 'selection' ? 'Нет выделенных точек — используйте лассо (L)' : 'Нет видимых групп');
    for (const g of targets) { last = await api.post(`/api/clouds/${g.id}/delete-points`, { mode, clip: S.clip, filter: filterDto(), ...extra }); total += last.removed; }
    await refresh(last.project); msg(`Удалено точек: ${fmtInt(total)}`, 'ok');
  });
  panel('Удаление точек из облака',
    h('h3', {}, 'Выделение лассо'),
    h('div', { class: 'note' }, `Выделено: ${fmtInt(selCount)}. Обведите точки инструментом «Лассо» (L); Shift — добавить, Ctrl — вычесть.`),
    h('div', { class: 'row' },
      h('button', { class: 'btn', onclick: () => setMode('lasso') }, '◌ Лассо'),
      h('button', { class: 'btn', onclick: () => run('Сброс…', async () => { await api.post('/api/select/clear'); await refresh(); }) }, 'Снять выделение'),
      h('button', { class: 'btn danger', onclick: () => del('selection') }, 'Удалить выделенные (Del)')),
    h('h3', {}, 'По обрезке (видимые группы)'),
    h('div', { class: 'row' },
      h('button', { class: 'btn', onclick: () => del('clipInside') }, 'Удалить внутри зоны'),
      h('button', { class: 'btn', onclick: () => del('clipOutside') }, 'Удалить вне зоны')),
    h('button', { class: 'btn wide', onclick: () => del('hidden') }, 'Удалить скрытые фильтром и обрезкой'),
    h('h3', {}, 'По классам'),
    h('div', { class: 'list' }, classChecks.map(({ c, cb }) => h('label', { class: 'check' }, cb, S.project.classNames[c] || `Класс ${c}`))),
    h('button', { class: 'btn danger wide', onclick: () => del('classes', { classes: classChecks.filter(x => x.cb.checked).map(x => x.c) }) }, 'Удалить точки выбранных классов'));
};

// ---------- Point clouds: color & filter
function filterDto() {
  const f = S.filter;
  return { visibleClasses: f.visibleClasses, zMin: f.zMin, zMax: f.zMax, intensityMin: f.intensityMin, intensityMax: f.intensityMax, firstReturnOnly: f.firstReturnOnly };
}

TOOLS.colorFilter = () => {
  const o = origin();
  const [za, zb] = visibleZRange();
  const modeSel = sel([['rgb', 'RGB'], ['elevation', 'Высота'], ['intensity', 'Интенсивность'], ['classification', 'Классификация'], ['returns', 'Номер отражения'], ['uniform', 'По группе'], ['deviation', 'Отклонение от поверхности']], S.colorMode);
  modeSel.onchange = () => { S.colorMode = modeSel.value; $('colorMode').value = S.colorMode; applyColorMode(); };
  const classSet = [...new Set(groups().flatMap(g => Object.keys(g.classes).map(Number)))].sort((a, b) => a - b);
  const vis = S.filter.visibleClasses;
  const classChecks = classSet.map(c => h('label', { class: 'check' }, h('input', {
    type: 'checkbox', checked: !vis || vis.includes(c), onchange: e => {
      let v = S.filter.visibleClasses ?? [...Array(256).keys()];
      v = e.target.checked ? [...new Set([...v, c])] : v.filter(x => x !== c);
      S.filter.visibleClasses = v.length >= 256 ? null : v;
      applyColorMode();
    }
  }), h('span', { class: 'swatch', style: { background: rgb(CLASS_COLORS[c] || [0.7, 0.7, 0.7]), width: '10px', height: '10px', display: 'inline-block', borderRadius: '2px' } }), S.project.classNames[c] || `Класс ${c}`));
  const zMin = num(((S.filter.zMin ?? za) + o[2]).toFixed(2), 0.1), zMax = num(((S.filter.zMax ?? zb) + o[2]).toFixed(2), 0.1);
  const iMin = num(S.filter.intensityMin ?? '', 1, { placeholder: 'мин' }), iMax = num(S.filter.intensityMax ?? '', 1, { placeholder: 'макс' });
  const first = h('input', { type: 'checkbox', checked: S.filter.firstReturnOnly });
  const apply = () => {
    S.filter.zMin = +zMin.value - o[2] <= za + 1e-6 ? null : +zMin.value - o[2];
    S.filter.zMax = +zMax.value - o[2] >= zb - 1e-6 ? null : +zMax.value - o[2];
    S.filter.intensityMin = iMin.value === '' ? null : +iMin.value;
    S.filter.intensityMax = iMax.value === '' ? null : +iMax.value;
    S.filter.firstReturnOnly = first.checked;
    applyColorMode();
  };
  for (const el of [zMin, zMax, iMin, iMax, first]) el.onchange = apply;
  const size = h('input', { type: 'range', min: 1, max: 10, step: 0.5, value: $('pointSize').value, oninput: e => { $('pointSize').value = e.target.value; viewer.setPointSize(+e.target.value); } });
  panel('Цвет и фильтр облака точек',
    h('h3', {}, 'Цветовой режим'), field('Режим', modeSel), field('Размер точек', size),
    h('h3', {}, 'Фильтр по классам'),
    h('div', { class: 'row' },
      h('button', { class: 'btn small', onclick: () => { S.filter.visibleClasses = null; applyColorMode(); openTool('colorFilter', true); } }, 'Все'),
      h('button', { class: 'btn small', onclick: () => { S.filter.visibleClasses = [2]; applyColorMode(); openTool('colorFilter', true); } }, 'Только земля'),
      h('button', { class: 'btn small', onclick: () => { S.filter.visibleClasses = [...Array(256).keys()].filter(x => x !== 7 && x !== 18); applyColorMode(); openTool('colorFilter', true); } }, 'Без шума')),
    h('div', { class: 'list' }, classChecks.length ? classChecks : h('div', { class: 'note' }, 'нет данных')),
    h('h3', {}, 'Фильтр по высоте и интенсивности'),
    field('Отметка от', zMin), field('Отметка до', zMax), field('Интенсивность от', iMin), field('Интенсивность до', iMax),
    h('label', { class: 'check' }, first, 'Только первые отражения'),
    h('button', { class: 'btn wide', onclick: () => { S.filter = { visibleClasses: null, zMin: null, zMax: null, intensityMin: null, intensityMax: null, firstReturnOnly: false }; applyColorMode(); openTool('colorFilter', true); } }, 'Сбросить фильтры'));
};

// ---------- Point clouds: clipping
function resetClipBox() {
  const b = S.project?.bounds;
  if (!b) return;
  const pad = 0.01;
  S.clip.boxMin = [b[0] - pad, b[1] - pad, b[2] - pad];
  S.clip.boxMax = [b[3] + pad, b[4] + pad, b[5] + pad];
}

function clipAxisVector(axis) {
  if (axis === 'x') return [1, 0, 0];
  if (axis === 'y') return [0, 1, 0];
  if (axis === 'z') return [0, 0, 1];
  // view direction projected to horizontal (vertical section across the view) or full view direction
  const cam = viewer.camera.position, t = viewer.controls.target;
  let d = [t.x - cam.x, t.y - cam.y, axis === 'view' ? t.z - cam.z : 0];
  if (axis === 'across') d = [-(t.y - cam.y), t.x - cam.x, 0];
  const l = Math.hypot(...d) || 1;
  return d.map(v => v / l);
}

function updatePlaneFromUi() {
  const b = S.project?.bounds;
  if (!b) return;
  const n = clipAxisVector(S.clipUi.planeAxis);
  const corners = [];
  for (const x of [b[0], b[3]]) for (const y of [b[1], b[4]]) for (const z of [b[2], b[5]]) corners.push(n[0] * x + n[1] * y + n[2] * z);
  const lo = Math.min(...corners), hi = Math.max(...corners);
  const d = lo + (hi - lo) * S.clipUi.planePos;
  const s = S.clipUi.planeFlip ? -1 : 1;
  S.clip.planeNormal = n.map(v => v * s);
  S.clip.planeD = d * s;
}

function updateSectionFromUi() {
  const b = S.project?.bounds;
  if (!b) return;
  const n = clipAxisVector(S.clipUi.sectionAxis);
  const c = [(b[0] + b[3]) / 2, (b[1] + b[4]) / 2, (b[2] + b[5]) / 2];
  const ext = Math.abs(n[0]) * (b[3] - b[0]) / 2 + Math.abs(n[1]) * (b[4] - b[1]) / 2 + Math.abs(n[2]) * (b[5] - b[2]) / 2;
  const off = (S.clipUi.sectionPos - 0.5) * 2 * ext;
  S.clip.sectionNormal = n;
  S.clip.sectionOrigin = [c[0] + n[0] * off, c[1] + n[1] * off, c[2] + n[2] * off];
}

TOOLS.clip = () => {
  const b = S.project?.bounds;
  if (!b) return panel('Обрезка и сечение', h('p', { class: 'note' }, 'Нет данных.'));
  const o = origin();
  const c = S.clip, u = S.clipUi;
  const apply = () => { viewer.setClip(c); updateClipButton(); };
  const boxRow = (axis, i) => {
    const lo = b[i], hi = b[i + 3], span = Math.max(hi - lo, 1e-6);
    const mk = (val, isMax) => h('input', {
      type: 'range', min: 0, max: 1000, value: Math.round(((val - lo) / span) * 1000), oninput: e => {
        const v = lo + (+e.target.value / 1000) * span;
        if (isMax) c.boxMax[i] = Math.max(v, c.boxMin[i] + 0.01); else c.boxMin[i] = Math.min(v, c.boxMax[i] - 0.01);
        c.boxEnabled = true; c.enabled = true;
        label.textContent = `${fmt(c.boxMin[i] + o[i], 1)} … ${fmt(c.boxMax[i] + o[i], 1)}`;
        apply();
      }
    });
    const label = h('div', { class: 'note', style: { gridColumn: '2 / 4', marginTop: '-4px' } }, `${fmt(c.boxMin[i] + o[i], 1)} … ${fmt(c.boxMax[i] + o[i], 1)}`);
    return [h('div', { class: 'slider-row' }, h('span', {}, axis), mk(c.boxMin[i], false), mk(c.boxMax[i], true)), h('div', { class: 'slider-row' }, h('span'), label)];
  };
  const planeAxis = sel([['x', 'X (восток)'], ['y', 'Y (север)'], ['z', 'Z (высота)'], ['view', 'По направлению взгляда']], u.planeAxis);
  planeAxis.onchange = () => { u.planeAxis = planeAxis.value; updatePlaneFromUi(); c.planeEnabled = true; c.enabled = true; apply(); };
  const planePos = h('input', { type: 'range', min: 0, max: 1000, value: u.planePos * 1000, style: { width: '100%' }, oninput: e => { u.planePos = e.target.value / 1000; updatePlaneFromUi(); c.planeEnabled = true; c.enabled = true; apply(); } });
  const secAxis = sel([['x', 'Поперёк X'], ['y', 'Поперёк Y'], ['across', 'Вдоль взгляда (вертикальный разрез)'], ['z', 'Горизонтальный срез']], u.sectionAxis);
  secAxis.onchange = () => { u.sectionAxis = secAxis.value; updateSectionFromUi(); c.sectionEnabled = true; c.enabled = true; apply(); };
  const secPos = h('input', { type: 'range', min: 0, max: 1000, value: u.sectionPos * 1000, style: { width: '100%' }, oninput: e => { u.sectionPos = e.target.value / 1000; updateSectionFromUi(); c.sectionEnabled = true; c.enabled = true; apply(); } });
  const thick = num(c.sectionThickness, 0.1); thick.oninput = () => { c.sectionThickness = Math.max(0.01, +thick.value); apply(); };
  panel('Обрезка, сечение и зона ограничения',
    h('div', { class: 'row' },
      h('button', { class: 'btn' + (c.enabled ? ' primary' : ''), onclick: () => { c.enabled = !c.enabled; apply(); openTool('clip', true); } }, c.enabled ? 'Обрезка включена' : 'Обрезка выключена'),
      h('button', { class: 'btn', onclick: () => { resetClip(); openTool('clip', true); } }, 'Сброс')),
    h('h3', {}, 'Зона ограничения (бокс)'),
    check('Включить', c.boxEnabled, e => { c.boxEnabled = e.target.checked; apply(); }),
    check('Инвертировать (скрыть внутри)', c.boxInvert, e => { c.boxInvert = e.target.checked; apply(); }),
    boxRow('X', 0), boxRow('Y', 1), boxRow('Z', 2),
    h('button', { class: 'btn small', onclick: () => { resetClipBox(); apply(); openTool('clip', true); } }, 'Бокс по всему проекту'),
    h('h3', {}, 'Плоскость обрезки'),
    check('Включить', c.planeEnabled, e => { c.planeEnabled = e.target.checked; if (e.target.checked) updatePlaneFromUi(); apply(); }),
    field('Нормаль', planeAxis), planePos,
    check('Обратная сторона', u.planeFlip, e => { u.planeFlip = e.target.checked; updatePlaneFromUi(); apply(); }),
    h('h3', {}, 'Сечение'),
    check('Включить', c.sectionEnabled, e => { c.sectionEnabled = e.target.checked; if (e.target.checked) updateSectionFromUi(); apply(); }),
    field('Направление', secAxis), field('Толщина, м', thick), secPos,
    h('button', { class: 'btn wide', onclick: () => { if (!c.sectionEnabled) { updateSectionFromUi(); c.sectionEnabled = true; c.enabled = true; apply(); } viewer.setOrtho(true); $('btnOrtho').classList.add('active'); viewer.viewAlong(c.sectionNormal.map(v => -v)); } }, 'Смотреть сечение (орто)'),
    h('p', { class: 'note' }, 'Обрезка влияет на отображение, выделение, создание групп и удаление точек «по зоне».'));
};

function resetClip() {
  Object.assign(S.clip, { enabled: true, boxEnabled: false, boxInvert: false, planeEnabled: false, sectionEnabled: false });
  resetClipBox();
  viewer.setClip(S.clip);
  updateClipButton();
  msg('Обрезка сброшена');
}

function updateClipButton() {
  const active = S.clip.enabled && (S.clip.boxEnabled || S.clip.planeEnabled || S.clip.sectionEnabled);
  $('btnClipToggle').classList.toggle('active', active);
  $('btnClipToggle').textContent = t(S.clip.enabled ? '✂ Обрезка' : '✂ Обрезка (выкл)');
}

TOOLS.help = () => panel('О программе',
  h('div', { class: 'big' }, 'TerraSurvey 1.0'),
  h('p', { class: 'note' }, 'Демонстрационное ПО для обработки поверхностей, объёмов и облаков точек. Ядро — .NET 10 (C#), интерфейс — Three.js.'),
  h('h3', {}, 'Форматы'),
  h('div', { class: 'kv' }, h('span', {}, 'Облака'), h('span', {}, 'LAS 1.0–1.4, LAZ, XYZ/CSV/TXT/PTS, PLY'), h('span', {}, 'Поверхности'), h('span', {}, 'OBJ, PLY, LandXML'),
    h('span', {}, 'Экспорт'), h('span', {}, 'LAS, PLY, XYZ, LandXML, OBJ, DXF, CSV')),
  h('h3', {}, 'Горячие клавиши'),
  h('table', { class: 't' }, [['1–4', 'Виды'], ['O', 'Орто/перспектива'], ['F', 'Показать всё'], ['W', 'Каркас'], ['L', 'Лассо'], ['P', 'Полигон'], ['I', 'Координаты точки'], ['C', 'Обрезка вкл/выкл'], ['R', 'Сброс обрезки'], ['Del', 'Удалить выделенные точки'], ['Esc', 'Отмена инструмента']].map(([k, v]) => h('tr', {}, h('td', {}, k), h('td', {}, v)))));

// ------------------------------------------------------------------ modes: lasso, draw, pick
const overlay = $('overlay');
const octx = overlay.getContext('2d');
let lassoPts = null;

function setMode(mode) {
  if (S.mode === mode) mode = null;
  S.mode = mode;
  S.draft = [];
  viewer.setDraft(null);
  lassoPts = null;
  clearOverlay();
  for (const [id, m] of [['btnLasso', 'lasso'], ['btnDraw', 'draw'], ['btnPick', 'pick']]) $(id).classList.toggle('active', S.mode === m);
  overlay.classList.toggle('capture', mode === 'lasso');
  const hint = $('hint');
  const text = { lasso: 'Лассо: обведите точки (Shift — добавить, Ctrl — вычесть), Esc — выход', draw: 'Полигон: щелчки — вершины, двойной щелчок/Enter — завершить, Backspace — отменить вершину', pick: S.pickHint || 'Щёлкните точку в сцене' }[mode];
  hint.textContent = tr(text || '');
  hint.classList.toggle('hidden', !text);
  if (mode !== 'pick') { S.pickCallback = null; S.pickHint = null; }
  viewer.controls.enabled = mode !== 'lasso';
}

function startPick(cb, hint) { S.pickCallback = cb; S.pickHint = hint; S.mode = null; setMode('pick'); }

function clearOverlay() {
  overlay.width = overlay.clientWidth; overlay.height = overlay.clientHeight;
  octx.clearRect(0, 0, overlay.width, overlay.height);
}

function drawLasso() {
  clearOverlay();
  if (!lassoPts || lassoPts.length < 2) return;
  octx.strokeStyle = '#ffd23f'; octx.lineWidth = 1.5; octx.setLineDash([6, 4]);
  octx.fillStyle = 'rgba(255,210,63,0.12)';
  octx.beginPath();
  octx.moveTo(lassoPts[0][0], lassoPts[0][1]);
  for (const p of lassoPts) octx.lineTo(p[0], p[1]);
  octx.closePath(); octx.fill(); octx.stroke();
}

let lassoMod = 'new';
overlay.addEventListener('pointerdown', e => {
  if (S.mode !== 'lasso') return;
  lassoMod = e.shiftKey ? 'add' : (e.ctrlKey || e.metaKey) ? 'subtract' : 'new';
  const r = overlay.getBoundingClientRect();
  lassoPts = [[e.clientX - r.left, e.clientY - r.top]];
  overlay.setPointerCapture(e.pointerId);
});
overlay.addEventListener('pointermove', e => {
  if (S.mode !== 'lasso' || !lassoPts) return;
  const r = overlay.getBoundingClientRect();
  const p = [e.clientX - r.left, e.clientY - r.top], q = lassoPts[lassoPts.length - 1];
  if (Math.hypot(p[0] - q[0], p[1] - q[1]) > 4) { lassoPts.push(p); drawLasso(); }
});
overlay.addEventListener('pointerup', async e => {
  if (S.mode !== 'lasso' || !lassoPts) return;
  const pts = lassoPts; lassoPts = null;
  if (pts.length < 3) { clearOverlay(); return; }
  const r = overlay.getBoundingClientRect();
  const poly = pts.map(([x, y]) => [x / r.width * 2 - 1, -(y / r.height * 2 - 1)]);
  const ids = groups().filter(g => g.visible).map(g => g.id);
  await run('Выделение точек…', async () => {
    const res = await api.post('/api/select', { groupIds: ids, mvp: viewer.mvp(), polygon: poly, mode: lassoMod, clip: S.clip, filter: filterDto() });
    const total = Object.values(res.counts).reduce((a, b) => a + b, 0);
    await refresh();
    msg(`Выделено точек: ${fmtInt(total)} — Del удалит, «Новая группа» перенесёт`, 'ok');
    if (S.tool !== 'newGroup' && S.tool !== 'deletePoints') openTool('deletePoints');
  });
  clearOverlay();
});

// click handling on the 3D canvas for draw/pick
const canvas = viewer.renderer.domElement;
let downAt = null;
canvas.addEventListener('pointerdown', e => { downAt = [e.clientX, e.clientY]; });
canvas.addEventListener('pointerup', e => {
  if (!downAt || Math.hypot(e.clientX - downAt[0], e.clientY - downAt[1]) > 4 || e.button !== 0) return;
  if (S.mode === 'draw') {
    const p = viewer.pick(e.clientX, e.clientY, { clipTest: clipTestFn() });
    if (!p) return;
    S.draft.push(p.point);
    viewer.setDraft(S.draft);
    msg(`Вершина ${S.draft.length}: ${toWorld(p.point).map(v => fmt(v, 3)).join('; ')}`);
  } else if (S.mode === 'pick') {
    const p = viewer.pick(e.clientX, e.clientY, { clipTest: clipTestFn() });
    if (!p) return;
    const w = toWorld(p.point);
    msg(`Точка (${p.kind === 'surface' ? 'поверхность' : p.kind === 'cloud' ? 'облако' : 'плоскость'}): X ${fmt(w[0], 3)}  Y ${fmt(w[1], 3)}  Z ${fmt(w[2], 3)}`, 'ok');
    if (S.pickCallback) { const cb = S.pickCallback; setMode(null); cb(p.point); }
  }
});
canvas.addEventListener('dblclick', () => { if (S.mode === 'draw') finishDraw(); });

function clipTestFn() {
  const c = S.clip;
  if (!c.enabled) return null;
  return p => {
    if (c.boxEnabled) {
      const inside = p.x >= c.boxMin[0] && p.x <= c.boxMax[0] && p.y >= c.boxMin[1] && p.y <= c.boxMax[1] && p.z >= c.boxMin[2] && p.z <= c.boxMax[2];
      if (inside === c.boxInvert) return false;
    }
    if (c.planeEnabled && c.planeNormal[0] * p.x + c.planeNormal[1] * p.y + c.planeNormal[2] * p.z > c.planeD) return false;
    if (c.sectionEnabled) {
      const n = c.sectionNormal, o = c.sectionOrigin;
      if (Math.abs(n[0] * (p.x - o[0]) + n[1] * (p.y - o[1]) + n[2] * (p.z - o[2])) > c.sectionThickness / 2) return false;
    }
    return true;
  };
}

async function finishDraw() {
  // a double click adds the same vertex twice — drop duplicates
  const pts = S.draft.filter((p, i, a) => i === 0 || Math.hypot(p[0] - a[i - 1][0], p[1] - a[i - 1][1]) > 1e-3);
  if (pts.length < 3) { msg('Нужно минимум 3 вершины', 'err'); return; }
  setMode(null);
  const name = await prompt('Новый полигон', 'Имя границы:', t('Граница {0}', polylines().length + 1));
  if (!name) { viewer.setDraft(null); return; }
  await run('Сохранение…', async () => {
    const r = await api.post('/api/polylines', { name, points: pts, closed: true });
    await refresh(r.project);
    select('polyline', r.id);
  });
}

// hover coordinates
let hoverT = 0;
canvas.addEventListener('pointermove', e => {
  const now = performance.now();
  if (now - hoverT < 120 || e.buttons) return;
  hoverT = now;
  const p = viewer.pick(e.clientX, e.clientY, { includePoints: false, clipTest: clipTestFn() });
  if (p && p.kind === 'surface') { const w = toWorld(p.point); $('stCoords').textContent = `X ${fmt(w[0], 3)}   Y ${fmt(w[1], 3)}   Z ${fmt(w[2], 3)}`; }
  else if (p) { const w = toWorld(p.point); $('stCoords').textContent = t('X {0}   Y {1}   (на плоскости)', fmt(w[0], 2), fmt(w[1], 2)); }
  if (S.mode === 'draw' && S.draft.length && p) viewer.setDraft([...S.draft, p.point]);
});

viewer.on('frame', () => { $('compass').querySelector('.needle').style.transform = `rotate(${-viewer.azimuth()}rad)`; $('compass').style.transform = ''; });

// ------------------------------------------------------------------ import
async function importDialog(files) {
  const order = sel([['auto', 'Авто'], ['XYZ', 'X Y Z'], ['YXZ', 'Y X Z'], ['XYZI', 'X Y Z I'], ['XYZRGB', 'X Y Z R G B'], ['XYZIRGB', 'X Y Z I R G B'], ['PENZD', 'Имя, E, N, Z, Описание'], ['PNEZD', 'Имя, N, E, Z, Описание']], 'auto');
  const stride = num(1, 1, { min: 1 });
  const yUp = h('input', { type: 'checkbox' });
  const fileInfo = h('div', { class: 'note' }, files ? [...files].map(f => f.name).join(', ') : 'Файлы не выбраны');
  const input = h('input', { type: 'file', multiple: true, accept: '.las,.laz,.xyz,.txt,.csv,.pts,.ply,.obj,.xml,.landxml', onchange: e => { files = e.target.files; fileInfo.textContent = [...files].map(f => t('{0} ({1} МБ)', f.name, (f.size / 1048576).toFixed(1))).join(', '); } });
  const pathIn = h('input', { type: 'text', placeholder: 'или полный путь к файлу на этом компьютере', style: { width: '100%' } });
  const body = h('div', {},
    h('div', { class: 'row' }, input), fileInfo, h('div', { class: 'row' }, pathIn),
    h('h3', { style: { color: 'var(--muted)', fontSize: '11px', textTransform: 'uppercase' } }, 'Параметры'),
    field('Колонки (XYZ/CSV/TXT)', order), field('Брать каждую N-ю точку', stride), field('Модель: ось Y вверх (OBJ/PLY)', yUp),
    h('div', { class: 'note' }, 'LAS 1.0–1.4 и LAZ (форматы 0–3, 6–8), XYZ/CSV/TXT/PTS, PLY (точки или сетка), OBJ, LandXML (поверхности TIN и CgPoints).'));
  const r = await modal('Импорт данных', body, [{ label: 'Отмена', value: null }, { label: 'Импортировать', value: 'ok', primary: true }]);
  if (r !== 'ok') return;
  const opts = { columnOrder: order.value, stride: +stride.value || 1, yUp: yUp.checked };
  await run('Импорт…', async () => {
    let res;
    if (pathIn.value.trim()) res = await api.post('/api/import-path', { path: pathIn.value.trim(), ...opts });
    else if (files?.length) res = await api.upload(files, opts);
    else throw new Error('Выберите файл');
    S.fitted = false;
    await refresh(res.project);
    const info = res.results.map(x => `${x.file.split(/[\\/]/).pop()}: ` + [x.points ? t('{0} точек', fmtInt(x.points)) : '', x.triangles ? t('{0} треуг.', fmtInt(x.triangles)) : ''].filter(Boolean).join(', ')).join('; ');
    msg(t('Импортировано — {0}', info), 'ok');
  });
}

async function openDemo() {
  await run('Создание демо-проекта (2 съёмки, ~0,9 млн точек, ЦМР)…', async () => {
    S.fitted = false; S.volumes = []; S.contours.clear();
    await refresh(await api.post('/api/demo', { withSurfaces: true }));
    msg('Демо-проект открыт: две съёмки площадки до и после земляных работ', 'ok');
  });
}

// drag & drop
const vp = $('viewport');
vp.addEventListener('dragover', e => { e.preventDefault(); $('dropzone').classList.remove('hidden'); });
vp.addEventListener('dragleave', e => { if (e.target === $('dropzone')) $('dropzone').classList.add('hidden'); });
vp.addEventListener('drop', e => { e.preventDefault(); $('dropzone').classList.add('hidden'); if (e.dataTransfer.files.length) importDialog(e.dataTransfer.files); });

// ------------------------------------------------------------------ menus
const MENUS = [
  ['Файл', [
    ['Новый проект', async () => { if (await confirmBox('Новый проект', 'Закрыть текущий проект без сохранения?')) await run('…', async () => { S.fitted = false; S.volumes = []; S.contours.clear(); await refresh(await api.post('/api/project/new')); openTool('welcome'); }); }],
    ['Открыть демо-проект', openDemo],
    '-',
    ['Импорт файлов…', () => importDialog(), 'Ctrl+I'],
    '-',
    ['Снимок экрана (PNG)', () => { const a = h('a', { href: viewer.screenshot(), download: 'TerraSurvey.png' }); document.body.append(a); a.click(); a.remove(); }]
  ]],
  ['Поверхности', [
    { head: 'Создание' },
    ['Создать поверхность…', () => openTool('createSurface')],
    ['Нарисовать границу (полигон)', () => setMode('draw'), 'P'],
    { head: 'Редактирование' },
    ['Объекты, вырезка, обрезка, пустоты…', () => openTool('editSurface')],
    ['Контуры…', () => openTool('contours')],
    { head: 'Анализ' },
    ['Вычисление объёмов…', () => openTool('volumes')],
    ['Карта выемок и насыпей…', () => openTool('cutfill')],
    ['Сравнительная карта…', () => openTool('compare')]
  ]],
  ['Облака точек', [
    ['Новая группа облаков точек…', () => openTool('newGroup')],
    ['Добавление и удаление…', () => openTool('addRemove')],
    ['Очистка и сокращение…', () => openTool('clean')],
    ['Удаление точек…', () => openTool('deletePoints')],
    ['Выделить лассо', () => setMode('lasso'), 'L'],
    '-',
    ['Цветовой режим и фильтр…', () => openTool('colorFilter')],
    ['Плоскость обрезки, сечение, зона…', () => openTool('clip')],
    ['Включить/выключить обрезку', () => { S.clip.enabled = !S.clip.enabled; viewer.setClip(S.clip); updateClipButton(); }, 'C'],
    ['Сброс обрезки', resetClip, 'R']
  ]],
  ['Вид', [
    ['3D (изометрия)', () => viewer.viewPreset('iso'), '1'], ['Сверху', () => viewer.viewPreset('top'), '2'], ['Спереди', () => viewer.viewPreset('front'), '3'], ['Справа', () => viewer.viewPreset('right'), '4'],
    '-',
    ['Ортографическая проекция', toggleOrtho, 'O'], ['Показать всё', () => viewer.fit(S.project?.bounds), 'F'], ['Каркас поверхностей', toggleWire, 'W'],
    ['Круглые точки', () => { S.round = !(S.round ?? true); viewer.setRoundPoints(S.round); }]
  ]],
  ['Справка', [['О программе и горячие клавиши', () => openTool('help')]]]
];

function buildMenus() {
  const nav = $('menus');
  nav.innerHTML = '';
  for (const [title, items] of MENUS) {
    const m = h('div', { class: 'menu' }, h('div', { class: 'menu-title' }, title),
      h('div', { class: 'menu-items' }, items.map(it => it === '-' ? h('div', { class: 'menu-sep' }) : it.head ? h('div', { class: 'menu-head' }, it.head)
        : h('div', { class: 'menu-item', onclick: () => { closeMenus(); it[1](); } }, h('span', {}, it[0]), it[2] ? h('span', { class: 'kbd' }, it[2]) : null))));
    m.querySelector('.menu-title').addEventListener('click', e => { e.stopPropagation(); const open = m.classList.contains('open'); closeMenus(); if (!open) m.classList.add('open'); });
    m.addEventListener('mouseenter', () => { if (document.querySelector('.menu.open') && !m.classList.contains('open')) { closeMenus(); m.classList.add('open'); } });
    nav.append(m);
  }
}
document.addEventListener('click', () => closeMenus());
const closeMenus = () => document.querySelectorAll('.menu.open').forEach(m => m.classList.remove('open'));

function toggleOrtho() { viewer.setOrtho(!viewer.isOrtho); $('btnOrtho').classList.toggle('active', viewer.isOrtho); }
function toggleWire() { viewer.setWireframe(!viewer.showWire); $('btnWire').classList.toggle('active', viewer.showWire); }

// ------------------------------------------------------------------ toolbar & keys
document.querySelectorAll('[data-view]').forEach(b => b.addEventListener('click', () => viewer.viewPreset(b.dataset.view)));
$('btnOrtho').onclick = toggleOrtho;
$('btnFit').onclick = () => viewer.fit(S.project?.bounds);
$('btnWire').onclick = toggleWire;
$('colorMode').onchange = e => { S.colorMode = e.target.value; applyColorMode(); if (S.tool === 'colorFilter') openTool('colorFilter', true); };
$('pointSize').oninput = e => viewer.setPointSize(+e.target.value);
$('surfaceStyle').onchange = e => viewer.setSurfaceStyle(e.target.value);
$('btnClipToggle').onclick = () => { if (!S.clip.boxEnabled && !S.clip.planeEnabled && !S.clip.sectionEnabled) { openTool('clip'); return; } S.clip.enabled = !S.clip.enabled; viewer.setClip(S.clip); updateClipButton(); if (S.tool === 'clip') openTool('clip', true); };
$('btnClipReset').onclick = () => { resetClip(); if (S.tool === 'clip') openTool('clip', true); };
$('btnLasso').onclick = () => setMode('lasso');
$('btnDraw').onclick = () => setMode('draw');
$('btnPick').onclick = () => setMode('pick');

document.addEventListener('keydown', async e => {
  if (e.target.matches('input, select, textarea') || !$('modal').classList.contains('hidden')) return;
  const k = e.key.toLowerCase();
  if (e.ctrlKey && k === 'i') { e.preventDefault(); importDialog(); return; }
  if (e.ctrlKey || e.metaKey || e.altKey) return;
  if (k === 'escape') { setMode(null); closeMenus(); }
  else if (k === 'enter' && S.mode === 'draw') finishDraw();
  else if (k === 'backspace' && S.mode === 'draw') { S.draft.pop(); viewer.setDraft(S.draft); }
  else if (k === '1') viewer.viewPreset('iso');
  else if (k === '2') viewer.viewPreset('top');
  else if (k === '3') viewer.viewPreset('front');
  else if (k === '4') viewer.viewPreset('right');
  else if (k === 'o' || k === 'щ') toggleOrtho();
  else if (k === 'f' || k === 'а') viewer.fit(S.project?.bounds);
  else if (k === 'w' || k === 'ц') toggleWire();
  else if (k === 'l' || k === 'д') setMode('lasso');
  else if (k === 'p' || k === 'з') setMode('draw');
  else if (k === 'i' || k === 'ш') setMode('pick');
  else if (k === 'c' || k === 'с') { S.clip.enabled = !S.clip.enabled; viewer.setClip(S.clip); updateClipButton(); }
  else if (k === 'r' || k === 'к') resetClip();
  else if (k === 'delete') {
    const sel = groups().filter(g => g.selected > 0);
    if (!sel.length) return;
    const n = sel.reduce((a, g) => a + g.selected, 0);
    if (!await confirmBox('Удаление точек', `Удалить выделенные точки (${fmtInt(n)})?`)) return;
    await run('Удаление…', async () => { let last; for (const g of sel) last = await api.post(`/api/clouds/${g.id}/delete-points`, { mode: 'selection' }); await refresh(last.project); msg(`Удалено: ${fmtInt(n)}`, 'ok'); });
  }
});

// ------------------------------------------------------------------ language
const DOC_TITLE = document.title;
function buildLangSwitch() {
  const el = $('langSwitch');
  el.innerHTML = '';
  for (const [code, label, title] of LANGS)
    el.append(h('button', { class: code === lang() ? 'active' : '', title, onclick: () => switchLang(code) }, label));
}
function applyLanguage() {
  document.title = tr(DOC_TITLE);
  for (const id of ['toolbar', 'busy', 'dropzone', 'compass']) translateStatic($(id));
  buildMenus();
  buildLangSwitch();
  updateClipButton();
  msg('');
  if (S.mode) { const m = S.mode; S.mode = null; setMode(m); }
}
async function switchLang(code) {
  if (code === lang()) return;
  await setLang(code);
  applyLanguage();
  if (S.project) await refresh(await api.get('/api/project'));
  else openTool(S.tool || 'welcome', true);
}

// ------------------------------------------------------------------ start
applyLanguage();
openTool('welcome');
refresh().then(updateClipButton).catch(e => msg(e.message, 'err'));
