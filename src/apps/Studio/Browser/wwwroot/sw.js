// The Studio's service worker: it shows what servers push while no tab of the Studio is open, and opens the Studio
// at what a notification is about. The browser reads the message (RFC 8291) before it comes here.

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));

self.addEventListener('push', event => {
  const notice = event.data ? event.data.json() : null;
  if (!notice) return;
  event.waitUntil(
    self.registration.showNotification(notice.title, {
      body: notice.body,
      tag: notice.tag,
      icon: 'icon-192.png',
      data: { open: notice.open },
    })
  );
});

self.addEventListener('notificationclick', event => {
  event.notification.close();
  const open = event.notification.data?.open ?? '';
  event.waitUntil(
    (async () => {
      const tabs = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
      const tab = tabs.find(each => new URL(each.url).origin === self.location.origin);
      if (tab) {
        await tab.focus();
        tab.postMessage({ open });
      } else {
        await self.clients.openWindow(`./?open=${encodeURIComponent(open)}`);
      }
    })()
  );
});
