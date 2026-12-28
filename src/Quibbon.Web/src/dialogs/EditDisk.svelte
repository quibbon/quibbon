<script lang="ts">
  import { changeWatched } from '../lib/act.ts';
  import { refresh } from '../lib/app.svelte.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import type { WatchedDisk } from '../lib/types.ts';
  import Act from '../parts/Act.svelte';
  import Dialog from '../parts/Dialog.svelte';
  let { server, disk, close }: { server: string; disk: WatchedDisk; close: () => void } = $props();
  // svelte-ignore state_referenced_locally
  const d = disk;
  // Without a number of its own, a disk has the usual limit, unless it has one in GB.
  let percent = $state<number | null>(d.percent ?? (d.freeGb == null ? d.usual : null)), freeGb = $state<number | null>(d.freeGb ?? null), required = $state(!!d.required), problem = $state('');
  async function send(change: object) {
    const said = await changeWatched(server, change);
    problem = said.isOk ? '' : said.text;
    if (problem) return;
    close();
    tell(said.text);
    refresh();
  }
</script>
{#snippet extra()}<Act kind="" run={() => send({ remove: [`disk:${d.name}`] })}>Use the settings file again</Act>{/snippet}
<Dialog title="Limit of the disk {d.name}" {close} save={() => send({ disks: [{ path: d.name, enabled: true, percent: percent ?? null, freeGb: freeGb ?? null, required }] })} {problem} extra={d.isChosen ? extra : undefined}>
  <label for="disk-percent">Tell me when more than this is used (%)</label><input id="disk-percent" type="number" min="1" max="100" step="any" bind:value={percent}>
  <label for="disk-free">Tell me when less than this is free (GB)</label><input id="disk-free" type="number" min="0.1" max="1000000" step="any" bind:value={freeGb}>
  <p class="quiet">One of the two is enough. Free space suits large disks better.</p>
  <label class="choice"><input type="checkbox" bind:checked={required}><span>Also tell me when this disk is not there</span></label>
  <p class="quiet">After you change a limit here, cleaning this disk always asks you first.</p>
</Dialog>
