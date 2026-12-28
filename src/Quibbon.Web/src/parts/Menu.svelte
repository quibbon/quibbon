<script lang="ts">
  import { DropdownMenu } from 'bits-ui';
  import Icon, { type IconName } from './Icon.svelte';
  export interface Item { text: string; icon?: IconName; run?: () => unknown; href?: string; isDangerous?: boolean }
  let { items, label, text, kind = 'bare', isCurrent = false }: { items: Item[]; label: string; text?: string; kind?: string; isCurrent?: boolean } = $props();
</script>
<DropdownMenu.Root>
  <DropdownMenu.Trigger class={kind} aria-label={text ? undefined : label} aria-current={isCurrent ? 'page' : undefined}>{#if text}{text}<Icon name="down" size={14} />{:else}<Icon name="more" />{/if}</DropdownMenu.Trigger>
  <DropdownMenu.Portal>
    <DropdownMenu.Content class="menu" align="end" sideOffset={4} aria-label={label}>
      {#each items as item (item.text)}
        <DropdownMenu.Item class={item.isDangerous ? 'bad' : ''} onSelect={() => { if (item.href) location.hash = item.href; else item.run?.(); }}>{#if item.icon}<Icon name={item.icon} />{/if}{item.text}</DropdownMenu.Item>
      {/each}
    </DropdownMenu.Content>
  </DropdownMenu.Portal>
</DropdownMenu.Root>
