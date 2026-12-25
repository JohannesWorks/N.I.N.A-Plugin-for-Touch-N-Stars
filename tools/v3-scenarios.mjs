// Plays the situations of docs/rebuild/TESTING.md (app repository) through against a running NINA or PINS, idle and
// during an exposure. SENDS COMMANDS through the ninaAPI, so it only accepts a camera whose name contains "simulator".
//
//   node tools/v3-scenarios.mjs <host> [pluginPort=5000] [simulator, e.g. http://127.0.0.1:11111] [only]
//
// With the address of tools/alpaca-sim, whose camera has to be the selected one, it also pulls the cable and lets the
// camera fail. The last argument runs only the situations whose name contains it.
//
// Exit code 0: every state was right. 1: at least one was not. 2: could not run.
import net from 'node:net';
import { isDeepStrictEqual } from 'node:util';
import { SILENCE_MS, V3Client, differences, exit, getJson, now, sleep } from './v3-client.mjs';

const [host, pluginPort = '5000', simulator, only = ''] = process.argv.slice(2);
if (!host) {
  console.error('usage: node tools/v3-scenarios.mjs <host> [pluginPort] [simulator] [only]');
  process.exit(2);
}
const address = `${host}:${pluginPort}`;
const api = `http://${host}:${await getJson(`http://${address}/api/get-api-port`)}/v2/api/equipment/camera`;

// NINA reads the camera every 2 s and v3 sends at most one change per second.
const SETTLE_MS = 6000;
const results = [];

async function command(path) {
  const answer = await getJson(`${api}/${path}`);
  if (!answer.Success) throw new Error(`${path}: ${answer.Error}`);
  return answer.Response;
}
const cameraInfo = () => command('info');
const camera = (client) => client.live?.topics.camera;

async function until(what, condition, timeout = SETTLE_MS) {
  const start = Date.now();
  while (Date.now() - start < timeout) {
    if (await condition()) return Date.now() - start;
    await sleep(50);
  }
  throw new Error(`${what}: not within ${timeout / 1000} s`);
}

/** The app that was open all along, a freshly opened one and NINA itself have to say the same. */
async function agree(client) {
  let reason = '';
  await until('app, fresh app and NINA agree', async () => {
    const [state, theirs] = [await getJson(`http://${address}/api/v3/state`), await cameraInfo()];
    if (!client.live) reason = 'not live';
    else if (!isDeepStrictEqual(client.live.topics, state.topics)) reason = 'open app differs from a fresh one';
    else reason = [...differences('camera', state.topics.camera, theirs)].map((d) => d.join(': ')).join('; ');
    return reason === '';
  }).catch((error) => {
    throw new Error(`${error.message} (${reason})`);
  });
}

async function scenario(name, run) {
  if (!name.includes(only)) return;
  const client = new V3Client(address);
  try {
    const detail = await run(client);
    if (client.live) await agree(client);
    if (client.problems.length) throw new Error(client.problems.join('; '));
    results.push(true);
    console.log(`${now()} ok    ${name}${detail ? ` (${detail})` : ''}`);
  } catch (error) {
    results.push(false);
    console.log(`${now()} WRONG ${name}: ${error.message}`);
  } finally {
    client.stop();
  }
}
const open = (client) => (client.start(), until('app is live', () => client.live));
const expose = (seconds) => command(`capture?duration=${seconds}&save=false&omitImage=true`);

/** A connection that can fall silent like a phone that leaves the Wi-Fi: nothing arrives and nobody says goodbye. */
async function openTunnel() {
  let frozen = false;
  const server = net.createServer((phone) => {
    const rig = net.connect(Number(pluginPort), host);
    for (const [from, to] of [[phone, rig], [rig, phone]]) {
      from.on('data', (data) => !frozen && to.write(data));
      from.on('error', () => to.destroy());
      from.on('close', () => !frozen && to.destroy());
    }
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  return { address: `127.0.0.1:${server.address().port}`, freeze: (value) => (frozen = value), close: () => server.close() };
}

const before = await cameraInfo();
const devices = await command('list-devices');
const wasConnected = before.Connected;
if (!wasConnected) await command('connect');
await until('camera connected', async () => (await cameraInfo()).Connected, 20000);
const { Name, BinX, BinningModes, HasDewHeater, DewHeaterOn, CanSetTemperature } = await cameraInfo();
if (!/simulator/i.test(Name)) {
  if (!wasConnected) await command('disconnect');
  console.error(`"${Name}" is no simulator, nothing was tested`);
  await exit(2);
}
console.log(`camera "${Name}", ${devices.length} devices listed, connected before: ${wasConnected}`);
const exposing = async () => (await cameraInfo()).IsExposing;
const idle = () => until('NINA idle', async () => !(await exposing()), 30000);

await scenario('S7 disconnected and connected again while the app is open', async (app) => {
  await open(app);
  await command('disconnect');
  const off = await until('app shows disconnected', () => camera(app)?.Connected === false);
  await agree(app);
  await command('connect');
  const on = await until('app shows connected', () => camera(app)?.Connected === true);
  return `after ${off} and ${on} ms`;
});

await scenario('S2 disconnected while the app is closed, idle', async (app) => {
  await open(app);
  app.stop();
  await command('disconnect');
  await open(app);
  await until('shows disconnected', () => camera(app)?.Connected === false);
  await agree(app);
  app.stop();
  await command('connect');
  await open(app);
  await until('shows connected', () => camera(app)?.Connected === true);
});

// The simulators differ in what can be set.
const setting = HasDewHeater
  ? { field: 'DewHeaterOn', other: !DewHeaterOn, set: (value) => command(`dew-heater?power=${value}`) }
  : BinningModes.length > 1
    ? { field: 'BinX', other: BinningModes.find((mode) => mode.X !== BinX).X, set: (n) => command(`set-binning?binning=${n}x${n}`) }
    : null;
if (setting) {
  await scenario(`S2 value changed while the app is closed (${setting.field})`, async (app) => {
    await open(app);
    const old = camera(app)[setting.field];
    app.stop();
    await setting.set(setting.other);
    await open(app);
    await until('shows the new value', () => camera(app)?.[setting.field] === setting.other);
    await agree(app);
    await setting.set(old);
    await until('shows the old value again', () => camera(app)?.[setting.field] === old);
  });
} else {
  console.log(`${now()} -     S2 value changed while the app is closed: not tested, this camera has nothing to set`);
}

if (CanSetTemperature) {
  await scenario('S1 S2 cooling: target changes and is reached, app closed in between', async (app) => {
    await open(app);
    // Unknown for up to a second after connecting
    await until('shows a temperature', () => Number.isFinite(camera(app)?.Temperature));
    const target = Math.round(camera(app).Temperature) - 3;
    await command(`cool?temperature=${target}&minutes=0`);
    await until('shows the cooler on', () => camera(app)?.CoolerOn === true, 15000);
    app.stop();
    await sleep(1500);
    await open(app);
    if (camera(app)?.CoolerOn !== true) throw new Error('the reopened app does not show the running cooler');
    const reached = await until('shows the target as reached', () => camera(app)?.AtTargetTemp === true, 60000);
    await agree(app);
    // NINA looks every 5 s whether the target is reached. Warming before that cancels the cooling, which then may set
    // the target back to the current temperature (race in the ninaAPI): the camera stays cold for minutes.
    await sleep(6000);
    await command('warm?minutes=0');
    // NINA warms up to 20 °C and then waits 20 s before it turns the cooler off.
    await until('shows the cooler off', () => camera(app)?.CoolerOn === false, 90000);
    return `${target} °C after ${(reached / 1000).toFixed(1)} s`;
  });
} else {
  console.log(`${now()} -     cooling: not tested, this camera has no cooler`);
}

await scenario('exposure started elsewhere shows up and ends', async (app) => {
  await open(app);
  await expose(4);
  const start = await until('shows exposing', () => camera(app)?.IsExposing === true);
  const end = Date.parse(camera(app).ExposureEndTime) - Date.now();
  if (Math.abs(end) > 6000) throw new Error(`the end of the exposure is ${end} ms away`);
  const done = await until('shows idle', () => camera(app)?.IsExposing === false, 15000);
  await idle();
  return `start after ${start} ms, end ${done} ms later`;
});

await scenario('S1 closed and opened again during an exposure', async (app) => {
  await open(app);
  await expose(10);
  await until('shows exposing', () => camera(app)?.IsExposing === true);
  const endTime = camera(app).ExposureEndTime;
  app.stop();
  await sleep(1500);
  await open(app);
  if (camera(app)?.IsExposing !== true) throw new Error('the reopened app does not show the running exposure');
  if (camera(app).ExposureEndTime !== endTime) throw new Error(`other end: ${endTime}, now ${camera(app).ExposureEndTime}`);
  await until('shows idle', () => camera(app)?.IsExposing === false, 20000);
  await idle();
});

await scenario('S2 exposure ends while the app is closed', async (app) => {
  await open(app);
  await expose(3);
  await until('shows exposing', () => camera(app)?.IsExposing === true);
  app.stop();
  await idle();
  await open(app);
  await until('shows idle', () => camera(app)?.IsExposing === false);
});

await scenario('exposure aborted while the app is closed', async (app) => {
  await open(app);
  await expose(20);
  await until('shows exposing', () => camera(app)?.IsExposing === true);
  app.stop();
  await command('abort-exposure');
  await open(app);
  await until('shows idle', () => camera(app)?.IsExposing === false);
  await idle();
});

await scenario('S4 two apps show the same during an exposure', async (app) => {
  const second = new V3Client(address);
  try {
    await Promise.all([open(app), open(second)]);
    await expose(3);
    await until('both show exposing', () => camera(app)?.IsExposing && camera(second)?.IsExposing);
    await until('both show idle', () => !camera(app)?.IsExposing && !camera(second)?.IsExposing, 15000);
    await idle();
    await agree(second);
  } finally {
    second.stop();
  }
});

await scenario('S4 opened and closed 20 times quickly', async (app) => {
  for (let i = 0; i < 20; i++) {
    await open(app);
    app.stop();
  }
  await open(app);
});

await scenario('S6 network silent during an exposure that ends meanwhile', async () => {
  const tunnel = await openTunnel();
  const app = new V3Client(tunnel.address);
  try {
    await open(app);
    await expose(4);
    await until('shows exposing', () => camera(app)?.IsExposing === true);
    tunnel.freeze(true);
    const noticed = await until('app notices the silence', () => !app.live, SILENCE_MS + 2000);
    tunnel.freeze(false);
    await idle();
    await until('app is live again', () => app.live, 20000);
    await until('shows idle', () => camera(app)?.IsExposing === false);
    await agree(app);
    if (app.problems.length) throw new Error(app.problems.join('; '));
    return `noticed after ${(noticed / 1000).toFixed(1)} s`;
  } finally {
    app.stop();
    tunnel.close();
  }
});

if (simulator) {
  const sim = async (path, body) => {
    const response = await fetch(`${simulator}/sim/${path}`, body && { method: 'POST', body: JSON.stringify(body) });
    if (!response.ok) throw new Error(`${path}: ${await response.text()}`);
    return response.json();
  };

  await scenario('S2 temperature changes by itself while the app is closed', async (app) => {
    await open(app);
    app.stop();
    await sim('set', { temperature: 3, ambient: 3 });
    await open(app);
    await until('shows 3 °C', () => camera(app)?.Temperature === 3);
    await agree(app);
    await sim('reset', {});
  });

  await scenario('S6 one exposure is started exactly once, although the app connects anew', async (app) => {
    const started = async () => (await sim('state')).calls['PUT startexposure'] ?? 0;
    const count = await started();
    await open(app);
    await expose(5);
    for (let i = 0; i < 3; i++) {
      app.stop();
      await sleep(300);
      await open(app);
    }
    await idle();
    await until('shows idle', () => camera(app)?.IsExposing === false);
    const times = (await started()) - count;
    if (times !== 1) throw new Error(`the camera was told ${times} times`);
  });

  await scenario('S7 temperature cannot be read any more', async (app) => {
    await open(app);
    await sim('fail', { member: 'ccdtemperature', times: 'always', errorMessage: 'sensor gone' });
    await sleep(5000);
    await agree(app);
    await sim('reset', {});
  });

  await scenario('S7 cable pulled during an exposure and plugged in again', async (app) => {
    await open(app);
    await expose(30);
    await until('shows exposing', () => camera(app)?.IsExposing === true);
    await sim('unplug', {});
    const gone = await until('NINA gives the camera up', async () => !(await cameraInfo()).Connected, 60000);
    await until('shows disconnected', () => camera(app)?.Connected === false);
    await agree(app);
    await sim('plug', {});
    await command('connect');
    await until('shows connected', () => camera(app)?.Connected === true, 20000);
    await until('shows idle', () => camera(app)?.IsExposing === false, 15000);
    return `NINA noticed after ${(gone / 1000).toFixed(1)} s`;
  });
  await sim('plug', {});
  await sim('reset', {});
}

if (!wasConnected) await command('disconnect');
const wrong = results.filter((result) => !result).length;
console.log(wrong ? `RESULT: ${wrong} of ${results.length} wrong` : `RESULT: all ${results.length} right`);
await exit(wrong ? 1 : 0);
