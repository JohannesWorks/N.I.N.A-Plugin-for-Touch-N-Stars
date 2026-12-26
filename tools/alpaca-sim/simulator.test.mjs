// node --test tools/alpaca-sim/simulator.test.mjs
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import dgram from 'node:dgram';
import { once } from 'node:events';
import { after, before, beforeEach, test } from 'node:test';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { startSimulator } from './simulator.mjs';

let simulator;
before(async () => (simulator = await startSimulator({ port: 0, discovery: false })));
after(() => simulator.stop());

const device = (member) => `${simulator.url}/api/v1/camera/0/${member}`;
const get = async (member, init) => (await fetch(device(member), init)).json();
const value = async (member) => {
  const answer = await get(member);
  assert.equal(answer.ErrorNumber, 0, `${member}: ${answer.ErrorMessage}`);
  return answer.Value;
};
const send = (member, form = {}) => fetch(device(member), { method: 'PUT', body: new URLSearchParams(form) });
async function put(member, form) {
  const answer = await (await send(member, form)).json();
  assert.equal(answer.ErrorNumber, 0, `${member}: ${answer.ErrorMessage}`);
}
const putError = async (member, form) => (await (await send(member, form)).json()).ErrorNumber;
async function sim(action, body) {
  const response = await fetch(`${simulator.url}/sim/${action}`, { method: 'POST', body: JSON.stringify(body ?? {}) });
  assert.equal(response.status, 200);
  return response.json();
}
const state = async () => (await fetch(`${simulator.url}/sim/state`)).json();
const near = (actual, expected, tolerance) => assert.ok(Math.abs(actual - expected) <= tolerance, `${actual} is not ${expected} ± ${tolerance}`);
async function expose(seconds, light = 'True') {
  await put('startexposure', { Duration: seconds, Light: light });
}
async function imageReady() {
  while (!(await value('imageready'))) await sleep(10);
}

beforeEach(async () => {
  await sim('reset');
  await put('connected', { Connected: 'True' });
});

test('management names camera, focuser and dome', async () => {
  const read = async (path) => (await (await fetch(`${simulator.url}/management/${path}`)).json()).Value;
  assert.deepEqual(await read('apiversions'), [1]);
  assert.equal((await read('v1/description')).ServerName, 'TNS Simulator');
  const [camera, focuser, dome, ...others] = await read('v1/configureddevices');
  assert.deepEqual([camera.DeviceName, camera.DeviceType, camera.DeviceNumber], ['TNS Simulator Camera', 'Camera', 0]);
  assert.deepEqual([focuser.DeviceName, focuser.DeviceType, focuser.DeviceNumber], ['TNS Simulator Focuser', 'Focuser', 0]);
  assert.deepEqual([dome.DeviceName, dome.DeviceType, dome.DeviceNumber, others.length], ['TNS Simulator Dome', 'Dome', 0, 0]);
  assert.match(camera.UniqueID, /^[0-9a-f-]{36}$/);
});

test('envelope carries the transaction and ignores the casing of parameters', async () => {
  const first = await get('name?clientid=1&CLIENTTRANSACTIONID=77');
  assert.deepEqual({ ...first, ServerTransactionID: 0 }, { ClientTransactionID: 77, ServerTransactionID: 0, ErrorNumber: 0, ErrorMessage: '', Value: 'TNS Simulator Camera' });
  const second = await get('name');
  assert.equal(second.ClientTransactionID, 0);
  assert.equal(second.ServerTransactionID, first.ServerTransactionID + 1);
  await put('gain', { gAIN: 7 });
  assert.equal(await value('gain'), 7);
});

test('bad requests are HTTP 400, refusals of the device are not', async () => {
  const status = async (promise) => (await promise).status;
  assert.equal(await status(fetch(device('nosuchmember'))), 400);
  assert.equal(await status(fetch(device('constructor'))), 400);
  assert.equal(await status(fetch(`${simulator.url}/api/v1/camera/1/name`)), 400);
  assert.equal(await status(fetch(`${simulator.url}/api/v1/telescope/0/name`)), 400);
  assert.equal(await status(fetch(device('startexposure'))), 400);
  assert.equal(await status(fetch(device('name?ClientTransactionID=-1'))), 400);
  assert.equal(await status(send('gain')), 400);
  assert.equal(await status(send('gain', { Gain: 'much' })), 400);
  assert.equal(await status(send('cooleron', { CoolerOn: '1' })), 400);

  assert.equal(await putError('gain', { Gain: 301 }), 0x401);
  assert.equal(await putError('binx', { BinX: 3 }), 0x401);
  assert.equal(await putError('pulseguide', { Direction: 0, Duration: 10 }), 0x400);
  assert.equal(await putError('action', { Action: 'x', Parameters: '' }), 0x40c);
  assert.equal((await get('gains')).ErrorNumber, 0x400);
  assert.equal((await get('lastexposureduration')).ErrorNumber, 0x40b);
  assert.equal((await get('imagearray')).ErrorNumber, 0x40b);
});

test('disconnected it only says who it is', async () => {
  await put('connected', { Connected: 'False' });
  assert.equal((await get('ccdtemperature')).ErrorNumber, 0x407);
  assert.equal(await putError('startexposure', { Duration: 1, Light: 'True' }), 0x407);
  assert.equal(await value('interfaceversion'), 3);
  assert.equal(await value('connected'), false);
  await put('connect');
  assert.equal(await value('connected'), true);
});

test('exposure takes its time', async () => {
  const start = Date.now();
  await expose(0.8);
  await sleep(400);
  assert.equal(await value('camerastate'), 2);
  assert.equal(await value('imageready'), false);
  near(await value('percentcompleted'), 50, 25);
  assert.equal(await putError('startexposure', { Duration: 1, Light: 'True' }), 0x40b);
  await imageReady();
  near(Date.now() - start, 1000, 200);
  assert.equal(await value('camerastate'), 0);
  assert.equal(await value('percentcompleted'), 100);
  near(await value('lastexposureduration'), 0.8, 0.001);
  near(Date.parse(`${await value('lastexposurestarttime')}Z`), start, 200);
});

test('abort leaves no image, stop keeps what there is', async () => {
  await expose(30);
  await put('abortexposure');
  assert.equal(await value('camerastate'), 0);
  assert.equal(await value('imageready'), false);
  await sleep(250);
  assert.equal(await value('imageready'), false);

  await expose(30);
  await sleep(200);
  await put('stopexposure');
  await imageReady();
  near(await value('lastexposureduration'), 0.2, 0.15);
});

test('an area outside the sensor is refused', async () => {
  await put('binx', { BinX: 2 });
  assert.equal(await value('biny'), 2);
  assert.equal(await putError('startexposure', { Duration: 0, Light: 'True' }), 0x401);
  await put('numx', { NumX: 320 });
  await put('numy', { NumY: 240 });
  await expose(0);
});

test('image as ImageBytes and as JSON is the same', async () => {
  await put('numx', { NumX: 64 });
  await put('numy', { NumY: 48 });
  await expose(0.1);
  await imageReady();
  const response = await fetch(device('imagearray?ClientTransactionID=5'), { headers: { Accept: 'application/imagebytes, application/json' } });
  assert.equal(response.headers.get('content-type'), 'application/imagebytes');
  const bytes = Buffer.from(await response.arrayBuffer());
  const header = Array.from({ length: 11 }, (_, i) => bytes.readInt32LE(i * 4));
  assert.ok(header[3] > 0);
  // version, error, client, server, data start, Int32, sent as UInt16, rank, width, height, none
  assert.deepEqual(header.with(3, 0), [1, 0, 5, 0, 44, 2, 8, 2, 64, 48, 0]);
  assert.equal(bytes.length, 44 + 64 * 48 * 2);

  const json = await get('imagearray');
  assert.deepEqual([json.Type, json.Rank, json.Value.length, json.Value[0].length], [2, 2, 64, 48]);
  assert.equal(json.Value[3][7], bytes.readUInt16LE(44 + (3 * 48 + 7) * 2));
});

test('a light has stars, a dark does not', async () => {
  const brightest = async (light) => {
    await expose(0.2, light);
    await imageReady();
    return (await get('imagearray')).Value.flat().reduce((a, b) => Math.max(a, b));
  };
  const [light, dark] = [await brightest('True'), await brightest('False')];
  assert.ok(light > 5 * dark, `${light} against ${dark}`);
});

test('cools with the set rate, holds, and warms up again', async () => {
  await sim('set', { coolingRate: 20 });
  await put('setccdtemperature', { SetCCDTemperature: '10.5' });
  assert.equal(await value('ccdtemperature'), 20);
  assert.equal(await value('coolerpower'), 0);
  await put('cooleron', { CoolerOn: 'True' });
  await sleep(200);
  near(await value('ccdtemperature'), 16, 2.5);
  assert.equal(await value('coolerpower'), 100);
  await sleep(500);
  assert.equal(await value('ccdtemperature'), 10.5);
  near(await value('coolerpower'), 21, 1);
  await put('cooleron', { CoolerOn: 'False' });
  assert.equal(await value('coolerpower'), 0);
  await sleep(700);
  assert.equal(await value('ccdtemperature'), 20);
});

test('a target out of reach keeps the cooler at full power', async () => {
  await sim('set', { coolingRate: 1000 });
  await put('setccdtemperature', { SetCCDTemperature: -50 });
  await put('cooleron', { CoolerOn: 'True' });
  await sleep(150);
  assert.equal(await value('ccdtemperature'), -25);
  assert.equal(await value('coolerpower'), 100);
});

test('the test plays hardware', async () => {
  const now = await sim('set', { temperature: -3, coolingRate: 0, coolerPower: 37, ambient: 12 });
  assert.deepEqual([now.temperature, now.coolerPower, now.ambient], [-3, 37, 12]);
  assert.equal(await value('ccdtemperature'), -3);
  assert.equal(await value('coolerpower'), 37);
  assert.equal((await sim('set', { coolerPower: null })).coolerPower, 0);
  const wrong = await fetch(`${simulator.url}/sim/set`, { method: 'POST', body: '{"temprature":1}' });
  assert.equal(wrong.status, 400);

  const fresh = await sim('reset');
  assert.deepEqual([fresh.temperature, fresh.connected], [20, true]);
});

test('fails once, n times, or until reset', async () => {
  const errors = async (count, member = 'ccdtemperature') => {
    const found = [];
    for (let i = 0; i < count; i++) found.push((await get(member)).ErrorNumber);
    return found;
  };
  await sim('fail', { member: 'CCDTemperature' });
  assert.equal(await value('coolerpower'), 0);
  assert.deepEqual(await errors(2), [0x500, 0]);
  await sim('fail', { member: 'ccdtemperature', times: 2, errorNumber: 0x40b, errorMessage: 'sensor gone' });
  assert.equal((await get('ccdtemperature')).ErrorMessage, 'sensor gone');
  assert.deepEqual(await errors(2), [0x40b, 0]);
  await sim('fail', { member: '*', times: 'always' });
  assert.deepEqual(await errors(3), [0x500, 0x500, 0x500]);
  await sim('reset');
  assert.deepEqual(await errors(1), [0]);
});

test('fails for writing only', async () => {
  await sim('fail', { member: 'setccdtemperature', method: 'PUT', times: 'always' });
  assert.equal(await value('setccdtemperature'), 0);
  assert.equal(await putError('setccdtemperature', { SetCCDTemperature: -5 }), 0x500);
  assert.equal(await value('setccdtemperature'), 0);
});

test('hangs, and a caller that gave up is not obeyed later', async () => {
  await sim('fail', { member: 'gain', hangMs: 200 });
  const start = Date.now();
  assert.equal(await value('gain'), 100);
  near(Date.now() - start, 250, 100);

  await sim('fail', { member: 'startexposure', hangMs: 300 });
  await assert.rejects(fetch(device('startexposure'), { method: 'PUT', body: 'Duration=5&Light=True', signal: AbortSignal.timeout(100) }));
  await sleep(350);
  const { cameraState, calls } = await state();
  assert.equal(cameraState, 'idle');
  assert.equal(calls['PUT startexposure'], 1);
});

test('drops one connection', async () => {
  await sim('fail', { member: 'gain', drop: true });
  await assert.rejects(get('gain'));
  assert.equal(await value('gain'), 100);
});

test('unplugged every device call is hung up on, an exposure goes on', async () => {
  await expose(0.1);
  assert.equal((await sim('unplug')).plugged, false);
  await assert.rejects(get('name'));
  await assert.rejects(send('abortexposure'));
  await sleep(350);
  assert.equal((await sim('plug')).plugged, true);
  assert.equal(await value('imageready'), true);
});

test('interface version 4 reports its state in one piece, without what fails', async () => {
  const seven = await startSimulator({ port: 0, discovery: false, interfaceVersion: 4 });
  const call = async (member, init) => (await (await fetch(`${seven.url}/api/v1/camera/0/${member}`, init)).json()).Value;
  try {
    assert.equal(await call('interfaceversion'), 4);
    await call('connect', { method: 'PUT' });
    assert.equal(await call('connecting'), false);
    const names = (await call('devicestate')).map(({ Name }) => Name);
    assert.deepEqual(names, ['CameraState', 'CCDTemperature', 'CoolerPower', 'HeatSinkTemperature', 'ImageReady', 'PercentCompleted']);
    await fetch(`${seven.url}/sim/fail`, { method: 'POST', body: '{"member":"ccdtemperature"}' });
    assert.ok(!(await call('devicestate')).some(({ Name }) => Name === 'CCDTemperature'));
  } finally {
    await seven.stop();
  }
});

test('is discovered, and shares the discovery port', async () => {
  const discoveryPort = 32999;
  const both = await Promise.all([0, 0].map((port) => startSimulator({ port, discoveryPort })));
  const client = dgram.createSocket('udp4');
  try {
    const answers = [];
    client.on('message', (message) => answers.push(JSON.parse(message).AlpacaPort));
    await new Promise((resolve) => client.bind(0, '127.0.0.1', resolve));
    client.setBroadcast(true);
    client.send('alpacadiscovery1', discoveryPort, '127.255.255.255');
    for (let i = 0; i < 100 && answers.length < 2; i++) await sleep(20);
    assert.deepEqual(answers.sort(), both.map(({ port }) => port).sort());
  } finally {
    client.close();
    await Promise.all(both.map((one) => one.stop()));
  }
});

test('goes on without discovery', async () => {
  const messages = [];
  const occupant = dgram.createSocket('udp4');
  await new Promise((resolve) => occupant.bind(0, resolve));
  const discoveryPort = occupant.address().port;
  const lonely = await startSimulator({ port: 0, discoveryPort, log: (text) => messages.push(text) });
  try {
    assert.equal((await fetch(`${lonely.url}/sim/state`)).status, 200);
    assert.match(messages.join(), /no discovery/);
  } finally {
    occupant.close();
    await lonely.stop();
  }
});

test('starts from the command line, refuses a taken port', async () => {
  const start = (...args) => spawn(process.execPath, [fileURLToPath(new URL('server.mjs', import.meta.url)), '--no-discovery', ...args]);
  const server = start('--port', '0');
  try {
    const [line] = await once(server.stdout, 'data');
    assert.equal((await fetch(String(line).match(/http:\S+\/sim\/state/)[0])).status, 200);
  } finally {
    server.kill();
  }
  await once(server, 'exit');
  const [code] = await once(start('--port', String(simulator.port)), 'exit');
  assert.equal(code, 1);
});

test('an abort leaves the roof of the dome half open, and closing it again helps', async () => {
  const { Dome } = await import('./dome.mjs');
  const dome = new Dome(3);
  const after = (seconds) => {
    dome.updatedAt -= seconds * 1000;
    dome.advance();
    return dome.snapshot();
  };
  dome.members.openshutter.put();
  assert.equal(dome.members.slewing.get(), true);
  assert.equal(after(13).shutter, 'open');
  assert.equal(dome.members.slewing.get(), false);
  dome.members.closeshutter.put();
  after(6);
  dome.members.abortslew.put();
  const aborted = after(20);
  assert.equal(aborted.shutter, 'error');
  assert.equal(aborted.abortedShutter, 1);
  near(aborted.opened, 0.5, 0.01);
  dome.members.closeshutter.put();
  assert.equal(after(7).shutter, 'closed');
});

test('the dome turns the short way, parks and finds home', async () => {
  const { Dome } = await import('./dome.mjs');
  const dome = new Dome(3);
  const after = (seconds) => {
    dome.updatedAt -= seconds * 1000;
    dome.advance();
    return dome.snapshot();
  };
  dome.members.slewtoazimuth.put(() => '340');
  assert.equal(after(1.1).azimuth, 340);
  dome.members.park.put();
  assert.equal(after(1).atPark, false);
  assert.equal(after(5).atPark, true);
  dome.members.findhome.put();
  const home = after(5);
  assert.deepEqual([home.atHome, home.atPark, home.azimuth, home.goal], [true, false, 0, null]);
});

test('stars get wider away from the best position of the focuser', async () => {
  const { Camera } = await import('./camera.mjs');
  const { Focuser } = await import('./focuser.mjs');
  const focuser = new Focuser(3);
  const camera = new Camera(3, focuser);
  const brightest = () => {
    camera.startExposure(0, true);
    Object.assign(camera.running, { startedAt: -1000, endsAt: 0 });
    camera.advance();
    return camera.readImage().pixels.reduce((a, b) => Math.max(a, b));
  };
  focuser.settable.position(5300);
  const unconnected = brightest();
  focuser.setConnected(true);
  const blurred = brightest();
  focuser.settable.position(5000);
  const sharp = brightest();
  assert.equal(focuser.blur, 1);
  assert.ok(blurred < sharp / 2, `${blurred} and ${sharp}`);
  assert.ok(Math.abs(unconnected - sharp) < sharp / 10);
});
