// Orders to a server that wants the signature of one of its owners for each change. The server says what it would do, the approval page shows that and
// asks for the passkey, and back here the same order goes to the server once more, with the signature.
import EditJob from '../dialogs/EditJob.svelte';
import { changeWatched } from './act.ts';
import { call, go, linkTo, message, noAnswer, refresh, takeOrder } from './app.svelte.ts';
import { open, tell } from './talk.svelte.ts';
import { fromBase64Url } from './text.ts';

interface Answer { id: string; clientData: string; authenticatorData: string; signature: string; number: string; choice: string }
const start = '#signed/';

function read(hash: string): Answer | null {
  try {
    const answer = JSON.parse(fromBase64Url(hash.slice(start.length)));
    return ['id', 'clientData', 'authenticatorData', 'signature', 'number', 'choice'].every(k => typeof answer[k] === 'string') ? answer : null;
  } catch { return null; }
}

/** When the person comes back from the approval page: finishes what they signed. @returns Whether that is why this page was opened. */
export function finishSigned(): boolean {
  if (!location.hash.startsWith(start)) {
    // "Go back" there. Nothing was signed, so nothing waits any more, and the person is where they were.
    const left = takeOrder();
    if (left && location.hash === '') { history.replaceState(null, '', left.back || '#'); refresh(); return true; }
    return false;
  }
  const answer = read(location.hash), order = takeOrder();
  history.replaceState(null, '', order?.back || '#');
  // A link from somewhere else does nothing: only what was ordered in this tab goes on, and only with the number that it got.
  if (!answer || !order || order.number !== answer.number) { refresh(); tell('There is nothing here that waits for this signature. Try again.', true); return true; }
  const { number, id, clientData, authenticatorData, signature } = answer;
  (async () => {
    await refresh();
    tell(answer.choice === 'decline' ? 'Signed. Waiting for the server…' : 'Signed. The server does it now…');
    try {
      const response = await call(order.path, { ...order.body, number, signature: { id, clientData, authenticatorData, signature } });
      await show(order.path, order.body.text ?? '', response);
    } catch { tell(noAnswer, true); } finally { refresh(); }
  })();
  return true;
}

async function show(path: string, text: string, response: Response) {
  const [, server = '', what = ''] = /^\/servers\/([^/]+)\/signed(\/.*)$/.exec(path) ?? [], name = decodeURIComponent(server);
  if (response.status === 409 && what === '/watched') {
    // It has doubts about the change. Whoever wants it anyway signs that too.
    const { isOk, text: said } = await changeWatched(name, JSON.parse(text), await message(response));
    return tell(said, !isOk);
  }
  if (!response.ok) return tell(await message(response, response.status === 409 ? 'That is not waiting any more.' : undefined), true);
  if (what.endsWith('/decline')) return tell('Declined. Nothing was done on the server.');
  const got = response.status === 204 ? null : await response.json().catch(() => null);
  if (what === '/jobs' || what.endsWith('/show')) return open(EditJob, { server: name, job: null, made: got });
  if (typeof got?.succeeded === 'boolean') return tell(got.message || (got.succeeded ? 'Done.' : 'It did not work.'), !got.succeeded);
  if (what.endsWith('/run') && got?.id) return go(linkTo(name, got.id));
  tell(['Done.', ...(got?.lines ?? [])].join(' '));
}
