// Checks the one address (/api/nina, /ws/nina) and manual slewing (/ws/mount) of the v3 contract against a running rig.
// MOVES THE MOUNT: it only accepts a simulator, which has to be connected. Leaves it unparked and standing.
//
//   node tools/v3-mount-check.mjs <host> <part,part…> [pluginPort=5000]
//
// Parts: address, steer, stop, others, lost.
import { V3Client, exit, getJson, sleep } from './v3-client.mjs';

const [host, wanted, port = '5000'] = process.argv.slice(2);
if (!wanted) {
  console.error('usage: node tools/v3-mount-check.mjs <host> <address,steer,stop,others,lost> [pluginPort]');
  await exit(2);
}
const address = `${host}:${port}`;
let failed = 0;
function check(name, ok, detail = '') {
  if (!ok) failed++;
  console.log(`${ok ? 'ok      ' : 'WRONG   '} ${name}${detail === '' ? '' : `: ${detail}`}`);
}
const text = (value) => JSON.stringify(value);
async function until(condition, seconds = 15) {
  for (let i = 0; i < seconds * 20; i++) {
    const result = await condition();
    if (result) return result;
    await sleep(50);
  }
  return null;
}
const nina = async (path) => {
  const response = await fetch(`http://${address}/api/nina/${path}`, { signal: AbortSignal.timeout(120000) });
  return { status: response.status, ...(await response.json().catch(() => ({}))) };
};
const { capabilities } = await getJson(`http://${address}/api/v3/info`);
const client = new V3Client(address);
const mount = () => client.live?.topics.mount ?? {};

/** One who steers, as the app does it: hold every 800 ms. */
class Hand {
  static all = [];
  states = [];
  errors = [];
  press = 0;
  async connect() {
    Hand.all.push(this);
    this.socket = new WebSocket(`ws://${address}/ws/mount`);
    this.socket.onmessage = ({ data }) => {
      const message = JSON.parse(data);
      (message.type === 'error' ? this.errors : this.states).push({ at: Date.now(), ...message });
    };
    await until(() => this.states.length > 0, 5);
    return this;
  }
  get state() {
    return this.states.at(-1);
  }
  send(message) {
    this.socket.send(text(message));
  }
  move(direction, hold = true) {
    clearInterval(this.holding);
    const press = ++this.press;
    this.send({ type: 'move', press, direction, ...(capabilities.manualSlewRate && { rate: 2 }) });
    if (hold) this.holding = setInterval(() => this.send({ type: 'hold', press }), 800);
    return press;
  }
  release() {
    clearInterval(this.holding);
    this.send({ type: 'release', press: this.press });
  }
  stop() {
    clearInterval(this.holding);
    this.send({ type: 'stop', press: this.press });
  }
  leave() {
    clearInterval(this.holding);
    this.socket.close();
  }
  error = (from) => this.errors.slice(from).map(({ code }) => code).join(' ');
}
const position = async () => {
  const { Response: info } = await nina('equipment/mount/info');
  return { ra: info.RightAscension, dec: info.Declination, slewing: info.Slewing, parked: info.AtPark, home: info.AtHome, tracking: info.TrackingEnabled };
};
/** Degrees between two looks, along both axes. */
const moved = (a, b) => ({ ra: ((b.ra - a.ra) * 15 + 540) % 360 - 180, dec: b.dec - a.dec });
const size = ({ ra, dec }) => Math.hypot(ra, dec);
const round = (value) => text(Object.fromEntries(Object.entries(value).map(([key, number]) => [key, typeof number === 'number' ? Math.round(number * 1000) / 1000 : number])));
async function stands() {
  await sleep(2500);
  const a = await position();
  await sleep(2500);
  return size(moved(a, await position())) < 0.05;
}
const steering = () => Hand.all.some(({ state }) => state?.state === 'moving');
/** A target the mount needs a while to get to. */
async function slewAway() {
  // What the state still says about the movement before would pass for this one
  if (!steering()) await until(() => !mount().Slewing, 8);
  const from = await position();
  const dec = from.dec > 20 ? 0 : 60;
  const ra = ((from.ra + 3) % 24) * 15;
  nina(`equipment/mount/slew?ra=${ra}&dec=${dec}&waitForResult=true`).catch(() => {});
  await until(() => mount().Slewing, 8);
  return { ra: ra / 15, dec };
}
const isAt = async (target) => size(moved(target, await position())) < 1;
async function ready() {
  if ((await position()).parked) await nina('equipment/mount/unpark');
  await until(async () => !(await position()).parked, 15);
  await nina('equipment/mount/tracking?mode=0');
  if (Math.abs((await position()).dec) > 80) {
    await nina(`equipment/mount/slew?ra=${(((await position()).ra + 1) % 24) * 15}&dec=40&waitForResult=true`);
  }
  await until(async () => !(await position()).slewing, 90);
  await sleep(1500);
}

async function checkAddress() {
  const direct = `http://${host}:${await getJson(`http://${address}/api/get-api-port`)}/v2/api`;
  for (const path of ['version', 'equipment/camera/info', 'equipment/filterwheel/info', 'profile/show?active=true', 'nothing/here']) {
    const [a, b] = await Promise.all([fetch(`${direct}/${path}`), fetch(`http://${address}/api/nina/${path}`)]);
    const [one, two] = [await a.text(), await b.text()];
    const names = (value) => {
      try {
        return Object.keys(JSON.parse(value).Response ?? {}).join();
      } catch {
        return value;
      }
    };
    check(`address: ${path}`, a.status === b.status && names(one) === names(two) && a.headers.get('content-type') === b.headers.get('content-type'), `${b.status}, ${two.length} bytes`);
  }
  const from = Date.now();
  await Promise.all([...Array(5)].map(() => nina('equipment/focuser/info')));
  check('address: five at once', Date.now() - from < 3000, `${Date.now() - from} ms`);
  const messages = [];
  const socket = new WebSocket(`ws://${address}/ws/nina/socket`);
  socket.onmessage = ({ data }) => messages.push(data);
  check('address: the event socket opens', await until(() => socket.readyState === 1, 10));
  await nina('equipment/filterwheel/change-filter?filterId=0');
  await sleep(1500);
  const { Response: wheel } = await nina('equipment/filterwheel/info');
  const other = wheel.AvailableFilters?.find(({ Id }) => Id !== wheel.SelectedFilter?.Id);
  await nina(`equipment/filterwheel/change-filter?filterId=${other?.Id}`);
  check('address: its events arrive', await until(() => messages.some((message) => /FILTERWHEEL/.test(message)), 20), `${messages.length} messages`);
  socket.close();
  const tppa = new WebSocket(`ws://${address}/ws/nina/tppa`);
  check('address: the TPPA socket opens', await until(() => tppa.readyState === 1, 10));
  tppa.close();
}

async function checkSteer() {
  const hand = await new Hand().connect();
  check('steer: idle to begin with', hand.state?.state === 'idle', text(hand.state));
  const ways = {};
  for (const direction of ['north', 'south', 'east', 'west']) {
    const a = await position();
    hand.move(direction);
    await sleep(3200);
    const during = hand.state;
    hand.release();
    const from = Date.now();
    await until(() => hand.state.state === 'idle', 20);
    const took = Date.now() - from;
    await sleep(1500);
    ways[direction] = moved(a, await position());
    check(`steer: ${direction}`, during.state === 'moving' && during.yours && size(ways[direction]) > 0.02 && (await stands()), `${round(ways[direction])}, stood after ${took} ms`);
  }
  check('steer: north and south are opposite', ways.north.dec * ways.south.dec < 0, `${round(ways.north)} ${round(ways.south)}`);
  check('steer: east and west are opposite', ways.east.ra * ways.west.ra < 0, `${round(ways.east)} ${round(ways.west)}`);
  hand.move('north');
  await sleep(1500);
  hand.move('west');
  await sleep(1500);
  check('steer: a new direction takes over', hand.state.state === 'moving' && hand.state.direction === 'west', text(hand.state));
  hand.release();
  check('steer: it stands', await stands());
  hand.move('south', false);
  await sleep(3500);
  check('steer: without hold it ends', hand.error() === 'mount.holdTimeout' && (await stands()), hand.error());
  const errors = hand.errors.length;
  hand.send({ type: 'move', press: ++hand.press, direction: 'up' });
  await sleep(300);
  check('steer: nonsense is refused', hand.error(errors) === 'request.invalid', hand.error(errors));
  hand.leave();
}

async function checkStop() {
  const hand = await new Hand().connect();
  hand.move('north');
  await sleep(1500);
  hand.stop();
  check('stop: during a press', (await stands()) && hand.state.state === 'idle', text(hand.state));

  let target = await slewAway();
  const errors = hand.errors.length;
  hand.move('north');
  await sleep(500);
  check('stop: no steering into a slew', hand.error(errors) === 'mount.slewing', hand.error(errors));
  const from = Date.now();
  hand.stop();
  await until(async () => !(await position()).slewing, 10);
  check('stop: a slew', !(await isAt(target)) && (await stands()), `${Date.now() - from} ms`);

  target = await slewAway();
  hand.stop();
  await sleep(400);
  target = await slewAway();
  check('stop: a slew right after it is not touched', await until(() => isAt(target), 90), round(await position()));
  const { tracking } = await position();
  hand.stop();
  await sleep(2500);
  console.log(`         a stop while it stands: tracking ${tracking} before, ${(await position()).tracking} after`);

  await until(() => !mount().Slewing, 8);
  nina('equipment/mount/park').catch(() => {});
  await until(() => mount().Slewing, 8);
  hand.stop();
  await sleep(4000);
  const after = await position();
  check('stop: a park', !after.slewing, round(after));
  if (after.parked) await ready();
  hand.leave();
}

/** What NINA begins right after a press must run to its end. */
async function checkOthers() {
  const [hand, other] = [await new Hand().connect(), await new Hand().connect()];
  hand.move('north');
  await sleep(1200);
  other.move('west');
  await sleep(400);
  check('others: one steers', other.error() === 'mount.busy' && other.state.yours !== true && other.state.state === 'moving', `${other.error()} ${text(other.state)}`);
  other.stop();
  await sleep(400);
  check('others: everybody may stop', hand.state.state !== 'moving' && (await stands()), text(hand.state));

  for (const direction of ['west', 'north']) {
    hand.move(direction);
    await sleep(1500);
    hand.release();
    const target = await slewAway();
    check(`others: a slew right after steering ${direction}`, await until(() => isAt(target), 90), round(await position()));
  }
  await until(async () => !(await position()).slewing, 30);
  const errors = hand.errors.length;
  hand.move('south');
  await sleep(1500);
  check('others: steering after the slew', hand.state.state === 'moving', hand.error(errors));
  const target = await slewAway();
  await sleep(1500);
  if (hand.state.state === 'moving') {
    // NINA itself waits for the end of a press if the driver reports it as a slew, as INDI does
    const { dec } = await position();
    await sleep(1500);
    check('others: a slew waits for the end of the press', (await position()).dec < dec, 'released now');
    hand.release();
  } else {
    clearInterval(hand.holding);
    check('others: a slew ends the press', /mount\.slewing/.test(hand.error(errors)), hand.error(errors));
  }
  check('others: and gets there', await until(() => isAt(target), 90), round(await position()));

  hand.move('west');
  await sleep(1500);
  hand.release();
  const home = await nina('equipment/mount/home');
  if (home.Success) {
    check('others: a way home right after steering', await until(async () => (await position()).home, 90), round(await position()));
    const from = hand.errors.length;
    await nina('equipment/mount/home');
    await sleep(500);
    hand.move('south');
    await sleep(600);
    const refused = hand.error(from);
    hand.release();
    await sleep(17000);
    const before = await position();
    hand.move('south');
    await sleep(2500);
    hand.release();
    await sleep(1500);
    check('others: steering works again after a home at home', size(moved(before, await position())) > 0.02, `refused before with "${refused}"`);
  } else console.log(`         no way home: ${home.Error}`);
  await ready();
  hand.move('east');
  await sleep(1500);
  hand.release();
  await nina('equipment/mount/park');
  check('others: a park right after steering', await until(async () => (await position()).parked, 90), round(await position()));
  const from = hand.errors.length;
  hand.move('north');
  await sleep(500);
  hand.release();
  check('others: a parked mount is not steered', hand.error(from) === 'mount.parked', hand.error(from));
  await ready();
  const all = [...hand.errors, ...other.errors].map(({ code }) => code);
  check('others: every stop was confirmed', !all.includes('mount.stopNotConfirmed'), all.join(' '));
  hand.leave();
  other.leave();
}

async function checkLost() {
  const watcher = await new Hand().connect();
  const hand = await new Hand().connect();
  hand.move('north');
  await sleep(1500);
  hand.leave();
  check('lost: the end of the connection stops', (await until(() => watcher.state.state !== 'moving', 5)) && (await stands()), text(watcher.state));

  const again = await new Hand().connect();
  again.move('west');
  await sleep(1500);
  await nina('equipment/mount/disconnect');
  await sleep(1000);
  clearInterval(again.holding);
  check('lost: a mount that is disconnected ends the press', /mount\.notConnected/.test(again.error()), again.error());
  await nina('equipment/mount/connect');
  await until(async () => (await nina('equipment/mount/info')).Response?.Connected, 60);
  await sleep(3000);
  check('lost: it stands after the reconnect', await stands(), again.error());
  await ready();
  const target = await slewAway();
  check('lost: a slew after it gets there', await until(() => isAt(target), 90), round(await position()));
  again.leave();
  watcher.leave();
}

client.start();
if (!(await until(() => mount().Connected !== undefined)) || !capabilities.ninaApi || !capabilities.manualSlew) {
  console.error(`no v3 state, or not the capabilities: ${text(capabilities)}`);
  await exit(2);
}
if (!mount().Connected || !/simulat/i.test(`${mount().Name} ${mount().DisplayName} ${mount().Description}`)) {
  console.error(`no simulator is connected as mount: "${mount().Name}"`);
  await exit(2);
}
if ((await nina('sequence/state').catch(() => ({}))).Response && client.live.topics.sequence?.running) {
  console.error('a sequence is running');
  await exit(2);
}
const parts = { address: checkAddress, steer: checkSteer, stop: checkStop, others: checkOthers, lost: checkLost };
for (const name of wanted.split(',')) {
  if (name !== 'address') await ready();
  await parts[name]().catch((error) => check(`${name}: ran to its end`, false, error.stack));
}
client.stop();
console.log(failed === 0 ? 'RESULT: everything as expected' : `RESULT: ${failed} wrong`);
await exit(failed === 0 ? 0 : 1);
