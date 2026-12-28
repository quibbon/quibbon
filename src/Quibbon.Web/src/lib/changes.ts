import type { IconName } from '../parts/Icon.svelte';

const icons: Record<string, IconName> = { start: 'power', update: 'update', service: 'refresh', container: 'box', settings: 'file', action: 'shield' };
export const iconOf = (kind: string): IconName => icons[kind] ?? 'dot';
export const kinds: Record<string, string> = { start: 'Server', update: 'Update', service: 'Service', container: 'Container', settings: 'Settings', action: 'Action' };
