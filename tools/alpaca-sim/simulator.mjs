// The Alpaca server around the simulated devices: HTTP, discovery and the control API for tests (/sim/).
import dgram from 'node:dgram';
import http from 'node:http';
import os from 'node:os';
import { setTimeout as delay } from 'node:timers/promises';
import { Camera } from './camera.mjs';
import { Dome } from './dome.mjs';
import { Focuser } from './focuser.mjs';
import { AlpacaError, BadRequest, ErrorCode, bool, imageBytes, imageJson, integer, number } from './protocol.mjs';

const VERSION = '1.0';
const DISCOVERY_PORT = 32227;

/** Thrown to hang up without an answer. */
class Dropped extends Error {}

/** One device with what every Alpaca device has: the common members, the pulled cable and the failures of a test. */
class Slot {
  plugged = true;
  failures = new Map();
  calls = {};

  constructor(device) {
    this.device = device;
    this.key = `${device.type}/${device.number}`.toLowerCase();
  }

  common = {
    connected: { get: () => this.device.connected, put: (form) => this.device.setConnected(bool(form('Connected'))) },
    connect: { put: () => this.device.setConnected(true) },
    disconnect: { put: () => this.device.setConnected(false) },
    connecting: { get: () => false },
    name: { get: () => this.device.name },
    description: { get: () => this.device.description },
    driverinfo: { get: () => 'Touch-N-Stars test simulator, tools/alpaca-sim' },
    driverversion: { get: () => VERSION },
    interfaceversion: { get: () => this.device.interfaceVersion },
    supportedactions: { get: () => [] },
  };
  whenConnected = {
    devicestate: { get: () => this.#deviceState() },
    action: { put: () => Slot.#refuse(ErrorCode.actionNotImplemented, 'There are no actions') },
    commandblind: { put: () => Slot.#refuse(ErrorCode.notImplemented, 'CommandBlind is not implemented') },
    commandbool: { put: () => Slot.#refuse(ErrorCode.notImplemented, 'CommandBool is not implemented') },
    commandstring: { put: () => Slot.#refuse(ErrorCode.notImplemented, 'CommandString is not implemented') },
  };

  static #refuse(errorNumber, message) {
    throw new AlpacaError(errorNumber, message);
  }

  // ASCOM wants values that cannot be read left out, so a failing member is missing here and its failure is not used up.
  #deviceState() {
    return this.device.stateMembers
      .filter((name) => !this.#failure('GET', name.toLowerCase()))
      .map((name) => ({ Name: name, Value: this.device.members[name.toLowerCase()].get() }));
  }

  has(member) {
    return [this.common, this.whenConnected, this.device.members].some((members) => Object.hasOwn(members, member));
  }

  #failure(method, member) {
    const failure = this.failures.get(member) ?? this.failures.get('*');
    return failure && (!failure.method || failure.method === method) ? failure : null;
  }

  async call(method, member, form, abandoned) {
    if (!this.has(member)) throw new BadRequest(`${this.key} has no member "${member}"`);
    const { get, image, put } = this.common[member] ?? this.whenConnected[member] ?? this.device.members[member];
    const run = method === 'GET' ? (get ?? image) : put;
    if (!run) throw new BadRequest(`${member} does not support ${method}`);

    const call = `${method} ${member}`;
    this.calls[call] = (this.calls[call] ?? 0) + 1;
    if (!this.plugged) throw new Dropped();
    await this.#failOnPurpose(method, member, abandoned);

    this.device.advance();
    if (!this.device.connected && !Object.hasOwn(this.common, member)) Slot.#refuse(ErrorCode.notConnected, `${this.device.name} is not connected`);
    const value = run(form);
    if (method === 'PUT') return {};
    return image ? { image: value } : { value };
  }

  async #failOnPurpose(method, member, abandoned) {
    const failure = this.#failure(method, member);
    if (!failure) return;
    if (failure.times !== 'always' && --failure.times === 0) this.failures.delete(failure.member);
    if (failure.hangMs) {
      await delay(failure.hangMs, null, { ref: false });
      // Whoever has given up waiting must not find his command carried out later.
      if (abandoned() || !this.plugged) throw new Dropped();
    }
    if (failure.drop) throw new Dropped();
    if (failure.errorNumber) throw new AlpacaError(failure.errorNumber, failure.errorMessage);
  }

  // --- control API ---

  state() {
    this.device.advance();
    const { plugged, calls, failures, device } = this;
    return { device: this.key, name: device.name, plugged, connected: device.connected, ...device.snapshot(), failures: [...failures.values()], calls };
  }

  reset() {
    this.plugged = true;
    this.failures.clear();
    this.calls = {};
    this.device.reset();
  }

  set({ device: _, ...values }) {
    const { settable } = this.device;
    const unknown = Object.keys(values).filter((name) => !Object.hasOwn(settable, name));
    if (unknown.length || !Object.keys(values).length)
      throw new BadRequest(`cannot set "${unknown.join(', ')}", only ${Object.keys(settable).join(', ')}`);
    this.device.advance();
    for (const [name, value] of Object.entries(values)) settable[name](value);
  }

  fail({ member, method, times = 1, errorNumber, errorMessage = 'Failed on purpose', hangMs = 0, drop = false }) {
    const name = String(member ?? '').toLowerCase();
    if (name !== '*' && !this.has(name)) throw new BadRequest(`${this.key} has no member "${member}"`);
    if (method !== undefined && method !== 'GET' && method !== 'PUT') throw new BadRequest('method is GET or PUT');
    if (times !== 'always' && integer(times) < 0) throw new BadRequest('times is a count or "always"');
    if (times === 0) return void this.failures.delete(name);

    const failure = { member: name, method, times, errorMessage, hangMs: number(hangMs), drop: bool(drop) };
    // Without any detail it is a driver error; a hang alone answers late, but correctly.
    failure.errorNumber = errorNumber === undefined ? (failure.hangMs || failure.drop ? 0 : ErrorCode.driver) : integer(errorNumber);
    this.failures.set(name, failure);
  }
}

const isLoopback = (address) => address === 'localhost' || address === '::1' || address.startsWith('127.');
const isOwnAddress = (address) =>
  isLoopback(address) || Object.values(os.networkInterfaces()).some((list) => list.some((entry) => entry.address === address));

/**
 * Answers "alpacadiscovery1" from the address the server listens on. The client takes the address of the answer as the
 * address of the device, so on 127.0.0.1 only programs on this machine get one.
 */
async function startDiscovery({ host, port, discoveryPort, log }) {
  const open = (options) =>
    new Promise((resolve, reject) => {
      const socket = dgram.createSocket({ type: 'udp4', reuseAddr: true });
      socket.once('error', (error) => (socket.close(), reject(error)));
      socket.bind(options, () => {
        socket.removeAllListeners('error');
        socket.on('error', (error) => log(`discovery: ${error.message}`));
        resolve(socket);
      });
    });

  const listener = await open({ port: discoveryPort });
  let sender = listener;
  if (host !== '0.0.0.0') {
    try {
      sender = await open({ address: host === 'localhost' ? '127.0.0.1' : host, port: 0 });
    } catch (error) {
      listener.close();
      throw error;
    }
  }
  listener.on('message', (message, from) => {
    if (!message.toString('latin1').startsWith('alpacadiscovery1')) return;
    if (isLoopback(host) && !isOwnAddress(from.address)) return;
    sender.send(JSON.stringify({ AlpacaPort: port }), from.port, from.address);
  });
  return () => new Set([listener, sender]).forEach((socket) => socket.close());
}

async function readBody(request) {
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  return Buffer.concat(chunks).toString('utf8');
}

/** Parameter names in any casing, as Alpaca prescribes for the query. */
function parameters(text) {
  const values = new Map([...new URLSearchParams(text)].map(([name, value]) => [name.toLowerCase(), value]));
  return (name) => {
    const value = values.get(name.toLowerCase());
    if (value === undefined) throw new BadRequest(`parameter ${name} is missing`);
    return value;
  };
}
function transactionId(form, name) {
  let text;
  try {
    text = form(name);
  } catch {
    return 0;
  }
  const id = integer(text);
  if (id < 0 || id > 0xffffffff) throw new BadRequest(`${name} ${id} is not an unsigned 32 bit integer`);
  return id;
}

/** Starts the simulator. `port` 0 takes a free one. Resolves to { url, port, stop }. */
export async function startSimulator({
  port = 11111,
  host = '127.0.0.1',
  discovery = true,
  discoveryPort = DISCOVERY_PORT,
  interfaceVersion = 3,
  log = () => {},
} = {}) {
  const focuser = new Focuser(interfaceVersion);
  const devices = [new Camera(interfaceVersion, focuser), focuser, new Dome(interfaceVersion)];
  const slots = new Map(devices.map((device) => new Slot(device)).map((slot) => [slot.key, slot]));
  let transactions = 0;

  const management = {
    '/management/apiversions': () => [1],
    '/management/v1/description': () => ({
      ServerName: 'TNS Simulator',
      Manufacturer: 'Touch-N-Stars',
      ManufacturerVersion: VERSION,
      Location: os.hostname(),
    }),
    '/management/v1/configureddevices': () =>
      [...slots.values()].map(({ device }) => ({
        DeviceName: device.name,
        DeviceType: device.type,
        DeviceNumber: device.number,
        UniqueID: device.uniqueId,
      })),
  };

  const control = {
    'POST /sim/reset': (slot) => slot.reset(),
    'POST /sim/set': (slot, body) => slot.set(body),
    'POST /sim/fail': (slot, body) => slot.fail(body),
    'POST /sim/unplug': (slot) => (slot.plugged = false),
    'POST /sim/plug': (slot) => (slot.plugged = true),
    'GET /sim/state': () => {},
  };

  const reply = (response, status, type, body) => {
    const bytes = Buffer.from(body);
    response.writeHead(status, { 'Content-Type': type, 'Content-Length': bytes.length }).end(bytes);
  };
  const json = (response, value, status = 200) => reply(response, status, 'application/json; charset=utf-8', JSON.stringify(value));

  async function handle(request, response) {
    const url = new URL(request.url, 'http://simulator');
    const path = url.pathname.toLowerCase().replace(/\/$/, '');
    const text = await readBody(request);

    if (path.startsWith('/sim/')) {
      const action = control[`${request.method} ${path}`];
      if (!action) return json(response, { error: `use one of ${Object.keys(control).join(', ')}` }, 404);
      let body;
      try {
        body = text ? JSON.parse(text) : {};
      } catch {
        throw new BadRequest('the body is not JSON');
      }
      const slot = slots.get(body?.device ?? url.searchParams.get('device') ?? 'camera/0');
      if (!slot) throw new BadRequest(`there is only ${[...slots.keys()].join(', ')}`);
      action(slot, body);
      return json(response, slot.state());
    }
    // NINA opens this when somebody presses the settings button of the device.
    if (path === '/setup' || path.startsWith('/setup/')) return reply(response, 200, 'text/html', '<p>This simulator is controlled through /sim/, see tools/alpaca-sim.</p>');

    const form = parameters(request.method === 'PUT' ? text : url.search);
    transactionId(form, 'ClientID');
    const ClientTransactionID = transactionId(form, 'ClientTransactionID');
    const envelope = { ClientTransactionID, ServerTransactionID: ++transactions, ErrorNumber: 0, ErrorMessage: '' };

    if (Object.hasOwn(management, path) && request.method === 'GET') return json(response, { ...envelope, Value: management[path]() });

    const [, type, number, member] = path.match(/^\/api\/v1\/([a-z]+)\/(\d+)\/([a-z]+)$/) ?? [];
    const slot = slots.get(`${type}/${number}`);
    if (!slot || !['GET', 'PUT'].includes(request.method)) throw new BadRequest(`nothing at ${request.method} ${url.pathname}`);
    try {
      const { value, image } = await slot.call(request.method, member, form, () => response.destroyed);
      if (!image) return json(response, { ...envelope, Value: value });
      if (request.headers.accept?.includes('application/imagebytes'))
        return reply(response, 200, 'application/imagebytes', imageBytes(image, ClientTransactionID, envelope.ServerTransactionID));
      return json(response, { ...envelope, ...imageJson(image) });
    } catch (error) {
      if (!(error instanceof AlpacaError)) throw error;
      return json(response, { ...envelope, ErrorNumber: error.errorNumber, ErrorMessage: error.message });
    }
  }

  const server = http.createServer((request, response) => {
    handle(request, response).catch((error) => {
      if (error instanceof Dropped || response.destroyed) return request.socket.destroy();
      if (!(error instanceof BadRequest)) log(`${request.method} ${request.url}: ${error.stack}`);
      reply(response, error instanceof BadRequest ? 400 : 500, 'text/plain; charset=utf-8', error.message);
    });
  });
  // The client keeps idle connections for a minute. Closing them first would look like a failure nobody asked for.
  server.keepAliveTimeout = 120000;

  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(port, host, resolve);
  });
  const { port: boundPort } = server.address();

  let stopDiscovery = () => {};
  if (discovery) {
    try {
      stopDiscovery = await startDiscovery({ host, port: boundPort, discoveryPort, log });
    } catch (error) {
      log(`no discovery, enter the address by hand: ${error.message}`);
    }
  }

  return {
    port: boundPort,
    url: `http://${host === '0.0.0.0' ? '127.0.0.1' : host}:${boundPort}`,
    stop() {
      stopDiscovery();
      const closed = new Promise((resolve) => server.close(resolve));
      server.closeAllConnections();
      return closed;
    },
  };
}
