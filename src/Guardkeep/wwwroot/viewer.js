'use strict';
const $ = id => document.getElementById(id);

function el(tag, attributes, ...children) {
  const node = document.createElement(tag);
  for (const [name, value] of Object.entries(attributes)) node.setAttribute(name, value);
  node.append(...children);
  return node;
}

const post = (path, body) => fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });

async function refresh() {
  const { id, pc, servers } = await (await fetch('/api/servers')).json();
  $('command').textContent = `sudo guardkeep add-device ${pc || 'my-pc'} ${id}`;
  $('list').replaceChildren(...servers.map(show));
  if (servers.length === 0) $('list').append(el('p', { class: 'quiet' }, 'There is none yet.'));
}

function show(server) {
  const state = el('span', { class: 'quiet' }, 'Checking…');
  const remove = el('button', { type: 'button' }, 'Remove');
  remove.addEventListener('click', async () => {
    if (!confirm(`Remove ${server.name} from this PC? Run "sudo guardkeep remove-device" on the server too, so that it no longer accepts this PC.`)) return;
    await post(`/api/servers/${server.name}/remove`, {});
    refresh();
  });
  fetch(`/api/servers/${server.name}/check`).then(r => r.json()).then(({ problem, hub, offers }) => {
    state.className = problem ? 'bad' : 'good';
    state.textContent = problem || (hub ? `ready, opens through ${hub}` : 'ready');
    for (const name of offers) {
      const through = el('button', { type: 'button' }, `Always open through ${name}`);
      through.addEventListener('click', async () => {
        await post(`/api/servers/${server.name}/hub`, { hub: name });
        refresh();
      });
      state.after(el('div', {}, el('span', { class: 'quiet' }, `${name} says that it is the hub of this server. Choose it only if you set it up like that. `), through));
    }
  });
  return el('div', { class: 'known' }, el('div', {}, el('a', { href: server.url }, server.name), el('span', { class: 'quiet' }, ` ${server.address}`), el('br', {}), state), remove);
}

$('add').addEventListener('submit', async e => {
  e.preventDefault();
  const response = await post('/api/servers', { name: $('name').value, line: $('line').value });
  $('message').textContent = response.ok ? '' : (await response.json()).message;
  if (!response.ok) return;
  $('name').value = $('line').value = '';
  refresh();
});

refresh();
