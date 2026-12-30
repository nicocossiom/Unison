import { video } from './video.js';
globalThis.unisonVideo = video;
import { dotnet } from './_framework/dotnet.js';

// What the web server says beside the Studio, when it says anything: studio.json, { "server": "name:port" }, or
// { "server": "same-origin" } when the web server passes WebSockets on to an automation server.
const served = await fetch('studio.json', { cache: 'no-store' })
  .then(response => (response.ok ? response.json() : {}))
  .catch(() => ({}));

// The server to show first: a link's ?server=name:port, else the one studio.json names.
function openedWith() {
  const linked = new URLSearchParams(globalThis.location.search).get('server');
  if (linked) return linked;
  if (served.server === 'same-origin') {
    const { hostname, port, protocol } = globalThis.location;
    return `${hostname}:${port || (protocol === 'https:' ? 443 : 80)}`;
  }
  return typeof served.server === 'string' && served.server.length > 0 ? served.server : null;
}

// The service worker, which shows notifications servers push while no tab of the Studio is open. Browsers allow one
// only on a secure page: HTTPS, or this computer.
const worker =
  'serviceWorker' in navigator && globalThis.isSecureContext
    ? navigator.serviceWorker.register('./sw.js').catch(() => null)
    : Promise.resolve(null);

// What a notification opened is about: the one that opened this tab, then those opened while it is open.
let opened = new URLSearchParams(globalThis.location.search).get('open');
let tellOpened = null;
navigator.serviceWorker?.addEventListener('message', event => {
  if (typeof event.data?.open === 'string') tellOpened ? tellOpened(event.data.open) : (opened = event.data.open);
});

const base64Url = buffer =>
  btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
const fromBase64Url = text => {
  const plain = atob(text.replace(/-/g, '+').replace(/_/g, '/'));
  return Uint8Array.from(plain, char => char.charCodeAt(0));
};

// The system's notifications, through the service worker where there is one.
const notifications = {
  supported: () => 'Notification' in globalThis,
  allowed: () => 'Notification' in globalThis && Notification.permission === 'granted',
  allow: async () => 'Notification' in globalThis && (await Notification.requestPermission()) === 'granted',
  show: async (title, body, tag, open) => {
    const registration = await worker;
    const options = { body, tag, icon: 'icon-192.png', data: { open } };
    if (registration) {
      await registration.showNotification(title, options);
      return;
    }
    const shown = new Notification(title, options);
    shown.onclick = () => {
      globalThis.focus();
      tellOpened?.(open);
    };
  },
  // Subscribes to Web Push with a server's key: the endpoint, key and secret, one per line; empty where it cannot.
  // A browser keeps one subscription: one for another server's key is replaced, and that server stops reaching it.
  push: async serverKey => {
    const registration = await worker;
    if (!registration?.pushManager) return '';
    const key = fromBase64Url(serverKey);
    let subscription = await registration.pushManager.getSubscription();
    const same = subscription?.options?.applicationServerKey
      ? base64Url(subscription.options.applicationServerKey) === base64Url(key)
      : false;
    if (subscription && !same) {
      await subscription.unsubscribe();
      subscription = null;
    }
    subscription ??= await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
    return [subscription.endpoint, base64Url(subscription.getKey('p256dh')), base64Url(subscription.getKey('auth'))].join('\n');
  },
  // Called with what each notification opened is about, the one that opened this tab first.
  listen: tell => {
    tellOpened = tell;
    if (opened) tell(opened);
    opened = null;
  },
};

// Settings the Studio keeps in this browser.
globalThis.unisonStudio = {
  removePrefix: prefix => {
    for (const key of Object.keys(globalThis.localStorage))
      if (key.startsWith(prefix)) globalThis.localStorage.removeItem(key);
  },
  get: key => globalThis.localStorage.getItem(key),
  set: (key, value) => globalThis.localStorage.setItem(key, value),
  server: openedWith,
  notifications,
};

const runtime = await dotnet.withDiagnosticTracing(false).withApplicationArgumentsFromQuery().create();
const config = runtime.getConfig();
await runtime.runMain(config.mainAssemblyName, [globalThis.location.href]);
