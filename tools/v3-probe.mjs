// Follows the v3 contract like a client does and compares every topic with what the ninaAPI delivers.
// Reads only; it sends no command to the rig.
//
//   node tools/v3-probe.mjs <host> [seconds=60] [pluginPort=5000]
//
// Exit code 0: no gap, no lasting difference. 1: problems found. 2: v3 not available.
const [host, seconds = '60', pluginPort = '5000'] = process.argv.slice(2);
if (!host) {
  console.error('usage: node tools/v3-probe.mjs <host> [seconds] [pluginPort]');
  process.exit(2);
}

const plugin = `http://${host}:${pluginPort}`;
const TOPICS = { camera: 'equipment/camera/info' };
// Deliberate differences: the ninaAPI never copies HasBattery and always answers false.
const IGNORED = new Set(['camera.HasBattery']);
const DATES = new Set(['camera.ExposureEndTime']);
const SILENCE_MS = 12000;
const SAMPLE_MS = 2000;

const stats = { events: 0, heartbeats: 0, changes: {}, connects: 0, resyncs: [], samples: 0, stateChecks: 0 };
const problems = [];
const lasting = new Map();
let previous = new Map();
let live = null;
let socket = null;
let lastMessageAt = 0;
let stopped = false;

const now = () => new Date().toISOString().slice(11, 23);
const log = (text) => console.log(`${now()} ${text}`);
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function getJson(url) {
  const response = await fetch(url, { signal: AbortSignal.timeout(5000) });
  if (!response.ok) throw new Error(`${response.status} ${url}`);
  return response.json();
}

function apply(event) {
  if (event.session !== live.session) return resync('session changed');
  const expected = event.type === 'heartbeat' ? live.seq : live.seq + 1;
  if (event.seq !== expected) {
    problems.push(`${now()} gap: expected ${expected}, got ${event.seq} (${event.type})`);
    return resync('gap');
  }
  live.seq = event.seq;
  if (event.type === 'heartbeat') {
    stats.heartbeats++;
    return;
  }
  stats.events++;
  if (event.type === 'changed') {
    stats.changes[event.topic] = (stats.changes[event.topic] ?? 0) + 1;
    live.topics[event.topic] = event.data;
  }
}

function resync(reason) {
  if (stopped) return;
  stats.resyncs.push(`${now()} ${reason}`);
  log(`resync: ${reason}`);
  live = null;
  const old = socket;
  socket = null;
  old?.close();
  setTimeout(connect, 1000);
}

// "Connecting" in CONTRACT.md: open the socket, buffer, read the state, drop what it already contains.
function connect() {
  if (stopped) return;
  const mine = new WebSocket(`ws://${host}:${pluginPort}/ws/events`);
  socket = mine;
  let buffer = [];
  lastMessageAt = Date.now();

  mine.onmessage = async ({ data }) => {
    if (socket !== mine) return;
    lastMessageAt = Date.now();
    const event = JSON.parse(data);
    if (live) return apply(event);
    buffer.push(event);
    if (buffer.length > 1) return;
    try {
      const state = await getJson(`${plugin}/api/v3/state`);
      if (socket !== mine) return;
      live = state;
      stats.connects++;
      log(`live: session ${state.session}, seq ${state.seq}, topics ${Object.keys(state.topics).join(', ') || '-'}`);
      const pending = buffer;
      buffer = [];
      for (const waiting of pending) {
        if (!live) return;
        if (waiting.session !== live.session || waiting.seq > live.seq) apply(waiting);
      }
    } catch (error) {
      if (socket === mine) resync(`state: ${error.message}`);
    }
  };
  mine.onerror = () => {};
  mine.onclose = ({ code }) => socket === mine && resync(`socket closed (${code})`);
}

function differences(topic, ours, theirs) {
  const found = new Map();
  for (const key of new Set([...Object.keys(ours), ...Object.keys(theirs)])) {
    const name = `${topic}.${key}`;
    if (IGNORED.has(name)) continue;
    let [a, b] = [ours[key], theirs[key]];
    if (DATES.has(name)) [a, b] = [Date.parse(a), Date.parse(b)];
    [a, b] = [JSON.stringify(a), JSON.stringify(b)];
    if (a !== b) found.set(name, `v3 ${a}, ninaAPI ${b}`);
  }
  return found;
}

// Both sides are read at slightly different moments and v3 may be a second behind, so only a difference that is
// identical in two samples in a row counts.
async function compare(apiBase) {
  if (!live) return;
  const current = new Map();
  for (const [topic, path] of Object.entries(TOPICS)) {
    const theirs = (await getJson(`${apiBase}/${path}`)).Response;
    if (!live?.topics[topic]) continue;
    for (const [name, text] of differences(topic, live.topics[topic], theirs)) current.set(name, text);
  }
  stats.samples++;
  for (const [name, text] of current) {
    if (previous.get(name) !== text) continue;
    if (!lasting.has(name)) log(`DIFFERENT ${name}: ${text}`);
    lasting.set(name, { text, count: (lasting.get(name)?.count ?? 0) + 1 });
  }
  previous = current;
}

// What the events add up to has to be exactly the state the server reports for the same number.
async function checkState() {
  const state = await getJson(`${plugin}/api/v3/state`);
  if (!live || state.session !== live.session || state.seq !== live.seq) return;
  stats.stateChecks++;
  if (JSON.stringify(state.topics) !== JSON.stringify(live.topics)) {
    problems.push(`${now()} the events do not add up to the state at seq ${state.seq}`);
  }
}

// process.exit() right after a request crashes Node on Windows, so give it a moment to close its handles.
async function exit(code) {
  await sleep(300);
  process.exit(code);
}

let info;
try {
  info = await getJson(`${plugin}/api/v3/info`);
} catch (error) {
  console.error(`v3 is not available: ${error.message}`);
  await exit(2);
}
console.log('info', JSON.stringify(info));
const apiBase = `http://${host}:${await getJson(`${plugin}/api/get-api-port`)}/v2/api`;

connect();
const end = Date.now() + Number(seconds) * 1000;
while (Date.now() < end) {
  await sleep(SAMPLE_MS);
  if (live && Date.now() - lastMessageAt > SILENCE_MS) resync('no message for 12 s');
  try {
    await compare(apiBase);
    await checkState();
  } catch (error) {
    log(`not reachable: ${error.message}`);
  }
}
stopped = true;
socket?.close();

console.log(JSON.stringify(stats, null, 2));
for (const [name, { text, count }] of lasting) console.log(`difference in ${count} samples: ${name}: ${text}`);
for (const problem of problems) console.log(`problem: ${problem}`);
const ok = problems.length === 0 && lasting.size === 0 && stats.samples > 0 && stats.stateChecks > 0;
console.log(ok ? 'RESULT: ok' : 'RESULT: problems found');
await exit(ok ? 0 : 1);
