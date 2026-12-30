<script lang="ts">
  // Somebody of a client decides on a fix. Everything that the passkey confirms is here, so it can be read first.
  import { decideSigned } from '../lib/act.ts';
  import { cardOf, nameOf, refresh } from '../lib/app.svelte.ts';
  import { why } from '../lib/passkey.ts';
  import { tell } from '../lib/talk.svelte.ts';
  import type { Proposal } from '../lib/types.ts';
  import Dialog from '../parts/Dialog.svelte';
  import Prose from '../parts/Prose.svelte';
  let { server, incident, title, proposal, how, close }: { server: string; incident: string; title: string; proposal: Proposal; how: 'approve' | 'decline'; close: () => void } = $props();
  let problem = $state('');
  const isApproval = $derived(how === 'approve');
  async function save() {
    problem = '';
    try {
      const { succeeded, message } = await decideSigned(server, incident, proposal, how);
      tell(isApproval ? message : 'Declined. Nothing was done on the server.', !succeeded);
      close();
    } catch (e) { problem = why(e); } finally { refresh(); }
  }
</script>
<Dialog title={isApproval ? 'Approve this fix?' : 'Decline this fix?'} {close} {save} {problem} saveText={isApproval ? 'Approve with your passkey' : 'Decline with your passkey'} busyText={isApproval ? 'Confirm, then wait…' : 'Confirm…'}>
  <dl class="facts"><dt>Server</dt><dd>{nameOf(server)}</dd><dt>Problem</dt><dd class="break">{title}</dd></dl>
  <h3>{isApproval ? 'What will be done' : 'What will not be done'}</h3><p class="preview break">{proposal.preview}</p>
  {#if isApproval}<p>{proposal.effect}</p>{:else}<p>Nothing is done on the server, and the problem stays open.</p>{/if}
  {#if proposal.estimate}<p class="quiet">{proposal.estimate}</p>{/if}
  {#if isApproval && cardOf(server)?.dryRun}<p class="warn">This server only practises: it writes down what it would do, and changes nothing.</p>{/if}
  <h3>Why it was proposed</h3><Prose text={proposal.reason} />
  <p class="quiet">Your passkey confirms exactly this, once. The people who look after your servers are told.</p>
</Dialog>
