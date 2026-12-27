const $ = id => document.getElementById(id);
const [token, startAt] = location.hash.slice(1).split('/');
const SHORTEST = 0.1, LONGEST_SHARE = 600, BIG_SHARE = 500; // seconds, and MB that ask before uploading

const video = $('video'), strip = $('strip'), film = $('film');
let clips = [], connected = false, clip = null;
let clipSeconds = 30, bookmarking = false; // from the settings: how far a clip reaches back, and which way of recording is on
let trimIn = 0, trimOut = 0, from = 0, to = 0; // trim, and the part of the clip the strip shows
let uploading = new Map(); // id -> percent
let preparing = ''; // the clip whose upload waits for a copy that every browser plays
const titles = new Map(); // typed but not saved yet

// ---- title bar -------------------------------------------------------------

// Our own window has no title bar, so the page draws one. Edge's app window has its own.
const host = window.chrome?.webview;
if (host) {
  document.documentElement.classList.add('framed');
  $('window').hidden = false;
  for (const el of $('window').querySelectorAll('button')) el.onclick = () => host.postMessage(el.dataset.does);
  for (const el of $('window').querySelectorAll('i')) el.onpointerdown = e => { if (e.button === 0) host.postMessage(el.dataset.does); };
  host.addEventListener('message', e => {
    const maximized = e.data === 'maximized', button = $('window').querySelector('[data-does=maximize]');
    document.documentElement.classList.toggle('maximized', maximized);
    button.title = button.ariaLabel = maximized ? 'Restore' : 'Maximize';
  });
  host.postMessage('ready');
}
// A file dropped here would replace the page, and the buttons with it.
for (const name of ['dragover', 'drop']) addEventListener(name, e => e.preventDefault());

// ---- server ----------------------------------------------------------------

async function call(path, body) {
  const method = body === undefined ? 'GET' : 'POST', task = `${method} ${path.split(/[/?]/)[1]}`;
  const response = await fetch(path, {
    method,
    headers: { 'X-Token': token },
    body: body === undefined ? undefined : JSON.stringify(body),
  }).catch(() => null);
  const data = await response?.json().catch(() => null) ?? {};
  if (!response?.ok) throw Object.assign(new Error(data.error || 'BabaClips stopped responding. Close this window and open it again.'), { task });
  if (task === failedTask) hideProblem(); // it worked this time
  return data;
}
const media = (kind, id) => `/${kind}/${id}?k=${token}`;

const events = new EventSource(`/events?k=${token}`);
events.onmessage = e => {
  const m = JSON.parse(e.data);
  if (m.type === 'clips') { refresh(); if (inSettings()) call('/settings').then(o => { options.storage = o.storage; paintStorage(); }, () => {}); }
  if (m.type === 'settings') showSettings();
  if (m.type === 'status') paintStatus(m.status);
  if (m.type === 'move') {
    if (!m.move && options?.move) say('Your clips are in the new folder now');
    if (options) { options.move = m.move; paintMove(); }
    if (m.move?.state === 'stuck' && !inSettings()) fail(`Some clips haven't moved yet. ${m.move.problem}`, 'POST move');
  }
  if (m.type === 'import') {
    if (options) { options.import = m.import ?? null; options.missed = m.missed ?? []; paintImport(); }
    const took = m.takenOut ? `Took out ${count(m.takenOut, 'clip')}. ` : '';
    const tell = m.problem || m.missed?.length ? text => fail(text, 'POST medal') : say;
    if (!m.import) tell(m.missed.length && !m.problem ? `${took}Imported ${count(m.count, 'clip')} from Medal. ${count(m.missed.length, 'post')} couldn't be downloaded. Settings lists ${m.missed.length === 1 ? 'it' : 'them'}.`
      : m.problem ? `${took}Imported ${count(m.count, 'clip')} from Medal, but not all of them. ${m.problem} Import again to get the rest.`
      : m.takenOut && !m.count ? `Took out ${count(m.takenOut, 'clip')}. Medal still has ${m.takenOut === 1 ? 'it' : 'them'}.` : `${took}Imported ${count(m.count, 'clip')} from Medal`);
  }
  if (m.type === 'update') { paintUpdate(m); if (m.problem) fail(m.problem, 'POST update'); }
  if (m.type === 'notice') say(m.message);
  if (m.type === 'progress') { uploading.set(m.id, m.percent); preparing = m.preparing ? m.id : ''; paintActions(); }
  if (m.type === 'preparing' && m.id === clip?.id && !playsAsIs(clip)) {
    if (m.ready) { $('making').hidden = true; video.src = media('playable', clip.id); paintFilm(); }
    else sayMaking(m.problem ?? `Getting the picture ready, ${m.percent}%`);
  }
  if (m.type === 'mixing' && mixing) mixing.textContent = `Saving, ${m.percent}%`;
  if (m.type === 'combining' && joining) $('join').querySelector('.main').textContent = `Combining, ${m.percent}%`;
  if (m.type === 'sharing') { paintSending(m.sharing); if (!m.sharing) sharedAll(m); }
  if (m.type === 'failed') { uploading.delete(m.id); paintActions(); fail(m.message, 'POST upload'); }
  if (m.type === 'uploaded') {
    uploading.delete(m.id);
    titles.delete(m.id);
    refresh();
    copy(m.id, m.url, 'Shared. The link is on your clipboard.');
    if (m.warning) fail(m.warning, 'POST unshare');
    if (inSettings()) loadSharing();
  }
};
addEventListener('focus', () => refresh());

// ---- shelf -----------------------------------------------------------------

async function refresh(select) {
  let data;
  try { data = await call('/clips'); } catch (e) { fail(e); return; }
  clips = data.clips;
  ({ connected, clipSeconds, bookmarking } = data);
  if (!clips.length) { expand(false); paintStart(data); }
  $('expand').disabled = !clips.length;
  const asked = clips.find(c => c.id === select);
  if (asked && !matches(asked)) filter.kind = ''; // a trim you just made shouldn't be hidden
  if (asked && !found(asked)) closeSearch();
  paintShelf();

  const wanted = clips.find(c => c.id === (select ?? clip?.id)) ?? visible()[0] ?? null;
  if (inSettings()) { clip = wanted ?? clip; return; }
  if (wanted?.id !== clip?.id || !clip) { open(wanted); settle(!!asked); } // back from a new trim is the clip it came from
  else {
    clip = wanted;
    if (clip && document.activeElement !== $('title')) $('title').value = titleOf(clip);
    paintActions();
    if (clip && !onDeepLol.has(clip.id)) askDeepLol(clip); // its match may only just be known
  }
}
/** What you see until there's a clip. */
function paintStart({ games, clipHotkey }) {
  const named = games.length > 6 ? [...games.slice(0, 5), `${games.length - 5} more`] : games;
  $('start-games').textContent = games.length
    ? `${new Intl.ListFormat('en').format(named)} ${games.length === 1 ? 'works' : 'work'} right away. Add any other game once, while it's open.`
    : 'No games are on your list yet. Add one once, while it\'s open.';
  const key = showKey(clipHotkey), tilde = clipHotkey === 'Tilde';
  $('start-key').textContent = tilde ? '~' : key;
  $('start-key').className = !tilde && key.length > 2 ? 'long' : '';
  $('start-press').textContent = `Press ${tilde ? '~' : key} after a good play`;
  $('start-does').textContent = (tilde ? 'It\'s the key left of 1. ' : '') + (bookmarking
    ? 'It bookmarks the moment. The whole game is recorded, and shows up here once you close it.'
    : `It saves the last ${lengthName(clipSeconds)}, and the clip shows up here.`);
  $('start-share').textContent = connected ? 'Share puts the clip online and copies its link.' : 'Sharing needs the key file you were sent. Everything else works without it.';
  $('start-connect').hidden = connected;
}
async function settingsAt(id) {
  await showSettings(id);
  $(id).scrollIntoView({ block: 'center' });
}
$('start-add').onclick = () => settingsAt('add-game');
$('start-change').onclick = () => settingsAt('clip-key');
$('start-connect').onclick = async () => { if (await connect()) refresh(); };
$('start-medal').onclick = async () => { await settingsAt('medal'); $('medal').click(); };
const titleOf = c => titles.get(c.id) ?? c.title ?? '';
const playedAs = c => [...new Set(c.played.map(p => p.character))].join(', ');
const timeOf = c => new Date(c.saved).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
/** What a clip is called in the list: your title, or who you played, or when it was. */
const labelOf = c => titleOf(c) || playedAs(c) || timeOf(c);

// What the two filters are set to. Empty means everything.
const filter = { game: '', kind: '' };

// A shared trim counts as both trimmed and shared.
const matches = (c, { game, kind } = filter) => (!game || c.game === game)
  && (!kind || (kind === 'shared' ? !!c.url : c.kind === kind));
const visible = () => clips.filter(c => matches(c) && found(c));

function paintShelf() {
  if (!clips.some(c => c.game === filter.game)) filter.game = '';

  const list = $('list'), scroll = list.scrollTop, focused = document.activeElement?.dataset?.id;
  const loaded = new Map([...list.querySelectorAll('.clip img')].map(image => [image.closest('.clip').dataset.id, image])); // so they don't flicker
  nearby.disconnect();
  list.replaceChildren();
  let day = '';
  for (const c of clips.filter(c => matches(c))) { // the search hides rows in sift()
    const label = dayOf(new Date(c.saved));
    if (label !== day) list.append(make('h2', { textContent: day = label }));
    const still = make('span', { className: 'still' });
    const image = loaded.get(c.id) ?? make('img', { alt: '' });
    image.onerror = () => image.remove();
    still.append(image);
    nearby.observe(still);
    if (c.duration) still.append(make('span', { className: 'time', textContent: brief(c.duration) }));
    const about = make('span', { className: 'about' }), first = make('span', {}), kinds = make('span', {});
    const time = timeOf(c), called = labelOf(c), who = playedAs(c);
    // Kills, deaths and assists. A recording can hold more than one match.
    // Siege has one entry for each round, which add up by match.
    const matches = new Map();
    for (const p of c.played) if (p.kills !== null) {
      const total = matches.get(p.match ?? p) ?? [0, 0, 0];
      matches.set(p.match ?? p, [total[0] + p.kills, total[1] + p.deaths, total[2] + p.assists]);
    }
    const score = [...matches.values()].map(total => total.join('/')).join(', ');
    first.append(make('b', { textContent: called, title: called === time ? '' : called }), gameTag(c.game));
    if (who && who !== called) kinds.append(make('span', { className: 'who', textContent: who, title: who }));
    if (score) kinds.append(make('span', { className: 'score', textContent: score, title: `Kills, deaths and assists: ${score}` }));
    else if (called !== time) kinds.append(make('time', { textContent: time })); // a score already tells recordings apart
    if (c.kind !== 'clip') { // the card's colour says it too, but not to everyone
      const name = { trim: 'Trimmed clip', combined: 'Combined clip', session: 'Full recording' }[c.kind];
      const kind = make('em', { className: 'kind', role: 'img', ariaLabel: name, title: name });
      kind.append(line(types[c.kind].symbol));
      kinds.append(kind);
    }
    if (c.kind === 'session' && c.bookmarks.length) {
      const marks = make('span', { className: 'marks', textContent: c.bookmarks.length, title: count(c.bookmarks.length, 'bookmark') });
      marks.prepend(line(PAW));
      kinds.append(marks);
    }
    if (c.url) kinds.append(make('em', { className: 'shared', textContent: 'Shared' }));
    about.append(first);
    if (kinds.childElementCount) about.append(kinds);
    const row = make('button', { className: 'clip', title: called === time ? '' : time });
    row.dataset.id = c.id;
    row.style.setProperty('--game', colorOf(c.game));
    row.style.setProperty('--type', types[c.kind].color);
    row.setAttribute('aria-current', c.id === clip?.id && !inSettings());
    row.append(still, about);
    row.onclick = e => pick(c, e);
    list.append(row);
  }
  sift();
  list.scrollTop = scroll;
  if (focused) list.querySelector(`[data-id="${focused}"]`)?.focus();
}
// Pictures load within one screen of what you see. Those you scroll past are given up, because the browser asks for only six things
// at once, and hundreds of pictures in line would hold up the clip you click. Those far away are let go, which saves memory.
const nearby = new IntersectionObserver(entries => {
  for (const { target, isIntersecting } of entries) {
    const image = target.querySelector('img');
    if (!isIntersecting) image?.removeAttribute('src');
    else if (image && !image.hasAttribute('src')) image.src = media('thumbnail', target.closest('.clip').dataset.id);
  }
}, { root: $('list'), rootMargin: '100% 0px' });
function gameTag(game) {
  const text = shortNames[game] ?? game, tag = make('em', { className: 'game', textContent: text, title: game });
  tag.classList.toggle('whole', text.length <= 9); // a long title gives way to it, not the other way round
  return tag;
}
$('show-all').onclick = () => { filter.game = filter.kind = ''; closeSearch(); paintShelf(); open(visible()[0] ?? null); };

/** Puts a clip in the player. In the library, where the player rests, it's only the one you go back to. */
function open(next) {
  clip = next;
  if (failedTask === 'play') hideProblem();
  hideSettings();
  for (const row of document.querySelectorAll('.clip')) row.setAttribute('aria-current', row.dataset.id === clip?.id);
  showCurrent();
  video.pause();
  unopened = expanded;
  settle();
  if (!clip || expanded) { closeSound(); leaveFull(); filmJob++; video.removeAttribute('src'); video.load(); return; }

  const readable = !!clip.duration;
  $('unplayable').hidden = readable;
  $('glow').hidden = !readable;
  if (readable) { $('screen').style.setProperty('--w', clip.width); $('screen').style.setProperty('--h', clip.height); }
  for (const id of ['player', 'heading', 'strip', 'save', 'share']) $(id).hidden = !readable;
  filmJob++;
  film.width = film.width; // clear the last clip's frames
  $('making').hidden = true;
  if (readable && playsAsIs(clip)) video.src = media('video', clip.id); else { video.removeAttribute('src'); video.load(); }
  if (readable && !playsAsIs(clip)) prepare(clip);
  from = 0; to = clip.duration || 1;
  trimIn = 0; trimOut = to;
  mark = -1; wide = null;
  drawMarks();
  drawLevels();
  $('title').value = titleOf(clip);
  $('title').placeholder = `Name this ${clip.kind === 'session' ? 'recording' : 'clip'}`;
  paintTrim();
  paintFilm();
  wake();
  askDeepLol(clip);
}

// What players call them, for the small tag in the list. Other games show their whole name, cut off if it's long.
const shortNames = { 'League of Legends': 'LoL', 'Rainbow Six Siege': 'Siege', 'Path of Exile': 'PoE' };

// Each game keeps its own Nord colour, so you can find it at a glance.
const gameColors = { 'League of Legends': 13, Deadlock: 12, 'Rainbow Six Siege': 9, 'Path of Exile': 15, Minecraft: 7, Desktop: 4 };
function colorOf(game) {
  const spare = [7, 9, 12, 13, 15];
  const n = gameColors[game] ?? spare[[...game].reduce((sum, ch) => (sum * 31 + ch.charCodeAt(0)) >>> 0, 7) % spare.length];
  return `var(--nord${n})`;
}

// ---- filters ---------------------------------------------------------------

// Drawn for BabaClips, not the games' own artwork. Other games get their initials.
const ALL = 'M4 5h7v6H4zM13 5h7v6h-7zM4 13h7v6H4zM13 13h7v6h-7z';
const gameSymbols = {
  'League of Legends': 'M5 4l10 10M19 4L9 14M5 14l5 5M19 14l-5 5M7.5 16.5L5 19M16.5 16.5L19 19',
  Deadlock: 'M7.5 16V5h9v11M3.5 16.5c5 2.6 12 2.6 17 0M7.5 12.5h9',
  'Rainbow Six Siege': 'M12 3.5l7.5 2.7v5.3c0 4.5-3.2 7.6-7.5 9-4.3-1.4-7.5-4.5-7.5-9V6.2zM8.5 10.5h7',
  'Path of Exile': 'M7 4.5h10l4 5.5-9 10.5L3 10zM3 10h18M9 10l3 10 3-10-3-5.5z',
  Minecraft: 'M12 3l8 4.5v9L12 21l-8-4.5v-9zM4 7.5l8 4.5 8-4.5M12 12v9',
  Desktop: 'M3 5h18v11.5H3zM9 20h6M12 16.5V20',
};
const JOINED = 'M2.5 7h19v10h-19zM8.8 7v10M15.2 7v10';
// The colours are the ones of the tags in the list.
const types = {
  '': { name: 'All types', short: 'All types', color: 'var(--ink)', symbol: ALL },
  session: { name: 'Full recordings', short: 'Full', color: 'var(--session)', symbol: 'M3.5 5.5h17v13h-17zM7.5 5.5v13M16.5 5.5v13M3.5 9.8h4M3.5 14.2h4M16.5 9.8h4M16.5 14.2h4' },
  clip: { name: 'Clips', short: 'Clips', color: 'var(--play)', symbol: 'M3.5 6h12v12h-12zM15.5 10.5l5-3v9l-5-3' },
  trim: { name: 'Trimmed clips', short: 'Trimmed', color: 'var(--trim)', symbol: 'M3.5 6.5a2.5 2.5 0 105 0a2.5 2.5 0 10-5 0M3.5 17.5a2.5 2.5 0 105 0a2.5 2.5 0 10-5 0M8.2 8L20 17M8.2 16L20 7' },
  combined: { name: 'Combined clips', short: 'Combined', color: 'var(--combined)', symbol: JOINED },
  shared: { name: 'Shared clips', short: 'Shared', color: 'var(--on)', symbol: 'M10 14a4 4 0 005.7 0l3-3A4 4 0 0013 5.3l-1.3 1.3M14 10a4 4 0 00-5.7 0l-3 3A4 4 0 0011 18.7l1.3-1.3' },
};

function line(path) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg'), shape = document.createElementNS(svg.namespaceURI, 'path');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', true);
  shape.setAttribute('d', path);
  svg.append(shape);
  return svg;
}
const initials = game => (game.replace(/['’]/g, '').match(/[\p{L}\p{N}]+/gu) ?? ['?']).slice(0, 2).map(word => [...word][0].toUpperCase()).join('');
function gameBadge(game) {
  const badge = make('i', { className: game ? 'badge' : 'badge all' });
  if (game) badge.style.setProperty('--tone', colorOf(game));
  const symbol = game ? gameSymbols[game] : ALL;
  badge.ariaHidden = true;
  badge.append(symbol ? line(symbol) : initials(game));
  return badge;
}
function kindBadge(kind) {
  const badge = make('i', { className: 'badge kind' });
  badge.style.setProperty('--tone', types[kind].color);
  badge.append(line(types[kind].symbol));
  return badge;
}

// Each number is what you'd see after picking that, so it follows the other filter and the search.
const countWith = change => clips.filter(c => matches(c, { ...filter, ...change }) && found(c)).length;

function paintFilters() {
  $('top').querySelector('h2 small').textContent = clips.length ? clips.length.toLocaleString() : '';
  $('filters').hidden = !clips.length || selecting();
  const games = new Set(clips.map(c => c.game)).size, { game, kind } = filter, n = countWith({});
  const shown = kind ? count(n, kind === 'session' ? 'recording' : 'clip') : `${n} ${query.length ? 'found' : 'in all'}`; // "Clips" is one of the types
  const paint = (id, badge, name, detail, title, tone) => {
    const text = make('span', {});
    text.append(make('b', { textContent: name }), make('small', { textContent: detail }));
    $(id).replaceChildren(badge, text, line(DOWN));
    $(id).title = title;
    $(id).classList.toggle('picked', !!tone);
    $(id).style.setProperty('--tone', tone);
  };
  paint('game', gameBadge(game), game ? shortNames[game] ?? game : 'All games', game ? shown : count(games, 'game'), game, game && colorOf(game));
  paint('kind', kindBadge(kind), types[kind].short, shown, kind && types[kind].name, kind && types[kind].color);
}

function filterRow(which, value, badge, name, tone) {
  const n = countWith({ [which]: value });
  const row = menuRow(name, filter[which] === value, () => {
    filter[which] = value;
    paintShelf();
    if (!visible().some(c => c.id === clip?.id)) open(visible()[0] ?? null);
  });
  row.classList.toggle('none', !n);
  row.style.setProperty('--tone', tone);
  row.prepend(badge);
  row.append(make('small', { textContent: n }));
  return row;
}
/** One line in a menu, here and in Settings. */
function menuRow(name, current, pick) {
  const row = make('button', {});
  row.append(make('span', { textContent: name, title: name }));
  if (current) { row.setAttribute('aria-current', true); row.append(line(CHECK)); }
  row.onclick = () => { row.closest('.menu').hidePopover(); pick(); };
  return row;
}
const PAW = 'M1.7 11a2.3 3 0 104.6 0a2.3 3 0 10-4.6 0zM6.7 5.5a2.3 3 0 104.6 0a2.3 3 0 10-4.6 0zM12.7 5.5a2.3 3 0 104.6 0a2.3 3 0 10-4.6 0zM17.7 11a2.3 3 0 104.6 0a2.3 3 0 10-4.6 0zM12 11.5c3.5 0 6.5 4 6.5 6.8 0 2.4-2 3.200-3.6 2.9-1-.2-1.9-.5-2.9-.5s-1.9.3-2.9.5c-1.6.3-3.6-.5-3.6-2.9 0-2.800 3-6.8 6.5-6.8z'; // a bookmark
const CHECK = 'M5 12.5l4.5 4.5L19 7.5', DOWN = 'M6 9l6 6 6-6';

function paintGameMenu() {
  const totals = new Map(), wanted = $('find-game').value.trim().toLowerCase();
  for (const c of clips) totals.set(c.game, (totals.get(c.game) ?? 0) + 1);
  const games = [...totals.keys()].sort((a, b) => totals.get(b) - totals.get(a) || a.localeCompare(b));
  const found = games.filter(g => [g, shortNames[g] ?? '', initials(g)].some(name => name.toLowerCase().includes(wanted)));
  const rows = found.map(g => filterRow('game', g, gameBadge(g), g, colorOf(g)));
  if (!wanted) rows.unshift(filterRow('game', '', gameBadge(''), 'All games', 'var(--soft)'));
  $('game-menu').querySelector('.find').hidden = games.length < 9;
  $('game-menu').querySelector('div').replaceChildren(...rows);
  $('game-menu').querySelector('p').textContent = found.length ? '' : 'No game with that name.';
}
$('find-game').oninput = () => { paintGameMenu(); $('game-menu').querySelector('div').scrollTop = 0; };

// Filled when it opens, and left alone while it's open, so a new clip can't move a row under the pointer.
function hangMenu(button, menu, fill) {
  menu.addEventListener('beforetoggle', e => {
    button.classList.toggle('open', e.newState === 'open');
    if (e.newState !== 'open') return;
    fill();
    // The browser focuses this as the menu opens, before any key can arrive.
    (menu.querySelector('.find:not([hidden]) input') ?? menu.querySelector('[aria-current]') ?? menu.querySelector('button')).autofocus = true;
    requestAnimationFrame(() => unfold(button, menu)); // it's open by then, but not painted yet
  });
  menu.addEventListener('toggle', e => { if (e.newState === 'open') menu.querySelector('[aria-current]')?.scrollIntoView({ block: 'nearest' }); });
  menu.addEventListener('keydown', e => {
    e.stopPropagation(); // or Space would play the clip and Escape would leave Settings
    const rows = [...menu.querySelectorAll('button')], at = rows.indexOf(document.activeElement);
    if (e.key === 'Enter' && at < 0) { if (e.target.value.trim()) rows[0]?.click(); return; }
    const next = { ArrowDown: at + 1, ArrowUp: at - 1, Home: at < 0 ? null : 0, End: at < 0 ? null : rows.length - 1 }[e.key];
    if (next === undefined || next === null) return;
    e.preventDefault();
    (rows[next] ?? (next < 0 ? menu.querySelector('.find:not([hidden]) input') : null))?.focus();
  });
  button.addEventListener('keydown', e => {
    if (e.key === 'ArrowDown') { e.preventDefault(); menu.showPopover({ source: button }); }
  });
}
/** The menu springs out of its button, up or down, and its rows follow one after the other. Closing is a quick fade in app.css. */
function unfold(button, menu) {
  if (calm.matches || !menu.matches(':popover-open')) return;
  const up = menu.getBoundingClientRect().top < button.getBoundingClientRect().top, from = up ? 10 : -10;
  menu.style.transformOrigin = up ? 'bottom' : 'top';
  menu.animate({ opacity: [0, 1], scale: ['1 .86', '1 1'], translate: [`0 ${from}px`, '0 0'] }, { duration: 260, easing: 'cubic-bezier(.25, 1.35, .45, 1)' });
  const rows = [...menu.querySelectorAll('button')].slice(0, 9);
  if (up) rows.reverse();
  rows.forEach((row, i) => row.animate({ opacity: [0, 1], translate: [`0 ${from}px`, '0 0'] },
    { duration: 220, delay: 30 + i * 22, easing: 'cubic-bezier(.2, .8, .3, 1)', fill: 'backwards' }));
}
for (const which of ['game', 'kind']) hangMenu($(which), $(`${which}-menu`), () => {
  const menu = $(`${which}-menu`);
  const filters = $('filters').getBoundingClientRect(), wide = Math.min(filters.width, 296);
  menu.style.setProperty('--top', `${filters.bottom + 8}px`);
  menu.style.setProperty('--wide', `${wide}px`);
  menu.style.setProperty('--left', `${Math.min($(which).getBoundingClientRect().left, filters.right - wide)}px`);
  $('find-game').value = '';
  $('find-game').autofocus = false;
  if (which === 'game') paintGameMenu();
  else menu.querySelector('div').replaceChildren(...Object.entries(types).map(([kind, t]) => filterRow('kind', kind, kindBadge(kind), t.name, t.color)));
});

// ---- search ----------------------------------------------------------------

// In a wide list the field is always there. Otherwise the magnifying glass grows into one that covers the two filters, which
// still count, so it names the ones that are on. Closing it clears it, so a search can't be left on unseen.
let query = [];
const plain = text => text.normalize('NFD').replace(/[\u0300-\u036f'’.]/g, '').toLowerCase(); // kaisa finds Kai'Sa

// In your own language and in English: "december", "dec", "friday".
const dateWords = [[], 'en'].flatMap(language => ['long', 'short'].map(length => new Intl.DateTimeFormat(language, { weekday: length, month: length })));
const dateOrder = new Intl.DateTimeFormat([]).formatToParts().map(p => p.type).filter(type => ['day', 'month', 'year'].includes(type));

const searchable = new WeakMap(); // clips are new objects after each refresh, so this can't go stale
function searchText(c) {
  let known = searchable.get(c);
  if (known) return known;
  const saved = new Date(c.saved), day = dayOf(saved), date = { day: saved.getDate(), month: saved.getMonth() + 1, year: saved.getFullYear() };
  const renamed = /^(Clip|Session) \d{4}-/.test(c.name) ? '' : c.name;
  known = {
    text: plain([renamed, c.game, shortNames[c.game] ?? '', ...c.played.map(p => p.character)].join('\n')),
    words: plain([...dateWords.map(d => d.format(saved)), day === 'Today' || day === 'Yesterday' ? day : ''].join(' ')).split(/[^\p{L}]+/u).filter(Boolean),
    // 12/25 or 25/12, whichever way round your PC writes it, and 2026-12-25.
    dates: [dateOrder.map(part => date[part]), dateOrder.filter(part => part !== 'year').map(part => date[part]), [date.year, date.month, date.day]],
    date,
  };
  searchable.set(c, known);
  return known;
}

// Every word has to be somewhere: "ahri december" is Ahri clips from December.
function found(c) {
  if (!query.length) return true;
  const { text, words, dates, date } = searchText(c), title = plain(titleOf(c)); // the title can change while the clip stays
  return query.every(raw => {
    const word = plain(raw);
    if (text.includes(word) || title.includes(word) || words.some(w => w.startsWith(word))) return true;
    if (/^\d+$/.test(raw)) return +raw === date.day || +raw === date.year;
    if (!/^\d+([/.-]\d*)+$/.test(raw)) return false;
    const parts = raw.split(/[/.-]/).filter(Boolean).map(Number);
    return dates.some(d => parts.every((n, i) => n === d[i] || (d[i] === date.year && n === date.year % 100 && i > 0)));
  });
}

// ---- the list's three widths -----------------------------------------------

// Beside the player, folded into a strip, or over the whole window as the library. It's the same list each time: these are two
// classes, and app.css picks rows or tiles by the list's own width.
let folded = false, expanded = false;
let unopened = false; // the player doesn't have the current clip yet, because it was picked while the library was open
let place = 0; // how far the library was scrolled
const showCurrent = () => document.querySelector('.clip[aria-current=true]')?.scrollIntoView({ block: 'nearest' });

function fold(on) {
  if (on === folded) return;
  if (on) { unselect(); closeSearch(); } // neither should stay on unseen
  folded = on;
  paintLayout();
}
function expand(on) {
  if (on === expanded) return;
  if (on) {
    if (inSettings()) leaveSettings();
    if (!clips.length) return;
    video.pause();
    leaveFull();
  } else place = $('list').scrollTop;
  document.querySelector('.menu:popover-open')?.hidePopover();
  expanded = on;
  paintLayout();
  if (on) { $('list').scrollTop = place; showCurrent(); }
  else if (unopened) open(clip);
  settle();
  paintBatch(); // one clip can be selected here, but not beside the player
}
function paintLayout() {
  document.body.classList.toggle('folded', folded && !expanded);
  document.body.classList.toggle('library', expanded);
  const place = $(expanded ? 'above' : 'shelf');
  if ($('status').parentNode !== place) place.append($('status')); // at the top right in the library, below the list beside the player
  $('fold').title = $('fold').ariaLabel = folded ? 'Show the clips (L)' : 'Hide the clips (L)';
  $('expand').title = $('expand').ariaLabel = expanded ? 'Back to the player (G)' : 'Library: clips over the whole window (G)';
  showCurrent();
}

/** Makes a change to the list's width as a short slide. The page itself changes at once: the browser takes a picture of before
 *  and moves it to after (app.css, "slide"), so nothing is laid out again on the way. The change is made one frame later. */
let gliding = null;
function glide(change, how = 'opening') {
  if (!document.startViewTransition || calm.matches) { change(); return; }
  const root = document.documentElement;
  root.classList.remove('gliding', 'folding', 'opening');
  root.classList.add('gliding', how);
  const slide = gliding = document.startViewTransition(change);
  slide.ready.catch(() => {}); // skipped, because another one started or the window is hidden. The change is made anyway
  slide.finished.finally(() => {
    if (slide !== gliding) return;
    gliding = null;
    root.classList.remove('gliding', how);
  });
}
const toggleFold = () => glide(() => fold(!folded), 'folding'), toggleLibrary = () => glide(() => expand(!expanded));
$('fold').onclick = toggleFold;
$('expand').onclick = toggleLibrary;

/** Opens a clip in the player, wherever you clicked it. */
function show(c) {
  const back = expanded && c.id === clip?.id; // it's still there, with its trim
  if (expanded && !back) { clip = c; unopened = true; }
  if (expanded) glide(() => { expand(false); settle(true); });
  else { open(c); settle(true); }
}
/** The arrow keys in the library only move the focus, so the player keeps its clip. Enter is a click on the tile. */
function step(key) {
  const tiles = [...$('list').querySelectorAll('.clip:not([hidden])')], at = tiles.indexOf(document.activeElement);
  let next = { ArrowLeft: tiles[at - 1], ArrowRight: tiles[at + 1], Home: tiles[0], End: tiles.at(-1) }[key];
  if (at < 0) next = tiles.find(tile => tile.dataset.id === clip?.id) ?? tiles[0];
  else if (key === 'ArrowUp' || key === 'ArrowDown') {
    const down = key === 'ArrowDown', from = tiles[at].getBoundingClientRect();
    let row = null, off = Infinity;
    for (const tile of down ? tiles.slice(at + 1) : tiles.slice(0, at).reverse()) {
      const { top, left } = tile.getBoundingClientRect();
      if (Math.abs(top - from.top) < 1) continue; // the row you're on
      row ??= top;
      if (Math.abs(top - row) >= 1) break; // past the next one
      if (Math.abs(left - from.left) < off) { off = Math.abs(left - from.left); next = tile; }
    }
  }
  next?.focus({ focusVisible: true });
}

// ---- back and forward -------------------------------------------------------

// The library, Settings and each clip you pick are pages in the browser's own history, so the mouse's side buttons and Alt with
// Left or Right work as on the web. Moving through clips with the arrow keys stays on one page, or going back would take as long.
let at = history.state?.at ?? 0, last = at; // where we are in the history, and where it ends
let settling = false, stepped = false, returning = false;
const here = () => inSettings() ? 'settings' : expanded ? 'library' : `clip/${clip?.id ?? ''}`;
const isClip = page => page.startsWith('clip/');

/** Notes where you are, once everything that one click does is done. `step` is for a clip you picked. */
function settle(step = false) {
  stepped ||= step;
  if (!settling) queueMicrotask(() => { settling = false; note(stepped); stepped = false; });
  settling = true;
}
function note(step) {
  const page = here(), { page: before, from } = history.state ?? {};
  if (page === before) return;
  if (!before || (isClip(page) && isClip(before) && !step)) history.replaceState({ page, from, at }, '');
  else if (page === from && !step) { returning = true; history.back(); } // closing something is going back, not a new page
  else { history.pushState({ page, from: before, at: ++at }, ''); last = at; }
}
addEventListener('popstate', ({ state }) => {
  if (!state) return;
  const way = Math.sign(state.at - at);
  if (returning) { returning = false; at = state.at; settle(); return; }
  if (asking()) { if (way) history.go(at - state.at); return; } // the question first
  at = state.at;
  const { page } = state, next = clips.find(c => page === `clip/${c.id}`);
  if (page === here() || (isClip(page) && !next) || (page === 'library' && !clips.length)) { // nothing to see, or it was deleted
    if (way < 0 ? at > 0 : way > 0 && at < last) history.go(way);
    else history.replaceState({ ...state, page: here() }, '');
    return;
  }
  document.querySelector('.menu:popover-open')?.hidePopover();
  unselect();
  leaveFull();
  if (page === 'settings') showSettings();
  else if (page === 'library') glide(() => expand(true));
  else if (expanded) show(next);
  else open(next);
});
// Not left to the browser, because it skips pages that you did nothing on, and could go back to before BabaClips.
const walk = way => { if (way > 0 || at > 0) history.go(way); };
for (const type of ['mousedown', 'mouseup']) addEventListener(type, e => {
  if (e.button !== 3 && e.button !== 4) return;
  e.preventDefault();
  if (type === 'mouseup') walk(e.button === 3 ? -1 : 1);
}, true);
addEventListener('keydown', e => {
  const way = e.altKey && !e.ctrlKey && !e.shiftKey ? { ArrowLeft: -1, ArrowRight: 1 }[e.key] : { BrowserBack: -1, BrowserForward: 1 }[e.key];
  if (!way || listening) return;
  e.preventDefault();
  if (!e.repeat) walk(way);
}, true);

// ---- several at once -------------------------------------------------------

// Shift-click selects everything from the last clip you clicked, Ctrl-click adds or takes out one, as in Windows. One clip
// is what the player shows, so a selection starts at two, or at one in the library. It only holds clips you can see.
const chosen = new Set(); // ids
let anchor = null; // where the next Shift-click starts, or null for the clip in the player
const selecting = () => chosen.size > (expanded ? 0 : 1);
const picked = () => clips.filter(c => chosen.has(c.id));
/** "2 recordings and 3 clips". `mark` is for text that goes through write(), which gives each its own colour. */
const what = (list, mark = false) => {
  const recordings = list.filter(c => c.kind === 'session').length, others = list.length - recordings;
  const parts = [recordings && count(recordings, 'recording'), others && count(others, 'clip')];
  return [parts[0] && mark ? inRecordings(parts[0]) : parts[0], parts[1] && mark ? inClips(parts[1]) : parts[1]].filter(Boolean).join(' and ');
};
const megabytes = list => list.reduce((sum, c) => sum + c.bytes, 0) / 1e6;

function pick(c, e) {
  const adds = e.ctrlKey || e.metaKey;
  if (!e.shiftKey && !adds) { unselect(); show(c); return; }
  if (inSettings()) leaveSettings();
  const shown = visible().map(c => c.id), at = shown.indexOf(c.id);
  if (!chosen.size && !expanded && shown.includes(clip?.id)) chosen.add(clip.id);
  if (e.shiftKey) {
    const start = shown.indexOf(anchor ?? clip?.id), first = start < 0 ? at : start;
    if (!adds) chosen.clear();
    for (const id of shown.slice(Math.min(first, at), Math.max(first, at) + 1)) chosen.add(id);
    anchor = shown[first];
  } else {
    if (!chosen.delete(c.id)) chosen.add(c.id);
    anchor = c.id;
  }
  const [only] = chosen;
  if (!expanded && chosen.size === 1 && only !== clip?.id) open(clips.find(c => c.id === only));
  paintBatch();
}
function unselect() {
  anchor = null;
  if (!chosen.size) return;
  chosen.clear();
  paintBatch();
}
function paintBatch() {
  if (!selecting()) { chosen.clear(); anchor = null; }
  for (const row of $('list').querySelectorAll('.clip')) {
    const on = chosen.has(row.dataset.id);
    row.classList.toggle('chosen', on);
    if (selecting()) row.setAttribute('aria-pressed', on); else row.removeAttribute('aria-pressed');
  }
  $('batch').hidden = !selecting();
  $('filters').hidden = !clips.length || selecting();
  const summary = $('top').querySelector('p'), clear = $('unselect');
  for (const el of [$('top').querySelector('h2'), $('fold'), $('expand'), $('open-settings')]) el.hidden = selecting();
  summary.hidden = clear.hidden = !selecting();
  if (!selecting()) return;
  const all = picked(), able = all.filter(canShare), linked = !able.length && all.some(c => c.url), moving = all.some(onItsWay);
  const [number, detail] = summary.children;
  write(number, `${now(all.length)} ${all.length === 1 ? 'item' : 'items'}`);
  write(detail, now(size(megabytes(all))));
  summary.title = what(all);
  $('share-all').querySelector('span').textContent = linked ? 'Copy links' : 'Share';
  $('share-all').classList.toggle('linked', linked);
  $('share-all').disabled = !linked && (!able.length || !!sending);
  $('share-all').title = linked ? '' : sending ? 'Other clips are still being shared' : able.length ? '' : 'Trim these to 10 minutes or less to share them';
  $('combine').disabled = all.length < 2 || all.some(c => !c.duration);
  $('delete-all').disabled = moving;
  $('delete-all').title = moving ? 'Some of these are being shared' : '';
}

const onItsWay = c => uploading.has(c.id) || !!sending?.left.includes(c.id);
const canShare = c => !c.url && !onItsWay(c) && !!c.duration && c.duration <= LONGEST_SHARE;

$('unselect').onclick = unselect;
$('share-all').onclick = async () => {
  const all = picked(), able = all.filter(canShare), links = all.filter(c => c.url);
  if (!able.length) { copy('', links.map(c => c.url).join('\n'), `${count(links.length, 'link')} copied.`, 'Copy links'); return; }
  if (!await ready()) return;
  const need = megabytes(able), long = all.filter(c => c.duration > LONGEST_SHARE && !c.url);
  $('share-all').disabled = true;
  try {
    const { used, limitGb } = await call('/sharing'), left = limitGb * 1e9 - used; // counted like the limit
    if (limitGb && need * 1e6 > left) {
      fail(`These take about ${size(need)}, and you have ${size(Math.max(0, left) / 1e6)} left for shared clips. Choose fewer, or remove links from old clips.`, 'GET sharing');
      return;
    }
  } catch (e) { fail(e); return; }
  finally { paintBatch(); }
  const notes = [`${able.length === 1 ? 'It uploads' : 'They upload'} about ${now(size(need))}${able.length === 1 ? '' : ', one after another, and wait while you play'}.`,
    long.length && `${what(long, true)} ${long.length === 1 ? 'is' : 'are'} over 10 minutes and won't be shared. Trim ${long.length === 1 ? 'it' : 'them'} first.`,
    links.length && `${now(links.length)} already ${links.length === 1 ? 'has a link' : 'have links'}.`];
  if (!await sure(`Share ${what(able, true)}?`, notes.filter(Boolean).join(' '), 'Share', false)) return;
  try { await call('/share', { ids: able.map(c => c.id) }); }
  catch (e) { fail(e); return; }
  unselect();
};
$('delete-all').onclick = async () => {
  const all = picked(), linked = all.filter(c => c.url).length;
  const links = linked === all.length ? 'They are all shared.' : `${now(`${linked} of them`)} ${linked === 1 ? 'is' : 'are'} shared.`;
  const answer = await sure(`Do you want to delete ${what(all, true)}?`, `This moves ${now(size(megabytes(all)))} to the Recycle Bin.${linked
    ? ` ${links} If you keep the ${linked === 1 ? 'link' : 'links'}, people can still watch, but BabaClips can't remove ${linked === 1 ? 'it' : 'them'} anymore unless you put the ${linked === 1 ? 'file' : 'files'} back.` : ''}`,
  linked ? 'Delete with links' : 'Delete', true, linked ? 'Keep the links' : '');
  if (!answer || all.some(onItsWay)) return;
  unselect();
  if (all.some(c => c.id === clip?.id)) { // let go of the file first
    const gone = new Set(all.map(c => c.id)), shown = visible(), at = shown.findIndex(c => c.id === clip.id);
    open(shown.slice(at).find(c => !gone.has(c.id)) ?? shown.slice(0, at).findLast(c => !gone.has(c.id)) ?? null);
  }
  if (linked && answer !== 'other') say('Deleting');
  const done = [];
  let problem = null;
  for (const c of all) {
    try {
      if (c.url && answer !== 'other') await call(`/unshare/${c.id}`, {});
      await call(`/delete/${c.id}`, {});
      done.push(c);
    } catch (e) { problem = e; break; } // the next one would probably fail too
  }
  await refresh();
  $('notice').hidden = true;
  if (problem) fail(`${done.length ? `Only ${what(done)} went to the Recycle Bin.` : 'Nothing was deleted.'} ${problem.message}`, problem.task);
  else say(`${what(done)} moved to the Recycle Bin${!linked ? '' : answer === 'other' ? '. The links still work' : ', and the links are removed'}.`);
};

// Several clips in one video. The window lists them, oldest first, and they're combined in the order you give them.
let order = []; // clips, with why one doesn't fit under `problem`
let joining = false;
const fitting = () => order.filter(c => !c.problem);
function paintJoin() {
  const box = $('join'), list = box.querySelector('ol'), focused = document.activeElement?.dataset?.join;
  let n = 0;
  list.replaceChildren(...order.map(c => {
    const row = make('li', { tabIndex: 0, draggable: !joining }), text = make('span', {}), image = make('img', { alt: '', src: media('thumbnail', c.id), draggable: false });
    row.dataset.join = c.id;
    row.classList.toggle('left-out', !!c.problem);
    image.onerror = () => image.remove();
    const still = make('i', {}), day = dayOf(new Date(c.saved)), called = labelOf(c);
    still.append(image);
    text.append(make('b', { textContent: called }), make('small', { textContent: c.problem ? `Left out. ${c.problem}` : called === timeOf(c) ? day : `${day}, ${timeOf(c)}` }));
    row.append(make('em', { textContent: c.problem ? '' : ++n }), still, text, make('time', { textContent: c.duration ? brief(c.duration) : '' }));
    return row;
  }));
  if (focused) list.querySelector(`[data-join="${focused}"]`)?.focus();
  const fit = fitting(), seconds = fit.reduce((sum, c) => sum + c.duration, 0);
  write(box.querySelector('strong'), fit.length < 2 ? 'These clips don\'t fit together, so they can\'t be combined.' : `${now(brief(seconds))} long, about ${now(size(megabytes(fit)))}`);
  const go = box.querySelector('.main');
  go.disabled = joining || fit.length < 2;
  if (!joining) go.textContent = fit.length < 2 ? 'Combine' : `Combine ${fit.length} clips`;
}
function moveJoin(id, to) {
  const at = order.findIndex(c => c.id === id);
  if (joining || at < 0 || to < 0 || to >= order.length || to === at) return;
  order.splice(to, 0, ...order.splice(at, 1));
  paintJoin();
}
function sayJoin(problem = '') {
  $('join-problem').textContent = problem;
  $('join-problem').hidden = !problem;
}
$('combine').onclick = async () => {
  const all = picked().sort((a, b) => new Date(a.saved) - new Date(b.saved));
  $('combine').disabled = true;
  try {
    const { clips: checked } = await call('/combine/check', { ids: all.map(c => c.id) });
    order = all.map((c, i) => ({ ...c, problem: checked[i].problem }));
  } catch (e) { fail(e); return; }
  finally { paintBatch(); }
  sayJoin();
  paintJoin();
  $('join').showModal();
};
$('join').querySelector('ol').addEventListener('keydown', e => {
  const id = e.target.dataset.join, step = { ArrowUp: -1, ArrowDown: 1 }[e.key];
  if (!id || !step) return;
  e.preventDefault();
  moveJoin(id, order.findIndex(c => c.id === id) + step);
});
let dragged = null; // the id of the clip you're dragging
$('join').querySelector('ol').addEventListener('dragstart', e => {
  dragged = e.target.closest('li').dataset.join;
  e.dataTransfer.effectAllowed = 'move';
  e.target.closest('li').classList.add('dragged');
});
$('join').querySelector('ol').addEventListener('dragover', e => {
  if (!dragged) return;
  e.preventDefault();
  const rows = [...e.currentTarget.children], from = order.findIndex(c => c.id === dragged);
  const past = rows.filter((row, i) => i !== from && e.clientY > row.getBoundingClientRect().top + row.offsetHeight / 2).length;
  if (past === from) return;
  // The rows move instead of being made again, because the browser drops a drag whose row is gone.
  const row = rows[from];
  order.splice(past, 0, ...order.splice(from, 1));
  e.currentTarget.insertBefore(row, rows.filter(r => r !== row)[past] ?? null);
});
$('join').querySelector('ol').addEventListener('drop', e => e.preventDefault());
$('join').querySelector('ol').addEventListener('dragend', () => { dragged = null; paintJoin(); });
$('join').querySelector('div > button').onclick = () => $('join').close();
$('join').addEventListener('close', () => { if (joining) call('/combine/stop', {}).catch(() => {}); });
$('join').querySelector('.main').onclick = async () => {
  const ids = fitting().map(c => c.id);
  joining = true;
  sayJoin();
  paintJoin();
  $('join').querySelector('.main').textContent = 'Combining';
  let made = null, problem = '';
  try { made = await call('/combine', { ids }); }
  catch (e) { problem = e.message; }
  joining = false;
  if (problem && $('join').open) { sayJoin(problem); paintJoin(); return; }
  $('join').close();
  if (problem) { fail(problem, 'POST combine'); return; }
  if (made.stopped) { say('Stopped. Nothing was made.'); return; }
  unselect();
  expand(false);
  await refresh(made.id);
  say(`Combined ${ids.length} clips. The originals are still here.`);
};

// Clips on their way, below the list. The program does the work, so closing this window doesn't stop it.
let sending = null;
function paintSending(next) {
  sending = next ?? null;
  $('sending').hidden = !sending;
  if (sending) {
    const { done, total, percent, preparing, waiting } = sending;
    $('sending').querySelector('i').style.width = `${percent}%`;
    write($('sending').querySelector('span'), waiting ? `${inClips(count(total - done, 'clip'))} to share after your game`
      : `${preparing ? 'Preparing' : 'Sharing'} ${now(`${done + 1} of ${total}`)}`);
  }
  paintActions();
  if (selecting()) paintBatch();
}
$('sending').querySelector('button').onclick = () => call('/share/stop', {}).catch(e => fail(e));
function sharedAll({ urls, total, problem, warning, stopped }) {
  refresh();
  const some = `Shared ${urls.length} of ${total}.`;
  if (urls.length) copy('', urls.join('\n'), `${urls.length === total ? `Shared all ${total}.` : some} The ${urls.length === 1 ? 'link is' : 'links are'} on your clipboard.`, 'Copy links');
  else if (stopped) say('Stopped. Nothing was shared.');
  if (problem) fail(`${some} ${problem}`, 'POST share');
  else if (warning) fail(warning, 'POST unshare');
  if (inSettings()) loadSharing();
}

const searching = () => $('filters').classList.contains('searching');
function openSearch() {
  if (!clips.length) return;
  fold(false);
  unselect(); // its bar is where the search goes
  document.querySelector('.menu:popover-open')?.hidePopover();
  $('filters').classList.add('searching');
  $('find').focus();
  $('find').select();
  paintSearch();
}
function closeSearch() {
  if (!searching()) return;
  $('filters').classList.remove('searching');
  if ($('search').contains(document.activeElement)) document.activeElement.blur(); // so Space plays again
  $('find').value = '';
  query = [];
  sift();
  showCurrent();
}

// Hides rows instead of making new ones, so typing doesn't reload the pictures.
function sift() {
  const shown = new Set(visible().map(c => c.id));
  let heading = null;
  for (const el of $('list').children) {
    if (el.matches('h2')) { heading = el; el.hidden = true; continue; }
    el.hidden = !shown.has(el.dataset.id);
    if (!el.hidden && heading) heading.hidden = false;
  }
  for (const id of chosen) if (!shown.has(id)) chosen.delete(id); // deleted or hidden, so you can't act on what you don't see
  paintBatch();
  paintFilters();
  paintSearch();
}

function paintSearch() {
  const hits = visible().length, line = $('search').querySelector('p');
  line.firstChild.textContent = hits ? count(hits, 'clip') : 'No clips';
  const chip = (which, name, title, tone) => {
    const el = make('button', { title: `Only ${title}. Click to search everything.`, ariaLabel: `Stop showing only ${title}` });
    el.style.setProperty('--tone', tone);
    el.append(make('span', { textContent: name }), cross());
    el.onclick = () => { filter[which] = ''; paintShelf(); if (!clip) open(visible()[0] ?? null); $('find').focus(); };
    return el;
  };
  const { game, kind } = filter;
  line.replaceChildren(line.firstChild,
    ...game ? [chip('game', shortNames[game] ?? game, game, colorOf(game))] : [],
    ...kind ? [chip('kind', types[kind].short, types[kind].name.toLowerCase(), types[kind].color)] : []);

  // Nothing here, but the filters may be hiding it.
  const [message, button] = $('no-hits').children, others = clips.filter(found).length;
  $('no-hits').hidden = !query.length || hits > 0;
  message.textContent = `Nothing matches "${$('find').value.trim()}"${others ? ' with these filters' : ''}.`;
  button.hidden = !others;
  button.textContent = `Show ${count(others, 'clip')} without filters`;
}
const cross = () => line('M7 7l10 10M17 7L7 17');

$('search').onclick = e => { if (!e.target.closest('#find, p, #close-search')) openSearch(); };
$('find').onfocus = () => { if (!searching()) openSearch(); };
$('find').onblur = () => { // in a wide list there's nothing to close when it's empty, so Escape is free again
  if (!$('find').value && getComputedStyle($('search')).getPropertyValue('--always')) $('filters').classList.remove('searching');
};
$('close-search').onclick = closeSearch;
$('no-hits').querySelector('button').onclick = () => { filter.game = filter.kind = ''; paintShelf(); if (!clip) open(visible()[0] ?? null); $('find').focus(); };
$('find').oninput = () => {
  query = $('find').value.split(/[\s,]+/).filter(raw => plain(raw));
  sift();
  $('list').scrollTop = 0;
};
$('search').addEventListener('keydown', e => {
  if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); closeSearch(); return; } // or it would leave Settings too
  if (e.target !== $('find') || !['ArrowDown', 'ArrowUp', 'Enter'].includes(e.key) || e.isComposing) return;
  e.preventDefault();
  if (expanded && e.key !== 'Enter') { step(e.key === 'ArrowDown' ? 'Home' : ''); return; }
  const shown = visible(), at = shown.findIndex(c => c.id === clip?.id);
  if (expanded) { if (shown.length) { $('find').blur(); show(shown[0]); } return; }
  const next = e.key === 'Enter' ? shown[Math.max(at, 0)] : shown[at < 0 ? 0 : at + (e.key === 'ArrowDown' ? 1 : -1)];
  if (next && (next !== clip || inSettings())) open(next);
  if (next && e.key === 'Enter') { $('find').blur(); settle(true); } // the keys are the player's now
});
// First in line, because an open menu keeps its keys to itself.
addEventListener('keydown', e => {
  if (listening || asking()) return;
  if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === 'f') { e.preventDefault(); openSearch(); }
  else if (e.key === 'Escape' && selecting() && !isFull()) { e.stopPropagation(); unselect(); }
  else if (e.key === 'Escape' && document.querySelector('.menu:popover-open')) return; // it closes by itself
  else if (e.key === 'Escape' && searching() && !inSettings()) { e.preventDefault(); e.stopPropagation(); closeSearch(); }
  else if (e.key === 'Escape' && expanded) { e.preventDefault(); glide(() => expand(false)); }
}, true);

// ---- what's being captured -------------------------------------------------

let status = null;
function paintStatus(next) {
  status = next;
  const box = $('status'), [, words, button] = box.children, [does, clock, what] = words.children;
  box.hidden = !status;
  if (!status) return;
  const says = {
    idle: ['Waiting for a game', status.bookmarks ? 'Recording starts when you play' : 'Clips start when you play'],
    starting: ['Getting ready', status.game],
    ready: [status.bookmarks ? 'Not recording' : 'Ready to clip', status.game],
    recording: ['Recording', status.game],
    finishing: ['Saving the recording', status.game],
    stopping: ['Finishing up', status.game],
  }[status.state];
  if (status.problem) says.splice(0, 2, 'Capture stopped', status.problem);
  box.className = status.problem ? 'problem' : status.state === 'ready' && status.bookmarks ? 'off' : status.state;
  does.textContent = says[0];
  what.textContent = says[1];
  box.title = says.filter(Boolean).join('\n'); // the strip only has room for the dot
  clock.hidden = status.state !== 'recording';
  button.hidden = !['ready', 'recording'].includes(status.state) && !status.reinstall;
  button.textContent = status.reinstall ? 'Download BabaClips' : status.state === 'recording' ? 'Stop' : 'Record';
  button.title = status.reinstall ? 'Opens the download page' : status.state === 'recording' ? 'Stop and save the full recording' : 'Record everything from now on';
  tick();
}
function tick() {
  if (status?.state === 'recording') $('status').querySelector('time').textContent = brief((Date.now() - new Date(status.since)) / 1000);
}
setInterval(tick, 1000);
$('status').querySelector('button').onclick = () => call(status.reinstall ? '/update/page' : '/record', {}).catch(e => fail(e));

// ---- player ----------------------------------------------------------------

const length = () => clip?.duration || 0;
const frame = () => clip?.frame ?? 1 / 60; // how long one lasts, in seconds
const trimmed = () => trimIn > 0.001 || trimOut < length() - 0.001;
const clamp = (v, a, b) => Math.min(b, Math.max(a, v));

function seek(t) {
  video.currentTime = clamp(t, 0, Math.max(0, length() - frame() / 2)); // halfway the last frame, so it shows
  paintHead(video.currentTime);
  wake(); // the time is in the player's controls
}
let pastTrim = false; // playing from a time picked after the end of the trim
function toggle() {
  if (!video.paused) { video.pause(); return; }
  pastTrim = false;
  // Play what will be kept: restart from the trim if we're outside it or at its end.
  if (video.currentTime < trimIn - frame() || video.currentTime >= trimOut - frame() * 2) seek(trimIn);
  video.play().catch(() => {});
}
// Clicking the picture shows for a moment what the click did. Windows' animation setting turns it off.
let cueing = null;
function cue() {
  if (calm.matches) return;
  $('cue').classList.toggle('on', video.paused); // the bars mean it's paused now
  cueing?.cancel();
  cueing = $('cue').animate({ opacity: [0, 1, 1, 0], scale: [.8, 1, 1, 1.1], offset: [0, .2, .5, 1] }, { duration: 600, easing: 'ease-out' });
}
video.onplay = () => { $('play').classList.add('on'); $('play').ariaLabel = 'Pause'; wake(); follow(); };
video.onpause = () => { $('play').classList.remove('on'); $('play').ariaLabel = 'Play'; wake(); };

// The player's controls lie on the picture. They show while you point at it, for a moment after something changes,
// and stay away otherwise, so you can see the whole frame you're cutting on.
let resting = 0;
function wake(after = 2000) {
  $('screen').classList.remove('idle');
  clearTimeout(resting);
  resting = setTimeout(() => {
    if ($('controls').matches(':hover, :active, :has(:focus-visible)') || video.paused && $('player').matches(':hover')) return wake();
    $('screen').classList.add('idle');
  }, after);
}
$('screen').onpointermove = () => wake();
$('screen').onpointerleave = () => wake(400);
$('controls').addEventListener('focusin', () => wake());

// The page fills the window by itself. Our own window fills the screen when it hears about it.
const isFull = () => !!document.fullscreenElement;
const leaveFull = () => { if (isFull()) document.exitFullscreen(); };
$('full').onclick = () => isFull() ? leaveFull() : $('screen').requestFullscreen().catch(() => {});
document.onfullscreenchange = () => {
  host?.postMessage(isFull() ? 'fill screen' : 'leave screen');
  $('full').ariaLabel = isFull() ? 'Leave fullscreen' : 'Fullscreen';
  $('full').title = `${$('full').ariaLabel} (F)`;
  wake();
};
$('full').ariaLabel = 'Fullscreen';
$('full').title = 'Fullscreen (F)';

video.onseeked = video.onloadeddata = () => { paintHead(video.currentTime); paintGlow(); };
video.onerror = () => { if (video.getAttribute('src') && !cantShow()) fail("This clip couldn't be played.", 'play'); };
video.onloadedmetadata = () => { if (!video.videoWidth) cantShow(); };

// Edge plays H.265, which Medal often uses, only with an extension from Microsoft's store. Without it you'd get the sound
// over a black picture and no error. Then BabaClips makes a copy in H.264, and the clip stays as it is.
let showsHevc = !!video.canPlayType('video/mp4; codecs="hvc1.1.6.L153.B0"');
const playsAsIs = c => showsHevc || !c.hevc;
function cantShow() { // it said it could, but didn't
  if (!clip?.hevc || !showsHevc) return false;
  showsHevc = false;
  open(clip);
  return true;
}
function sayMaking(text) { $('making').textContent = text; $('making').hidden = false; }
async function prepare(c) {
  try {
    const { ready } = await call(`/playable/${c.id}`, {});
    if (c.id !== clip?.id || video.getAttribute('src')) return; // another clip by now, or it was ready very soon
    if (ready) { video.src = media('playable', c.id); paintFilm(); }
    else if ($('making').hidden) sayMaking('Getting the picture ready');
  } catch (e) { if (c.id === clip?.id) sayMaking(e.message); }
}

function follow() {
  if (video.paused) return;
  playSounds();
  if (!pastTrim && video.currentTime >= trimOut - frame() / 2) { video.pause(); seek(trimOut - frame()); return; }
  paintHead(video.currentTime);
  if (performance.now() - glowed > 200 && !calm.matches) paintGlow(.2);
  requestAnimationFrame(follow);
}

// The clip's own colours behind the player, as on the website: a tiny copy of the picture, stretched and
// so blurred for free. It changes with the picture, at most 5 times a second, and costs nothing while paused.
const tiny = Object.assign(document.createElement('canvas'), { width: 12, height: 7 });
let glowed = 0;
function paintGlow(strength = 1) { // less than 1 eases into the new colours
  if (video.readyState < 2) return;
  glowed = performance.now();
  tiny.getContext('2d').drawImage(video, 0, 0, 12, 7);
  const pen = $('glow').getContext('2d');
  pen.globalAlpha = strength;
  pen.imageSmoothingQuality = 'high';
  pen.drawImage(tiny, 0, 0, 192, 108);
}

const slider = $('volume').querySelector('input');
let volume = +(localStorage.volume ?? 0.8), silent = false; // silent only until the window closes, so a forgotten mute doesn't last
let audible = volume || 0.8; // what the speaker button goes back to
slider.oninput = () => { silent = false; volume = +slider.value; paintVolume(); };
// These keys move the slider while it has the focus, instead of the clip.
const keepKeys = e => { if (/^(Arrow|Page|Home|End)/.test(e.key)) e.stopPropagation(); };
slider.onkeydown = keepKeys;
$('mute').onclick = () => {
  if (silent || !volume) { volume = audible; silent = false; }
  else silent = true;
  paintVolume();
};
function paintVolume() {
  const level = silent ? 0 : volume;
  if (level) audible = level;
  localStorage.volume = volume;
  video.volume = volume;
  video.muted = silent || mixHeard();
  if (sound) sound.out.gain.setTargetAtTime(level, sound.context.currentTime, .01);
  slider.value = level;
  slider.style.setProperty('--at', level);
  slider.ariaValueText = $('volume').querySelector('output').textContent = `${Math.round(level * 100)}%`;
  $('volume').classList.toggle('silent', !level);
  $('volume').classList.toggle('quiet', level < 0.5);
  $('mute').ariaLabel = level ? 'Mute' : 'Turn sound on';
  $('mute').title = `${$('mute').ariaLabel} (M)`;
}

// ---- how loud each sound is ------------------------------------------------

// The recorder keeps every source in a track of its own, by these names. The video element only plays the first
// track, the finished mix. So once you move a slider, that one is muted and the sources play here instead, five
// seconds at a time. Saving makes the same mix again from the clip itself (Sound.cs and Converter.cs).
const sources = {
  Game: ['Game', 'M7 8h10a4.5 4.5 0 014.4 5.4l-.6 2.8a2.2 2.2 0 01-3.9.8L15.5 15h-7l-1.4 2a2.2 2.2 0 01-3.9-.8l-.6-2.800A4.5 4.5 0 017 8zM8.5 10v3M7 11.500h3M15.5 11.500h.01'],
  'Voice chat': ['Discord', 'M4 13v-1a8 8 0 0116 0v1M4 13h3v6H5.500A1.5 1.5 0 014 17.500zM20 13h-3v6h1.500a1.5 1.5 0 001.5-1.500z'],
  Desktop: ['PC sound', 'M3.5 5h17v11h-17zM9 20h6M12 16v4'],
  Microphone: ['Microphone', 'M9 6a3 3 0 016 0v5a3 3 0 01-6 0zM5.5 11a6.5 6.5 0 0013 0M12 17.500V21'],
};
const PIECE = 5, RATE = 48000, HEADROOM = 8; // four sources, each at most twice as loud
let levels = {};     // of the clip in the player, 1 for as it was recorded
let sound = null;    // what plays them, only made once it's needed
/** The desktop's sound has the game and Discord in it already, so those can't be changed apart from it. */
const soundsOf = c => (c?.sounds.includes('Desktop') ? ['Desktop', 'Microphone'] : ['Game', 'Voice chat', 'Microphone']).filter(name => c?.sounds.includes(name));
const mixed = () => Object.values(levels).some(level => level !== 1);
const mixHeard = () => !!sound?.ready && mixed();
/** The same as Sound.Limit, so what you save sounds like what you heard. Change both together. */
const limit = x => Math.abs(x) <= .9 ? x : Math.sign(x) * (.9 + .1 * Math.tanh((Math.abs(x) - .9) / .1));

function openSound() {
  const context = new AudioContext({ sampleRate: RATE });
  const into = context.createGain(), bend = context.createWaveShaper(), out = context.createGain(), gains = {};
  into.gain.value = 1 / HEADROOM; // a curve only takes -1 to 1
  bend.curve = Float32Array.from({ length: 65537 }, (_, i) => limit((i / 32768 - 1) * HEADROOM));
  out.gain.value = silent ? 0 : volume;
  into.connect(bend).connect(out).connect(context.destination);
  for (const name of soundsOf(clip)) {
    gains[name] = context.createGain();
    gains[name].gain.value = levels[name];
    gains[name].connect(into);
  }
  context.suspend(); // the sound card only has work while the clip plays
  sound = { id: clip.id, context, out, gains, pieces: new Map(), nodes: new Map(), ready: false };
}
function closeSound() {
  sound?.context.close();
  sound = null;
}

/** Five seconds of every source, cut to exactly that, so the pieces fit together without a gap. */
async function loadPiece(mine, n) {
  const load = async name => {
    const response = await fetch(`/sound/${mine.id}/${encodeURIComponent(name)}?from=${n * PIECE}&k=${token}`);
    if (!response.ok) throw new Error((await response.json().catch(() => ({}))).error ?? 'BabaClips stopped responding.');
    const whole = mine.context.createBuffer(2, PIECE * RATE, RATE);
    if (response.status === 204) return [name, whole]; // this one is over already
    const start = +response.headers.get('X-Start'), data = await mine.context.decodeAudioData(await response.arrayBuffer());
    const skip = Math.round((n * PIECE - start) * RATE);
    for (const side of [0, 1])
      whole.copyToChannel(data.getChannelData(Math.min(side, data.numberOfChannels - 1)).subarray(Math.max(0, skip)), side, Math.max(0, -skip));
    return [name, whole];
  };
  const piece = { sounds: null };
  mine.pieces.set(n, piece);
  try { piece.sounds = await Promise.all(Object.keys(mine.gains).map(load)); }
  catch (e) {
    if (sound !== mine) return; // another clip is in the player
    closeSound();
    paintVolume();
    fail(`The separate sounds can't be played, so you hear the clip as it was recorded. Saving still uses your levels. ${e.message}`, 'sound');
    return;
  }
  if (sound !== mine || mine.ready) return;
  mine.ready = true; // until now the finished mix played on
  paintVolume();
}

function hush() {
  if (!sound) return;
  for (const nodes of sound.nodes.values()) for (const node of nodes) node.stop();
  sound.nodes.clear();
  sound.context.suspend();
}
/** Keeps the sources in step with the picture. Runs with every frame while the clip plays. */
function playSounds() {
  if (!sound) return;
  const { context, pieces, nodes, gains } = sound, t = video.currentTime, n = Math.floor(t / PIECE);
  if (mixed()) for (const k of [n, n + 1]) if (!pieces.has(k) && k * PIECE < length()) loadPiece(sound, k);
  for (const k of pieces.keys()) if (k < n || k > n + 1) pieces.delete(k);
  if (!mixHeard() || video.paused || video.seeking || video.readyState < 3) { if (nodes.size) hush(); return; }
  if (context.state !== 'running') { context.resume(); return; } // the next frame tries again

  // Clip time 0 on the sound card's clock. What it plays now is heard a little later, so it runs ahead by that much.
  const now = context.currentTime, zero = now - (context.outputLatency || 0) - t;
  const off = zero - sound.zero;
  sound.off = nodes.size ? sound.off * .9 + off * .1 : 0;
  if (nodes.size && (Math.abs(off) > .25 || Math.abs(sound.off) > .04)) { hush(); return; } // it starts again in step
  if (!nodes.size) sound.zero = Math.round(zero * RATE) / RATE;
  for (const k of [n, n + 1]) {
    if (nodes.has(k) || !pieces.get(k)?.sounds) continue;
    const at = sound.zero + k * PIECE, late = Math.max(0, now + .01 - at);
    if (late >= PIECE) continue;
    nodes.set(k, pieces.get(k).sounds.map(([name, buffer]) => {
      const node = new AudioBufferSourceNode(context, { buffer });
      node.connect(gains[name]);
      node.start(at + late, late);
      return node;
    }));
  }
}
video.addEventListener('playing', playSounds);
video.addEventListener('timeupdate', playSounds); // also when the window is minimized, and nothing is drawn
for (const event of ['pause', 'seeking', 'waiting', 'emptied']) video.addEventListener(event, hush);
video.addEventListener('seeked', playSounds);

function setLevel(name, level) {
  levels[name] = level;
  if (mixed() && !sound && failedTask === 'sound') hideProblem();
  if (mixed() && !sound) openSound();
  sound?.gains[name].gain.setTargetAtTime(level, sound.context.currentTime, .01);
  if (!mixed()) hush();
  playSounds();
  paintVolume();
  paintLevels();
  paintActions();
}
function drawLevels() {
  if ($('levels').matches(':popover-open')) $('levels').hidePopover();
  closeSound();
  const names = soundsOf(clip);
  levels = Object.fromEntries(names.map(name => [name, 1]));
  $('sound').hidden = !names.length || !clip.duration;
  $('levels').firstElementChild.replaceChildren(...names.map(name => {
    const row = make('div'), button = make('button'), label = make('label', { textContent: sources[name][0], htmlFor: `level-${name}` });
    const input = make('input', { type: 'range', min: 0, max: 2, step: .05, id: `level-${name}` });
    let before = 1;
    button.append(line(sources[name][1]));
    button.onclick = () => {
      if (levels[name]) { before = levels[name]; setLevel(name, 0); } else setLevel(name, before);
    };
    input.oninput = () => setLevel(name, +input.value);
    input.ondblclick = () => setLevel(name, 1);
    input.onkeydown = keepKeys;
    row.append(button, label, input, make('output', { ariaHidden: true }));
    row.dataset.sound = name;
    return row;
  }));
  paintLevels();
  paintVolume();
}
function paintLevels() {
  for (const row of $('levels').firstElementChild.children) {
    const name = row.dataset.sound, level = levels[name], [button, , input, output] = row.children;
    input.value = level;
    input.style.setProperty('--at', level / 2);
    input.ariaValueText = output.textContent = `${Math.round(level * 100)}%`;
    button.title = button.ariaLabel = `${level ? 'Mute' : 'Unmute'} ${sources[name][0]}`;
    button.replaceChildren(line(sources[name][1] + (level ? '' : 'M4 4l16 16')));
    row.classList.toggle('silent', !level);
  }
  $('levels').querySelector('p button').disabled = !mixed();
  $('sound').classList.toggle('changed', mixed());
}
$('levels').addEventListener('toggle', e => $('sound').classList.toggle('open', e.newState === 'open'));
$('levels').querySelector('p button').onclick = () => { for (const name in levels) setLevel(name, 1); };
paintVolume();

// ---- trim ------------------------------------------------------------------

const percent = t => (t - from) / (to - from) * 100;
const timeAt = x => { const r = strip.getBoundingClientRect(); return from + clamp((x - r.left) / r.width, 0, 1) * (to - from); };

function setTrim(a, b) {
  pastTrim = false;
  trimIn = clamp(a, 0, length());
  trimOut = clamp(b, 0, length());
  paintTrim();
}
function setIn(t) { t = clamp(t, 0, length() - SHORTEST); setTrim(t, t > trimOut - SHORTEST ? Math.min(t + 30, length()) : trimOut); }
function setOut(t) { t = clamp(t, SHORTEST, length()); setTrim(t < trimIn + SHORTEST ? Math.max(t - 30, 0) : trimIn, t); }

function paintTrim() {
  const a = clamp(percent(trimIn), 0, 100), b = clamp(percent(trimOut), 0, 100);
  $('cut-left').style.width = `${a}%`;
  $('cut-right').style.width = `${100 - b}%`;
  $('keep').style.left = `${a}%`;
  $('keep').style.width = `${b - a}%`;
  $('in').style.left = `${a}%`;
  $('out').style.left = `${b}%`;
  $('in').hidden = trimIn < from || trimIn > to;
  $('out').hidden = trimOut < from || trimOut > to;
  for (const [el, t] of [[$('in'), trimIn], [$('out'), trimOut]]) {
    el.ariaValueMin = 0; el.ariaValueMax = length(); el.ariaValueNow = t.toFixed(2); el.ariaValueText = exact(t);
  }
  $('length').firstElementChild.textContent = brief(trimOut - trimIn);
  $('length').lastElementChild.textContent = trimmed() ? 'selected' : clip?.kind === 'session' ? 'whole recording' : 'whole clip';
  $('length').classList.toggle('whole', !trimmed());
  $('reset').hidden = !trimmed();
  paintHead(video.currentTime);
  paintMarks();
  paintActions();

  const zoomed = to - from < length() - 0.01;
  $('overview').hidden = !zoomed; // it sits in the gap under the strip, so nothing moves while you zoom
  if (zoomed) {
    $('overview').firstElementChild.style.width = `${(to - from) / length() * 100}%`;
    $('overview').firstElementChild.style.marginLeft = `${from / length() * 100}%`;
  }
}
function paintHead(t) {
  const p = percent(t);
  $('head').style.left = `${p}%`;
  $('head').hidden = p < -0.1 || p > 100.1;
  $('clock').innerHTML = `<b>${brief(t)}</b> <span>/ ${brief(length())}</span>`;
  $('position').style.setProperty('--at', length() ? t / length() : 0);
}

function drag(element, move, done) {
  element.addEventListener('pointerdown', e => {
    if (e.button) return;
    e.stopPropagation();
    element.setPointerCapture(e.pointerId);
    const playing = !video.paused;
    video.pause();
    move(e, true);
    const onMove = ev => move(ev, false);
    element.addEventListener('pointermove', onMove);
    const stop = () => {
      element.removeEventListener('pointermove', onMove);
      element.removeEventListener('pointerup', stop);
      element.removeEventListener('pointercancel', stop);
      if (playing) done?.();
    };
    element.addEventListener('pointerup', stop);
    element.addEventListener('pointercancel', stop);
  });
}
// Dragging a handle shows the frame you're cutting on.
drag($('in'), e => { setTrim(clamp(timeAt(e.clientX), 0, trimOut - SHORTEST), trimOut); seek(trimIn); });
drag($('out'), e => { setTrim(trimIn, clamp(timeAt(e.clientX), trimIn + SHORTEST, length())); seek(trimOut - frame()); });
// Picking a new time keeps a playing clip playing. Past the end of the trim, that means to the end of the clip.
const playOn = () => { pastTrim = video.currentTime >= trimOut - frame(); video.play().catch(() => {}); };
drag(strip, e => seek(timeAt(e.clientX)), playOn);
// The timeline on the picture always covers the whole recording, so a zoomed filmstrip moves along. Its knob is 12 pixels wide.
drag($('position'), e => { const r = $('position').getBoundingClientRect(); seek(clamp((e.clientX - r.left - 6) / (r.width - 12), 0, 1) * length()); reveal(video.currentTime); }, playOn);

let grip = 0;
drag($('overview'), (e, first) => {
  const r = $('overview').getBoundingClientRect(), span = to - from, t = (e.clientX - r.left) / r.width * length();
  if (first) grip = t >= from && t <= to ? t - from : span / 2;
  view(t - grip, span);
}, playOn);

/** Moves a zoomed filmstrip if this time isn't on it. */
function reveal(t) { const span = to - from; if (t < from || t > to) view(t - span / 2, span); }
function view(start, span) {
  span = clamp(span, Math.min(2, length()), length());
  from = clamp(start, 0, length() - span);
  to = from + span;
  paintTrim();
  paintFilm();
}
strip.addEventListener('wheel', e => {
  e.preventDefault();
  const span = to - from;
  if (e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return view(from + (e.deltaX || e.deltaY) / 1000 * span, span);
  const t = timeAt(e.clientX), next = clamp(span * (e.deltaY > 0 ? 1.25 : 0.8), Math.min(2, length()), length());
  view(t - (t - from) / span * next, next);
}, { passive: false });

const frameAt = t => Math.floor((t + .0003) / frame()); // a time read back can be a hair before the frame it's on
const middle = t => (frameAt(t) + .5) * frame(); // the player goes here, because files round the start of a frame
/** Where a key takes this time, or undefined for any other key. By character, so "," and "." work wherever a keyboard has them. */
function moved(t, e) {
  const frames = { ',': -1, '.': 1 }[e.key];
  if (frames) return (frameAt(t) + frames) * frame();
  const by = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
  return by && t + by * (e.shiftKey ? 1 : 5);
}
// A handle stops at the other one, as when you drag it.
for (const [el, get, set] of [
  [$('in'), () => trimIn, t => setTrim(clamp(t, 0, trimOut - SHORTEST), trimOut)],
  [$('out'), () => trimOut, t => setTrim(trimIn, clamp(t, trimIn + SHORTEST, length()))]])
  el.addEventListener('keydown', e => {
    const t = moved(get(), e);
    if (t === undefined || e.ctrlKey || e.altKey || e.metaKey) return;
    e.preventDefault(); e.stopPropagation();
    set(t);
    seek(middle(el.id === 'in' ? trimIn : trimOut - frame()));
  });

// ---- bookmarks -------------------------------------------------------------

// What you marked with the clip key while it recorded. You press it after the play, like the clip key, so trimming
// around one reaches back as far as a clip does, and a little past it.
const AFTER = 5;
let mark = -1;   // the one you went to last
let wide = null; // what the strip showed before trimming around one zoomed in

const marksOf = c => c?.duration ? c.bookmarks.filter(t => t <= c.duration + 1).map(t => Math.min(t, c.duration - (c.frame ?? 1 / 60))) : [];
function drawMarks() {
  $('marks').replaceChildren(...marksOf(clip).map((t, i) => {
    const el = make('button', { title: `Bookmark at ${brief(t)}`, ariaLabel: `Go to the bookmark at ${brief(t)}` });
    el.append(line(PAW));
    el.onpointerdown = e => e.stopPropagation(); // the strip would take the click for itself
    el.onclick = () => goTo(i);
    return el;
  }));
}
function paintMarks() {
  const all = marksOf(clip);
  [...$('marks').children].forEach((el, i) => {
    el.style.left = `${percent(all[i])}%`;
    el.hidden = all[i] < from || all[i] > to;
    el.classList.toggle('on', i === mark);
  });
  strip.classList.toggle('marked', all.length > 0);
  $('bookmarks').hidden = !all.length;
  if (!all.length) return;
  $('bookmarks').querySelector('span').textContent = mark < 0 ? count(all.length, 'bookmark') : `Bookmark ${mark + 1} of ${all.length}`;
  $('trim-mark').disabled = mark < 0;
  $('trim-mark').title = mark < 0 ? 'Choose a bookmark first' : `Keep ${lengthName(clipSeconds)} before it and ${AFTER} seconds after (T)`;
}
function goTo(i) {
  const all = marksOf(clip), t = all[i];
  if (t === undefined) return;
  mark = i;
  pastTrim = t >= trimOut - frame();
  seek(t);
  reveal(t);
  paintMarks();
}
/** From the one you're at, or else from where you are in the recording. */
function stepMark(by) {
  const all = marksOf(clip), now = video.currentTime;
  goTo(mark >= 0 ? mark + by : by > 0 ? all.findIndex(t => t > now + frame()) : all.findLastIndex(t => t < now - frame()));
}
function trimMark() {
  const t = marksOf(clip)[mark];
  if (t === undefined) return;
  setTrim(t - clipSeconds, t + AFTER);
  seek(trimIn);
  // In a long recording that's only a few pixels, so zoom in until both handles are easy to drag.
  const part = trimOut - trimIn, span = part * 2;
  if (to - from > span * 1.5 || trimIn < from || trimOut > to) {
    wide ??= [from, to - from];
    view(trimIn - part / 2, span);
  }
}
$('last-mark').onclick = () => stepMark(-1);
$('next-mark').onclick = () => stepMark(1);
$('trim-mark').onclick = trimMark;

// ---- filmstrip -------------------------------------------------------------

// A second, silent player steps through the clip to draw its frames.
const reel = document.createElement('video');
reel.muted = true; reel.preload = 'auto';
let filmJob = 0, filmTimer = 0;

function paintFilm() {
  clearTimeout(filmTimer);
  filmTimer = setTimeout(drawFilm, 120); // wait for zooming or resizing to settle
}
async function drawFilm() {
  const job = ++filmJob;
  const scale = devicePixelRatio, w = strip.clientWidth, h = strip.clientHeight;
  if (!clip?.duration || !w) return;
  film.width = w * scale; film.height = h * scale;
  const pen = film.getContext('2d');
  const tiles = Math.max(1, Math.ceil(w / (h * clip.width / clip.height))), tile = film.width / tiles;
  const src = video.getAttribute('src'); // the copy, if the clip can't be shown as it is
  if (!src) return;
  if (reel.getAttribute('src') !== src) {
    reel.src = src;
    if (!await once(reel, 'loadeddata')) return;
  }
  for (let i = 0; i < tiles; i++) {
    if (job !== filmJob) return;
    reel.currentTime = clamp(from + (i + 0.5) / tiles * (to - from), 0, length() - frame());
    if (!await once(reel, 'seeked') || job !== filmJob) return;
    const high = tile * clip.height / clip.width; // cover the tile, keeping proportions
    const drawnH = Math.max(film.height, high), drawnW = drawnH * clip.width / clip.height;
    pen.save();
    pen.beginPath(); pen.rect(Math.floor(i * tile), 0, Math.ceil(tile), film.height); pen.clip();
    pen.drawImage(reel, i * tile + (tile - drawnW) / 2, (film.height - drawnH) / 2, drawnW, drawnH);
    pen.restore();
  }
}
const once = (el, name) => new Promise(done => {
  const finish = ok => { el.removeEventListener(name, yes); el.removeEventListener('error', no); clearTimeout(timer); done(ok); };
  const yes = () => finish(true), no = () => finish(false), timer = setTimeout(no, 8000);
  el.addEventListener(name, yes); el.addEventListener('error', no);
});
new ResizeObserver(paintFilm).observe(strip);
// The rows under the picture are as wide as it is, so their edges line up. app.css keeps them from getting too narrow.
new ResizeObserver(() => { if (video.offsetWidth) $('desk').style.setProperty('--picture', `${video.offsetWidth}px`); }).observe(video);

// ---- actions ---------------------------------------------------------------

/** Where the match of a clip can be opened, or null if it isn't known. A Deadlock recording can hold several, told apart by their times. */
const matchSite = ({ id, played }) =>
  played.length === 1 && played[0].league ? ((played[0].league.onDeepLol ?? onDeepLol.get(id)) ? 'DeepLoL' : null)
    : played.some(p => p.deadlock) && (played.length === 1 || played.every(p => p.start)) ? 'Statlocker' : null;

/** What DeepLoL said about League clips in this window. It doesn't have every mode, so there's no button until it says yes, or can't say. */
const onDeepLol = new Map();
async function askDeepLol({ id, played }) {
  const league = played.length === 1 && played[0].league;
  if (!league || typeof league.onDeepLol === 'boolean' || onDeepLol.get(id)) return;
  try { onDeepLol.set(id, (await call(`/match/${id}/exists`, {})).exists ?? true); } catch { return; }
  if (clip?.id === id) paintActions();
}

function paintActions() {
  if (!clip) return;
  const turn = sending ? sending.left.indexOf(clip.id) : -1; // among several being shared, 0 is the one that's uploading
  const busy = uploading.has(clip.id) || turn >= 0, cut = trimmed(), changed = cut || mixed();
  const percentDone = uploading.get(clip.id) ?? (turn === 0 ? sending.percent : 0), readying = preparing === clip.id || (turn === 0 && sending.preparing);
  const share = $('share'), linked = !!clip.url && !changed && !busy;
  share.classList.toggle('busy', busy);
  share.classList.toggle('linked', linked);
  share.querySelector('i').style.width = busy ? `${percentDone}%` : 0;
  const long = trimOut - trimIn > LONGEST_SHARE;
  share.querySelector('span').textContent = turn > 0 || (turn === 0 && sending.waiting) ? 'Waiting to share' : busy ? `${readying ? 'Preparing' : 'Sharing'}${percentDone > 0 ? `, ${percentDone}%` : ''}` : linked ? 'Copy link' : long ? 'Trim to share' : cut ? 'Trim and share' : changed ? 'Save and share' : 'Share';
  share.disabled = busy || !clip.duration || (long && !linked);
  share.title = long && !linked ? 'Trim this to 10 minutes or less to share it' : '';
  $('save').disabled = !changed || !clip.duration;
  $('save').textContent = changed && !cut ? 'Save copy' : 'Save trim';
  const site = matchSite(clip), match = $('match');
  match.hidden = !site;
  if (site) {
    match.firstElementChild.src = `/${site.toLowerCase()}.png`;
    match.title = `Open ${clip.played.length > 1 ? 'the match at this point' : 'this match'} on ${site}, in your browser`;
    match.setAttribute('aria-label', match.title);
  }
  $('unshare').hidden = !clip.url || busy;
  $('title').title = linked ? 'A new title changes your list, not the page you shared' : '';
  $('delete').disabled = busy;
  const justCopied = linked && copied === clip.id;
  share.classList.toggle('copied', justCopied);
  if (justCopied) share.querySelector('span').textContent = 'Link copied';
}

const changed = () => trimmed() || mixed();
let mixing = null; // the words on the button you pressed, while a new mix is being made
async function trim(which) {
  $('save').disabled = $('share').disabled = true;
  if (mixed()) mixing = which === 'share' ? $('share').querySelector('span') : $('save');
  try { return await call(`/trim/${clip.id}`, { start: trimIn, end: trimOut, levels: mixed() ? levels : null }); }
  catch (e) { fail(e); return null; }
  finally { mixing = null; paintActions(); }
}
$('save').onclick = async () => {
  const what = trimmed() ? 'Trim' : 'Copy', saved = await trim('save');
  if (!saved) return;
  await refresh(saved.id);
  say(`${what} saved. The original is still here.`);
};
$('share').onclick = async () => {
  if (clip.url && !changed()) { copy(clip.id, clip.url, 'Link copied.'); return; }
  let id = clip.id;
  if (!connected && (!await ready() || clip?.id !== id)) return;
  const title = $('title').value, part = trimOut - trimIn, mb = clip.bytes / 1e6 * part / length();
  if (mb > BIG_SHARE) {
    const what = trimmed() ? 'this trim' : clip.kind === 'session' ? 'the whole recording' : 'the whole clip';
    const why = `It's ${now(brief(part))} long and uploads about ${now(size(mb))}. For a smaller upload, trim it first.`;
    if (!await sure(`Share ${what}?`, why, 'Share', false) || clip?.id !== id) return;
  }
  if (changed()) {
    const saved = await trim('share');
    if (!saved) return;
    id = saved.id;
    titles.set(id, title);
    await refresh(id);
  }
  uploading.set(id, 0);
  paintActions();
  try { await call(`/upload/${id}`, { title }); }
  catch (e) { uploading.delete(id); paintActions(); fail(e); }
};
/** Whether sharing works. Without a key it asks for one first. */
async function ready() {
  if (connected) return true;
  const why = 'Choose the key file (.csv) you were sent. You only do this once. BabaClips keeps its own encrypted copy, so you can delete the file afterward. Without a key file, everything except sharing still works.';
  return await sure('Connect to share clips', why, 'Choose key file', false) && await connect();
}
/** Windows asks for the key file, and BabaClips keeps the key if AWS accepts it. */
async function connect() {
  const buttons = [$('share'), $('connect'), $('start-connect')];
  for (const button of buttons) button.disabled = true;
  try {
    if (!(await call('/connect', {})).connected) return false;
    connected = true;
    say('Connected. You can delete the key file now.');
    return true;
  } catch (e) { fail(e); return false; }
  finally {
    for (const button of buttons) button.disabled = false;
    paintActions();
  }
}
$('title').oninput = () => titles.set(clip.id, $('title').value);
$('title').onkeydown = e => { if (e.key === 'Enter' && !e.isComposing) $('title').blur(); }; // saves it, and gives the keys back to the player
$('title').onchange = async () => { // when you leave the field or press Enter
  for (const [id, title] of [...titles]) {
    try { await call(`/title/${id}`, { title }); }
    catch (e) { fail(e); continue; }
    const c = clips.find(c => c.id === id);
    if (c) c.title = title.trim();
    if (titles.get(id) === title) titles.delete(id); // you may be typing again already
  }
  // Clicking a clip also leaves the field, and drawing the list again halfway through that click would lose it.
  if (pressing) addEventListener('pointerup', () => setTimeout(paintShelf), { once: true });
  else paintShelf();
};
let pressing = false;
addEventListener('pointerdown', () => { pressing = true; }, true);
for (const over of ['pointerup', 'pointercancel']) addEventListener(over, () => { pressing = false; }, true);
$('reveal').onclick = () => call(`/reveal/${clip.id}`, {}).catch(e => fail(e));
$('match').onclick = () => call(`/match/${clip.id}`, { time: video.currentTime }).catch(e => fail(e));
$('unshare').onclick = async () => {
  const target = clip;
  if (!await sure('Remove the link?', 'Links you already sent stop working within 5 minutes, and sharing again makes a new one. The clip stays on this PC.', 'Remove link')) return;
  try { await call(`/unshare/${target.id}`, {}); } catch (e) { fail(e); return; }
  await refresh();
  say('Link removed. It stops working within 5 minutes.');
};
$('delete').onclick = async () => {
  const target = clip;
  let linked = !!target.url;
  if (linked) {
    const what = target.kind === 'session' ? 'recording' : 'clip';
    const answer = await sure(`Delete this ${what} and its link?`, `You shared this ${what}. If you keep the link, people can still watch it, but BabaClips can't remove the link anymore unless you put the file back. The file goes to the Recycle Bin either way.`, 'Delete both', true, 'Keep the link');
    if (!answer) return;
    if (answer !== 'other') {
      $('delete').disabled = $('unshare').disabled = true;
      try { await call(`/unshare/${target.id}`, {}); linked = false; }
      catch (e) { fail(`Nothing was deleted, because the link couldn't be removed. ${e.message}`, e.task); return; }
      finally { $('unshare').disabled = false; paintActions(); }
    }
  }
  const shown = visible(), at = shown.findIndex(c => c.id === target.id);
  if (clip?.id === target.id) open(shown[at + 1] ?? shown[at - 1] ?? null); // let go of the file first
  try { await call(`/delete/${target.id}`, {}); } catch (e) { fail(e); refresh(target.id); return; }
  await refresh();
  say(linked ? 'Moved to the Recycle Bin. Its link still works.' : target.url ? 'Moved to the Recycle Bin, and its link is removed.' : 'Moved to the Recycle Bin.');
};
$('play').onclick = toggle;
video.onclick = () => { toggle(); cue(); };
video.ondblclick = () => $('full').click(); // its two clicks play and pause again
$('set-in').onclick = () => setIn(video.currentTime);
$('set-out').onclick = () => setOut((frameAt(video.currentTime) + 1) * frame()); // keep the frame you're looking at
$('reset').onclick = () => { setTrim(0, length()); if (wide) view(...wide); wide = null; };

addEventListener('keydown', e => {
  if (inSettings() || asking() || e.ctrlKey || e.altKey || e.metaKey || e.target.matches('input:not([type=range]), #filters button')) return;
  const layout = { g: () => { if (!e.repeat) toggleLibrary(); }, l: () => { if (!e.repeat && !expanded) toggleFold(); } }[e.key.toLowerCase()];
  if (layout) { e.preventDefault(); layout(); return; }
  if (expanded) {
    if (/^(Arrow(Up|Down|Left|Right)|Home|End)$/.test(e.key) && !e.shiftKey) { e.preventDefault(); step(e.key); }
    if (e.key === 'Delete' && !e.repeat && selecting()) $('delete-all').click();
    return;
  }
  if (!clip) return;
  const shown = visible(), at = shown.findIndex(c => c.id === clip.id);
  const stepFrame = () => { video.pause(); seek(middle(moved(video.currentTime, e))); };
  const jump = () => { const playing = !video.paused; seek(moved(video.currentTime, e)); reveal(video.currentTime); if (playing) playOn(); };
  const keys = {
    ' ': () => { if (!e.repeat) toggle(); },
    ',': stepFrame, '.': stepFrame, ArrowLeft: jump, ArrowRight: jump,
    ArrowUp: () => { unselect(); if (shown[at - 1]) open(shown[at - 1]); },
    ArrowDown: () => { unselect(); if (shown[at + 1]) open(shown[at + 1]); },
    m: () => { if (!e.repeat) { $('mute').click(); wake(); } },
    f: () => { if (!e.repeat) $('full').click(); },
    Escape: isFull() ? leaveFull : $('levels').matches(':popover-open') && (() => $('levels').hidePopover()),
    b: () => stepMark(e.shiftKey ? -1 : 1), t: trimMark,
    i: () => $('set-in').click(), o: () => $('set-out').click(),
    Home: () => seek(trimIn), End: () => seek(trimOut - frame()),
    Delete: () => { if (!e.repeat) $(selecting() ? 'delete-all' : 'delete').click(); }, // a disabled button ignores it
  };
  const act = keys[e.key.length === 1 ? e.key.toLowerCase() : e.key];
  if (!act) return;
  e.preventDefault();
  act();
});
// Space should always mean play, so buttons don't hold on to focus after a mouse click.
addEventListener('pointerup', () => { if (document.activeElement?.matches('button, input[type=range]')) document.activeElement.blur(); });

// ---- small things ----------------------------------------------------------

// A clicked button dips by about 4 pixels, whatever its size. It starts on the click and not on the press,
// because a button that shrinks under the pointer misses clicks on its edge.
const calm = matchMedia('(prefers-reduced-motion: reduce)');
addEventListener('click', e => {
  const button = e.target.closest?.('button');
  const at = button && (parseFloat(getComputedStyle(button).scale) || 1); // some are bigger while you point at them
  if (button && !calm.matches) button.animate({ scale: [at, at * (1 - 4 / Math.max(button.offsetWidth, 40)), at] }, { duration: 160, easing: 'ease-out' });
}, true);

let noticeTimer = 0;
function say(text, action, act) {
  const [message, button] = $('notice').children;
  message.textContent = text;
  button.hidden = !action;
  button.textContent = action ?? '';
  button.onclick = act ?? null;
  $('notice').hidden = false;
  clearTimeout(noticeTimer);
  noticeTimer = setTimeout(() => { $('notice').hidden = true; }, action ? 12000 : Math.max(3500, text.length * 70));
}
/** Something went wrong. It stays until you close it, or until the same thing works. */
let failedTask = '';
function fail(problem, task = problem.task ?? '') {
  $('problem').firstElementChild.textContent = problem.message ?? problem;
  $('problem').hidden = false;
  failedTask = task;
}
function hideProblem() {
  $('problem').hidden = true;
  failedTask = '';
}
$('problem').querySelector('button').onclick = hideProblem;
let copied = null, copiedTimer = 0; // the clip whose button says "Link copied" for a moment
async function copy(id, url, done, action = 'Copy link') {
  const write = async text => {
    await navigator.clipboard.writeText(url);
    say(text);
    copied = id;
    paintActions();
    clearTimeout(copiedTimer);
    copiedTimer = setTimeout(() => { copied = null; paintActions(); }, 2000);
  };
  try { await write(done); }
  catch { say(action === 'Copy link' ? url : done.replace(/ The links? .*/, ''), action, () => write(action === 'Copy link' ? 'Link copied.' : 'Links copied.').catch(() => {})); } // window wasn't in front
}
const make = (tag, props) => Object.assign(document.createElement(tag), props);
const two = n => String(n).padStart(2, '0');
function exact(t) { // read out for the trim handles, which move by single frames
  const c = Math.round(Math.max(0, t) * 100), m = Math.floor(c / 6000), h = Math.floor(m / 60);
  return `${h ? `${h}:${two(m % 60)}` : m}:${two(Math.floor(c / 100) % 60)}.${two(c % 100)}`;
}
function brief(t) {
  const s = Math.round(t), h = Math.floor(s / 3600);
  return h ? `${h}:${two(Math.floor(s / 60) % 60)}:${two(s % 60)}` : `${Math.floor(s / 60)}:${two(s % 60)}`;
}
function dayOf(d) {
  const days = Math.round((new Date().setHours(0, 0, 0, 0) - new Date(d).setHours(0, 0, 0, 0)) / 864e5);
  if (days === 0) return 'Today';
  if (days === 1) return 'Yesterday';
  return d.toLocaleDateString([], { weekday: 'long', month: 'long', day: 'numeric', year: d.getFullYear() === new Date().getFullYear() ? undefined : 'numeric' });
}

// ---- settings --------------------------------------------------------------

// The green button above Settings, and the same thing on the Settings page, where you can also look for one yourself.
let updates = { update: null, looked: null }, looking = false, lookFailed = '';
function paintUpdate(now) {
  if (now.looked !== updates.looked || now.update) lookFailed = ''; // it has worked since
  updates = now;
  paintVersion();
  const button = $('update'), { update } = now;
  button.hidden = !update;
  if (!update) return;
  const ready = update.state === 'available' || update.state === 'locked';
  button.disabled = !ready;
  button.textContent = ready ? `Update to ${update.version}`
    : update.state === 'downloading' ? `Downloading ${update.version}, ${update.percent}%` : 'Waiting to update';
  button.title = update.state === 'locked' ? 'This copy can\'t update itself. Settings says what to do.'
    : update.state === 'available' ? 'BabaClips closes and opens again. Your clips and settings stay.'
    : update.state === 'waiting' ? 'It waits for your game to close, and for clips that are being trimmed, shared, moved or imported.' : '';
}
function paintVersion() {
  if (!options) return;
  const { update, looked } = updates, button = $('look-for-update');
  write($('version'), options.version ? `BabaClips ${options.version}` : 'Built on this PC');
  button.hidden = !options.version;
  const ready = update?.state === 'available' || update?.state === 'locked';
  button.disabled = update ? !ready : looking;
  button.classList.toggle('ready', ready);
  button.textContent = !update ? looking ? 'Checking...' : 'Check for updates'
    : update.state === 'locked' ? `Download ${update.version}`
    : update.state === 'available' ? `Update to ${update.version}` : update.state === 'downloading' ? `Downloading, ${update.percent}%` : 'Waiting';
  const day = looked && dayOf(new Date(looked));
  const note = !options.version ? 'It has no version number and doesn\'t update itself. Run .\\install to update it.'
    : update?.state === 'locked' ? `${now(update.version)} is out, but Windows doesn't let this copy update itself in ${update.folder}. Download and install it once by hand, then delete that folder and any shortcuts to it. After that, updates work from here. Your clips and settings stay.`
    : update?.state === 'available' ? `${now(update.version)} is out. BabaClips closes and opens again. Your clips and settings stay.`
    : update?.state === 'downloading' ? `Getting ${update.version}. You can keep using BabaClips.`
    : update ? `${update.version} is ready. It waits for your game to close, and for clips that are being trimmed, shared, moved or imported.`
    : lookFailed ? lookFailed
    : looked ? `This is the newest version. Last checked ${day === 'Today' || day === 'Yesterday' ? day.toLowerCase() : `on ${day}`} at ${timeOf({ saved: looked }).replace(/\s/g, '\u00a0')}.`
    : 'It also checks each time you open this window.';
  write($('update-note'), note);
}
const startUpdate = () => call('/update', {}).catch(e => fail(e));
$('update').onclick = async () => {
  if (updates.update?.state !== 'locked') return startUpdate();
  await showSettings('look-for-update');
  $('look-for-update').scrollIntoView({ block: 'center' });
};
$('look-for-update').onclick = async () => {
  if (updates.update?.state === 'locked') return call('/update/page', {}).catch(e => fail(e));
  if (updates.update) return startUpdate();
  looking = true;
  lookFailed = '';
  paintVersion();
  let problem;
  try {
    const now = await call('/update/look', {});
    paintUpdate(now);
    problem = now.problem;
  } catch (e) { problem = e.message; }
  looking = false;
  lookFailed = problem ?? '';
  paintVersion();
};
call('/update').then(paintUpdate, () => {});

const inSettings = () => !$('settings').hidden;
const asking = () => !!document.querySelector('dialog[open]');
let options = null, listening = null;

// The notes in Settings, the questions and the bar for a selection have two quiet colours, for skimming: one for how things are on this PC right now, one for
// BabaClips' own name. `now` marks the first kind, with two characters that no text has. `write` finds the second itself.
// Numbers of recordings and clips have the colours those have in the list and its filters.
const marks = { '\uE000': 'now', '\uE002': 'recordings', '\uE003': 'clips' };
const now = text => `\uE000${text}\uE001`, inRecordings = text => `\uE002${text}\uE001`, inClips = text => `\uE003${text}\uE001`;
function write(el, text) {
  if (el.textContent === text.replace(/[\uE000-\uE003]/g, '')) return; // or a screen reader hears it again
  el.replaceChildren(...text.split(/([\uE000\uE002\uE003].*?\uE001|BabaClips)/).filter(Boolean).map(part =>
    part === 'BabaClips' ? make('em', { className: 'app', textContent: part })
      : marks[part[0]] ? make('em', { className: marks[part[0]], textContent: part.slice(1, -1) }) : part));
}

// How much of the space for shared clips is used. Only AWS knows, so it's asked each time Settings opens.
let space = '';
async function loadSharing() {
  space = 'Looking up how much space your shared clips use.';
  paintSharing();
  if (!connected) return;
  try {
    const { used, limitGb } = await call('/sharing'), gb = +(used / 1e9).toFixed(1); // counted like the limit
    space = !limitGb ? `Your shared clips use ${now(`${gb} GB`)}.` : `Your shared clips use ${now(`${gb} of ${limitGb} GB`)}.${gb > limitGb * .75 ? ' Remove links from old clips to make room.' : ''}`;
  } catch (e) { space = `Couldn't look up how much space your shared clips use. ${e.message}`; }
  paintSharing();
}
function paintSharing() {
  $('connection').textContent = connected ? 'Connected' : 'Not connected';
  write($('connection-note'), connected ? space : 'To share clips with a link, choose the key file (.csv) you were sent. Everything else works without one.');
  $('connect').textContent = connected ? 'Use another key' : 'Choose key file';
}
$('connect').onclick = async () => { if (await connect()) loadSharing(); };

// The tabs. The one you were on stays until the window closes.
const tabs = [...$('tabs').children];
function showTab(tab) {
  document.querySelector('.pick-menu:popover-open')?.hidePopover();
  stopListening();
  for (const t of tabs) {
    t.ariaSelected = t === tab;
    t.tabIndex = t === tab ? 0 : -1; // Tab goes on to the settings, the arrows to the other tabs
    $(t.getAttribute('aria-controls')).hidden = t !== tab;
  }
  $('settings').scrollTop = 0;
}
for (const tab of tabs) tab.onclick = () => showTab(tab);
$('tabs').onkeydown = e => {
  const at = tabs.indexOf(e.target), next = { ArrowRight: at + 1, ArrowLeft: at - 1, Home: 0, End: -1 }[e.key];
  if (next === undefined || e.ctrlKey || e.altKey || e.metaKey) return;
  e.preventDefault();
  const tab = tabs.at(next % tabs.length);
  showTab(tab);
  tab.focus();
};

/** On the tab you were on, or the one with this setting. */
async function showSettings(id) {
  try { options = await call('/settings'); } catch (e) { fail(e); settle(); return; }
  if (expanded) { expand(false); fromLibrary = true; }
  unselect();
  video.pause();
  leaveFull();
  $('bench').hidden = $('empty').hidden = $('no-match').hidden = true;
  $('settings').hidden = false;
  settle();
  if (id) showTab($($(id).closest('.page').getAttribute('aria-labelledby')));
  $('open-settings').setAttribute('aria-current', true);
  for (const row of document.querySelectorAll('.clip')) row.setAttribute('aria-current', false);
  paintSettings();
  loadSharing();
  call('/programs').then(paintPrograms, () => {});
}
let fromLibrary = false; // where Done goes back to
function hideSettings() {
  document.querySelector('.pick-menu:popover-open')?.hidePopover();
  stopListening();
  $('settings').hidden = true;
  fromLibrary = false;
  $('open-settings').setAttribute('aria-current', false);
  $('empty').hidden = clips.length > 0;
  $('bench').hidden = !clip;
  $('no-match').hidden = !!clip || !clips.length;
  const type = filter.kind ? types[filter.kind].name.toLowerCase() : 'clips';
  $('no-match').querySelector('p').textContent = `There are no ${type}${filter.game ? ` from ${filter.game}` : ''}.`;
}
$('open-settings').onclick = () => inSettings() ? leaveSettings() : showSettings();
$('close-settings').onclick = leaveSettings;
function leaveSettings() {
  const back = fromLibrary;
  open(clip && clips.some(c => c.id === clip.id) ? clip : visible()[0] ?? null);
  if (back) expand(true);
  if (!clips.length) refresh(); // the first screen names your key and games
}

// A button that opens the same kind of menu as the filters. Each choice is a value, its text and maybe a badge.
const choices = {};
function choose(id, value, list) {
  if (!list.some(([v]) => v === value)) list.push([value, `${value}`]); // set by hand in the file
  choices[id] = { value, list };
  const text = list.find(([v]) => v === value)[1];
  $(id).replaceChildren(make('span', { textContent: text }), line(DOWN));
  $(id).ariaLabel = `${$(id).labels[0].textContent}: ${text}`;
}
function picker(button, pick) {
  const menu = make('div', { className: 'menu pick-menu', popover: 'auto', role: 'group', ariaLabel: button.labels[0].textContent });
  menu.append(make('div', {}));
  button.closest('.group').prepend(menu); // where it takes on the group's colour
  button.popoverTargetElement = menu;
  hangMenu(button, menu, () => {
    const { value, list } = choices[button.id];
    menu.firstChild.replaceChildren(...list.filter(([v]) => v !== '').map(([v, text, badge]) => {
      const row = menuRow(text, v === value, () => { if (v !== value) pick(v); });
      if (badge) row.prepend(badge);
      return row;
    }));
  });
}
const lengthName = s => s < 60 ? `${s} seconds` : s % 60 ? `${Math.floor(s / 60)} min ${s % 60} s` : s === 60 ? '1 minute' : s >= 5400 ? `${s / 3600} hours` : `${s / 60} minutes`;

function paintSettings() {
  const o = options, s = o.screen;
  paintVersion();
  paintKeys();
  choose('clip-seconds', o.clipSeconds, [...new Set([15, 30, 45, 60, 90, 120, 180, 300, o.clipSeconds])].sort((a, b) => a - b).map(v => [v, lengthName(v)]));

  // Recordings are never scaled up, so only offer sizes smaller than the screen.
  const sizes = [720, 1080, 1440, 2160].filter(h => h < s.height).map(h => [h, `${h}p`]);
  choose('resolution', o.maxHeight >= s.height ? 0 : o.maxHeight, [...sizes, [0, `Same as your screen, ${s.height}p`]]);
  choose('fps', o.fps, [30, 60, 120, 144].map(v => [v, `${v} fps`]));
  // The bitrates follow the resolution and frame rate above. "custom" can only be set in the file.
  choose('quality', o.quality, [['small', 'Small files'], ['standard', 'Standard'], ['high', 'High detail'], ['custom', 'Custom']]
    .filter(([v]) => v !== 'custom' || o.quality === v).map(([v, name]) => [v, `${name} (${o.bitrates[v] / 1000} Mbps)`]));
  $('gpu-option').hidden = o.cards.length < 2 && !o.gpuIndex; // nothing to choose
  choose('gpu', o.gpuIndex, o.cards.map(c => [c.index, c.index ? c.name : `${c.name} (main screen)`]));
  paintStorage();
  paintMove();
  paintImport();
  choose('keep-days', o.keepSessionsDays, [[0, 'Off'], [3, 'After 3 days'], [7, 'After 7 days'], [14, 'After 14 days'], [30, 'After 30 days']]);

  const perSecond = o.output.kbps / 8000; // MB
  const hour = now(size(perSecond * 3600)), key = now(showKey(o.clipHotkey)), full = o.recordFullSessions;
  write($('estimate'), full ? `At these settings, an hour of recording is about ${hour}.`
    : `At these settings, a clip is about ${now(size(perSecond * o.clipSeconds))} and an hour of full recording is about ${hour}.`);
  const [clipsMode, fullMode] = $('mode').querySelectorAll('label');
  write(clipsMode.lastElementChild, `${key} saves the last ${now(lengthName(o.clipSeconds))}. The rest of the game isn't kept.`);
  write(fullMode.lastElementChild, `Every game is recorded from start to finish, about ${hour} an hour. ${key} marks a moment, so you can find it and cut clips afterward.`);
  for (const input of $('mode').querySelectorAll('input')) input.checked = input.value === `${full}`;
  $('clip-key').labels[0].textContent = full ? 'Add a bookmark' : 'Save a clip';
  $('feedback').textContent = full ? 'When you add a bookmark' : 'When you save a clip';
  $('clip-length').hidden = full;
  $('picture-title').textContent = full ? 'Picture' : 'Clips and picture';
  $('clip-popup').checked = o.clipPopup;
  const admin = o.administrator;
  $('administrator').checked = admin.on;
  write($('administrator-note'), admin.on === admin.now
    ? 'Only if your keys do nothing in a game that runs as administrator. BabaClips then has full control of this PC.'
    : admin.on ? 'Starts the next time BabaClips opens. To do that now, choose Quit in the tray menu and open it again.'
    : 'BabaClips has those rights right now, but won\'t the next time it opens normally. Turn this on to keep them.');
  $('clip-sound').checked = o.clipSound;
  $('clip-sound-note').textContent = o.desktopSound
    ? 'Silent in games while all sound on this PC is recorded, or it would be in your clips.'
    : 'A lower one plays if it didn\'t work. Silent while you capture the desktop, so it isn\'t recorded.';
  $('microphone').checked = o.microphone;
  const { all, name: heard, reason } = o.microphones, chosen = o.microphoneDevice;
  $('microphone-option').hidden = !o.microphone;
  choose('microphone-device', chosen, [['default', 'Automatic'], ...all.map(m => [m.id, m.name]),
    ...(chosen === 'default' || all.some(m => m.id === chosen) ? [] : [[chosen, 'Not connected']])]);
  write($('microphone-option').querySelector('p'), chosen !== 'default' ? 'If Discord or your game goes quiet while you play, choose Automatic.' : {
    VoiceChat: `Discord is using ${now(heard)}, so that's the one it records.`,
    Default: `Now ${now(heard)}, the default in Windows. In a Discord call, it records the one Discord uses.`,
    Bluetooth: `${now(heard)} is on a Bluetooth headset, so it's only recorded while another program uses it. Opening it could cut off your sound. To always record your voice, choose another microphone.`,
    None: 'Windows doesn\'t see a microphone right now.',
  }[reason]);
  $('desktop-sound').checked = o.desktopSound;
  $('voice').checked = !!o.voiceApp;
  $('voice-note').textContent = !o.desktopSound ? '' : 'Discord is in your clips either way now, as part of all sound. This also keeps it on a track of its own, for video editors.';
  $('deadlock').checked = o.deadlockNames;
  const cut = Math.max(o.folder.lastIndexOf('\\'), o.folder.lastIndexOf('/')) + 1;
  $('folder').querySelector('span').textContent = o.folder.slice(0, cut);
  $('folder').querySelector('b').textContent = o.folder.slice(cut);
  $('folder').title = `${o.folder}\nChoose another folder`;
  $('folder').ariaLabel = `Clips are saved in ${o.folder}. Choose another folder`;

  // Some games ship under several program names. Show those as one.
  $('games').replaceChildren(...[...Map.groupBy(o.games, g => g.name)].map(([name, all]) => {
    const row = make('li', {}), remove = make('button', { className: 'plain', textContent: 'Remove' });
    const programs = all.map(g => g.exe).join(', ');
    remove.ariaLabel = `Remove ${name}`;
    remove.onclick = () => { for (const g of all) change({ removeGame: g.exe }); };
    row.append(gameBadge(name), make('span', { textContent: name }), make('small', { textContent: programs, title: programs }), remove);
    return row;
  }));
}
// Counted the way File Explorer does, so the numbers match.
function size(mb) {
  const m = mb / 1.048576;
  return m < 1000 ? `${m < 20 ? Math.round(m) : Math.round(m / 5) * 5} MB` : `${(m / 1024).toFixed(m < 10240 ? 1 : 0)} GB`;
}

function paintMove() {
  const m = options.move;
  $('move').hidden = !m;
  if (!m) return;
  const stuck = m.state === 'stuck', left = m.total - m.done;
  $('move').className = m.state;
  $('move').children[0].textContent = stuck ? `${left ? `${count(left, 'clip or recording', 'clips and recordings')} still in ${m.from}. ` : ''}${m.problem}`
    : `Moving your clips here, ${m.done} of ${m.total} done (${size(m.bytes / 1e6)} of ${size(m.totalBytes / 1e6)}).${m.state !== 'waiting' ? '' : left ? ' The rest waits until your game ends.' : ' A recording that is still going moves when it ends.'}`;
  $('move-retry').hidden = !stuck;
  $('move-stop').textContent = stuck ? 'Leave them there' : 'Stop';
}
$('move-retry').onclick = () => call('/move/retry', {}).catch(e => fail(e));
$('move-stop').onclick = () => call('/move/stop', {}).then(() => say('Clips that already moved stay in the new folder. The rest stay in the old one.'), e => fail(e));
const count = (n, one, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;

function paintStorage() {
  const s = options.storage, limit = options.folderLimitGb, GB = 2 ** 30;
  const field = $('folder-limit');
  if (document.activeElement !== field) field.value = limit || '';
  $('usage').hidden = !!s.problem;
  const roomFor = s.free === null ? Infinity : ((s.total ?? 0) + s.free) / GB; // everything here plus what's free
  $('limit-note').textContent = s.problem ? `Nothing is deleted right now, because the list of shared clips can't be read. ${s.problem}`
    : !limit ? 'Nothing is deleted to save space.'
    : roomFor < limit ? `This drive only has room for about ${Math.floor(roomFor)} GB of clips, so it would fill up first. Choose a lower limit.`
    : 'Past this, the oldest full recordings are deleted for good, then the oldest clips you never shared.';
  $('limit-note').classList.toggle('warning', !!s.problem || (!!limit && roomFor < limit));
  if (s.problem) return;
  const whole = Math.max(limit * GB, s.total, 1);
  for (const [name, bytes] of [['session', s.recordings], ['unshared', s.clips], ['kept', s.kept]]) {
    $('bar').querySelector(`.${name}`).style.width = `${bytes / whole * 100}%`;
    $('usage').querySelector(`li.${name} b`).textContent = size(bytes / 1e6);
  }
  const imported = $('usage').querySelector('.imported');
  imported.hidden = !s.imported;
  imported.querySelector('b').textContent = size(s.imported / 1e6);
  $('usage-total').textContent = limit ? `${size(s.total / 1e6)} of ${limit.toLocaleString()} GB used` : `${size(s.total / 1e6)} used`;
}

function paintImport() {
  const m = options.import;
  $('medal').textContent = m ? 'Stop' : 'Import old clips from Medal';
  $('medal-note').textContent = !m ? 'Adds them to this list. Medal keeps its own, and nothing is uploaded.'
    : m.state === 'waiting' ? 'The rest waits until your game ends.'
    : !m.total ? 'Looking through your Medal clips.'
    : m.state === 'downloading' ? 'Downloading your posts from medal.tv.'
    : `${m.copies ? 'Copying' : 'Adding'} your Medal clips.`;
  // Clips from earlier imports count too, so the bar carries on where it was.
  const box = $('importing'), bar = box.querySelector('[role=progressbar]');
  box.hidden = !m?.total;
  if (m?.total) {
    const have = m.before + m.done, all = m.before + m.total, text = `${have.toLocaleString()} of ${count(all, 'clip')} imported`;
    bar.querySelector('.done').style.width = `${have / all * 100}%`;
    bar.querySelector('.failed').style.width = `${m.failed / all * 100}%`;
    bar.ariaValueMax = all;
    bar.ariaValueNow = have;
    bar.ariaValueText = text;
    box.classList.toggle('waiting', m.state === 'waiting');
    box.querySelector('b').textContent = text;
    box.querySelector('span').textContent = [m.failed && `${m.failed.toLocaleString()} couldn't be imported`,
      m.copies && m.state !== 'downloading' && m.bytes < m.totalBytes && `${size(m.bytes / 1e6)} of ${size(m.totalBytes / 1e6)} copied`].filter(Boolean).join(', ');
  }
  $('missed').hidden = !options.missed.length;
  $('missed').querySelector('ul').replaceChildren(...options.missed.map(p => {
    const row = make('li', {}), link = make('button', { className: 'plain', textContent: 'Open on Medal', ariaLabel: `Open ${p.title || 'this post'} on Medal` });
    link.onclick = () => call(`/medal/open/${encodeURIComponent(p.id)}`, {}).catch(e => fail(e));
    row.append(make('span', { textContent: p.title || 'Untitled' }), make('small', { textContent: p.game }), link);
    return row;
  }));
}
$('medal').onclick = async () => {
  if (options.import) { call('/medal/stop', {}).catch(e => fail(e)); return; }
  $('medal').disabled = true;
  $('medal-note').textContent = 'Looking for your Medal clips.';
  try { await importMedal(); } catch (e) { fail(e); }
  finally { $('medal').disabled = false; paintImport(); }
};
async function importMedal() {
  let found = await call('/medal');
  while (!found.clips?.length) { // not found, or nothing in it to import
    const [title, text] = !found.folder ? ["Couldn't find your Medal folder", 'BabaClips was unable to locate the folder where Medal saves clips. In Medal, it\'s in Settings under PC Storage. Choose that folder to continue.']
      : found.already ? ['Nothing new to import', `Every clip BabaClips can import from ${found.folder} was imported before.${skipped(found)}`]
      : ['No clips to import there', `There are no Medal clips that BabaClips can import in ${found.folder}.${skipped(found)}`];
    if (!await sure(title, text, found.folder ? 'Choose another folder' : 'Choose folder', false)) return;
    const { folder } = await call('/medal/choose', {});
    if (!folder) return;
    found = await call(`/medal?${new URLSearchParams({ folder })}`);
  }

  const f = found;
  const space = f.links ? 'Clips on this PC take no extra space, because both apps share the files. A clip you delete in one app stays in the other.'
    : 'Clips on this PC have to be copied, which waits while you play. Medal keeps its own.';
  const notes = [f.already && `${count(f.already, 'clip')} you imported before ${f.already === 1 ? 'is' : 'are'} left out.`,
    !f.knowsPosts && "BabaClips can't tell which ones you posted, because Medal's list of clips is missing or can't be read. So this is all of them.",
    f.postsElsewhere && `${count(f.postsElsewhere, 'clip')} you posted ${f.postsElsewhere === 1 ? "isn't" : "aren't"} in this folder and ${f.postsElsewhere === 1 ? "doesn't" : "don't"} have a public page, so ${f.postsElsewhere === 1 ? "it can't" : "they can't"} be imported.`].filter(Boolean).join(' ');
  const answer = sure('Import clips from Medal?', `They're in ${f.folder}. ${space} Nothing is uploaded, and your size limit leaves them alone. ${notes}${skipped(f)}`, 'Import', false);
  const box = $('choice'), range = $('longest-range'), yes = $('confirm').querySelector('[value=yes]'), takeOut = $('take-out').querySelector('input');
  const [fresh, before] = [0, 1].map(was => f.clips.filter(c => c[3] === was));
  // Every post is chosen at first, wherever it is. A post with a file on this PC is never downloaded.
  const kinds = KINDS.map((name, kind) => {
    const row = make('label', { className: 'tick', hidden: !f.clips.some(c => c[2] === kind) });
    const tick = make('input', { type: 'checkbox', checked: !f.knowsPosts || kind <= ONLINE, onchange: () => paint() });
    row.append(tick, make('span', { textContent: name }), make('b', {}));
    return row;
  });
  const ticked = kind => kinds[kind].firstChild.checked;
  let longest;
  const paint = () => {
    const minutes = LENGTHS[range.value], label = minutes === Infinity ? 'Any length' : lengthName(minutes * 60);
    longest = minutes === Infinity ? null : minutes * 60 + 5; // Medal's ten-minute clips can be a moment longer
    const short = ([seconds]) => longest === null || seconds <= longest, fits = c => short(c) && ticked(c[2]);
    kinds.forEach((row, kind) => { row.lastChild.textContent = fresh.filter(c => short(c) && c[2] === kind).length; });
    const chosen = fresh.filter(fits), others = before.filter(c => !fits(c)).length;
    const bytes = chosen.reduce((sum, [, b]) => sum + b, 0), online = chosen.filter(c => c[2] === ONLINE), download = online.reduce((sum, [, b]) => sum + b, 0);
    const needed = f.links ? download : bytes, full = f.room !== null && needed > f.room, left = fresh.length - chosen.length;
    range.style.setProperty('--at', range.value / range.max);
    range.ariaValueText = box.querySelector('output').textContent = label;
    const line = box.querySelector('strong');
    line.classList.toggle('warning', full);
    line.textContent = full ? `${count(chosen.length, 'clip')}, ${size(bytes / 1e6)}. There's only room for ${size(Math.max(f.room, 0) / 1e6)} on that drive.`
      : `${chosen.length ? `${count(chosen.length, 'clip')}, ${size(bytes / 1e6)}` : 'Nothing new to import'}.${left ? ` ${count(left, 'other')} left out.` : ''}`;
    $('online-note').hidden = !online.length;
    $('online-note').textContent = `${count(online.length, 'clip')} will be downloaded from ${online.length === 1 ? 'its' : 'their'} public ${online.length === 1 ? 'page' : 'pages'} on medal.tv, about ${size(download / 1e6)} in all. BabaClips doesn't sign in to Medal. Medal doesn't offer this officially, so some may not work.`;
    $('take-out').hidden = !others;
    $('take-out').querySelector('span').textContent = `Take out ${count(others, 'clip')} you imported before that ${others === 1 ? "doesn't" : "don't"} fit this choice. Medal keeps ${others === 1 ? 'it' : 'them'}, and shared ones stay.`;
    const removing = others && takeOut.checked;
    yes.textContent = [chosen.length && `Import ${count(chosen.length, 'clip')}`, removing && `${chosen.length ? 'take' : 'Take'} out ${others}`].filter(Boolean).join(', ') || 'Import';
    yes.disabled = !(chosen.length || removing) || full;
  };
  box.querySelector('fieldset').replaceChildren(...kinds);
  box.querySelector('fieldset').hidden = !f.knowsPosts;
  takeOut.checked = false;
  takeOut.onchange = paint;
  range.max = LENGTHS.length - 1;
  range.value = LENGTHS.indexOf(10);
  range.oninput = paint;
  box.hidden = false;
  paint();
  const go = await answer;
  box.hidden = true;
  yes.disabled = false;
  if (!go) return;
  options.import = { state: 'importing', done: 0, total: 0 }; // before asking, because a small import can be done before the answer
  try { await call('/medal/import', { folder: f.folder, longest, kinds: KINDS.map((_, kind) => kind).filter(ticked), takeOut: takeOut.checked && !$('take-out').hidden }); }
  catch (e) { options.import = null; throw e; }
}
const ONLINE = 1, KINDS = ['Posted, file on this PC', 'Posted, only on Medal', 'Saved with a key, not posted', 'Recorded automatically', "Medal doesn't say"]; // in the order of MedalKind
const LENGTHS = [0.5, 1, 2, 3, 5, 10, 15, 20, 30, 45, 60, 90, 120, 180, Infinity]; // minutes, one for each stop of the slider
function skipped(f) {
  const parts = [f.mkv && count(f.mkv, 'MKV file'), f.unreadable && count(f.unreadable, 'damaged or unfinished file')].filter(Boolean);
  return parts.length ? ` ${parts.join(' and ')} can't be imported.` : '';
}

// A feature request. What you typed stays until it has been sent, also when you cancel or sending fails.
const [cancelRequest, sendRequest] = $('request').querySelectorAll('button');
let sendingRequest = false;
function paintRequest(problem = '') {
  sendRequest.disabled = sendingRequest || !$('wish').value.trim();
  sendRequest.textContent = sendingRequest ? 'Sending...' : 'Send';
  $('wish').readOnly = $('asker').readOnly = sendingRequest;
  $('request-problem').textContent = problem;
  $('request-problem').hidden = !problem;
}
$('ask').onclick = () => {
  $('asker').value ||= localStorage.asker ?? '';
  if (!sendingRequest) paintRequest();
  $('request').showModal();
};
$('wish').oninput = () => paintRequest();
cancelRequest.onclick = () => $('request').close();
$('request').querySelector('form').onsubmit = async e => {
  e.preventDefault();
  if (sendRequest.disabled) return;
  sendingRequest = true;
  paintRequest();
  let problem;
  try {
    await call('/request', { text: $('wish').value, name: $('asker').value });
    localStorage.asker = $('asker').value.trim();
    $('wish').value = '';
  } catch (error) { problem = error.message; }
  sendingRequest = false;
  paintRequest(problem);
  if (problem && !$('request').open) fail(problem, 'POST request'); // closed while it was sending
  if (problem) return;
  $('request').close();
  say('Sent. Thanks for the idea!');
};

/** Saves a storage setting, but asks first if that would delete something straight away. */
async function limitStorage(values, undo = () => {}) {
  let frees;
  try { frees = await call(`/cleanup?${new URLSearchParams(values)}`); }
  catch (e) { fail(e); undo(); return; }
  if (frees.bytes) {
    const what = [frees.recordings && inRecordings(count(frees.recordings, 'full recording')), frees.clips && inClips(count(frees.clips, 'unshared clip'))].filter(Boolean).join(' and ');
    if (!await sure(`Delete ${what} now?`, `This ${values.outputFolder ? 'folder would be over your size limit, so this' : 'setting'} deletes your oldest files right away and frees ${now(size(frees.bytes / 1e6))}. They don't go to the Recycle Bin, so you can't get them back. Trims and shared clips stay.`, 'Delete and save')) { undo(); return; }
  }
  await change(values);
}
let asked = 0; // questions so far, so each gets its own answer
function sure(title, text, yes, danger = true, other = '') {
  const box = $('confirm');
  write(box.children[0], title);
  write(box.children[1], text);
  const button = box.querySelector('[value=yes]');
  button.textContent = yes;
  button.classList.toggle('danger', danger);
  box.querySelector('[value=other]').textContent = other;
  box.querySelector('[value=other]').hidden = !other;
  box.returnValue = 'no'; // what Esc means
  box.showModal();
  const mine = ++asked;
  return new Promise(done => box.addEventListener('close', function closed() {
    if (mine === asked && box.open) return; // the last question's, which can arrive after this one opens
    box.removeEventListener('close', closed);
    done(mine === asked && (box.returnValue === 'yes' || (box.returnValue === 'other' && 'other')));
  }));
}
$('folder-limit').onchange = () => {
  const field = $('folder-limit'), undo = () => { field.value = options.folderLimitGb || ''; };
  if (field.validity.badInput) { undo(); return; }
  const gb = Math.round(+field.value);
  field.value = gb || '';
  if (gb !== options.folderLimitGb) limitStorage({ folderLimitGb: gb }, undo);
};
$('folder').onclick = async () => {
  $('folder').disabled = true;
  try {
    const { folder } = await call('/choose-folder', {});
    if (!folder) return;
    const old = options.folder, there = await call(`/move?${new URLSearchParams({ to: folder })}`);
    let moveClips = false;
    if (there.count) {
      const what = count(there.count, 'clip or recording', 'clips and recordings'), amount = size(there.bytes / 1e6);
      const stay = 'If you leave them, they stay safe there, but this list and the size limit only cover the new folder.';
      const recording = ['recording', 'finishing'].includes(status?.state);
      const answer = there.fits
        ? await sure(`Move your clips to ${folder} too?`, `You have ${what} (${amount}) in ${old}. Shared links keep working.${recording ? ' The recording in progress moves once it has ended.' : ''} ${stay}`, 'Move them too', false, 'Leave them there')
        : await sure(`Save new clips in ${folder}?`, `There isn't enough room there to move the ${what} you have now (${amount}), so they stay in ${old}. This list and the size limit will only cover the new folder.${recording ? ' The recording in progress finishes in the old folder.' : ''}`, 'Use this folder', false);
      if (!answer) return;
      moveClips = there.fits && answer !== 'other';
    }
    await limitStorage({ outputFolder: folder, moveClips });
    if (options.folder !== folder) return; // refused, and the reason is showing
    await refresh();
    say(`New clips go to ${folder}`);
  } catch (e) { fail(e); }
  finally { $('folder').disabled = false; }
};
picker($('keep-days'), days => limitStorage({ keepSessionsDays: days }));

function paintPrograms(programs) {
  const known = new Set(options.games.map(g => g.exe.toLowerCase()));
  const open = programs.filter(p => !known.has(p.exe.toLowerCase()));
  $('add-game').disabled = !open.length;
  choose('add-game', '', [['', open.length ? 'Choose' : 'Nothing new is open'], ...open.map(p => [p.exe, p.name, gameBadge(p.name)])]);
}
picker($('add-game'), async exe => { await change({ addGame: exe }); call('/programs').then(paintPrograms, () => {}); });

let saving = Promise.resolve();
function change(values) {
  return saving = saving.then(async () => { // one at a time, so quick changes can't overwrite each other
    try { options = await call('/settings', values); }
    catch (e) { fail(e); }
    if (inSettings()) paintSettings(); // on failure this puts the old value back
  });
}
for (const el of document.querySelectorAll('#settings .pick[data-setting]')) picker(el, value => change({ [el.dataset.setting]: value }));
$('administrator').onchange = async e => {
  e.target.disabled = true; // Windows is asking
  try { options = await call('/administrator', { on: e.target.checked }); } catch (error) { fail(error); }
  e.target.disabled = false;
  if (inSettings()) paintSettings();
};
for (const el of document.querySelectorAll('#settings input[data-setting]')) el.onchange = () => change({ [el.dataset.setting]: el.checked });
for (const el of $('mode').querySelectorAll('input')) el.onchange = async () => {
  await change({ recordFullSessions: el.value === 'true' });
  if (['recording', 'finishing'].includes(status?.state)) say('This applies after the recording ends, so it isn\'t cut in two.');
};
$('voice').onchange = () => change({ voiceApp: $('voice').checked ? 'Discord.exe' : '' });
$('settings-file').onclick = () => call('/settings-file', {}).catch(e => fail(e));

// ---- choosing a key

const keyNames = { Tilde: 'Tilde ( ~ )', LeftBracket: '[', RightBracket: ']', Minus: '-', Equals: '=', Comma: ',', Period: '.', Slash: '/', Semicolon: ';', Quote: "'", Backslash: '\\' };
const showKey = text => text ? text.split('+').map(k => keyNames[k] ?? k.replace(/^Num(?=.)/, 'Numpad ')).join(' + ') : 'Off';

function paintKeys() {
  for (const el of document.querySelectorAll('.key')) {
    el.classList.toggle('listening', el === listening);
    el.textContent = el === listening ? 'Press a key' : showKey(options[el.dataset.setting]);
  }
  $('clip-key-note').textContent = listening
    ? (listening.id === 'record-key' ? 'Press Esc to cancel, or Backspace to turn this key off.' : 'Press Esc to cancel.')
    : /^([A-Z0-9]|Tilde|Minus|Equals|Comma|Period|Slash|Semicolon|Quote|Backslash|LeftBracket|RightBracket)$/.test(options.clipHotkey)
      ? `In a captured game, pressing this always ${options.recordFullSessions ? 'adds a bookmark' : 'saves a clip'}, even in chat. Everywhere else it types as usual.` : '';
}
for (const el of document.querySelectorAll('.key')) el.onclick = async () => {
  if (listening === el) return stopListening();
  listening = el;
  paintKeys();
  el.focus();
  await call('/hotkeys/listen', {}).catch(() => {});
};
function stopListening() {
  if (!listening) return;
  listening = null;
  paintKeys();
  call('/hotkeys/resume', {}).catch(() => {});
}
function keyName(code) {
  const same = { Backquote: 'Tilde', Minus: 'Minus', Equal: 'Equals', Comma: 'Comma', Period: 'Period', Slash: 'Slash', Semicolon: 'Semicolon', Quote: 'Quote', Backslash: 'Backslash',
    BracketLeft: 'LeftBracket', BracketRight: 'RightBracket', NumpadAdd: 'NumPlus', NumpadSubtract: 'NumMinus', NumpadMultiply: 'NumMultiply', NumpadDivide: 'NumDivide', NumpadDecimal: 'NumDecimal' };
  if (same[code]) return same[code];
  if (/^(F([1-9]|1\d|2[0-4])|Insert|Delete|Home|End|PageUp|PageDown|Pause|ScrollLock|PrintScreen)$/.test(code)) return code;
  return code.match(/^(?:Key|Digit)(.)$/)?.[1] ?? code.replace(/^Numpad(\d)$/, 'Num$1').match(/^Num\d$/)?.[0] ?? null;
}
async function onKeyChoice(e) {
  if (!listening) return;
  e.preventDefault(); e.stopImmediatePropagation();
  if (e.type === 'keydown' && e.key === 'Escape') return stopListening();
  if (['Control', 'Shift', 'Alt', 'Meta'].includes(e.key)) return; // wait for the key it goes with
  // Windows only reports Print Screen when it's released.
  if (e.type === 'keyup' && e.code !== 'PrintScreen') return;
  const el = listening;
  const off = e.code === 'Backspace' && el.id === 'record-key';
  const name = keyName(e.code);
  if (!name && !off) return fail("That key can't be used. Try another one.", 'POST settings');
  const text = off ? '' : [e.ctrlKey && 'Ctrl', e.altKey && 'Alt', e.shiftKey && 'Shift', name].filter(Boolean).join('+');
  listening = null; // before saving, so holding the key down doesn't choose it twice
  await change({ [el.dataset.setting]: text });
  call('/hotkeys/resume', {}).catch(() => {});
}
addEventListener('keydown', onKeyChoice, true);
addEventListener('keyup', onKeyChoice, true);
addEventListener('blur', stopListening);
showTab(tabs[0]);
addEventListener('keydown', e => { if (e.key === 'Escape' && inSettings() && !listening && !asking()) leaveSettings(); });

call('/status').then(s => { paintStatus(s.status); if (s.sharing) paintSending(s.sharing); }, () => {});
paintLayout();
await refresh();
if (startAt === 'settings') showSettings();
