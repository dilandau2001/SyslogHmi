'use strict';
// Everything that comes from a trace is written with textContent: anyone can send a trace, so it is never read as HTML.

const $ = id => document.getElementById(id);
const PAGE = 200, MAX_ROWS = 2000;
const COMPARISONS = { Contains: 'contains', NotContains: 'does not contain', Equals: 'is', NotEquals: 'is not', StartsWith: 'starts with', EndsWith: 'ends with', RegexMatch: 'matches regex' };
let fields = null, traces = [], rules = [], editing = null, conditions = [], search = 0, timer = 0;
// The tab of the pipeline shown instead of the stored traces: its id, the number of its last trace and its epoch
let view = '', viewLast = 0, viewEpoch = '', tabs = [];

function element(tag, properties = {}, ...children) {
  const e = Object.assign(document.createElement(tag), properties);
  e.append(...children);
  return e;
}

async function api(path, options = {}) {
  const headers = { 'X-Dilan-Syslog': '1' };
  if (options.json !== undefined) {
    headers['Content-Type'] = 'application/json';
    options = { method: 'POST', body: JSON.stringify(options.json) };
  }
  let response;
  try { response = await fetch('api/' + path, { ...options, headers }); }
  catch { throw new Error('The service does not answer'); }
  const text = await response.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { /* An error without details */ }
  if (response.ok) return data;
  if (response.status === 401 && path !== 'login') showLogin();
  const message = response.status === 429 ? 'Too many attempts. Wait a minute' : data?.error ?? `The service answered with error ${response.status}`;
  throw Object.assign(new Error(message), { status: response.status });
}

const mark = (e, on) => on ? e.setAttribute('aria-current', 'true') : e.removeAttribute('aria-current');
const pad = n => String(n).padStart(2, '0');
function local(date) {
  const d = new Date(date);
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
}

function paint(target, rule) {
  target.style.backgroundColor = rule.background === 'Transparent' ? '' : rule.background;
  target.style.color = rule.background === 'Transparent' && rule.foreground === 'Black' ? '' : rule.foreground;
  target.style.fontWeight = rule.bold ? 'bold' : '';
  target.style.fontStyle = rule.italic ? 'italic' : '';
}

// Session

function showLogin() {
  clearTimeout(timer);
  $('app').hidden = true;
  $('login').hidden = false;
  $('password').focus();
}

async function open() {
  fields = await api('fields');
  $('login').hidden = true;
  $('app').hidden = false;
  if (!$('severities').childElementCount) {
    $('severities').append(...fields.severities.map(s => check(s.name, s.value, true)));
    $('facilities').append(...fields.facilities.map(f => check(f.name, f.value, false)));
    $('add-filter').append(...fields.fields.map(f => element('option', { value: f.property, textContent: f.name, title: f.hint })));
  }
  editRule(null);
  selectTab('traces');
  await loadTabs();
  await loadTraces();
  poll();
}

const check = (name, value, checked) => element('label', { className: 'check', title: `${value < 0 ? '' : value + ': '}${name}` },
  element('input', { type: 'checkbox', value, checked, defaultChecked: checked }), name);

$('login').addEventListener('submit', async e => {
  e.preventDefault();
  $('login-error').textContent = '';
  try {
    await api('login', { json: { password: $('password').value } });
    $('password').value = '';
    await open();
  } catch (error) { $('login-error').textContent = error.message; }
});
$('logout').addEventListener('click', async () => {
  try { await api('logout', { method: 'POST' }); } catch { /* It was already closed */ }
  location.reload();
});

// Tabs

function selectTab(name) {
  for (const tab of document.querySelectorAll('main')) tab.hidden = tab.id !== name;
  for (const button of document.querySelectorAll('[data-tab]')) mark(button, button.dataset.tab === name);
  if (name === 'rules') loadRules();
  if (name === 'storage') loadStorage();
}
for (const button of document.querySelectorAll('[data-tab]')) button.addEventListener('click', () => selectTab(button.dataset.tab));

// Traces

function filterText() {
  const form = $('filters'), query = new URLSearchParams();
  for (const name of ['host', 'app', 'message']) if (form.elements[name].value.trim()) query.set(name, form.elements[name].value);
  for (const name of ['from', 'to']) {
    if (!form.elements[name].value) continue;
    const date = new Date(form.elements[name].value);
    if (name === 'to') date.setMinutes(date.getMinutes() + 1); // The minute chosen as the end is included
    query.set(name, date.toISOString());
  }
  const values = (id, checked) => [...$(id).querySelectorAll('input')].filter(i => i.checked === checked).map(i => i.value).join(',');
  if (values('severities', false)) query.set('hidden', values('severities', false));
  if (values('facilities', true)) query.set('facility', values('facilities', true));
  return query;
}

// A tab of the pipeline is filtered here: the service keeps its traces in memory, not in the database
function passes(t) {
  const form = $('filters');
  const lines = name => form.elements[name].value.split('\n').map(l => l.trim().toLowerCase()).filter(l => l);
  const has = (name, value) => { const wanted = lines(name); return !wanted.length || wanted.some(w => (value ?? '').toLowerCase().includes(w)); };
  if (!has('host', t.host) || !has('app', t.app) || !has('message', t.message)) return false;
  const names = (id, checked) => [...$(id).querySelectorAll('input')].filter(i => i.checked === checked).map(i => i.parentElement.textContent);
  if (names('severities', false).includes(t.severity)) return false;
  const facilities = names('facilities', true);
  if (facilities.length && !facilities.includes(t.facility)) return false;
  const time = new Date(t.timestamp);
  if (form.elements.from.value && time < new Date(form.elements.from.value)) return false;
  if (form.elements.to.value && time >= new Date(new Date(form.elements.to.value).getTime() + 60000)) return false;
  return true;
}

async function loadTabs() {
  tabs = await api('tabs');
  const simple = tabs.length === 1 && tabs[0].id === 'messages';
  if (simple || !tabs.some(t => t.id === view)) view = '';
  $('view').replaceChildren(element('option', { value: '', textContent: 'Stored traces' }),
    ...tabs.map(t => element('option', { value: t.id, textContent: `Live tab: ${t.title}` })));
  $('view').value = view;
  $('view').hidden = simple;
}

async function loadView() {
  const turn = ++search, id = view;
  const tab = tabs.find(t => t.id === id);
  const found = await api(`tabs/${encodeURIComponent(id)}?after=0&max=${MAX_ROWS}`);
  if (turn !== search || id !== view) return;
  [viewLast, viewEpoch] = [found.last, tab?.epoch ?? ''];
  traces = found.traces.filter(passes);
  $('older').hidden = true;
  $('trace-rows').replaceChildren(...traces.map(traceRow));
  showCount();
}

async function loadTraces(older = false) {
  if (view) {
    try { await loadView(); } catch (error) { $('traces-status').textContent = error.message; }
    return;
  }
  const turn = older ? search : ++search;
  const query = filterText();
  query.set('limit', PAGE);
  if (older && traces.length) query.set('before', traces.at(-1).id);
  try {
    const found = await api('traces?' + query);
    if (turn !== search) return; // The filters changed while it was searching
    traces = older ? traces.concat(found) : found;
    $('older').hidden = found.length < PAGE;
    if (older) $('trace-rows').append(...found.map(traceRow));
    else $('trace-rows').replaceChildren(...found.map(traceRow));
    showCount();
  } catch (error) { $('traces-status').textContent = error.message; }
}

async function addNew() {
  if (!$('live').checked) return;
  if (view) {
    const tab = tabs.find(t => t.id === view);
    if (!tab || tab.epoch !== viewEpoch || tab.last < viewLast) { await loadTraces(); return; } // Another pipeline, or the service started again
    if (tab.last === viewLast) return;
    const turn = search, id = view;
    const found = await api(`tabs/${encodeURIComponent(id)}?after=${viewLast}&max=${MAX_ROWS}`);
    if (turn !== search || id !== view) return;
    viewLast = found.last;
    return prepend(found.traces.filter(passes), found.traces.length === MAX_ROWS);
  }
  const turn = search, query = filterText();
  query.set('limit', 1000);
  query.set('after', traces[0]?.id ?? 0);
  const found = await api('traces?' + query);
  if (turn !== search || !found.length) return;
  const overlap = traces[0]?.id ?? 0;
  const fresh = found.filter(t => t.id > overlap);
  await prepend(fresh, fresh.length === 1000);
}

async function prepend(fresh, tooMany) {
  if (tooMany) { await loadTraces(); return; } // More than fit in one answer: start again from the last ones
  if (!fresh.length) return;
  traces = fresh.concat(traces);
  $('trace-rows').prepend(...fresh.map(traceRow));
  if (traces.length > MAX_ROWS) {
    traces.length = MAX_ROWS;
    while ($('trace-rows').childElementCount > MAX_ROWS) $('trace-rows').lastElementChild.remove();
    $('older').hidden = !!view;
  }
  showCount();
}

const showCount = () => { $('traces-status').textContent = traces.length ? `${traces.length.toLocaleString()} traces shown` : 'No trace passes the filters'; };

function traceRow(t) {
  const row = element('tr', { tabIndex: 0 }, ...[local(t.timestamp), t.host, t.app, t.severity, t.facility, t.message.replace(/\s*\n\s*/g, ' ↵ ')].map(textContent => element('td', { textContent })));
  paint(row, t);
  row.addEventListener('click', () => showDetail(t));
  row.addEventListener('keydown', e => { if (e.key === 'Enter') showDetail(t); });
  return row;
}

function showDetail(t) {
  const values = { 'Time stamp': local(t.timestamp), Received: local(t.received), Hostname: t.host, Application: t.app, PID: t.pid, 'Message ID': t.messageId, Severity: t.severity, Facility: t.facility, 'Imported from': t.source };
  $('detail-fields').replaceChildren(...Object.entries(values).filter(([, v]) => v).map(([name, v]) =>
    element('div', {}, element('dt', { textContent: name }), element('dd', { textContent: v }))));
  $('detail-text').textContent = t.message;
  $('detail').hidden = false;
}
$('close-detail').addEventListener('click', () => { $('detail').hidden = true; });

let typing = 0;
function filtersChanged() {
  const facilities = [...$('facilities').querySelectorAll('input:checked')].map(i => i.parentElement.textContent);
  $('facility-summary').textContent = !facilities.length ? 'All' : facilities.length > 3 ? `${facilities.length} selected` : facilities.join(', ');
  clearTimeout(typing);
  typing = setTimeout(() => loadTraces(), 400);
}
$('filters').addEventListener('input', filtersChanged);
$('filters').addEventListener('reset', () => setTimeout(filtersChanged));
$('filters').addEventListener('submit', e => e.preventDefault());
$('older').addEventListener('click', () => loadTraces(true));
$('view').addEventListener('change', () => { view = $('view').value; loadTraces(); });

$('export').addEventListener('change', () => {
  const query = filterText();
  query.set('format', $('export').value);
  $('export').value = '';
  element('a', { href: 'api/export?' + query, download: '' }).click();
});

$('import').addEventListener('click', () => $('file').click());
$('file').addEventListener('change', async () => {
  const file = $('file').files[0];
  $('file').value = '';
  if (!file) return;
  const send = again => api(`import?name=${encodeURIComponent(file.name)}&again=${again}`, { method: 'POST', body: file });
  $('import').disabled = true;
  $('traces-status').textContent = `Importing ${file.name}...`;
  try {
    let result;
    try { result = await send(false); }
    catch (error) {
      if (error.status !== 409) throw error;
      if (!confirm(`${file.name} was already imported. Its traces will be there twice.\n\nImport it again?`)) { showCount(); return; }
      result = await send(true);
    }
    await loadTraces();
    $('traces-status').textContent = `${result.message}, from ${file.name}`;
  } catch (error) { $('traces-status').textContent = `Nothing was imported: ${error.message}`; }
  finally { $('import').disabled = false; }
});

async function poll() {
  clearTimeout(timer);
  try {
    const s = await api('status');
    $('problem').textContent = s.problem;
    $('state').textContent = s.listening ? `Listening on ${s.ports || `TCP:${s.tcp} and UDP:${s.udp}${s.localOnly ? ' (this computer only)' : ''}`}` : 'Not listening';
    $('counts').textContent = `${s.received.toLocaleString()} received · ${s.stored.toLocaleString()} stored · ${s.version}`;
    if (!document.hidden && !$('traces').hidden) {
      await loadTabs();
      await addNew();
    }
  } catch (error) { $('problem').textContent = error.message; }
  clearTimeout(timer);
  if (!$('app').hidden) timer = setTimeout(poll, 2000);
}

// Color rules

async function loadRules() {
  try { rules = await api('rules'); } catch (error) { $('rule-error').textContent = error.message; return; }
  $('rule-list').replaceChildren(...rules.map(ruleItem));
}

function ruleItem(rule, index) {
  const button = (text, title, action, disabled = false) => {
    const b = element('button', { type: 'button', className: 'icon', textContent: text, title, ariaLabel: title, disabled });
    b.addEventListener('click', () => change(action));
    return b;
  };
  const active = element('input', { type: 'checkbox', checked: rule.active, title: 'Turns the rule on or off without deleting it', ariaLabel: 'Active' });
  active.addEventListener('change', () => change(() => api('rules', { json: { ...rule, active: active.checked } })));
  const name = element('button', { type: 'button', className: 'name', textContent: rule.name, title: 'Edits this rule' });
  paint(name, rule);
  name.addEventListener('click', () => editRule(rule));
  const move = step => () => {
    const ids = rules.map(r => r.id);
    ids.splice(index + step, 0, ids.splice(index, 1)[0]);
    return api('rules/order', { json: ids });
  };
  const item = element('li', {}, element('div', { className: 'row' }, active, name,
    button('↑', 'Moves the rule up: it goes before the others', move(-1), index === 0),
    button('↓', 'Moves the rule down: the ones above go first', move(1), index === rules.length - 1),
    button('✕', 'Deletes the rule at once. The traces are not deleted', async () => {
      await api('rules/' + rule.id, { method: 'DELETE' });
      if (editing?.id === rule.id) editRule(null);
    })), element('div', { className: 'hint', textContent: rule.summary }));
  mark(item, editing?.id === rule.id);
  return item;
}

async function change(action) {
  $('rule-error').textContent = '';
  try { await action(); } catch (error) { $('rule-error').textContent = error.message; }
  await loadRules();
  await loadTraces();
}

function hex(color, fallback) {
  // The color box only takes #rrggbb; the rules can also have names such as Yellow
  const canvas = document.createElement('canvas').getContext('2d');
  canvas.fillStyle = fallback;
  canvas.fillStyle = color;
  return canvas.fillStyle;
}

function editRule(rule) {
  editing = rule;
  $('rule-title').textContent = rule ? 'Edit rule' : 'New rule';
  $('rule-name').value = rule?.name ?? '';
  $('rule-match').value = rule?.match ?? 'All';
  $('background').value = hex(rule?.background ?? '#fde2e1', '#ffffff');
  $('foreground').value = hex(rule?.foreground ?? '#9b1c1c', '#000000');
  $('bold').checked = rule?.bold ?? false;
  $('italic').checked = rule?.italic ?? false;
  $('rule-error').textContent = '';
  conditions = structuredClone(rule?.conditions ?? []);
  showConditions();
  showSample();
  for (const [i, item] of [...$('rule-list').children].entries()) mark(item, rule !== null && rules[i]?.id === rule.id);
}

const optionsOf = property => ({ Severity: fields.severities, Facility: fields.facilities })[property];

const isDate = property => fields.fields.find(f => f.property === property)?.isDate ?? false;

// A range is written as two UTC dates: 2026-12-01T08:00Z/2026-12-01T09:30Z. The page shows them in local time
function dateInputs(c) {
  const toLocal = utc => utc ? local(utc).slice(0, 16).replace(' ', 'T') : '';
  const toUtc = text => text ? new Date(text).toISOString().slice(0, 16) + 'Z' : '';
  const [from, to] = (c.values[0] ?? '/').split('/');
  const input = (value, name, title) => element('input', { type: 'datetime-local', value: toLocal(value), ariaLabel: name, title });
  const start = input(from, 'From', 'First minute, in your local time. Empty: from the beginning');
  const end = input(to, 'To', 'Last minute, included, in your local time. Empty: without an end');
  for (const box of [start, end]) box.addEventListener('change', () => { c.values = [`${toUtc(start.value)}/${toUtc(end.value)}`]; });
  return [start, end];
}

function showConditions() {
  $('conditions').replaceChildren(...conditions.map((c, i) => {
    const field = fields.fields.find(f => f.property === c.property);
    const remove = element('button', { type: 'button', textContent: '✕', title: 'Removes this filter from the rule', ariaLabel: 'Remove filter' });
    remove.addEventListener('click', () => { conditions.splice(i, 1); showConditions(); });
    return element('div', { className: 'condition' }, element('strong', { textContent: field?.name ?? c.property, title: field?.hint ?? '' }), ...conditionInputs(c, field), remove);
  }));
  for (const option of $('add-filter').options) option.disabled = !!optionsOf(option.value) && conditions.some(c => c.property === option.value);
}

function conditionInputs(c, field) {
  const options = optionsOf(c.property);
  if (options && c.comparison === 'Equals') {
    const box = element('div', { className: 'checks' }, ...options.map(o => check(o.name, o.value, c.values.includes(String(o.value)))));
    box.addEventListener('change', () => { c.values = [...box.querySelectorAll('input:checked')].map(i => i.value); });
    return [box];
  }
  if (c.comparison === 'Between') return dateInputs(c);
  // A condition this editor cannot change is shown and kept
  if (options || !field || !COMPARISONS[c.comparison] || c.values.length > 1) return [element('span', { textContent: `${c.comparison} ${c.values.join(' or ')}` })];

  const comparison = element('select', { title: 'How the text is compared with the field', ariaLabel: 'Comparison' }, ...Object.entries(COMPARISONS).map(([value, textContent]) => element('option', { value, textContent })));
  comparison.value = c.comparison;
  comparison.addEventListener('change', () => { c.comparison = comparison.value; });
  const value = element('input', { type: 'text', value: c.values[0] ?? '', title: field.hint, ariaLabel: field.name });
  value.addEventListener('input', () => { c.values = [value.value]; });
  const exact = check('Aa', -1, c.caseSensitive);
  exact.title = 'Checked: upper and lower case have to be the same';
  exact.addEventListener('change', e => { c.caseSensitive = e.target.checked; });
  return [comparison, value, exact];
}

const style = () => ({ background: $('background').value, foreground: $('foreground').value, bold: $('bold').checked, italic: $('italic').checked });
const showSample = () => paint($('sample'), style());
for (const id of ['background', 'foreground', 'bold', 'italic']) $(id).addEventListener('input', showSample);

$('new-rule').addEventListener('click', () => editRule(null));
$('add-filter').addEventListener('change', () => {
  const property = $('add-filter').value;
  $('add-filter').value = '';
  conditions.push({ property, comparison: optionsOf(property) ? 'Equals' : isDate(property) ? 'Between' : 'Contains', values: [], caseSensitive: false });
  showConditions();
});
$('rule-form').addEventListener('submit', async e => {
  e.preventDefault();
  try {
    const saved = await api('rules', { json: { id: editing?.id ?? 0, name: $('rule-name').value, active: editing?.active ?? true, match: $('rule-match').value, ...style(), conditions } });
    await loadRules();
    editRule(saved);
    await loadTraces();
  } catch (error) { $('rule-error').textContent = error.message; }
});

// SQL

async function runQuery() {
  $('sql-status').textContent = 'Running...';
  try {
    const result = await api('query', { json: { sql: $('query').value } });
    const row = (tag, values) => element('tr', {}, ...values.map(textContent => element(tag, { textContent, title: tag === 'td' ? textContent : '' })));
    $('sql-head').replaceChildren(row('th', result.columns));
    $('sql-rows').replaceChildren(...result.rows.map(r => row('td', r)));
    $('sql-status').textContent = `${result.rows.length} rows${result.truncated ? '. There are more: add a filter' : ''}`;
  } catch (error) { $('sql-status').textContent = error.message; }
}
$('sql-form').addEventListener('submit', e => { e.preventDefault(); runQuery(); });
$('query').addEventListener('keydown', e => { if (e.key === 'Enter' && e.ctrlKey) { e.preventDefault(); runQuery(); } });

// Storage

const storage = $('storage-form').elements;
storage.cleanHour.append(...Array.from({ length: 24 }, (_, h) => element('option', { value: h, textContent: `${pad(h)}:00` })));
const archiveChanged = () => { $('archive-fields').hidden = !storage.archive.checked; };
storage.archive.addEventListener('change', archiveChanged);

async function loadStorage(status = null) {
  $('storage-status').textContent = '';
  try {
    status ??= await api('storage');
    for (const [name, value] of Object.entries(status.settings)) {
      const field = storage[name];
      if (!field) continue;
      if (name === 'archive') { field.checked = value; continue; }
      // A value written by hand in the settings file
      if (field.tagName === 'SELECT' && ![...field.options].some(o => o.value === String(value))) field.append(element('option', { value, textContent: `Every ${value} days` }));
      field.value = value;
    }
    $('archive-folder').textContent = status.folder;
    $('storage-summary').replaceChildren(...status.summary.map(textContent => element('li', { textContent })));
    archiveChanged();
  } catch (error) { $('storage-status').textContent = error.message; }
}

$('storage-form').addEventListener('submit', async e => {
  e.preventDefault();
  const settings = { archive: storage.archive.checked, compression: storage.compression.value };
  for (const name of ['keepDays', 'maxSizeMb', 'cleanEveryDays', 'cleanHour', 'keepArchivesDays', 'maxArchivesMb']) settings[name] = Number(storage[name].value);
  const effects = [];
  if (settings.keepDays) effects.push(`- The traces older than ${settings.keepDays} days will leave the database, now and from now on.`);
  if (settings.maxSizeMb) effects.push(`- When the database passes ${settings.maxSizeMb} MB, its oldest traces will leave.`);
  if (effects.length) effects.push(settings.archive ? '- Before that, they will be saved to files.' : '- They will be DELETED without a copy.');
  if (settings.keepArchivesDays) effects.push(`- The files with old traces will be DELETED after ${settings.keepArchivesDays} days.`);
  if (settings.maxArchivesMb) effects.push(`- When those files pass ${settings.maxArchivesMb} MB, the oldest ones will be DELETED.`);
  if (effects.length && !confirm(effects.join('\n') + '\n\nContinue?')) return;
  try {
    await loadStorage(await api('storage', { json: settings }));
    $('storage-status').textContent = 'Saved';
  } catch (error) { $('storage-status').textContent = error.message; }
});

$('clean').addEventListener('click', async () => {
  try {
    await api('storage/clean', { method: 'POST' });
    $('storage-status').textContent = 'Cleaning...';
    setTimeout(loadStorage, 2500);
  } catch (error) { $('storage-status').textContent = error.message; }
});

open().catch(error => { if (error.status !== 401) { showLogin(); $('login-error').textContent = error.message; } });
