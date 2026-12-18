// Runs the bundled star (Runtime/Plugins/WebGL/CouchGamesStar.jspre) in two
// headless Chromium pages, a host and a guest, through the same calls the
// jslib makes (window.CouchGamesUnityStar). Signaling is faked: this script
// relays it between the pages the way the platform's webrtc bridge would.
// The data channels are real. Checks that both links come up, that frames
// cross both ways, that the probe answers, and that a page with no signaling
// reports signaling-unavailable.
//   node test.mjs        (needs playwright and its Chromium)
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require('playwright');
const here = dirname(fileURLToPath(import.meta.url));
const bundle = readFileSync(join(here, '../../Runtime/Plugins/WebGL/CouchGamesStar.jspre'), 'utf8');

const failures = [];
const check = (ok, what) => {
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${what}`);
  if (!ok) failures.push(what);
};

// The fake platform bridge: window.CouchGames.webrtc, relaying through Node.
const fakePlatform = (me) => {
  const cbs = { signal: [], joined: [], left: [], exists: [], closed: [], ice: [], peers: [] };
  window.__cbs = cbs;
  window.__news = [];
  window.CouchGames = {
    webrtc: {
      connectSignaling: async () => {
        await window.__connect(me);
        return { success: true, payload: { peerId: me, roomId: 'room', iceServers: [] } };
      },
      disconnectSignaling: () => window.__disconnect(me),
      sendSignal: (to, data) => window.__signal(me, to, JSON.stringify(data)),
      requestIceServers: () => {},
      requestPeers: () => {},
      onSignal: (cb) => cbs.signal.push(cb),
      onPeerJoined: (cb) => cbs.joined.push(cb),
      onPeerLeft: (cb) => cbs.left.push(cb),
      onPeerExists: (cb) => cbs.exists.push(cb),
      onSignalingClosed: (cb) => cbs.closed.push(cb),
      onIceServers: (cb) => cbs.ice.push(cb),
      onPeers: (cb) => cbs.peers.push(cb),
    },
  };
};

const browser = await chromium.launch();
try {
  const context = await browser.newContext();
  const pages = {};
  const connected = new Set();
  const fire = (id, list, ...args) =>
    pages[id].evaluate(([list, args]) => window.__cbs[list].forEach((cb) => cb(...args)), [list, args]);

  for (const id of ['host-1', 'guest-1']) {
    const page = await context.newPage();
    pages[id] = page;
    page.on('pageerror', (err) => failures.push(`${id} page error: ${err.message}`));
    await page.exposeFunction('__connect', async (who) => {
      for (const other of connected) {
        await fire(other, 'joined', who);
        await fire(who, 'exists', other);
      }
      connected.add(who);
    });
    await page.exposeFunction('__disconnect', async (who) => {
      connected.delete(who);
      for (const other of connected) await fire(other, 'left', who);
    });
    await page.exposeFunction('__signal', async (from, to, data) => {
      if (connected.has(to)) await fire(to, 'signal', from, JSON.parse(data));
    });
    await page.goto('about:blank');
    await page.evaluate(fakePlatform, id);
    await page.addScriptTag({ content: bundle });
  }

  const rows = { host: { userId: 'host-1', role: 'host', controllerSlot: -1 }, guest: { userId: 'guest-1', role: 'guest', controllerSlot: 0 } };
  const roster = (id) => JSON.stringify({ isHost: id === 'host-1', me: id === 'host-1' ? rows.host : rows.guest, host: rows.host });

  for (const [id, page] of Object.entries(pages)) {
    check((await page.evaluate(() => window.CouchGamesUnityStar.unavailable())) === '', `${id}: the star is available`);
    await page.evaluate((r) => {
      const star = window.CouchGamesUnityStar;
      const t0 = performance.now();
      window.__h = star.create(r, 0);
      star.start(window.__h);
      setInterval(() => {
        star.poll(window.__h, Math.round(performance.now() - t0));
        const news = star.drain();
        if (news) window.__news.push(...JSON.parse(news));
      }, 50);
    }, roster(id));
  }

  const news = (id) => pages[id].evaluate(() => window.__news);
  const waitFor = async (id, test, ms = 15000) => {
    const end = Date.now() + ms;
    while (Date.now() < end) {
      const found = (await news(id)).find(test);
      if (found) return found;
      await new Promise((r) => setTimeout(r, 100));
    }
    return null;
  };

  const started = await waitFor('host-1', (n) => n[1] === 'started');
  check(started && started[2] === true, 'host: start answers ok');
  check(!!(await waitFor('guest-1', (n) => n[1] === 'started' && n[2] === true)), 'guest: start answers ok');
  check(!!(await waitFor('host-1', (n) => n[1] === 'ready' && n[2] === 'guest-1')), 'host: link to the guest comes up');
  check(!!(await waitFor('guest-1', (n) => n[1] === 'ready' && n[2] === 'host-1')), 'guest: link to the host comes up');
  check(
    JSON.parse(await pages['host-1'].evaluate(() => window.CouchGamesUnityStar.connected(window.__h))).includes('guest-1'),
    'host: connected lists the guest',
  );

  const frame = (kind, seq, body) => JSON.stringify({ v: 1, epoch: 1, kind, seq, body: Buffer.from(JSON.stringify(body)).toString('base64') });
  check(
    await pages['guest-1'].evaluate((f) => window.CouchGamesUnityStar.send(window.__h, '', f), frame('intent', 1, { jump: true })),
    'guest: send to the authority is taken',
  );
  const intent = await waitFor('host-1', (n) => n[1] === 'envelope');
  check(!!intent && intent[2] === 'guest-1' && JSON.parse(intent[3]).kind === 'intent', 'host: gets the guest\'s intent, from the guest');
  check(
    !!intent && JSON.parse(Buffer.from(JSON.parse(intent[3]).body, 'base64').toString()).jump === true,
    'host: the intent\'s body arrives whole',
  );
  check(
    await pages['host-1'].evaluate((f) => window.CouchGamesUnityStar.send(window.__h, 'guest-1', f), frame('snapshot', 1, { couch: 'world', x: 3 })),
    'host: send to the guest is taken',
  );
  const snap = await waitFor('guest-1', (n) => n[1] === 'envelope');
  check(!!snap && snap[2] === 'host-1' && JSON.parse(snap[3]).kind === 'snapshot', 'guest: gets the host\'s snapshot');
  check(
    !(await pages['host-1'].evaluate(() => window.CouchGamesUnityStar.send(window.__h, 'guest-1', '{"v":9}'))),
    'host: a bad frame is refused, not sent',
  );

  await pages['host-1'].evaluate(() => window.CouchGamesUnityStar.probe(7, 1500));
  const probe = await waitFor('host-1', (n) => n[0] === 0 && n[1] === 'probe' && n[2] === 7, 5000);
  check(!!probe && typeof probe[3] === 'boolean', `probe answers (ok=${probe && probe[3]}, reason=${probe && JSON.stringify(probe[4])})`);

  await pages['guest-1'].evaluate(() => window.CouchGamesUnityStar.close(window.__h));
  check(!!(await waitFor('host-1', (n) => n[1] === 'lost' && n[2] === 'guest-1')), 'host: the guest\'s link goes down when the guest closes');

  const bare = await context.newPage();
  await bare.goto('about:blank');
  await bare.addScriptTag({ content: bundle });
  check((await bare.evaluate(() => window.CouchGamesUnityStar.unavailable())) === 'signaling-unavailable', 'no platform bridge: signaling-unavailable');
} finally {
  await browser.close();
}

if (failures.length) {
  console.error(`${failures.length} check(s) failed`);
  process.exit(1);
}
console.log('Star bundle OK');
