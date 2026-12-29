// Notifications of this browser, for the app on a phone and for the page of clients.
export const canAlert = 'PushManager' in window && 'serviceWorker' in navigator;

export const startWorker = () => navigator.serviceWorker?.register('/worker.js').catch(() => null);

/** What this browser has already. It may have dropped it, for example after its data was cleared. */
export const subscription = async () => await (await navigator.serviceWorker?.getRegistration())?.pushManager?.getSubscription() ?? null;

const bytes = (text: string) => Uint8Array.from(atob(text.replaceAll('-', '+').replaceAll('_', '/')), c => c.charCodeAt(0));

/** @returns Null when the person or the browser does not allow it. */
export async function subscribe(publicKey: string) {
  if (await Notification.requestPermission() !== 'granted') return null;
  const { pushManager } = await navigator.serviceWorker.ready;
  // One for another key of the server would not work.
  await (await pushManager.getSubscription())?.unsubscribe();
  const { endpoint, keys } = (await pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: bytes(publicKey) })).toJSON();
  return { endpoint, p256dh: keys?.p256dh, auth: keys?.auth };
}
