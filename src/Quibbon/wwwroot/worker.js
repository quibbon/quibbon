'use strict';
// Shows alerts while the app is closed. It keeps no pages: without the hub there is nothing to see.
addEventListener('install', () => skipWaiting());
addEventListener('activate', e => e.waitUntil(clients.claim()));
addEventListener('push', e => {
  const alert = e.data?.json() ?? { title: 'An alert', body: 'Open the app to see more.', url: '/', tag: '' };
  // A later message about the same problem replaces the one before, and makes itself heard again.
  e.waitUntil(registration.showNotification(alert.title, { body: alert.body, icon: '/icon.svg', data: alert.url, ...(alert.tag ? { tag: alert.tag, renotify: true } : {}) }));
});
addEventListener('notificationclick', e => {
  e.notification.close();
  e.waitUntil((async () => {
    const url = new URL(e.notification.data, location.origin).href;
    const [open] = await clients.matchAll({ type: 'window' });
    if (!open) return clients.openWindow(url);
    await open.focus();
    return open.navigate(url);
  })());
});
