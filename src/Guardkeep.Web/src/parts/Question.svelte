<script lang="ts">
  import { onMount } from 'svelte';
  let { question }: { question: { title: string; text: string; yes: string; isDangerous?: boolean; answer: (yes: boolean) => void } } = $props();
  const id = $props.id();
  let box: HTMLDialogElement;
  onMount(() => box.showModal());
</script>
<dialog bind:this={box} class="small" role="alertdialog" aria-labelledby={id} aria-describedby="{id}-text" onclose={() => question.answer(false)}>
  <div class="sheet"><header><h2 {id}>{question.title}</h2></header><div class="body"><p id="{id}-text" class="break">{question.text}</p></div>
    <footer><button type="button" onclick={() => question.answer(false)}>Cancel</button><button type="button" class={question.isDangerous ? 'danger' : 'primary'} onclick={() => question.answer(true)}>{question.yes}</button></footer></div>
</dialog>
