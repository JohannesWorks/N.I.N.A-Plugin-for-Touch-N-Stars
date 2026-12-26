// Checks the device commands and jobs of the v3 contract against a running NINA or PINS.
// MOVES AND SWITCHES EVERYTHING: it refuses to start unless every connected device is a simulator.
// Leaves the devices connected; the dome ends closed.
//
//   node tools/v3-devices-check.mjs <host> <part,part…> [dev=id …]
//
// Parts: connect, focuser, filterwheel, rotator, dome, roof, switch, autofocus, others, night. What concerns the dome needs the slow one of alpaca-sim.
// `connect` needs the ids of the devices to connect, the others only devices that are connected.
// Exit code 0: everything as expected. 1: something differs. 2: not started.
import { V3Client, exit, getJson, sleep } from './v3-client.mjs';

const [host, wanted, ...pairs] = process.argv.slice(2);
if (!host || !wanted) {
  console.error('usage: node tools/v3-devices-check.mjs <host> <part,part…> [dev=id …]');
  process.exit(2);
}
const address = `${host}:5000`;
const ids = Object.fromEntries(pairs.map((pair) => [pair.slice(0, pair.indexOf('=')), pair.slice(pair.indexOf('=') + 1)]));
const ninaApi = `http://${host}:${await getJson(`http://${address}/api/get-api-port`)}/v2/api`;

let failed = 0;
function check(name, ok, detail = '') {
  if (!ok) failed++;
  console.log(`${ok ? 'ok      ' : 'WRONG   '} ${name}${detail === '' ? '' : `: ${detail}`}`);
}

let requests = 0;
async function call(method, path, body = {}, requestId = `check-${Date.now()}-${++requests}`) {
  const response = await fetch(`http://${address}/api/v3/${path}`, {
    method,
    signal: AbortSignal.timeout(30000),
    ...(method === 'GET' ? {} : { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ requestId, ...body }) }),
  });
  return { status: response.status, ...(await response.json().catch(() => ({}))) };
}
const post = (path, body) => call('POST', path, body);
const put = (path, body) => call('PUT', path, body);
const cancel = (id) => call('DELETE', `jobs/${id}`);
const old = async (path) => (await fetch(`${ninaApi}/${path}`, { signal: AbortSignal.timeout(60000) })).json();
const text = (value) => JSON.stringify(value);

const client = new V3Client(address);
const topic = (name) => client.live?.topics[name];
async function until(condition, seconds = 15) {
  for (let i = 0; i < seconds * 20; i++) {
    const result = await condition();
    if (result) return result;
    await sleep(50);
  }
  return null;
}
const job = (id) => topic('jobs')?.find((entry) => entry.id === id);
/** The end of a job as text, such as "succeeded" or "failed dome.notReached". */
async function ending(started, seconds = 60) {
  if (!started.jobId) return `${started.status} ${started.code ?? ''}`.trim();
  const ended = await until(() => job(started.jobId)?.state !== 'running' && job(started.jobId), seconds);
  if (!ended) return `${job(started.jobId)?.state ?? 'unknown'} after ${seconds} s`;
  return [ended.state, ended.error?.code].filter(Boolean).join(' ');
}
const outcome = (id) => job(id);
async function expectEnd(name, started, expected, seconds) {
  const end = await ending(started, seconds);
  check(name, end === expected, end === expected ? text(outcome(started.jobId)?.result ?? '') : `${end} instead of ${expected}; ${text(outcome(started.jobId) ?? started)}`);
}
const expectRefusal = (name, answer, code) =>
  check(name, answer.code === code && answer.status >= 400, answer.code === code ? answer.status : text(answer));

async function checkConnect() {
  for (const [device, id] of Object.entries(ids)) {
    if (topic(device).Connected) await expectEnd(`${device}: disconnect`, await post(`${device}/disconnect`), 'succeeded');
  }
  for (const [device, id] of Object.entries(ids)) {
    await expectEnd(`${device}: rescan`, await post(`${device}/rescan`), 'succeeded', 90);
    const { devices } = await call('GET', `${device}/devices`);
    check(`${device}: in the list`, devices?.some(({ Id }) => Id === id), `${devices?.length} devices`);
  }
  expectRefusal('unknown device', await post(`${Object.keys(ids)[0]}/connect`, { deviceId: 'not-there' }), `${Object.keys(ids)[0]}.noSuchDevice`);
  // All at once, while the state is read
  const started = await Promise.all(Object.entries(ids).map(async ([device, deviceId]) => [device, await post(`${device}/connect`, { deviceId })]));
  let slowest = 0;
  for (let i = 0; i < 8; i++) {
    const from = Date.now();
    await getJson(`http://${address}/api/v3/state`);
    slowest = Math.max(slowest, Date.now() - from);
    await sleep(100);
  }
  check('state answers while everything connects', slowest < 1500, `${slowest} ms at most`);
  for (const [device, answer] of started) {
    await expectEnd(`${device}: connect`, answer, 'succeeded', 90);
    check(`${device}: topic says connected`, await until(() => topic(device).Connected, 5));
    expectRefusal(`${device}: connect again`, await post(`${device}/connect`, { deviceId: ids[device] }), `${device}.alreadyConnected`);
  }
  const [device] = Object.keys(ids);
  await expectEnd(`${device}: disconnect`, await post(`${device}/disconnect`), 'succeeded');
  await expectEnd(`${device}: connect the one of the profile`, await post(`${device}/connect`), 'succeeded', 90);
}

async function checkFocuser() {
  const from = topic('focuser').Position;
  const near = from >= 1000 ? from - 100 : from + 100;
  const far = from >= 1000 ? 0 : from + 20000;
  await expectEnd('focuser: move', await post('focuser/move', { position: near }), 'succeeded');
  check('focuser: topic has the position', await until(() => topic('focuser').Position === near, 4), topic('focuser').Position);
  const id = `twice-${Date.now()}`;
  const [one, two] = [await call('POST', 'focuser/move', { position: near + 10 }, id), await call('POST', 'focuser/move', { position: near + 10 }, id)];
  check('focuser: the same request runs once', one.jobId && one.jobId === two.jobId, `${one.jobId} ${two.jobId}`);
  await ending(one);
  const replaced = await post('focuser/move', { position: far });
  await sleep(500);
  const next = await post('focuser/move', { position: near });
  await expectEnd('focuser: a new target replaces the running move', replaced, 'canceled');
  await expectEnd('focuser: and is reached', next, 'succeeded', 90);
  const stopped = await post('focuser/move', { position: far });
  await sleep(500);
  const stop = await post('focuser/stop');
  check('focuser: stop', stop.status === 200, text(stop));
  await expectEnd('focuser: the move is over', stopped, 'canceled');
  // The position in the topic is as old as NINA's last poll
  await sleep(2500);
  const [a, b] = [topic('focuser').Position, (await sleep(3000), topic('focuser').Position)];
  check('focuser: it stands', a === b, `${a} ${b}`);
  old(`equipment/focuser/move?position=${far}`).catch(() => {});
  await until(() => topic('focuser').IsMoving, 4);
  const foreign = await post('focuser/stop');
  await sleep(3000);
  const c = topic('focuser').Position;
  await sleep(2500);
  // It went on if it still moves, or if it got to the target after all
  const moves = c !== topic('focuser').Position || Math.abs(c - far) < 10;
  check('focuser: stop of a foreign move tells the truth', moves ? foreign.code === 'focuser.busy' : foreign.status === 200, `moves ${moves}, ${text(foreign)}`);
  await old('equipment/focuser/stop-move').catch(() => {});
  await sleep(1500);
  await expectEnd('focuser: back', await post('focuser/move', { position: from }), 'succeeded', 120);
  expectRefusal('focuser: nonsense', await post('focuser/move', { position: -5 }), 'request.invalid');
}

async function checkFilterWheel() {
  const { AvailableFilters: filters, SelectedFilter: selected } = topic('filterwheel');
  const target = filters.find(({ Id }) => Id !== selected?.Id);
  await expectEnd('filterwheel: change', await post('filterwheel/change-filter', { filter: target.Id }), 'succeeded', 90);
  check('filterwheel: topic has the filter', await until(() => topic('filterwheel').SelectedFilter?.Id === target.Id, 5), topic('filterwheel').SelectedFilter?.Name);
  const others = filters.filter(({ Id }) => Id !== target.Id).slice(0, 2);
  const first = await post('filterwheel/change-filter', { filter: others[0].Id });
  await sleep(200);
  const second = await post('filterwheel/change-filter', { filter: others.at(-1).Id });
  check('filterwheel: the first of two quick choices', /^(canceled|succeeded)$/.test(await ending(first, 90)), await ending(first));
  await expectEnd('filterwheel: the second of two quick choices', second, 'succeeded', 90);
  check('filterwheel: the last choice counts', await until(() => topic('filterwheel').SelectedFilter?.Id === others.at(-1).Id, 5), topic('filterwheel').SelectedFilter?.Name);
  expectRefusal('filterwheel: unknown filter', await post('filterwheel/change-filter', { filter: 999 }), 'filterwheel.noSuchFilter');
  const added = await post('filterwheel/add-filter');
  check('filterwheel: add', added.status === 200 && (await until(() => topic('filterwheel').AvailableFilters.length === filters.length + 1, 5)), text(added));
  const removed = await post('filterwheel/remove-filter', { filter: added.filter });
  check('filterwheel: remove', removed.status === 200 && (await until(() => topic('filterwheel').AvailableFilters.length === filters.length, 5)), text(removed));
  if (selected) await expectEnd('filterwheel: back', await post('filterwheel/change-filter', { filter: selected.Id }), 'succeeded', 90);
}

async function checkRotator() {
  const from = topic('rotator').MechanicalPosition;
  const target = (from + 20) % 360;
  await expectEnd('rotator: move', await post('rotator/move-mechanical', { position: target }), 'succeeded', 90);
  const first = await post('rotator/move-mechanical', { position: (target + 150) % 360 });
  await sleep(700);
  const second = await post('rotator/move-mechanical', { position: target });
  await expectEnd('rotator: a new target replaces the running move', first, 'canceled');
  await expectEnd('rotator: and is reached', second, 'succeeded', 120);
  const stopped = await post('rotator/move-mechanical', { position: (target + 150) % 360 });
  await sleep(700);
  const stop = await post('rotator/stop');
  check('rotator: stop', stop.status === 200, text(stop));
  await ending(stopped);
  await sleep(1500);
  const a = topic('rotator').MechanicalPosition;
  await sleep(2500);
  check('rotator: it stands', a === topic('rotator').MechanicalPosition, `${a} ${topic('rotator').MechanicalPosition}, job ${job(stopped.jobId)?.state}`);
  if (!topic('rotator').Synced) expectRefusal('rotator: not synced', await post('rotator/move', { position: 10 }), 'rotator.notSynced');
  if (topic('rotator').CanReverse) {
    const { Reverse: before } = topic('rotator');
    const turned = await put('rotator/reverse', { enabled: !before });
    check('rotator: reverse', turned.status === 200 && (await until(() => topic('rotator').Reverse === !before, 5)), text(turned));
    await put('rotator/reverse', { enabled: before });
  }
  await expectEnd('rotator: back', await post('rotator/move-mechanical', { position: from }), 'succeeded', 120);
}

const shutter = () => topic('dome').ShutterStatus;
const closing = () => until(() => shutter() === 'ShutterClosing', 6);
async function checkDome() {
  await expectEnd('dome: close to begin with', await post('dome/close'), 'succeeded', 120);
  await expectEnd('dome: open', await post('dome/open'), 'succeeded', 120);
  check('dome: topic says open', await until(() => shutter() === 'ShutterOpen', 5), shutter());
  await expectEnd('dome: slew', await post('dome/slew', { azimuth: 80 }), 'succeeded', 120);

  const close = await post('dome/close');
  check('dome: it closes', await closing(), shutter());
  expectRefusal('dome: slew while closing', await post('dome/slew', { azimuth: 200 }), 'dome.shutterClosing');
  expectRefusal('dome: home while closing', await post('dome/home'), 'dome.shutterClosing');
  const reopened = await post('dome/open');
  check('dome: open while closing', reopened.status === 409, text(reopened));
  expectRefusal('dome: following off while closing', await put('dome/following', { enabled: false }), 'dome.shutterClosing');
  expectRefusal('dome: cancel the closing', await cancel(close.jobId), 'dome.shutterClosing');
  await expectEnd('dome: the closing got through', close, 'succeeded', 120);
  check('dome: topic says closed', await until(() => shutter() === 'ShutterClosed', 5), shutter());

  const open = await post('dome/open');
  await sleep(300);
  const second = await post('dome/close');
  const [first, last] = [await ending(open, 120), await ending(second, 120)];
  await until(() => !/ing$/.test(shutter()), 30);
  await sleep(2500);
  check('dome: closed right after opening', last === 'succeeded' && shutter() === 'ShutterClosed', `open ${first}, close ${last}, ${shutter()}`);

  await expectEnd('dome: open again', await post('dome/open'), 'succeeded', 120);
  const park = await post('dome/park');
  await sleep(700);
  const during = [await cancel(park.jobId), await post('dome/home'), await post('dome/open')];
  check('dome: nothing ends a park', during.every(({ status }) => status === 409), during.map(({ code }) => code).join(' '));
  await expectEnd('dome: park', park, 'succeeded', 180);
  await sleep(2500);
  console.log(`         after the park: ${shutter()}, AtPark ${topic('dome').AtPark}`);

  await expectEnd('dome: open once more', await post('dome/open'), 'succeeded', 120);
  for (const [name, start] of [
    ['slew', () => post('dome/slew', { azimuth: 260 })],
    ['home', () => post('dome/home')],
    ['closing', () => post('dome/close')],
  ]) {
    const running = await start();
    await sleep(1200);
    const from = Date.now();
    const stop = await post('dome/stop');
    check(`dome: stop during ${name}`, stop.status === 200, `${Date.now() - from} ms, job ${await ending(running, 30)}`);
    await sleep(2500);
    const a = topic('dome');
    await sleep(3000);
    check(`dome: it stands after ${name}`, !topic('dome').Slewing && a.Azimuth === topic('dome').Azimuth && !/ing$/.test(shutter()), `${a.Azimuth} ${topic('dome').Azimuth} ${shutter()}`);
  }
  const slew = await post('dome/slew', { azimuth: (Number(topic('dome').Azimuth) + 170) % 360 });
  await sleep(1200);
  check('dome: cancel a slew', (await cancel(slew.jobId)).status < 300);
  await expectEnd('dome: the slew is canceled', slew, 'canceled');
  await expectEnd('dome: close at the end', await post('dome/close'), 'succeeded', 120);
  await sleep(1500);
  check('dome: closed at the end', shutter() === 'ShutterClosed', shutter());
}

/** Close right after something that NINA begins with an abort. Only a dome with a slow shutter shows whether the roof stays half open. */
async function checkRoof() {
  for (const [name, wait] of [['home', 300], ['home', 1500], ['park', 300], ['park', 1500]]) {
    await expectEnd(`roof: open before ${name}`, await post('dome/open'), 'succeeded', 120);
    await expectEnd('roof: turn away', await post('dome/slew', { azimuth: 200 }), 'succeeded', 120);
    const first = await post(`dome/${name}`);
    await sleep(wait);
    const close = await post('dome/close');
    const [one, two] = [await ending(first, 120), await ending(close, 120)];
    const closed = await until(() => shutter() === 'ShutterClosed', 5);
    check(`roof: close ${wait} ms after ${name}`, two === 'succeeded' && closed, `${name} ${one}, close ${two}, ${shutter()}`);
    if (!closed) await expectEnd('roof: close again', await post('dome/close'), 'succeeded', 120);
  }
  for (const wait of [0, 500]) {
    await expectEnd('roof: open before a stop', await post('dome/open'), 'succeeded', 120);
    const stopped = await post('dome/close');
    await sleep(2000);
    const stop = await post('dome/stop');
    await sleep(wait);
    const close = await post('dome/close');
    const [one, two] = [await ending(stopped, 120), await ending(close, 120)];
    check(`roof: close ${wait} ms after a stop`, stop.status === 200 && two === 'succeeded' && (await until(() => shutter() === 'ShutterClosed', 5)), `first ${one}, second ${two}, ${shutter()}`);
  }
  const open = await post('dome/open');
  await sleep(1500);
  expectRefusal('roof: home while opening', await post('dome/home'), 'dome.busy');
  await expectEnd('roof: the opening got through', open, 'succeeded', 120);
  await expectEnd('roof: close at the end', await post('dome/close'), 'succeeded', 120);
  const isClosed = () => until(() => shutter() === 'ShutterClosed', 8);
  // An opening that is ended at once: the dome still says that it is closed
  for (const wait of [0, 300, 1500]) {
    const opening = await post('dome/open');
    await sleep(wait);
    const closing = await ending(await post('dome/close'), 150);
    check(`roof: close ${wait} ms after an opening`, closing === 'succeeded' && (await isClosed()), `open ${await ending(opening)}, close ${closing}, ${shutter()}`);
  }
  // From an error an ASCOM dome closes completely before it opens
  await post('dome/open');
  await sleep(4000);
  await post('dome/stop');
  await until(() => !/Opening/.test(shutter()), 8);
  const stood = shutter();
  const again = await post('dome/open');
  await sleep(2500);
  const during = shutter();
  const over = await ending(await post('dome/close'), 150);
  check('roof: close during an opening from halfway', over === 'succeeded' && (await isClosed()), `stood ${stood}, then ${during}, open ${await ending(again)}, close ${over}, ${shutter()}`);
  // An opening that waits for a home
  await expectEnd('roof: turn away', await post('dome/slew', { azimuth: 200 }), 'succeeded', 120);
  let home = await post('dome/home');
  await expectEnd('roof: open during a home', await post('dome/open'), 'succeeded', 150);
  await ending(home, 120);
  await expectEnd('roof: turn away', await post('dome/slew', { azimuth: 200 }), 'succeeded', 120);
  home = await post('dome/home');
  const waiting = await post('dome/open');
  await expectEnd('roof: close while an opening waits', await post('dome/close'), 'succeeded', 150);
  await expectEnd('roof: the waiting opening is over', waiting, 'canceled');
  await sleep(6000);
  check('roof: and stays closed', shutter() === 'ShutterClosed', shutter());
}

async function checkSwitch() {
  const all = topic('switch').WritableSwitches ?? [];
  // Two that are not at their end
  const some = all.filter(({ Minimum, Maximum }) => Maximum > Minimum).slice(0, 2);
  const targets = some.map((one) => (one.Value === one.Maximum ? one.Minimum : one.Maximum));
  const jobs = await Promise.all(some.map(({ Id }, i) => put('switch/value', { id: Id, value: targets[i] })));
  for (const [i, started] of jobs.entries()) await expectEnd(`switch: ${some[i].Name} to ${targets[i]}`, started, 'succeeded');
  for (const [i, { Id, Value }] of some.entries()) await expectEnd(`switch: ${some[i].Name} back`, await put('switch/value', { id: Id, value: Value }), 'succeeded');
  if (some[0]) expectRefusal('switch: out of range', await put('switch/value', { id: some[0].Id, value: some[0].Maximum + 1000 }), 'switch.outOfRange');
  expectRefusal('switch: unknown', await put('switch/value', { id: 9999, value: 0 }), 'switch.noSuchSwitch');
}

async function checkAutofocus() {
  const from = topic('focuser').Position;
  const run = await post('focuser/autofocus');
  check('autofocus: topic says running', await until(() => topic('autofocus').running, 20));
  await sleep(3000);
  const refused = [await post('focuser/move', { position: from }), await post('filterwheel/change-filter', { filter: 0 }), await post('focuser/autofocus')];
  check('autofocus: the others are refused meanwhile', refused.every(({ code, status }) => status === 409 && /\.(busy|notConnected)$/.test(code)), refused.map(({ code }) => code).join(' '));
  await expectEnd('autofocus: to its end', run, 'succeeded', 240);
  check('autofocus: topic agrees', await until(() => topic('autofocus').lastRun?.result === 'succeeded' && Date.parse(topic('autofocus').lastRun.endedAt) > Date.parse(job(run.jobId).startedAt), 5), text(topic('autofocus').lastRun)?.slice(0, 160));

  const second = await post('focuser/autofocus');
  await until(() => topic('autofocus').running, 20);
  await sleep(6000);
  const from2 = Date.now();
  check('autofocus: cancel', (await cancel(second.jobId)).status < 300);
  await expectEnd('autofocus: is canceled', second, 'canceled', 180);
  const back = topic('focuser').Position;
  await sleep(3000);
  check('autofocus: over when the job is', !topic('focuser').IsMoving && back === topic('focuser').Position, `${Date.now() - from2 - 3000} ms, ${topic('focuser').Position} (began at ${from})`);
  check('autofocus: topic says canceled', topic('autofocus').lastRun?.result === 'canceled' && !topic('autofocus').running, topic('autofocus').lastRun?.result);

  await call('GET', '../autofocus/start');
  await until(() => topic('autofocus').running, 20);
  expectRefusal('autofocus: refused beside one of the old address', await post('focuser/autofocus'), 'focuser.busy');
  await call('GET', '../autofocus/stopp');
  await until(() => !topic('autofocus').running, 60);
}

/** What others do at the same time: NINA, the old addresses, a sequence, the shutdown at the end of the night. */
async function checkOthers() {
  const tns = async (method, path, body) => (await fetch(`http://${address}/api/${path}`, { method, ...(body && { body: JSON.stringify(body), headers: { 'Content-Type': 'application/json' } }) })).json();
  const from = topic('focuser').Position;

  await until(async () => !(await tns('GET', 'autofocus/info').catch(() => ({}))).autofocus_running && !topic('autofocus').running, 30);
  await sleep(3000);
  old('equipment/camera/capture?duration=8&save=false').catch(() => {});
  await until(() => topic('camera').IsExposing, 6);
  expectRefusal('others: autofocus during an exposure', await post('focuser/autofocus'), 'camera.busy');
  await until(() => !topic('camera').IsExposing, 20);
  await sleep(4000);

  const run = await post('focuser/autofocus');
  await until(() => topic('autofocus').running, 20);
  await sleep(3000);
  const sequence = await tns('POST', 'sequence/start', { skipValidation: true });
  check('others: no sequence starts during an autofocus', sequence.Success === false && /autofocus/i.test(text(sequence)), text(sequence).slice(0, 200));
  await tns('GET', 'autofocus/stopp');
  await expectEnd('others: the old stop ends the autofocus', run, 'canceled', 180);

  const move = await post('focuser/move', { position: from > 20000 ? 0 : from + 20000 });
  await sleep(1000);
  await old('equipment/focuser/disconnect');
  await expectEnd('others: a move without its focuser', move, 'failed focuser.notConnected', 30);
  await expectEnd('others: the focuser again', await post('focuser/connect'), 'succeeded', 60);
  await expectEnd('others: back', await post('focuser/move', { position: from }), 'succeeded', 120);

  if (topic('dome').Connected) {
    await expectEnd('others: dome open', await post('dome/open'), 'succeeded', 120);
    old('equipment/dome/close').catch(() => {});
    await closing();
    expectRefusal("others: dome slew during NINA's closing", await post('dome/slew', { azimuth: 200 }), 'dome.shutterClosing');
    expectRefusal("others: dome open during NINA's closing", await post('dome/open'), 'dome.shutterClosing');
    check("others: NINA's closing got through", await until(() => shutter() === 'ShutterClosed', 60), shutter());
  }
}

/** The shutdown at the end of the night ends an autofocus, closes and parks. Without disconnecting and warming up. */
async function checkNight() {
  await expectEnd('night: dome open', await post('dome/open'), 'succeeded', 120);
  const run = await post('focuser/autofocus');
  await until(() => topic('autofocus').running, 20);
  await sleep(4000);
  const url = `http://${address}/api/secure-observatory`;
  const body = JSON.stringify({ Park: true, CloseDome: true, CloseCover: false, WarmCamera: false, Disconnect: false });
  await fetch(url, { method: 'POST', body });
  await expectEnd('night: the autofocus is canceled', run, 'canceled', 200);
  const end = await until(async () => {
    const status = await getJson(url);
    return !/running/i.test(status.state ?? status.State) && status;
  }, 200);
  check('night: over', !!end, text(end)?.slice(0, 900));
  await sleep(1500);
  check('night: closed and parked', shutter() === 'ShutterClosed' && topic('mount').AtPark, `${shutter()}, mount parked ${topic('mount').AtPark}`);
  await sleep(3000);
  check('night: nothing works any more', !topic('autofocus').running && !topic('camera').IsExposing && topic('guider')?.State !== 'Guiding', topic('guider')?.State);
  await old('equipment/mount/unpark').catch(() => {});
}

client.start();
if (!(await until(() => topic('jobs')))) {
  console.error('no v3 state with jobs');
  await exit(2);
}
const devices = ['camera', 'mount', 'focuser', 'filterwheel', 'rotator', 'dome', 'switch', 'flatdevice', 'weather', 'safetymonitor'];
const real = devices.filter((name) => topic(name)?.Connected && !/simulat/i.test(`${topic(name).Name} ${topic(name).DisplayName} ${topic(name).Description}`));
if (real.length > 0) {
  console.error(`not a simulator: ${real.map((name) => `${name} "${topic(name).Name}"`).join(', ')}`);
  await exit(2);
}
const parts = {
  connect: checkConnect,
  focuser: checkFocuser,
  filterwheel: checkFilterWheel,
  rotator: checkRotator,
  dome: checkDome,
  roof: checkRoof,
  switch: checkSwitch,
  autofocus: checkAutofocus,
  others: checkOthers,
  night: checkNight,
};
for (const name of wanted.split(',')) {
  if (parts[name] && name !== 'connect' && !topic({ autofocus: 'focuser', others: 'focuser', night: 'dome', roof: 'dome' }[name] ?? name).Connected) {
    check(`${name}: connected`, false);
    continue;
  }
  await parts[name]().catch((error) => check(`${name}: ran to its end`, false, error.stack));
}
check('no job is left running', !topic('jobs').some(({ state }) => state === 'running'), text(topic('jobs').filter(({ state }) => state === 'running')));
check('no gap in the events', client.problems.length === 0, client.problems.join('; '));
client.stop();
console.log(failed === 0 ? 'RESULT: everything as expected' : `RESULT: ${failed} wrong`);
await exit(failed === 0 ? 0 : 1);
