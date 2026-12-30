import { mount } from 'svelte';
import './app.css';
import App from './App.svelte';
import { isEntrance, isPhone, refresh, signOut } from './lib/app.svelte.ts';
import { readCode as openLink } from './lib/entrance.svelte.ts';
import { readCode, start } from './lib/phone.svelte.ts';
import { finishSigned } from './lib/signed.ts';
import { finishList } from './lib/team.svelte.ts';

mount(App, { target: document.getElementById('root')! });
if (isEntrance) {
  addEventListener('hashchange', openLink);
  if (!finishList() && !finishSigned() && !openLink()) refresh();
} else if (!isPhone) refresh(); else if (readCode()) signOut(); else start();
