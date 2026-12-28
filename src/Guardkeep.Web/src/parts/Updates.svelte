<script lang="ts">
  import { app, call, isPhone, message, noAnswer, nameOf, refresh } from '../lib/app.svelte.ts';
  import { open, tell } from '../lib/talk.svelte.ts';
  import { time } from '../lib/text.ts';
  import type { Kind, UpdateRun, UpdateStep } from '../lib/types.ts';
  import SecurityUpdates from '../dialogs/SecurityUpdates.svelte';
  import Act from './Act.svelte';
  let { run }: { run: UpdateRun | null } = $props();
  const steps: Record<UpdateStep, [Kind, string]> = { waiting: ['quiet', 'waits for its turn'], installing: ['warn', 'installing…'], watching: ['warn', 'installed, now watched for new problems…'], done: ['good', 'done'], failed: ['bad', 'stopped here'], notStarted: ['quiet', 'not started'] };
  const isBusy = $derived(!!run && !run.finishedAt);
  async function stop() {
    const response = await call('/hub/updates/stop', {}).catch(() => null);
    if (!response?.ok && response?.status !== 409) tell(response ? await message(response) : noAnswer, true);
    await refresh();
  }
</script>
<section class="card"><header><h2>Security updates</h2>{#if !isPhone && app.isAdmin}{#if isBusy}<Act disabled={run?.isStopping} run={stop}>{run?.isStopping ? 'Stops after this server' : 'Stop after this server'}</Act>{:else}<button type="button" class="small" onclick={() => open(SecurityUpdates)}>Look for updates</button>{/if}{/if}</header>
  <div class="body">{#if run}<p class="quiet">{isBusy ? `Started ${time(run.startedAt)}` : `Last time: ${time(run.finishedAt!)}`}</p>
      <ul class="items">{#each run.servers as s (s.name)}<li><div><b>{app.fleet.servers.some(c => c.name === s.name) ? nameOf(s.name) : s.name}</b>{#if s.text}<p class="quiet">{s.text}</p>{/if}</div><span class={steps[s.step]?.[0]}>{steps[s.step]?.[1] ?? s.step}</span></li>{/each}</ul>
    {:else}<p class="quiet">{app.isAdmin ? 'Install' : 'An administrator can install'} them on several servers, one after the other, after {app.isAdmin ? 'you have seen' : 'seeing'} what each would install.</p>{/if}</div>
</section>
