'use strict';

const api = '/amhitz/print';
const byId = id => document.getElementById(id);
const statusText = {
  waiting: 'Waiting', accepted: 'Accepted', started: 'Started',
  handedOver: 'Handed over to the printer', failed: 'Failed', expired: 'Expired',
};

async function call(path, options = {}) {
  const response = await fetch(path, { ...options, headers: { 'X-AmHitz-Request': '1', ...options.headers } });
  if (response.status === 204) return null;
  const body = await response.json().catch(() => null);
  if (!response.ok) throw new Error(body?.message ?? `The server answers with code ${response.status}.`);
  return body;
}

const post = (path, body) => call(path, {
  method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body ?? {}),
});

function element(tag, text) {
  const node = document.createElement(tag);
  node.textContent = text;
  return node;
}

async function run(action) {
  byId('message').textContent = '';
  try {
    await action();
    await refresh();
  } catch (error) {
    byId('message').textContent = error.message;
  }
}

async function refresh() {
  const [targets, devices, jobs] = await Promise.all([call(`${api}/targets`), call(`${api}/devices`), call(`${api}/jobs`)]);

  const select = byId('target');
  const chosen = select.value;
  select.replaceChildren(...targets.map(t => {
    const option = element('option', `${t.printer} (${t.deviceName})`);
    option.value = JSON.stringify([t.deviceId, t.printer]);
    return option;
  }));
  if ([...select.options].some(o => o.value === chosen)) select.value = chosen;
  if (!targets.length) select.append(element('option', 'No shared printer'));
  for (const id of ['target', 'document', 'test-page', 'file']) byId(id).disabled = !targets.length;

  byId('devices').replaceChildren(...devices.map(d => {
    const item = element('li', `${d.name} – ${d.isActive ? 'connected' : 'not connected'} `);
    const remove = element('button', 'Remove');
    remove.onclick = () => run(() => call(`${api}/devices/${d.id}`, { method: 'DELETE' }));
    item.append(remove);
    return item;
  }));

  byId('jobs').replaceChildren(...jobs.map(j => {
    const row = document.createElement('tr');
    const status = statusText[j.status] + (j.message ? `: ${j.message}` : '');
    row.append(...[new Date(j.createdAt).toLocaleTimeString(), j.title, j.printer, status].map(t => element('td', t)));
    return row;
  }));
}

// One key for each intended print: if the browser repeats the call, it does not print twice.
function request(title) {
  const [deviceId, printer] = JSON.parse(byId('target').value);
  return { deviceId, printer, idempotencyKey: crypto.randomUUID(), title };
}

byId('document').onclick = () => run(() => post(`${api}/sample-document`, request('Delivery note')));
byId('test-page').onclick = () => run(() => post(`${api}/jobs/test-page`, request()));
byId('file').onchange = event => run(async () => {
  const [file] = event.target.files;
  if (!file) return;
  const form = new FormData();
  form.append('file', file);
  event.target.value = '';
  const { deviceId, printer, idempotencyKey } = request();
  await call(`${api}/jobs/upload?${new URLSearchParams({ deviceId, printer, idempotencyKey })}`, { method: 'POST', body: form });
});
byId('pair').onclick = () => run(async () => {
  byId('code').textContent = (await post(`${api}/pairing-codes`)).code;
});
// In the desktop shell the page can set up printing on this computer. In a normal browser this section stays hidden.
const sharingText = { none: 'Not shared', owner: 'Only for me', group: 'For my department' };
const pairingTimeoutMs = 10 * 60 * 1000;
let shell = null;

async function connectShell() {
  if (!window.amhitz) return;
  try {
    shell = await amhitz.connect([1]);
  } catch {
    return; // Without a common version the page works as in a normal browser.
  }
  if (!shell.capabilities.includes('printing.pair')) return;
  byId('computer').hidden = false;
  amhitz.on('printing.changed', () => run(refreshComputer));
}

async function refreshComputer() {
  if (byId('computer').hidden || byId('content').hidden) return;
  const [status, devices] = await Promise.all([amhitz.invoke('printing.status'), call(`${api}/devices`)]);

  // The shell does not know who is signed in here; the computer may be paired with another employee.
  const isMine = devices.some(d => d.id === status.deviceId);
  byId('computer-status').textContent = isMine ? `${shell.deviceName} is paired with your account.`
    : status.deviceId ? `${shell.deviceName} is paired with another account.`
    : `${shell.deviceName} is not paired.`;
  byId('pair-computer').hidden = isMine;
  byId('printers').replaceChildren(...(isMine ? status.printers : []).map(p => {
    const item = element('li', '');
    const label = element('label', `${p.name} `);
    const select = document.createElement('select');
    for (const [value, text] of Object.entries(sharingText)) {
      const option = element('option', text);
      option.value = value;
      select.append(option);
    }
    select.value = p.sharing;
    select.onchange = () => run(() => amhitz.invoke('printing.setSharing', { printer: p.name, sharing: select.value }));
    label.append(select);
    item.append(label);
    return item;
  }));
}

byId('pair-computer').onclick = () => run(async () => {
  const { code } = await post(`${api}/pairing-codes`);
  try {
    await amhitz.invoke('printing.pair', { code }, pairingTimeoutMs);
  } catch (error) {
    if (error.code !== 'declined') throw error;
  }
  await refreshComputer();
});

byId('employee').onchange = event => run(async () => {
  await call(`/sample/sign-in/${event.target.value}`, { method: 'POST' });
  byId('code').textContent = '';
  byId('content').hidden = false;
  await refreshComputer();
});

(async () => {
  await connectShell();
  const employees = await call('/sample/employees');
  byId('employee').append(element('option', 'Please choose'), ...employees.map(e => {
    const option = element('option', `${e.name}, ${e.department}`);
    option.value = e.id;
    return option;
  }));
  byId('employee').options[0].disabled = true;
  setInterval(() => byId('content').hidden || refresh().catch(() => { }), 2000);
})();
