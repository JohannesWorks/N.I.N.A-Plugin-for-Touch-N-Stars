// Takes one flat without choosing a filter and checks that the filter wheel stays where it is. SENDS COMMANDS, so
// it only accepts simulators. The devices of the active profile are used and disconnected again.
//
//   node tools/flats-filter-check.mjs <host> [filterId=3] [pluginPort=5000]
import { exit, getJson, sleep } from './v3-client.mjs';

const [host, filterId = '3', pluginPort = '5000'] = process.argv.slice(2);
const plugin = `http://${host}:${pluginPort}/api`;
const equipment = `http://${host}:${await getJson(`${plugin}/get-api-port`)}/v2/api/equipment`;
const call = async (path) => {
  const answer = await fetch(`${equipment}/${path}`, { signal: AbortSignal.timeout(60000) }).then((r) => r.json());
  if (!answer.Success) throw new Error(`${path}: ${answer.Error}`);
  return answer.Response;
};
const selected = async () => (await call('filterwheel/info')).SelectedFilter;
const devices = ['camera', 'filterwheel', 'flatdevice'];
const mine = [];
let ok = false;
try {
  for (const device of devices) {
    if (!(await call(`${device}/info`)).Connected) {
      await call(`${device}/connect`);
      mine.push(device);
    }
    const { Name, DisplayName } = await call(`${device}/info`);
    if (!/simulator/i.test(`${Name} ${DisplayName}`)) throw new Error(`"${Name}" is no simulator`);
  }
  await call(`filterwheel/change-filter?filterId=${filterId}`);
  for (let i = 0; i < 60 && (await selected())?.Id !== Number(filterId); i++) await sleep(500);
  const before = await selected();
  console.log(`before: ${before.Id} ${before.Name}`);

  const start = await fetch(`${plugin}/flats/multimode`, {
    method: 'POST',
    body: JSON.stringify({ mode: 'AutoExposure', filters: [{ filterId: null, count: 1, meanTolerance: 100, minExposure: 0.1, maxExposure: 0.2 }] }),
  }).then((r) => r.json());
  if (!start.Success) throw new Error(`flats: ${start.Error}`);
  let status;
  const seen = new Set();
  const end = Date.now() + 60000;
  do {
    await sleep(400);
    status = (await getJson(`${plugin}/flats/status`)).Response;
    const now = await selected();
    seen.add(`${now?.Id} ${now?.Name}`);
  } while (/run|captur|start|prepar/i.test(status.State) && Date.now() < end);
  await sleep(2500);
  const after = await selected();
  console.log(`run: ${JSON.stringify(status).slice(0, 400)}`);
  console.log(`seen: ${[...seen].join(', ')}; after: ${after?.Id} ${after?.Name}`);
  ok = after?.Id === before.Id && seen.size === 1;
} catch (error) {
  console.log(`failed: ${error.message}`);
} finally {
  for (const device of mine) await call(`${device}/disconnect`).catch(() => {});
}
console.log(ok ? 'RESULT: the filter wheel stayed where it was' : 'RESULT: wrong');
await exit(ok ? 0 : 1);
