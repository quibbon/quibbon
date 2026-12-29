<script lang="ts">
  // Alerts for somebody of a client. Each person decides alone, and an administrator only writes the e-mail address.
  import { alerts, sendTest, switchBrowser, switchMail, type MyAlerts } from '../lib/entrance.svelte.ts';
  import { why } from '../lib/passkey.ts';
  import { canAlert, startWorker, subscription } from '../lib/push.ts';
  import { count } from '../lib/text.ts';
  import Act from './Act.svelte';
  let my = $state.raw<MyAlerts | null>(null), problem = $state(''), note = $state('');
  async function read() {
    try { [my, problem] = [await alerts((await subscription())?.endpoint), '']; } catch (e) { problem = why(e); }
  }
  async function run(what: () => Promise<string>) {
    note = '';
    try { note = await what(); } catch (e) { note = why(e); }
    await read();
  }
  startWorker();
  read();
  const elsewhere = $derived(my ? my.browsers - (my.isOnHere ? 1 : 0) : 0);
</script>
<section class="card"><header><h2>Alerts</h2></header><div class="body">
  {#if problem}<p class="bad" role="alert">{problem}</p>{:else if !my}<p class="quiet" role="status">Loading…</p>{:else}
    <p class="quiet">You hear when one of your servers is offline or back, and when a problem waits for approval, needs a person, or is closed.</p>
    <ul class="items">
      <li><div><b>By e-mail</b><p class="quiet">{#if !my.hasMail}This page sends no e-mail.{:else if !my.email}There is no address for you yet. The people who run this page can add it.{:else if my.mailOn}E-mails go to {my.email}.{:else}You get no e-mails. They would go to {my.email}.{/if}</p></div>
        {#if my.mailOn || (my.hasMail && my.email)}<Act kind="" run={() => run(() => switchMail(!my!.mailOn))}>{my.mailOn ? 'Switch e-mails off' : 'Switch e-mails on'}</Act>{/if}</li>
      <li><div><b>In this browser</b><p class="quiet">{#if !canAlert}This browser cannot show them here. On an iPhone or iPad, add this page to the home screen and open it from there.{:else if my.isOnHere}Notifications arrive here, also when this page is closed and when you are signed out.{:else}You get no notifications here. To switch them on, you confirm with your passkey.{/if}{#if elsewhere > 0}{' '}They are on in {count(elsewhere, 'other browser')}.{/if}</p></div>
        {#if canAlert}<Act kind="" run={() => run(() => switchBrowser(my!))}>{my.isOnHere ? 'Switch notifications off' : 'Switch notifications on'}</Act>{/if}</li>
    </ul>
    {#if (my.hasMail && my.mailOn) || my.browsers > 0}<div class="row"><Act kind="" run={() => run(sendTest)}>Send a test</Act></div>{/if}{/if}
  {#if note}<p role="status">{note}</p>{/if}</div></section>
