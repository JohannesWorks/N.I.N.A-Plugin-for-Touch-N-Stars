// A stand-in for PHD2: speaks as much of its event server as NINA and PINS need to connect, guide, pause and stop.
// Nothing moves. The guide steps are a slow sine, so every step is different and still predictable.
//
//   node tools/phd2-sim.mjs [port=4401]
//
// Reachable from this computer only. For "localhost" NINA first starts the real PHD2 unless it is running, so either
// let that run idle or reach the simulator through a forwarded port of another address.
// Lines on stdin trigger what PHD2 cannot do on demand:
//   lose   the guide star is lost        find   it is back
//   drop   all connections break         quit
import net from 'node:net';
import { createInterface } from 'node:readline';

const port = Number(process.argv[2] ?? 4401);
const clients = new Set();
let state = 'Stopped';
let hasStar = true;
let frame = 0;

const send = (socket, message) => socket.write(`${JSON.stringify(message)}\r\n`);
function emit(Event, fields = {}) {
  for (const socket of clients) send(socket, { Event, Timestamp: Date.now() / 1000, Host: 'SIM', Inst: 1, ...fields });
}

function enter(next) {
  state = next;
  console.log(`state ${state}`);
}

let pending = null;
/** With `recalibrate` it calibrates for 5 s first. */
function guide(params) {
  clearTimeout(pending);
  if (Array.isArray(params) ? params[1] : params?.recalibrate) {
    enter('Calibrating');
    emit('StartCalibration', { Mount: 'Simulator' });
    pending = setTimeout(() => {
      emit('CalibrationComplete', { Mount: 'Simulator' });
      guide();
    }, 5000);
    return;
  }
  enter('Guiding');
  emit('StartGuiding');
  pending = setTimeout(() => {
    pending = null;
    emit('SettleDone', { Status: 0, TotalFrames: 3, DroppedFrames: 0 });
  }, 3000);
}

function stop() {
  if (state === 'Stopped') return;
  clearTimeout(pending);
  // The original ends a start that is under way with an error
  if (pending) emit('SettleDone', { Status: 1, Error: 'guiding stopped', TotalFrames: 1, DroppedFrames: 0 });
  pending = null;
  if (state === 'Guiding' || state === 'LostLock') emit('GuidingStopped');
  enter('Stopped');
  emit('LoopingExposuresStopped');
}

function pause(paused) {
  if (paused) {
    enter('Paused');
    emit('Paused');
  } else {
    emit('Resumed');
    guide();
  }
}

const profile = { id: 1, name: 'Simulator' };
const METHODS = {
  get_app_state: () => state,
  get_connected: () => true,
  get_calibrated: () => true,
  get_pixel_scale: () => 1.5,
  get_exposure: () => 1000,
  get_camera_frame_size: () => [1280, 1024],
  get_lock_position: () => [640, 512],
  get_profile: () => profile,
  get_profiles: () => [{ ...profile, selected: true }],
  get_lock_shift_params: () => ({ enabled: false, rate: [0, 0], units: 'arcsec/hr', axes: 'RA/Dec' }),
  get_current_equipment: () => ({ camera: { name: 'Simulator', connected: true }, mount: { name: 'Simulator', connected: true } }),
  find_star: () => [640, 512],
  guide,
  loop: () => {
    enter('Looping');
  },
  stop_capture: stop,
  set_paused: (params) => pause(Array.isArray(params) ? params[0] : params.paused),
  dither: () => {
    emit('GuidingDithered', { dx: 1, dy: 1 });
    setTimeout(() => emit('SettleDone', { Status: 0, TotalFrames: 2, DroppedFrames: 0 }), 2000);
  },
};

function answer(socket, { method, params, id }) {
  // PINS has its own PHD2 with more methods; an error for them is what the original PHD2 answers too.
  const known = METHODS[method];
  if (!known) console.log(`unknown method ${method}`);
  if (known) send(socket, { jsonrpc: '2.0', result: known(params ?? []) ?? 0, id });
  else send(socket, { jsonrpc: '2.0', error: { code: -32601, message: 'method not found' }, id });
}

setInterval(() => {
  frame++;
  if (state === 'Looping') emit('LoopingExposures', { Frame: frame });
  if (state !== 'Guiding' && state !== 'LostLock') return;
  if (!hasStar) {
    state = 'LostLock';
    emit('StarLost', { Frame: frame, Status: 1, AvgDist: 0, ErrorCode: 2 });
    return;
  }
  state = 'Guiding';
  const ra = Number(Math.sin(frame / 5).toFixed(3));
  const dec = Number(Math.cos(frame / 7).toFixed(3));
  emit('GuideStep', {
    Frame: frame, Time: frame, Mount: 'Simulator', dx: ra, dy: dec, RADistanceRaw: ra, DECDistanceRaw: dec,
    RADistanceGuide: ra, DECDistanceGuide: dec, RADuration: Math.round(Math.abs(ra) * 100), RADirection: ra < 0 ? 'East' : 'West',
    DECDuration: Math.round(Math.abs(dec) * 100), DecDirection: dec < 0 ? 'South' : 'North', StarMass: 10000, SNR: 30, HFD: 2.5, AvgDist: 0.5,
  });
}, 1000);

net.createServer((socket) => {
  clients.add(socket);
  let rest = '';
  socket.on('data', (data) => {
    const lines = (rest + data).split('\n');
    rest = lines.pop();
    for (const line of lines) if (line.trim()) answer(socket, JSON.parse(line));
  });
  socket.on('error', () => {});
  socket.on('close', () => clients.delete(socket));
  send(socket, { Event: 'Version', Timestamp: Date.now() / 1000, Host: 'SIM', Inst: 1, PHDVersion: '2.6.13', PHDSubver: '', OverlapSupport: true, MsgVersion: 1 });
  send(socket, { Event: 'AppState', Timestamp: Date.now() / 1000, Host: 'SIM', Inst: 1, State: state });
}).listen(port, '127.0.0.1', () => console.log(`PHD2 simulator on port ${port}`));

createInterface({ input: process.stdin }).on('line', (line) => {
  if (line === 'lose') hasStar = false;
  if (line === 'find') hasStar = true;
  if (line === 'drop') for (const socket of clients) socket.destroy();
  if (line === 'quit') process.exit();
});
