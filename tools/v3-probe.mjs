// Follows the v3 contract like a client does and compares every topic with what the ninaAPI delivers.
// Reads only; it sends no command to the rig.
//
//   node tools/v3-probe.mjs <host> [seconds=60] [pluginPort=5000]
//
// Exit code 0: no gap, no lasting difference. 1: problems found. 2: v3 not available.
import { isDeepStrictEqual } from 'node:util';
import { TOPICS, V3Client, differences, exit, getJson, now, sleep } from './v3-client.mjs';

const [host, seconds = '60', pluginPort = '5000'] = process.argv.slice(2);
if (!host) {
  console.error('usage: node tools/v3-probe.mjs <host> [seconds] [pluginPort]');
  process.exit(2);
}

const plugin = `http://${host}:${pluginPort}`;
const SAMPLE_MS = 2000;
const log = (text) => console.log(`${now()} ${text}`);
const client = new V3Client(`${host}:${pluginPort}`, log);
const lasting = new Map();
let previous = new Map();
const compared = new Set();
let samples = 0;
let stateChecks = 0;

// Both sides are read at slightly different moments and v3 may be a second behind, so only a difference that is
// identical in two samples in a row counts.
async function compare(apiBase) {
  const current = new Map();
  for (const [topic, path] of Object.entries(TOPICS)) {
    if (!client.live?.topics[topic]) continue; // reported at the end
    const theirs = (await getJson(`${apiBase}/${path}`)).Response;
    if (!client.live?.topics[topic]) continue; // the connection was lost meanwhile
    compared.add(topic);
    for (const [name, text] of differences(topic, client.live.topics[topic], theirs)) current.set(name, text);
  }
  samples++;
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
  const { live } = client;
  if (!live || state.session !== live.session || state.seq !== live.seq) return;
  stateChecks++;
  if (!isDeepStrictEqual(state.topics, live.topics)) {
    client.problems.push(`${now()} the events do not add up to the state at seq ${state.seq}`);
  }
}

let info;
try {
  info = await getJson(`${plugin}/api/v3/info`);
  console.log('info', JSON.stringify(info));
} catch (error) {
  console.error(`v3 is not available: ${error.message}`);
  await exit(2);
}
const apiBase = `http://${host}:${await getJson(`${plugin}/api/get-api-port`)}/v2/api`;

client.start();
const end = Date.now() + Number(seconds) * 1000;
while (Date.now() < end) {
  await sleep(SAMPLE_MS);
  if (!client.live) continue;
  try {
    await compare(apiBase);
    await checkState();
  } catch (error) {
    log(`not reachable: ${error.message}`);
  }
}
client.stop();

for (const topic of Object.keys(TOPICS)) {
  if (topic === 'guidecamera' && !info.capabilities.guideCamera) continue;
  if (!compared.has(topic)) client.problems.push(`the topic ${topic} was never there`);
}
const bytesPerSecond = Math.round(client.stats.bytes / Number(seconds));
console.log(JSON.stringify({ ...client.stats, bytesPerSecond, samples, stateChecks }, null, 2));
for (const [name, { text, count }] of lasting) console.log(`difference in ${count} samples: ${name}: ${text}`);
for (const problem of client.problems) console.log(`problem: ${problem}`);
const ok = client.problems.length === 0 && lasting.size === 0 && samples > 0 && stateChecks > 0;
console.log(ok ? 'RESULT: ok' : 'RESULT: problems found');
await exit(ok ? 0 : 1);
