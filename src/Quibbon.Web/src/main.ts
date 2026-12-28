import { mount } from 'svelte';
import './app.css';
import App from './App.svelte';
import { isPhone, refresh, signOut } from './lib/app.svelte.ts';
import { readCode, start } from './lib/phone.svelte.ts';

mount(App, { target: document.getElementById('root')! });
if (!isPhone) refresh(); else if (readCode()) signOut(); else start();
