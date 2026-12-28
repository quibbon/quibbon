<script lang="ts">
  import { onMount, type Snippet } from 'svelte';
  import Icon from './Icon.svelte';
  let { title, close, save, saveText = 'Save', busyText = 'Saving…', cancelText = 'Cancel', problem = '', canSave = true, kind = '', extra, children }:
    { title: string; close: () => void; save?: () => unknown; saveText?: string; busyText?: string; cancelText?: string; problem?: string; canSave?: boolean; kind?: string; extra?: Snippet; children: Snippet } = $props();
  const id = $props.id();
  let box: HTMLDialogElement, isBusy = $state(false);
  onMount(() => box.showModal());
  async function submit(e: SubmitEvent) {
    e.preventDefault();
    if (isBusy || !save) return;
    isBusy = true;
    try { await save(); } finally { isBusy = false; }
  }
</script>
<dialog bind:this={box} class={kind} aria-labelledby={id} onclose={close}>
  <form onsubmit={submit}>
    <header><h2 {id}>{title}</h2><button type="button" class="bare" aria-label="Close" onclick={() => box.close()}><Icon name="cross" /></button></header>
    <div class="body">{@render children()}{#if problem}<p class="bad" role="alert">{problem}</p>{/if}</div>
    <footer>{#if extra}<span class="left row">{@render extra()}</span>{/if}<button type="button" onclick={() => box.close()}>{cancelText}</button>{#if save && canSave}<button class="primary" disabled={isBusy}>{isBusy ? busyText : saveText}</button>{/if}</footer>
  </form>
</dialog>
