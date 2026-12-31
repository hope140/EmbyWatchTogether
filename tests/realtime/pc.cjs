'use strict';
// Black-box protocol transport. Only the native player is synthetic.
const readline = require('node:readline');
const { EwtRealtimeSyncController } = require(process.argv[2]);
let now = 10000, session = 1;
const output = [];
const snapshot = { itemId: 'ep1', mediaSourceId: 'ms1', serverId: 'srv',
  playSessionId: 'pc1', positionMs: 120000, isPaused: true, isBuffering: false, playbackRate: 1 };
const player = {
  getState: () => ({ ...snapshot }),
  pause() { snapshot.isPaused = true; },
  unpause() { snapshot.isPaused = false; },
  seekMs(value) { snapshot.positionMs = value; },
  setPlaybackRate(r) { snapshot.playbackRate = r; },
  switchItem({itemId}) { load(itemId); },
};
const c = new EwtRealtimeSyncController({
  player, nowMs: () => now, getServerId: () => 'srv', getDeviceId: () => process.argv[3],
  sendRaw: f => { output.push(f); return true; },
  timers: { setInterval: () => 1, clearInterval() {}, setTimeout: fn => { fn(); return 1; }, clearTimeout() {} },
});
function load(id) {
  snapshot.itemId = id;
  snapshot.playSessionId = 'pc' + (++session);
  snapshot.positionMs = 0;
  c.onPlaybackStart(snapshot);
}
readline.createInterface({input: process.stdin}).on('line', line => {
  const m = JSON.parse(line);
  if (!snapshot.isPaused && !snapshot.isBuffering) {
    snapshot.positionMs += (m.now - now) * snapshot.playbackRate;
  }
  now = m.now;
  if (m.op === 'open') { c.onPlaybackStart(snapshot); c.onWebSocketOpen(); }
  if (m.op === 'seek') snapshot.positionMs = m.position;
  if (m.op === 'play' || m.op === 'pause') snapshot.isPaused = m.op === 'pause';
  if (m.op === 'wait' || m.op === 'recover') snapshot.isBuffering = m.op === 'wait';
  if (m.op === 'select') for (const item of m.items) load(item);
  if (m.op === 'stop') c.onPlaybackStop();
  for (const f of m.frames) c.handleWebSocketMessage(f);
  c.tick();
  process.stdout.write(JSON.stringify({ sent: output.splice(0), item:snapshot.itemId, pos:snapshot.positionMs, paused:snapshot.isPaused })+'\n');
});
