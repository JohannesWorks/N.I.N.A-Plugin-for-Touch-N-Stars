// A simulated camera, focuser and dome that speak ASCOM Alpaca, for tests against a running NINA or PINS. They fail on command, the
// camera cools, and its stars get wider out of focus: an autofocus succeeds, which it does not with the simulators of NINA and PINS.
//
//   node tools/alpaca-sim/server.mjs [--port 11111] [--host 127.0.0.1] [--no-discovery] [--interface 3]
//
// --host 0.0.0.0 opens it to the network. --interface 4 adds DeviceState and Connect/Disconnect of ASCOM Platform 7,
// but NINA then always shows the camera state "Idle": it does not understand that value inside DeviceState.
//
// Tests control it with JSON. Every answer is the state of the device, or HTTP 400 with the reason as text. The camera is
// meant unless the body, or the address of a GET, says otherwise: { "device": "focuser/0" }, ?device=focuser/0
//   GET  /sim/state
//   POST /sim/reset    values, failures, call counts and cable as after the start; stays connected
//   POST /sim/set      { "temperature": 5 }   also ambient, coolingRate (°C/s), coolerOn, connected and
//                      coolerPower (stays until null). The temperature moves on from there, with coolingRate 0 it stays.
//                      Focuser: position, temperature, bestPosition, and blurSteps, the distance at which stars are 1.4 times as wide
//                      Dome: azimuth, open, and shutterSeconds, how long the roof takes
//   POST /sim/fail     { "member": "ccdtemperature" }   "*" for all; optional:
//                      times (1, or "always" until reset, 0 to end it), method ("GET" or "PUT"),
//                      errorNumber (0x500) and errorMessage, hangMs, drop (true hangs up without an answer)
//                      NINA asks up to 3 times and then keeps the last value, so a single failure only shows in its log.
//   POST /sim/unplug   every device call is hung up on, /sim/ and /management/ still answer
//   POST /sim/plug
import { parseArgs } from 'node:util';
import { startSimulator } from './simulator.mjs';

let options;
try {
  options = parseArgs({
    options: {
      port: { type: 'string', default: '11111' },
      host: { type: 'string', default: '127.0.0.1' },
      'no-discovery': { type: 'boolean', default: false },
      interface: { type: 'string', default: '3' },
    },
  }).values;
  if (!/^\d+$/.test(options.port) || Number(options.port) > 65535) throw new Error(`"${options.port}" is not a port`);
  if (!['3', '4'].includes(options.interface)) throw new Error('--interface is 3 or 4');
} catch (error) {
  console.error(`${error.message}\nusage: node server.mjs [--port 11111] [--host 127.0.0.1] [--no-discovery] [--interface 3]`);
  process.exit(2);
}

try {
  const simulator = await startSimulator({
    port: Number(options.port),
    host: options.host,
    discovery: !options['no-discovery'],
    interfaceVersion: Number(options.interface),
    log: (text) => console.warn(text),
  });
  console.log(`TNS Simulator on ${simulator.url} (listening on ${options.host}), control under ${simulator.url}/sim/state`);
  for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, () => simulator.stop());
} catch (error) {
  console.error(error.code === 'EADDRINUSE' ? `port ${options.port} is taken, choose another one with --port` : error.message);
  process.exitCode = 1;
}
