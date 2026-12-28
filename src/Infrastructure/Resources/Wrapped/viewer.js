/* Wrapped viewer v1 — docs/specs/wrapped/README.md §4.
 *
 * Reads window.WRAPPED (bundle v1), window.WRAPPED_THUMBS (thumbnail folder prefix)
 * and window.WRAPPED_MODE ('private' | 'public'), and renders into #wrapped-root.
 * Three views from the Astra designs: Floden, Baner and Ugeavisen, behind a
 * "Wrapped" opening. Plain JS, no network access, no inline handlers, no inline
 * style attributes (dynamic values are set through CSSOM), every text escaped.
 */
(function () {
  'use strict';

  const VIEWS = ['floden', 'baner', 'ugeavisen'];
  const VIEW_NAMES = { floden: 'Floden', baner: 'Baner', ugeavisen: 'Ugeavisen' };
  const STORE_VIEW = 'wrapped.view', STORE_THEME = 'wrapped.theme';

  function store(key, value) {
    try {
      if (value === undefined) return localStorage.getItem(key);
      localStorage.setItem(key, value);
    } catch (error) { /* storage can be unavailable (file://, privacy mode) */ }
    return null;
  }

  const esc = value => String(value ?? '').replace(/[&<>"']/g, char => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[char]));

  // ---------------------------------------------------------------- data
  const W = window.WRAPPED && typeof window.WRAPPED === 'object' ? window.WRAPPED : null;
  // Fail closed: private only when the page asks for it and the bundle is not a public one.
  const PRIVATE = window.WRAPPED_MODE === 'private' && !(W && W.audience === 'public');
  const THUMBS = typeof window.WRAPPED_THUMBS === 'string' ? window.WRAPPED_THUMBS : 'thumbs/';

  const str = (value, max) => typeof value === 'string' ? value.slice(0, max) : '';
  const num = value => Number.isFinite(Number(value)) ? Number(value) : 0;
  function safeUrl(value) {
    if (typeof value !== 'string' || !value) return '';
    try {
      const url = new URL(value);
      return url.protocol === 'https:' || url.protocol === 'http:' ? url.href : '';
    } catch (error) { return ''; }
  }

  const areas = [], areaIndex = new Map(), topicMap = new Map(), topicList = [];
  for (const raw of Array.isArray(W?.areas) ? W.areas : []) {
    if (!raw || areaIndex.has(raw.id)) continue;
    areaIndex.set(raw.id, areas.length);
    areas.push({ id: raw.id, name: str(raw.name, 120) || 'Område', n: 0 });
  }
  for (const raw of Array.isArray(W?.topics) ? W.topics : []) {
    if (!raw || topicMap.has(raw.id)) continue;
    const topic = { id: raw.id, name: str(raw.name, 120) || 'Emne', about: str(raw.about, 400), area: areaIndex.has(raw.area) ? areaIndex.get(raw.area) : -1, n: 0 };
    topicMap.set(raw.id, topic);
    topicList.push(topic);
  }
  const NO_TOPIC = { id: null, name: 'Uden emne', about: '', area: -1, n: 0 };

  // Rebuild every session from an allow-list; private fields exist only in private mode.
  const all = [];
  const byId = new Map();
  for (const raw of Array.isArray(W?.sessions) ? W.sessions : []) {
    if (!raw || typeof raw.id !== 'string' || byId.has(raw.id)) continue;
    const session = {
      id: raw.id.slice(0, 80), t: str(raw.t, 200) || 'Uden titel', s: str(raw.s, 1200),
      g: Array.isArray(raw.g) ? raw.g.filter(tag => typeof tag === 'string').slice(0, 8).map(tag => tag.slice(0, 60)) : [],
      k: raw.k, f: num(raw.f), l: num(raw.l), n: num(raw.n), th: !!raw.th,
      rel: Array.isArray(raw.rel) ? raw.rel.filter(id => typeof id === 'string').slice(0, 6) : []
    };
    if (!session.l) session.l = session.f;
    if (!session.f) session.f = session.l;
    if (PRIVATE) {
      session.o = !!raw.o;
      session.r = safeUrl(raw.r);
      session.tab = str(raw.tab, 120);
    }
    all.push(session);
    byId.set(session.id, session);
  }
  for (const session of all) session.rel = session.rel.filter(id => byId.has(id) && id !== session.id);
  all.sort((left, right) => right.l - left.l);

  const topicFor = session => topicMap.get(session.k) || NO_TOPIC;
  const colorClass = areaNumber => areaNumber >= 0 ? 'c' + (areaNumber % 10) : 'cx';
  const color = session => colorClass(topicFor(session).area);
  const fold = text => String(text).toLowerCase().normalize('NFKD').replace(/[\u0300-\u036f]/g, '');
  for (const session of all) {
    const topic = topicFor(session);
    topic.n++;
    if (topic.area >= 0) areas[topic.area].n++;
    session.search = fold([session.t, session.s, ...session.g, topic.name].join(' '));
  }
  const openCount = PRIVATE ? all.filter(session => session.o).length : 0;

  // ---------------------------------------------------------------- formatting
  const clock = new Intl.DateTimeFormat('da-DK', { hour: '2-digit', minute: '2-digit' });
  const shortDay = new Intl.DateTimeFormat('da-DK', { day: 'numeric', month: 'short' });
  const longDay = new Intl.DateTimeFormat('da-DK', { weekday: 'long', day: 'numeric', month: 'long' });
  const monthName = new Intl.DateTimeFormat('da-DK', { month: 'long' });
  const monthShort = new Intl.DateTimeFormat('da-DK', { month: 'short' });
  const cap = text => text ? text[0].toUpperCase() + text.slice(1) : '';
  const stamp = value => `${shortDay.format(value)} kl. ${clock.format(value)}`;
  const amount = (number, one, many) => `${number.toLocaleString('da-DK')} ${number === 1 ? one : many}`;
  const sessions = number => amount(number, 'session', 'sessioner');
  const prompts = session => amount(Number(session.n), 'prompt', 'prompts');
  const isOpen = session => PRIVATE && session.o;
  const resume = session => PRIVATE ? session.r : '';

  function group(items, key) {
    const groups = new Map();
    for (const item of items) {
      const value = key(item);
      if (!groups.has(value)) groups.set(value, []);
      groups.get(value).push(item);
    }
    return groups;
  }
  function midnight(value) { return new Date(value).setHours(0, 0, 0, 0); }
  function addDays(value, days) { const date = new Date(value); return date.setDate(date.getDate() + days); }
  function monday(value) { return addDays(midnight(value), -((new Date(value).getDay() + 6) % 7)); }
  function weekNumber(start) {
    const year = new Date(addDays(start, 3)).getFullYear();
    return 1 + Math.round((start - monday(new Date(year, 0, 4))) / 604800000);
  }

  // ---------------------------------------------------------------- icons
  const paths = {
    search: 'M20.5 20.5 16 16 M18 10.5a7.5 7.5 0 1 1-15 0 7.5 7.5 0 1 1 15 0',
    grid: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
    layers: 'M2 7l10-5 10 5-10 5z M2 12l10 5 10-5 M2 17l10 5 10-5',
    down: 'M6 9l6 6 6-6', up: 'M5 11l7-7 7 7 M12 4v16', close: 'M6 6l12 12M6 18 18 6',
    sun: 'M17 12a5 5 0 1 1-10 0 5 5 0 1 1 10 0 M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.5 1.5m11 11L19 19M5 19l1.5-1.5m11-11L19 5',
    moon: 'M21 13A9 9 0 0 1 11 3 9 9 0 1 0 21 13Z',
    arrow: 'M5 19 19 5M6 5h13v13',
    chain: 'M9 15l6-6m-4-2 2.5-2.5a4.25 4.25 0 1 1 6 6L17 13m-4 4-2.5 2.5a4.25 4.25 0 0 1-6-6L7 11',
    chat: 'M20 15a3 3 0 0 1-3 3H9l-5 3V6a3 3 0 0 1 3-3h10a3 3 0 0 1 3 3zM8 8h8m-8 5h5',
    tab: 'M3 5h7l2 3h9v12H3z',
    calendar: 'M3 6h18v15H3zM3 11h18M8 3v5m8-5v5',
    clock: 'M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0M12 7v5l3 2'
  };
  const icon = name => `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="${paths[name]}"/></svg>`;

  // ---------------------------------------------------------------- shared fragments
  const thumbSrc = session => esc(THUMBS + encodeURIComponent(session.id) + '.webp');
  const picture = session => session.th ? `<img loading="lazy" alt="" src="${thumbSrc(session)}">` : '';
  const state = session => PRIVATE ? `<span class="status${session.o ? ' live' : ''}">${session.o ? 'Åben nu' : 'Lukket'}</span>` : '';
  const tab = session => PRIVATE && session.tab && session.tab !== session.t ? `<p class="tab">${icon('tab')} Fane: ${esc(session.tab)}</p>` : '';
  const tags = session => `<div class="tags">${session.g.map(tag => `<span>${esc(tag)}</span>`).join('')}</div>`;
  function topicButton(session) {
    const topic = topicFor(session);
    if (topic === NO_TOPIC) return `<span class="topic ${color(session)}">${esc(topic.name)}</span>`;
    const areaName = topic.area >= 0 ? areas[topic.area].name + ': ' : '';
    return `<button class="topic ${color(session)}" data-topic="${esc(topic.id)}" title="${esc(areaName + topic.about)}">${esc(topic.name)}</button>`;
  }
  const headline = session => `<h3><button class="headline" data-detail="${esc(session.id)}">${esc(session.t)}</button></h3>`;
  function actions(session, related = true) {
    const href = resume(session);
    return `<div class="actions">${href ? `<a class="btn${session.o ? ' primary' : ''}" target="_blank" rel="noopener" href="${esc(href)}">${session.o ? 'Åbn i VS Code' : 'Genoptag'} ${icon('arrow')}</a>` : ''}
    ${related && session.rel.length ? `<button class="btn related" data-rel="${esc(session.id)}">${icon('chain')} Beslægtede (${session.rel.length})</button>` : ''}</div>`;
  }
  function detail(session) {
    return `${picture(session)}<div class="detailBody">
    <div class="info">${state(session)}<time title="Sidste prompt">${stamp(session.l)}</time><span>${icon('chat')}${prompts(session)}</span></div>
    ${topicButton(session)}<h3>${esc(session.t)}</h3>${tab(session)}
    <p class="summary">${esc(session.s)}</p>${tags(session)}${actions(session)}
    <p class="tab">Første prompt: ${stamp(session.f)}</p></div>`;
  }
  // Dynamic CSS values travel as data-css="--prop:value;…" and are applied through CSSOM,
  // so the viewer also works under a style-src policy without 'unsafe-inline'.
  function hydrate(node) {
    for (const item of node.querySelectorAll('[data-css]')) {
      for (const pair of item.dataset.css.split(';')) {
        const at = pair.indexOf(':');
        if (at > 0) item.style.setProperty(pair.slice(0, at).trim(), pair.slice(at + 1).trim());
      }
      item.removeAttribute('data-css');
    }
  }

  // ---------------------------------------------------------------- year stats
  const year = num(W?.year) || (all.length ? new Date(all[0].l).getFullYear() : new Date().getFullYear());
  const statsIn = W && typeof W.stats === 'object' && W.stats ? W.stats : {};
  const monthKey = value => { const date = new Date(value); return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}`; };
  const perMonth = group(all, session => monthKey(session.f || session.l));
  const totalPrompts = num(statsIn.prompts) || all.reduce((sum, session) => sum + session.n, 0);
  const activeDays = num(statsIn.activeDays) || new Set(all.map(session => midnight(session.l))).size;
  let busiest = typeof statsIn.busiestMonth === 'string' && /^\d{4}-\d{2}$/.test(statsIn.busiestMonth) ? statsIn.busiestMonth : '';
  if (!busiest) for (const [key, items] of perMonth) if (!busiest || items.length > perMonth.get(busiest).length) busiest = key;
  const longest = (typeof statsIn.longestSession === 'string' && byId.get(statsIn.longestSession)) ||
    all.reduce((best, session) => !best || session.n > best.n ? session : best, null);
  const firstDay = all.length ? all.reduce((min, session) => Math.min(min, session.f || session.l), Infinity) : 0;
  const lastDay = all.length ? all[0].l : 0;
  const keyDate = key => { const [y, m] = key.split('-').map(Number); return new Date(y, m - 1, 1); };
  const rangeLabel = all.length ? `${cap(monthName.format(firstDay))} – ${monthName.format(lastDay)} ${year}` : String(year);

  function duration(session) {
    const minutes = Math.max(0, Math.round((session.l - session.f) / 60000));
    if (minutes < 60) return `${minutes} min`;
    const hours = minutes / 60;
    if (hours < 48) return `${Math.round(hours)} t`;
    return `${Math.round(hours / 24)} dage`;
  }

  function intro() {
    const months = [];
    if (all.length) {
      const start = keyDate(monthKey(firstDay)), stop = keyDate(monthKey(lastDay));
      for (let date = new Date(start); date <= stop; date.setMonth(date.getMonth() + 1)) months.push(monthKey(date));
    }
    const peak = Math.max(1, ...months.map(key => perMonth.get(key)?.length || 0));
    const top = [...topicList].filter(topic => topic.n).sort((left, right) => right.n - left.n).slice(0, 5);
    const busiestLabel = busiest ? monthName.format(keyDate(busiest)) : '–';
    const stat = (value, label, extra = '') => `<div class="wr-stat"><b>${esc(value)}</b><span>${esc(label)}</span>${extra}</div>`;
    return `<section class="wr-intro" aria-labelledby="w-wrapped-title"><div class="wrap">
      <p class="wr-kicker">Et år med coding-agenter · ${esc(rangeLabel)}</p>
      <p class="wr-title" id="w-wrapped-title" role="heading" aria-level="1"><em>${esc(year)}</em> Wrapped<span>${esc(sessions(all.length))} · ${esc(topicList.length)} emner</span></p>
      <div class="wr-stats">
        ${stat(all.length.toLocaleString('da-DK'), 'sessioner', PRIVATE && openCount ? `<span class="status live">${esc(openCount)} åbne nu</span>` : '')}
        ${stat(totalPrompts.toLocaleString('da-DK'), 'prompts skrevet')}
        ${stat(activeDays.toLocaleString('da-DK'), 'aktive dage')}
        ${stat(cap(busiestLabel), `travleste måned${busiest && perMonth.get(busiest) ? ' · ' + sessions(perMonth.get(busiest).length) : ''}`)}
      </div>
      <div class="wr-lower">
        <section><h2>Måned for måned</h2>
          <div class="wr-months" data-css="--cols:${Math.max(1, months.length)}">${months.map(key => {
            const count = perMonth.get(key)?.length || 0;
            return `<span class="wr-month${key === busiest ? ' top' : ''}" title="${esc(cap(monthName.format(keyDate(key))))}: ${esc(sessions(count))}"><i data-css="--h:${(100 * count / peak).toFixed(1)}%"></i>${esc(monthShort.format(keyDate(key)).replace('.', ''))}</span>`;
          }).join('')}</div></section>
        <section class="wr-topics"><h2>Årets største emner</h2>
          ${top.map(topic => `<button class="rank" data-topic="${esc(topic.id)}"><span>${esc(topic.name)} <b>${topic.n}</b></span><i data-css="--share:${(100 * topic.n / top[0].n).toFixed(1)}%"></i></button>`).join('') || '<p class="wr-empty">Ingen emner endnu.</p>'}</section>
        <section><h2>Længste session</h2>
          ${longest ? `<button class="wr-long" data-detail="${esc(longest.id)}">${picture(longest)}<span><b>${esc(longest.t)}</b></span><small>${esc(prompts(longest))} · ${esc(duration(longest))} · ${esc(shortDay.format(longest.f))}</small></button>` : '<p class="wr-empty">Ingen sessioner.</p>'}</section>
      </div></div></section>`;
  }

  // ---------------------------------------------------------------- shell
  const controls = () => `<div id="w-controls">
  <div class="filters wrap" role="search">
    <label class="field search">${icon('search')}<input id="w-query" type="search" aria-label="Søg i sessioner" placeholder="Søg i sessioner…"></label>
    <label class="field"><select id="w-area" aria-label="Område"><option value="">Alle områder</option></select>${icon('grid')}${icon('down')}</label>
    <label class="field"><select id="w-topic" aria-label="Emne"><option value="">Alle emner</option></select>${icon('layers')}${icon('down')}</label>
    ${PRIVATE ? '<label class="switch"><input type="checkbox" id="w-only">Kun åbne</label>' : ''}
  </div>
  <div class="wrap row between" id="w-results" hidden><span id="w-count" role="status"></span><button id="w-clear">Nulstil filtre</button></div>
</div>`;
  const end = '<div id="w-end"><p id="w-notice" role="status"></p></div>';
  const openStat = () => PRIVATE ? `<span class="status live"><b>${esc(openCount)}</b> åbne</span>` : '';
  const sub = `Wrapped ${esc(year)}`;

  const HEADERS = {
    floden: () => `<header><div class="wrap row between">
  <div class="row brand"><svg class="mark" viewBox="0 0 36 36" aria-hidden="true"><path d="M3 15C12 15 11 5 21 5h9M3 23h3C16 23 15 13 25 13h8M5 31h5C20 31 19 21 29 21h4"/></svg><h1>Floden</h1><span>${sub}</span></div>
  <div class="row numbers"><span class="total"><b>${esc(all.length)}</b> sessioner</span><span class="extra"><b>${esc(topicList.length)}</b> emner</span>${openStat()}<button class="icon" id="w-theme"></button></div>
</div></header>`,
    baner: () => `<header><div class="wrap row between">
  <div class="row brand"><svg viewBox="0 0 32 32" aria-hidden="true"><path d="M3 6h16M12 16h17M3 26h10"/></svg><h1>Baner</h1><span>${sub}</span></div>
  <div class="row numbers"><span class="total"><b>${esc(all.length)}</b> sessioner</span><span class="extra"><b>${esc(areas.length)}</b> områder</span>${openStat()}<button class="icon" id="w-theme"></button></div>
</div></header>`,
    ugeavisen: () => `<header class="wrap mast">
  <section><strong>${sub}</strong>${esc(rangeLabel)}</section>
  <h1 class="row"><svg class="star" aria-hidden="true" viewBox="0 0 40 40"><path d="M20 0v40M0 20h40M10 2.68l20 34.64M2.68 10l34.64 20M2.68 30l34.64-20M10 37.32 30 2.68"/></svg>Ugeavisen</h1>
  <div class="row"><section><strong>${esc(all.length)} sessioner</strong>${esc(topicList.length)} emner i ${esc(areas.length)} områder</section><button class="icon" id="w-theme"></button></div>
</header>`
  };
  const MAINS = {
    floden: () => `<main class="wrap"><div id="w-stream"></div>${end}</main>`,
    baner: () => `<main class="wrap">
<div class="timeline">
  <div class="tools row between">
    <div class="mode row" role="group" aria-label="Tidsskala"><button id="w-weekly" aria-pressed="true">Uge</button><button id="w-daily" aria-pressed="false">Dag</button></div>
    <div class="legend row"><span><i></i>Første til sidste prompt</span><span><i class="continues"></i>Startet før</span>${PRIVATE ? '<span><b class="dot"></b>Åben nu</span>' : ''}</div>
  </div>
  <div id="w-pin" aria-hidden="true"></div>
  <div id="w-stream"></div>${end}
</div>
<aside id="w-inspector" aria-label="Valgt session"><div class="inspectorHead row">${icon('layers')}Valgt session</div><div id="w-picked" aria-live="polite"></div></aside>
</main>`,
    ugeavisen: () => `<main class="wrap"><section id="w-breaking" aria-label="Åbne sessioner lige nu" hidden></section><div id="w-stream"></div>${end}</main>`
  };
  const dialogs = `<button id="w-up" class="icon" aria-label="Til toppen" hidden>${icon('up')}</button>
<dialog id="w-detail" aria-labelledby="w-detailTitle">
  <div class="dialoghead row between"><h2 id="w-detailTitle">Session</h2><button data-close class="icon" aria-label="Luk">${icon('close')}</button></div>
  <div id="w-detailContent"></div>
</dialog>
<dialog id="w-family" aria-labelledby="w-familyTitle">
  <div class="dialoghead row between"><h2 id="w-familyTitle">Beslægtede sessioner</h2><button data-close class="icon" aria-label="Luk">${icon('close')}</button></div>
  <p id="w-source"></p><div id="w-matches" aria-live="polite"></div>
</dialog>`;
  const bar = () => `<div class="wr-bar"><div class="wrap row between">
  <div class="row wr-brand"><b>&gt;|</b>Wrapped ${esc(year)}<span>${PRIVATE ? '· privat' : '· offentlig'}</span></div>
  <div class="row wr-views" role="group" aria-label="Visning">${VIEWS.map(name => `<button data-view="${name}" aria-pressed="${name === view}">${VIEW_NAMES[name]}</button>`).join('')}</div>
</div></div>`;

  // ---------------------------------------------------------------- engine state
  let root, view = 'floden';
  let el = id => document.getElementById('w-' + id);
  let stream, units = [], active = new Set(), terms = [], radius = 8, layout = () => {}, afterUpdate = () => {};
  const filter = { query: '', area: '', topic: '', only: false };
  let timer, frame;

  function topicsOptions() {
    const select = el('topic');
    select.length = 1;
    for (const topic of topicList) {
      if (!filter.area || String(topic.area) === filter.area) select.add(new Option(`${topic.name} (${topic.n})`, String(topic.id)));
    }
    select.value = filter.topic;
    if (select.value !== filter.topic) filter.topic = '';
  }
  function matches(session) {
    return (!filter.only || isOpen(session)) && (!filter.area || String(topicFor(session).area) === filter.area) &&
      (!filter.topic || String(session.k) === filter.topic) && terms.every(term => session.search.includes(term));
  }
  function viewTop() {
    const anchor = root.querySelector('.wr-view');
    return anchor ? anchor.getBoundingClientRect().top + scrollY : 0;
  }
  function redraw(reset = false) {
    if (reset && scrollY > viewTop()) scrollTo(0, viewTop());
    const rows = all.filter(matches);
    const filtered = !!(terms.length || filter.area || filter.topic || filter.only);
    el('results').hidden = !filtered;
    el('count').textContent = filter.only && !terms.length && !filter.area && !filter.topic ? `${rows.length} af ${openCount} åbne sessioner` : sessions(rows.length);
    const previous = units;
    units = [];
    layout(rows, reset, filtered);
    active = new Set();
    units.forEach((unit, index) => {
      const old = previous[index];
      if (!reset && old?.key === unit.key) {
        unit.slot = old.slot;
        if (unit.slot.firstChild) active.add(index);
      } else {
        unit.slot = document.createElement('div');
        unit.slot.className = 'slot';
        unit.slot.style.height = unit.height + 'px';
        if (old) old.slot.replaceWith(unit.slot);
        else stream.append(unit.slot);
      }
    });
    previous.slice(units.length).forEach(unit => unit.slot.remove());
    el('notice').textContent = rows.length ? `Hele perioden · ${sessions(rows.length)}` : 'Ingen sessioner matcher dine filtre.';
    update();
  }
  function update() {
    if (!root || !stream) return;
    el('up').hidden = scrollY < innerHeight + viewTop();
    if (units.length) {
      let low = 0, high = units.length - 1;
      while (low < high) {
        const mid = Math.floor((low + high) / 2);
        if (units[mid].slot.getBoundingClientRect().bottom < innerHeight / 2) low = mid + 1;
        else high = mid;
      }
      const start = Math.max(0, Math.min(low - radius, units.length - 2 * radius));
      const stop = Math.min(units.length, start + 2 * radius);
      const anchor = units[low].slot;
      const offset = anchor.getBoundingClientRect().top;
      for (const index of active) {
        if (index >= start && index < stop) continue;
        const slot = units[index].slot;
        slot.style.height = slot.getBoundingClientRect().height + 'px';
        slot.replaceChildren();
        active.delete(index);
      }
      for (let index = start; index < stop; index++) {
        if (active.has(index)) continue;
        const unit = units[index];
        unit.slot.style.height = '';
        unit.slot.innerHTML = unit.html();
        hydrate(unit.slot);
        active.add(index);
      }
      const shift = anchor.getBoundingClientRect().top - offset;
      if (shift && scrollY > 0) scrollBy(0, shift);
    }
    afterUpdate();
  }
  function schedule() {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(update);
  }
  function apply() {
    clearTimeout(timer);
    terms = fold(filter.query).split(/\s+/).filter(Boolean);
    redraw(true);
  }

  // ---------------------------------------------------------------- dialogs
  function openDetail(session) {
    if (!session) return;
    el('detailContent').innerHTML = detail(session);
    hydrate(el('detailContent'));
    el('detail').showModal();
    el('detail').scrollTop = 0;
  }
  function related(session) {
    if (!session) return;
    const dialog = el('family');
    el('source').textContent = 'Beslægtet med: ' + session.t;
    const found = session.rel.map(id => byId.get(id)).filter(Boolean).sort((left, right) => right.l - left.l);
    el('matches').innerHTML = found.map(item => `<div class="match">${picture(item)}<div>
      <div class="info">${state(item)}<time>${stamp(item.l)}</time><span>${prompts(item)}</span></div>${headline(item)}
      <p class="summary clamp">${esc(item.s)}</p>${actions(item, false)}</div></div>`).join('') || 'Ingen beslægtede sessioner fundet.';
    if (!dialog.open) dialog.showModal();
    dialog.scrollTop = 0;
  }

  // ---------------------------------------------------------------- views
  const VIEW_SETUP = {
    floden() {
      radius = 8;
      function card(session) {
        return `<article class="${color(session)}">
    <div class="markTime${isOpen(session) ? ' on' : ''}"><time title="Sidste prompt: ${stamp(session.l)}">${clock.format(session.l)}</time></div>
    ${session.th ? `<div class="art">${picture(session)}${state(session)}</div>` : ''}
    <div class="copy"><div class="row between">${topicButton(session)}${session.th ? '' : state(session)}<span class="info">${icon('chat')}${prompts(session)}</span></div>
      ${headline(session)}${tab(session)}<p class="summary clamp">${esc(session.s)}</p>${tags(session)}${actions(session)}
    </div></article>`;
      }
      layout = rows => {
        for (const [day, items] of group(rows, session => midnight(session.l))) {
          for (let index = 0; index < items.length; index += 2) {
            const pair = items.slice(index, index + 2);
            const heading = index === 0 ? `<h2 class="day">${icon('calendar')}${cap(longDay.format(day))} ${new Date(day).getFullYear()} <span>${items.length}</span></h2>` : '';
            const overlap = index + 2 < items.length;
            units.push({ key: pair.map(item => item.id).join() + items.length, height: innerWidth < 781 ? pair.length * 500 : 550,
              html: () => `${heading}<div class="pair${overlap ? ' overlap' : ''}">${pair.map(card).join('')}</div>` });
          }
        }
      };
    },

    baner() {
      radius = 16;
      let daily = false, selected;
      const small = matchMedia('(max-width:1000px)');
      function refreshSummary() {
        const text = el('picked')?.querySelector('.summary.clamp');
        if (text && el('expand')) el('expand').hidden = text.scrollHeight <= text.clientHeight;
      }
      function selectSession(session) {
        selected = session;
        el('picked').innerHTML = session ? detail(session) : '';
        const text = el('picked').querySelector('.summary');
        if (text) {
          text.classList.add('clamp');
          const expand = document.createElement('button');
          expand.id = 'w-expand';
          expand.textContent = 'Vis hele resuméet';
          expand.setAttribute('aria-expanded', 'false');
          expand.onclick = () => {
            const collapsed = text.classList.toggle('clamp');
            expand.setAttribute('aria-expanded', String(!collapsed));
            expand.textContent = collapsed ? 'Vis hele resuméet' : 'Vis mindre';
          };
          text.after(expand);
          refreshSummary();
        }
        el('inspector').scrollTop = 0;
        for (const button of stream.querySelectorAll('.track')) button.setAttribute('aria-pressed', String(button.dataset.track === session?.id));
      }
      viewHooks.resize = refreshSummary;
      viewHooks.click = target => {
        const button = target.closest('[data-track]');
        if (!button || !stream.contains(button)) return false;
        const session = byId.get(button.dataset.track);
        selectSession(session);
        if (small.matches) openDetail(session);
        return true;
      };
      function setScale(dayMode) {
        daily = dayMode;
        el('weekly').setAttribute('aria-pressed', String(!daily));
        el('daily').setAttribute('aria-pressed', String(daily));
        redraw(true);
      }
      el('weekly').onclick = () => setScale(false);
      el('daily').onclick = () => setScale(true);
      function ruler(start, label) {
        const ticks = daily ? ['00', '04', '08', '12', '16', '20'] : ['Ma', 'Ti', 'On', 'To', 'Fr', 'Lø', 'Sø'];
        return `<div class="scale"><span>${label}</span><div class="ticks${daily ? ' hours' : ''}">${ticks.map((tick, index) => `<span>${tick}${daily ? '' : `<b>${new Date(addDays(start, index)).getDate()}</b>`}</span>`).join('')}</div></div>`;
      }
      function scale(start, count) {
        const title = daily ? cap(longDay.format(start)) : `<strong>Uge ${weekNumber(start)}</strong> ${shortDay.format(start)} – ${shortDay.format(addDays(start, 6))}`;
        return `<div class="period row between"><h2>${title}</h2><span>${sessions(count)}</span></div>${ruler(start, 'Sidste prompt ↓')}`;
      }
      afterUpdate = function pinRuler() {
        const pin = el('pin');
        if (!pin) return;
        const top = el('controls').getBoundingClientRect().bottom;
        const current = [...active].map(index => units[index]).find(unit => {
          const bounds = unit.slot.getBoundingClientRect();
          return bounds.top <= top && bounds.bottom > top;
        });
        const scaleNode = current?.slot.querySelector('.scale');
        if (!current || (scaleNode && scaleNode.getBoundingClientRect().top >= top)) {
          pin.replaceChildren();
          return;
        }
        pin.style.top = top + 'px';
        const key = current.start + ':' + daily;
        if (pin.dataset.key === key && pin.firstChild) return;
        pin.dataset.key = key;
        pin.innerHTML = ruler(current.start, daily ? shortDay.format(current.start) : `Uge ${weekNumber(current.start)}`);
      };
      function track(session, start) {
        const finish = addDays(start, daily ? 1 : 7);
        const position = time => 100 * (Math.min(finish, Math.max(start, time)) - start) / (finish - start);
        const from = position(session.f), to = position(session.l);
        const label = `${session.t} · ${stamp(session.f)} → ${stamp(session.l)}${PRIVATE ? ' · ' + (session.o ? 'Åben nu' : 'Lukket') : ''}`;
        return `<button class="track ${color(session)}${daily ? ' d' : ''}" data-track="${esc(session.id)}" aria-label="${esc(label)}" title="${esc(label)}" aria-pressed="${session === selected}">
    <span class="label row">${picture(session)}<span><b>${esc(session.t)}</b><small>${clock.format(session.l)} · ${prompts(session)}</small></span></span>
    <span class="ruler"><span class="duration${isOpen(session) ? ' on' : ''}${session.f < start ? ' earlier' : ''}" data-css="right:${(100 - to).toFixed(3)}%;width:${(to - from).toFixed(3)}%"></span></span></button>`;
      }
      layout = (rows, reset) => {
        if (reset || !selected || !rows.includes(selected)) selectSession(rows[0]);
        for (const [start, items] of group(rows, session => daily ? midnight(session.l) : monday(session.l))) {
          let first = true;
          for (const [index, lane] of group(items, session => topicFor(session).area)) {
            const name = index >= 0 ? areas[index].name : 'Uden område';
            const heading = `<button class="lane row ${colorClass(index)}"${index >= 0 ? ` data-area="${index}"` : ''}><i></i>${esc(name)} <small>${lane.length}</small>${icon('arrow')}</button>`;
            lane.forEach((session, offset) => {
              const prefix = (first ? scale(start, items.length) : '') + (offset === 0 ? heading : '');
              units.push({ start, key: session.id + prefix, height: (first ? 100 : 0) + (offset === 0 ? 44 : 0) + (innerWidth < 621 ? 65 : 52), html: () => prefix + track(session, start) });
              first = false;
            });
          }
        }
      };
    },

    ugeavisen() {
      radius = 5;
      const breaking = el('breaking');
      const oneColumn = matchMedia('(max-width:680px)'), twoColumns = matchMedia('(max-width:1000px)');
      let columnsNow = 0;
      viewHooks.resize = () => {
        const columns = oneColumn.matches ? 1 : twoColumns.matches ? 2 : 3;
        if (columnsNow && columns !== columnsNow) redraw();
      };
      function liveBox(rows, filtered) {
        const live = PRIVATE ? rows.filter(session => session.o).slice(0, 3) : [];
        breaking.hidden = !live.length || filter.only;
        breaking.innerHTML = breaking.hidden ? '' : `<button id="w-liveTitle"><span class="status live">Lige nu</span><small>${filtered ? 'Vis åbne' : `${esc(openCount)} åbne`} ${icon('arrow')}</small></button>` +
          live.map(session => `<button class="flash row" data-detail="${esc(session.id)}">${picture(session)}<span>${esc(session.t)}</span></button>`).join('');
        if (!breaking.hidden) el('liveTitle').onclick = () => { filter.only = true; if (el('only')) el('only').checked = true; apply(); };
      }
      function digest(start, items) {
        const counts = [...group(items, session => session.k)].sort((left, right) => right[1].length - left[1].length).slice(0, 3);
        const total = items.reduce((sum, session) => sum + Number(session.n), 0);
        return `<section class="digest"><h2>Uge <em>${weekNumber(start)}</em></h2>
    <span class="dateline">${shortDay.format(start)} – ${shortDay.format(addDays(start, 6))} ${new Date(start).getFullYear()}</span>
    <div class="figures"><span><b>${items.length}</b> ${items.length === 1 ? 'session' : 'sessioner'}</span><span><b>${total.toLocaleString('da-DK')}</b> prompts</span>${PRIVATE ? `<span><b>${items.filter(item => item.o).length}</b> åbne</span>` : ''}</div>
    <h3>Ugens største emner</h3>
    ${counts.map(([id, grouped]) => {
      const topic = topicMap.get(id) || NO_TOPIC;
      const share = (100 * grouped.length / counts[0][1].length).toFixed(1);
      return topic === NO_TOPIC
        ? `<span class="rank"><span>${esc(topic.name)} <b>${grouped.length}</b></span><i data-css="--share:${share}%"></i></span>`
        : `<button class="rank" data-topic="${esc(topic.id)}"><span>${esc(topic.name)} <b>${grouped.length}</b></span><i data-css="--share:${share}%"></i></button>`;
    }).join('')}
  </section>`;
      }
      function story(session) {
        return `<div class="info">${state(session)}<time title="Sidste prompt">${stamp(session.l)}</time><span>${prompts(session)}</span></div>
    ${topicButton(session)}${headline(session)}${tab(session)}<p class="summary clamp">${esc(session.s)}</p>${tags(session)}${actions(session)}`;
      }
      layout = (rows, reset, filtered) => {
        liveBox(rows, filtered);
        const columns = oneColumn.matches ? 1 : twoColumns.matches ? 2 : 3;
        columnsNow = columns;
        for (const [start, items] of group(rows, session => monday(session.l))) {
          const [latest, ...rest] = items;
          units.push({ key: `${columns}/${start}/${items.length}`, height: columns === 1 ? 850 : 440, html: () => {
            const lead = `<article class="lead">${picture(latest)}<div>${story(latest)}</div></article>`;
            const stats = digest(start, items);
            return `<div class="edition">${columns === 1 ? stats + lead : lead + stats}</div>`;
          } });
          const articles = [...group(rest, session => session.k).values()].flat();
          for (let offset = 0; offset < articles.length; offset += columns) {
            const row = articles.slice(offset, offset + columns);
            units.push({ key: row.map(item => item.id).join(), height: row.some(item => item.th) ? 540 : 370,
              html: () => `<div class="columns">${row.map(item => `<article>${picture(item)}${story(item)}</article>`).join('')}</div>` });
          }
        }
      };
    }
  };
  let viewHooks = {};

  // ---------------------------------------------------------------- theme
  const media = matchMedia('(prefers-color-scheme:dark)');
  const dark = () => root.dataset.theme ? root.dataset.theme === 'dark' : media.matches;
  function showTheme() {
    const button = el('theme');
    if (!button) return;
    button.innerHTML = icon(dark() ? 'sun' : 'moon');
    button.setAttribute('aria-label', dark() ? 'Skift til lyst tema' : 'Skift til mørkt tema');
  }

  // ---------------------------------------------------------------- render a view
  function render(name, keepScroll) {
    view = VIEWS.includes(name) ? name : 'floden';
    const wasBelow = keepScroll && root.querySelector('.wr-view') && scrollY > viewTop();
    for (const dialog of root.querySelectorAll('dialog[open]')) dialog.close();
    units = [];
    active = new Set();
    viewHooks = {};
    afterUpdate = () => {};
    root.dataset.view = view;
    root.innerHTML = bar() + intro() + `<div class="wr-view">${HEADERS[view]()}${controls()}${MAINS[view]()}</div>` + dialogs;
    hydrate(root);
    stream = el('stream');
    const area = el('area');
    areas.forEach((item, index) => area.add(new Option(`${item.name} (${item.n})`, String(index))));
    area.value = filter.area;
    if (area.value !== filter.area) filter.area = '';
    topicsOptions();
    el('query').value = filter.query;
    if (el('only')) el('only').checked = filter.only;
    showTheme();
    VIEW_SETUP[view]();
    terms = fold(filter.query).split(/\s+/).filter(Boolean);
    redraw(false);
    if (wasBelow) scrollTo(0, viewTop());
  }

  function setView(name, fromHash) {
    if (!VIEWS.includes(name)) return;
    store(STORE_VIEW, name);
    if (!fromHash) {
      try { history.replaceState(null, '', '#' + name); } catch (error) { location.hash = name; }
    }
    if (name !== view || !root.querySelector('.wr-view')) render(name, true);
  }

  function wire() {
    root.addEventListener('click', event => {
      const target = event.target;
      if (!(target instanceof Element)) return;
      if (viewHooks.click && viewHooks.click(target)) return;
      const button = target.closest('button');
      if (!button || !root.contains(button)) return;
      const data = button.dataset;
      if (button.id === 'w-theme') {
        root.dataset.theme = dark() ? 'light' : 'dark';
        store(STORE_THEME, root.dataset.theme);
        showTheme();
        return;
      }
      if (button.id === 'w-up') { scrollTo(0, viewTop()); return; }
      if (button.id === 'w-clear') {
        filter.query = filter.area = filter.topic = '';
        filter.only = false;
        el('query').value = el('area').value = '';
        if (el('only')) el('only').checked = false;
        topicsOptions();
        apply();
        return;
      }
      if (data.view) { setView(data.view); return; }
      if ('close' in data) button.closest('dialog').close();
      if (data.rel) related(byId.get(data.rel));
      if (data.detail) {
        el('family').close();
        openDetail(byId.get(data.detail));
      }
      if ('topic' in data || 'area' in data) {
        el('detail').close();
        el('family').close();
        const topic = 'topic' in data ? topicList.find(item => String(item.id) === data.topic) : null;
        filter.area = data.area ?? (topic && topic.area >= 0 ? String(topic.area) : '');
        el('area').value = filter.area;
        filter.topic = data.topic ?? '';
        topicsOptions();
        apply();
        if (scrollY < viewTop()) scrollTo(0, viewTop());
      }
    });
    root.addEventListener('input', event => {
      if (event.target.id !== 'w-query') return;
      filter.query = event.target.value;
      clearTimeout(timer);
      timer = setTimeout(apply, 180);
    });
    root.addEventListener('change', event => {
      const id = event.target.id;
      if (id === 'w-area') { filter.area = event.target.value; topicsOptions(); apply(); }
      else if (id === 'w-topic') { filter.topic = event.target.value; apply(); }
      else if (id === 'w-only') { filter.only = event.target.checked; apply(); }
    });
    root.addEventListener('error', event => { if (event.target.tagName === 'IMG') event.target.hidden = true; }, true);
    addEventListener('scroll', schedule, { passive: true });
    addEventListener('resize', () => { schedule(); if (viewHooks.resize) viewHooks.resize(); });
    addEventListener('hashchange', () => {
      const name = location.hash.slice(1);
      if (VIEWS.includes(name)) setView(name, true);
    });
    media.addEventListener('change', showTheme);
  }

  function start() {
    root = document.getElementById('wrapped-root');
    if (!root) {
      root = document.createElement('div');
      root.id = 'wrapped-root';
      document.body.append(root);
    }
    root.dataset.mode = PRIVATE ? 'private' : 'public';
    const theme = store(STORE_THEME);
    if (theme === 'dark' || theme === 'light') root.dataset.theme = theme;
    if (!W) {
      root.innerHTML = '<p class="wrap wr-empty">Ingen Wrapped-data fundet.</p>';
      return;
    }
    const fromHash = location.hash.slice(1);
    const saved = store(STORE_VIEW);
    wire();
    render(VIEWS.includes(fromHash) ? fromHash : VIEWS.includes(saved) ? saved : 'floden', false);
    if (location.hash.slice(1) !== view) { try { history.replaceState(null, '', '#' + view); } catch (error) { /* ignore */ } }
  }

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
  else start();
})();
