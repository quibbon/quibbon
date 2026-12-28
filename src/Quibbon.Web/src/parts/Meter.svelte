<script lang="ts">
  let { value }: { value: number } = $props();
</script>
<span class={['meter', value >= 95 ? 'bad' : value >= 85 && 'warn']} aria-hidden="true"><i style:width="{Math.min(100, Math.max(0, value))}%"></i></span>
