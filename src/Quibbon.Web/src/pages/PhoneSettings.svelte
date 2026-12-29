<script lang="ts">
  import { app, call, product, signOut, source } from '../lib/app.svelte.ts';
  import { phone, switchAlerts, testAlerts } from '../lib/phone.svelte.ts';
  import { canAlert } from '../lib/push.ts';
  import Act from '../parts/Act.svelte';
</script>
<h1>Settings</h1>
<section class="card"><header><h2>Alerts</h2></header><div class="body">
  {#if app.isClient}<p class="quiet">Alerts for you are not in this app. Sign in at the address for clients to switch them on, if there is one.</p>
  {:else if !canAlert}<p>For alerts, add this page to the home screen and open it from there.</p>
  {:else if phone.hasAlerts === null}<p class="quiet">The hub did not say whether this phone gets alerts.</p>
  {:else}<p class="quiet">{phone.hasAlerts ? 'Alerts arrive on this phone, also when the app is closed.' : 'This phone gets no alerts.'}</p>
    <div class="row"><Act kind="" run={switchAlerts}>{phone.hasAlerts ? 'Switch alerts off' : 'Switch alerts on'}</Act>{#if phone.hasAlerts}<Act kind="" run={testAlerts}>Send a test</Act>{/if}</div>{/if}
  {#if phone.note}<p role="status">{phone.note}</p>{/if}</div></section>
<section class="card"><header><h2>This phone</h2></header><div class="body">{#if app.fleet.phone}<p>Added as {app.fleet.phone}</p>{/if}<div class="row"><Act kind="" run={async () => { await call('/logout', {}).catch(() => null); signOut(); }}>Sign out</Act></div></div></section>
<p class="quiet">{product} {app.version} · <a href={source} target="_blank" rel="noopener noreferrer">Source code, AGPL-3.0</a></p>
