// Safari-safe offline Service Worker for Patrimoine (.NET 10 Blazor WASM PWA)
self.importScripts('./service-worker-assets.js');
self.addEventListener('install', event => event.waitUntil(onInstall(event)));
self.addEventListener('activate', event => event.waitUntil(onActivate(event)));
self.addEventListener('fetch', event => event.respondWith(onFetch(event)));

const cacheNamePrefix = 'offline-cache-';
const cacheName = `${cacheNamePrefix}${self.assetsManifest.version}`;
const offlineAssetsInclude = [
    /\.dll$/, /\.pdb$/, /\.wasm/, /\.html/, /\.mjs$/, /\.js$/, /\.json$/,
    /\.css$/, /\.woff2?$/, /\.png$/, /\.jpe?g$/, /\.gif$/, /\.ico$/,
    /\.blat$/, /\.dat$/, /\.webmanifest$/
];
const offlineAssetsExclude = [/^service-worker\.js$/];

// Automatically detect base path (works both on '/' and GitHub Pages '/Patrimoine/')
const base = new URL('./', self.location.href).pathname;
const baseUrl = new URL(base, self.origin);
const manifestUrlList = self.assetsManifest.assets.map(asset => new URL(asset.url, baseUrl).href);

async function onInstall(event) {
    console.info('Service worker: Install', cacheName);
    const cache = await caches.open(cacheName);
    const assetsToCache = self.assetsManifest.assets
        .filter(asset => offlineAssetsInclude.some(pattern => pattern.test(asset.url)))
        .filter(asset => !offlineAssetsExclude.some(pattern => pattern.test(asset.url)));

    // Cache assets individually so a single Safari SRI/redirect hiccup never blocks activation
    await Promise.allSettled(
        assetsToCache.map(async asset => {
            try {
                const req = new Request(asset.url, { cache: 'no-cache' });
                const resp = await fetch(req);
                if (resp.ok) {
                    await cache.put(req, resp);
                }
            } catch {
                // Ignore individual asset failures during install
            }
        })
    );

    await self.skipWaiting();
}

async function onActivate(event) {
    console.info('Service worker: Activate', cacheName);
    const cacheKeys = await caches.keys();
    await Promise.all(cacheKeys
        .filter(key => key.startsWith(cacheNamePrefix) && key !== cacheName)
        .map(key => caches.delete(key)));
    await self.clients.claim();
}

async function onFetch(event) {
    if (event.request.method !== 'GET') {
        return fetch(event.request);
    }

    const shouldServeIndexHtml = event.request.mode === 'navigate'
        && !manifestUrlList.some(url => url === event.request.url);

    // Network-first for HTML navigations so Safari never gets stuck on a stale index.html after deploy
    if (shouldServeIndexHtml) {
        const cache = await caches.open(cacheName);
        try {
            const networkResp = await fetch(new Request('index.html', { cache: 'no-cache' }));
            if (networkResp && networkResp.ok) {
                cache.put('index.html', networkResp.clone()).catch(() => {});
                return networkResp;
            }
        } catch {
            // Offline: fall back to cached index.html
        }
        const cachedIndex = await cache.match('index.html');
        if (cachedIndex) return cachedIndex;
        return fetch(event.request);
    }

    const cache = await caches.open(cacheName);
    const cachedResponse = await cache.match(event.request);
    return cachedResponse || fetch(event.request);
}
