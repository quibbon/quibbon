// What a button does on a server.
import { app, call, go, isPhone, linkTo, message, noAnswer, on, refresh } from './app.svelte.ts';
import { decide } from './phone.svelte.ts';
import { ask, tell } from './talk.svelte.ts';
import { labelOf } from './text.ts';
import type { Problem } from './types.ts';

/** @returns Whether it worked. If not, the person was told why. */
export async function act(server: string, path: string, text?: string): Promise<boolean> {
  try {
    if (isPhone && path.includes('/proposals/')) return await decide(server, path);
    const response = await call(on(server, path), text === undefined ? {} : { text });
    if (!response.ok) tell(response.status === 409 ? await message(response, path.endsWith('/run') ? 'The last run is not finished yet.' : 'That is not waiting any more.') : await message(response), true);
    else if (path.endsWith('/run')) go(linkTo(server, (await response.json()).id));
    return response.ok;
  } catch {
    tell(noAnswer, true);
    return false;
  } finally {
    refresh();
  }
}

export async function ignore(server: string, list: Problem[]) {
  const isYes = await ask(list.length === 1 ? 'Ignore this problem?' : `Ignore all ${list.length} open problems?`,
    list.length === 1 ? `${list[0]!.title}. Its proposals are declined. You are told again only if it goes away and comes back.` : 'Their proposals are declined. You are told of one again only if it goes away and comes back.', 'Ignore');
  if (isYes) await act(server, '/incidents/ignore', JSON.stringify(list.map(i => i.id)));
}

/** Asks the AI something new. @returns Why it did not work, or nothing. */
export async function askAi(server: string, text: string): Promise<string> {
  try {
    const response = await call(on(server, '/incidents'), { text });
    if (!response.ok) return await message(response);
    go(linkTo(server, (await response.json()).id));
    return '';
  } catch { return noAnswer; }
}

/** Changes what is watched. When the server has doubts, the person decides. @returns What it says, and whether it worked. */
export async function changeWatched(server: string, change: object): Promise<{ isOk: boolean; text: string }> {
  const send = (anyway: boolean) => call(on(server, '/watched'), { text: JSON.stringify({ ...change, anyway }) });
  try {
    let response = await send(false);
    if (response.status === 409) {
      const doubts = await message(response);
      if (!await ask('Save it anyway?', doubts, 'Save anyway')) return { isOk: false, text: doubts };
      response = await send(true);
    }
    if (!response.ok) return { isOk: false, text: await message(response) };
    return { isOk: true, text: ['Saved.', ...(await response.json()).lines].join(' ') };
  } catch {
    return { isOk: false, text: noAnswer };
  }
}

export async function removeServer(name: string) {
  if (!await ask(`Remove ${name} from the hub?`, 'The hub refuses its key from now on. Run "sudo guardkeep leave-hub" on the server too, so that it no longer trusts this hub.', 'Remove', true)) return;
  const response = await call(`/hub/servers/${encodeURIComponent(name)}/remove`, {}).catch(() => null);
  if (!response?.ok) return tell(response ? await message(response) : noAnswer, true);
  go('#fleet/overview');
  refresh();
}

export async function copy(text: string): Promise<boolean> {
  try { await navigator.clipboard.writeText(text); return true; } catch { return false; }
}
export const fileName = (server: string) => { const card = app.fleet.servers.find(s => s.name === server); return (card ? labelOf(card) : server).replace(/[^A-Za-z0-9-]+/g, '-'); };
