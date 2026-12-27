<script module lang="ts">
  // Drawn for Guardkeep, on a grid of 24.
  const shapes = {
    grid: 'M4 3h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1zM15 3h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-5a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1zM4 14h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1zM15 14h5a1 1 0 0 1 1 1v5a1 1 0 0 1-1 1h-5a1 1 0 0 1-1-1v-5a1 1 0 0 1 1-1z',
    alert: 'M12 3.500 2.500 20h19zM12 10v4M12 17v.1', globe: 'M3 12a9 9 0 1 0 18 0 9 9 0 0 0-18 0zM3 12h18M12 3c3.500 3.500 3.500 14.500 0 18M12 3c-3.500 3.500-3.500 14.500 0 18',
    report: 'M6 3h9l4 4v14H6zM9 12h6M9 16h6', search: 'M4 11a7 7 0 1 0 14 0 7 7 0 0 0-14 0zM20 20l-4-4', plus: 'M12 5v14M5 12h14', check: 'm5 12.500 4.500 4.500L19 7.500', cross: 'M6 6l12 12M18 6 6 18', right: 'm9 6 6 6-6 6', down: 'm6 9 6 6 6-6',
    shield: 'M12 3 5 6v6c0 4.500 3 7.500 7 9 4-1.500 7-4.500 7-9V6z', box: 'M12 3 4 7v10l8 4 8-4V7zM4 7l8 4 8-4M12 11v10', file: 'M6 3h8l5 5v13H6zM14 3v5h5', refresh: 'M20 11a8 8 0 1 0-1.500 6M20 5v6h-6', data: 'M5 6c0-4 14-4 14 0s-14 4-14 0v12c0 4 14 4 14 0V6M5 12c0 4 14 4 14 0',
    disk: 'M5 6h14a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2zM16 12h2', gear: 'M9 12a3 3 0 1 0 6 0 3 3 0 0 0-6 0zM12 2.500v4M12 17.500v4M2.500 12h4M17.500 12h4M5.300 5.300l2.800 2.800M15.900 15.900l2.800 2.800M18.700 5.300l-2.800 2.800M8.100 15.900l-2.800 2.800', menu: 'M4 7h16M4 12h16M4 17h16', terminal: 'm5 8 4 4-4 4M12 16h7',
    clock: 'M3 12a9 9 0 1 0 18 0 9 9 0 0 0-18 0zM12 7v5l3.500 2', person: 'M8 8a4 4 0 1 0 8 0 4 4 0 0 0-8 0zM4.500 20c1-8 14-8 15 0', talk: 'M4 5h16v11h-9l-4 4v-4H4z', update: 'M12 3v12M7 10l5 5 5-5M5 20h14', power: 'M12 3v9M7 6.500a8 8 0 1 0 10 0', off: 'M3 12a9 9 0 1 0 18 0 9 9 0 0 0-18 0zM6 6l12 12', more: 'M5 12v.1M12 12v.1M19 12v.1', dot: 'M9 12a3 3 0 1 0 6 0 3 3 0 0 0-6 0z', certificate: 'M5 4h14v11H5zM8 8h8M8 11h4M14 15v6l2-1.500 2 1.500v-6',
  };
  export type IconName = keyof typeof shapes;
</script>
<script lang="ts">
  let { name, size = 16, kind = '' }: { name: IconName; size?: number; kind?: string } = $props();
</script>
<svg class="icon {kind}" aria-hidden="true" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width={name === 'more' ? 3 : 1.8} stroke-linecap="round" stroke-linejoin="round"><path d={shapes[name]} /></svg>
