import { mount } from 'svelte';
import './app.css';
import App from './App.svelte';
import { isEntrance, isPhone, refresh, signOut } from './lib/app.svelte.ts';
import { readCode as openLink } from './lib/entrance.svelte.ts';
import { readCode, start } from './lib/phone.svelte.ts';

mount(App, { target: document.getElementById('root')! });
if (isEntrance) {
  addEventListener('hashchange', openLink);
  if (!openLink()) refresh();
} else if (!isPhone) refresh(); else if (readCode()) signOut(); else start();
