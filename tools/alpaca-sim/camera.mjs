// The simulated camera: everything it knows and does, without HTTP. Time is worked out when somebody asks, so there
// are no timers to stop.
import { AlpacaError, ErrorCode, bool, integer, notImplemented, number } from './protocol.mjs';

const WIDTH = 640;
const HEIGHT = 480;
const BINNINGS = [1, 2, 4];
const MAX_ADU = 65535;
const READOUT_MS = 200;
const EXPOSURE_MAX = 3600;
const GAIN = { min: 0, max: 300 };
const OFFSET = { min: 0, max: 100 };
const SETPOINT = { min: -60, max: 50 };
// How far below ambient the cooler gets at full power. NINA gives up on a target that is out of reach.
const MAX_COOLING = 45;

const State = { idle: 0, exposing: 2, reading: 3 };
const StateName = { 0: 'idle', 2: 'exposing', 3: 'reading' };

const clock = () => performance.now();
const round = (value) => Math.round(value * 100) / 100;
const limit = (value, low, high) => Math.min(high, Math.max(low, value));

function inRange(value, { min, max }, name) {
  if (value < min || value > max) throw new AlpacaError(ErrorCode.invalidValue, `${name} ${value} is not within ${min} to ${max}`);
  return value;
}

function random(seed) {
  return () => {
    seed = (seed + 0x6d2b79f5) | 0;
    let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

const starRandom = random(42);
const STARS = Array.from({ length: 40 }, () => ({
  x: 10 + starRandom() * (WIDTH - 20),
  y: 10 + starRandom() * (HEIGHT - 20),
  flux: 2000 * 50 ** starRandom(),
}));

/** Column by column, as Alpaca transmits it: all of x = 0 first. */
function render({ binning, startX, startY, width, height, duration, light, gain, offset, seed, blur }) {
  const amplify = 1 + gain / 100;
  const sky = light ? 20 * duration * binning ** 2 * amplify : 0;
  const image = new Float32Array(width * height).fill(offset * 10 + sky);

  const sigma = (1.6 * blur) / binning;
  const reach = Math.ceil(5 * sigma);
  for (const star of light ? STARS : []) {
    const [cx, cy] = [star.x / binning - startX, star.y / binning - startY];
    const peak = (star.flux * duration * amplify) / (2 * Math.PI * sigma ** 2);
    for (let x = Math.max(0, Math.floor(cx) - reach); x <= Math.min(width - 1, Math.ceil(cx) + reach); x++) {
      for (let y = Math.max(0, Math.floor(cy) - reach); y <= Math.min(height - 1, Math.ceil(cy) + reach); y++) {
        image[x * height + y] += peak * Math.exp(-((x - cx) ** 2 + (y - cy) ** 2) / (2 * sigma ** 2));
      }
    }
  }

  const noise = random(seed);
  const pixels = new Uint16Array(image.length);
  for (let i = 0; i < pixels.length; i++) {
    const spread = 8 + Math.sqrt(image[i]);
    pixels[i] = limit(Math.round(image[i] + spread * (noise() + noise() + noise() - 1.5)), 0, MAX_ADU);
  }
  return { width, height, pixels };
}

export class Camera {
  type = 'Camera';
  number = 0;
  name = 'TNS Simulator Camera';
  uniqueId = '6f0d1c52-7a55-4c0e-9a3b-544e5353494d';
  description = 'Simulator camera for automated tests of the Touch-N-Stars plugin';

  connected = false;
  #exposures = 0;

  /** @param {Focuser} focuser decides how sharp the stars are */
  constructor(interfaceVersion, focuser) {
    this.focuser = focuser;
    this.interfaceVersion = interfaceVersion;
    this.reset();
  }

  /** Back to a camera that was just switched on. Stays connected, so a test can clean up behind NINA's back. */
  reset() {
    Object.assign(this, {
      ambient: 20,
      temperature: 20,
      coolingRate: 1,
      coolerOn: false,
      setpoint: 0,
      forcedCoolerPower: null,
      gain: 100,
      offset: 10,
      binning: 1,
      startX: 0,
      startY: 0,
      numX: WIDTH,
      numY: HEIGHT,
      running: null,
      image: null,
      last: null,
      updatedAt: clock(),
    });
  }

  /** Brings temperature and exposure up to now. Called before anything is read or changed. */
  advance() {
    const seconds = (clock() - this.updatedAt) / 1000;
    this.updatedAt += seconds * 1000;
    const step = this.coolingRate * seconds;
    this.temperature += limit(this.#target() - this.temperature, -step, step);

    const { running } = this;
    if (running && clock() >= running.endsAt + READOUT_MS) this.#finish();
  }

  #target() {
    return this.coolerOn ? limit(this.setpoint, this.ambient - MAX_COOLING, this.ambient) : this.ambient;
  }

  #finish() {
    const { startedAt, endsAt, startTime, ...settings } = this.running;
    this.last = { startTime, duration: (endsAt - startedAt) / 1000 };
    this.image = { settings: { ...settings, duration: this.last.duration } };
    this.running = null;
  }

  get coolerPower() {
    if (this.forcedCoolerPower !== null) return this.forcedCoolerPower;
    if (!this.coolerOn) return 0;
    const difference = this.temperature - this.#target();
    if (Math.abs(difference) > 0.01) return difference > 0 ? 100 : 0;
    return round(limit(((this.ambient - this.temperature) / MAX_COOLING) * 100, 0, 100));
  }

  get cameraState() {
    if (!this.running) return State.idle;
    return clock() < this.running.endsAt ? State.exposing : State.reading;
  }

  get percentCompleted() {
    const { running } = this;
    if (!running) return this.image ? 100 : 0;
    if (clock() >= running.endsAt) return 100;
    return Math.floor(((clock() - running.startedAt) / (running.endsAt - running.startedAt)) * 100);
  }

  setConnected(value) {
    if (!value) this.running = null;
    this.connected = value;
  }

  startExposure(duration, light) {
    inRange(duration, { min: 0, max: EXPOSURE_MAX }, 'Duration');
    if (this.running) throw new AlpacaError(ErrorCode.invalidOperation, 'An exposure is already running');
    const { binning, startX, startY, numX, numY, gain, offset } = this;
    if (startX < 0 || startY < 0 || numX < 1 || numY < 1 || (startX + numX) * binning > WIDTH || (startY + numY) * binning > HEIGHT)
      throw new AlpacaError(ErrorCode.invalidValue, `The area ${startX},${startY} ${numX}x${numY} is outside the sensor at binning ${binning}`);

    this.image = null;
    const startedAt = clock();
    this.running = {
      startedAt,
      endsAt: startedAt + duration * 1000,
      startTime: new Date().toISOString().slice(0, 23),
      binning, startX, startY, width: numX, height: numY, light, gain, offset, seed: ++this.#exposures, blur: this.focuser.blur,
    };
  }

  stopExposure() {
    if (this.cameraState === State.exposing) this.running.endsAt = clock();
  }

  readImage() {
    if (!this.image) throw new AlpacaError(ErrorCode.invalidOperation, 'There is no image');
    return (this.image.pixels ??= render(this.image.settings));
  }

  #lastExposure() {
    if (!this.last) throw new AlpacaError(ErrorCode.invalidOperation, 'There was no exposure yet');
    return this.last;
  }

  #setBinning(value) {
    if (!BINNINGS.includes(value)) throw new AlpacaError(ErrorCode.invalidValue, `Binning ${value} is not one of ${BINNINGS.join(', ')}`);
    this.binning = value;
  }

  /** The Alpaca members by their lower case name. `put` gets a reader for the form fields. */
  members = {
    // Without these NINA would not see the difference between "cannot" and "does not work".
    bayeroffsetx: { get: notImplemented('BayerOffsetX') },
    bayeroffsety: { get: notImplemented('BayerOffsetY') },
    fastreadout: { get: notImplemented('FastReadout'), put: notImplemented('FastReadout') },
    gains: { get: notImplemented('Gains') },
    offsets: { get: notImplemented('Offsets') },
    ispulseguiding: { get: notImplemented('IsPulseGuiding') },
    pulseguide: { put: notImplemented('PulseGuide') },
    subexposureduration: { get: notImplemented('SubExposureDuration'), put: notImplemented('SubExposureDuration') },

    canabortexposure: { get: () => true },
    canasymmetricbin: { get: () => false },
    canfastreadout: { get: () => false },
    cangetcoolerpower: { get: () => true },
    canpulseguide: { get: () => false },
    cansetccdtemperature: { get: () => true },
    canstopexposure: { get: () => true },
    hasshutter: { get: () => false },

    cameraxsize: { get: () => WIDTH },
    cameraysize: { get: () => HEIGHT },
    electronsperadu: { get: () => round(1 / (1 + this.gain / 100)) },
    exposuremax: { get: () => EXPOSURE_MAX },
    exposuremin: { get: () => 0 },
    exposureresolution: { get: () => 0.001 },
    fullwellcapacity: { get: () => 50000 },
    maxadu: { get: () => MAX_ADU },
    maxbinx: { get: () => BINNINGS.at(-1) },
    maxbiny: { get: () => BINNINGS.at(-1) },
    pixelsizex: { get: () => 3.76 },
    pixelsizey: { get: () => 3.76 },
    readoutmodes: { get: () => ['Normal'] },
    sensorname: { get: () => 'TNS Simulator' },
    sensortype: { get: () => 0 },

    binx: { get: () => this.binning, put: (form) => this.#setBinning(integer(form('BinX'))) },
    biny: { get: () => this.binning, put: (form) => this.#setBinning(integer(form('BinY'))) },
    startx: { get: () => this.startX, put: (form) => (this.startX = integer(form('StartX'))) },
    starty: { get: () => this.startY, put: (form) => (this.startY = integer(form('StartY'))) },
    numx: { get: () => this.numX, put: (form) => (this.numX = integer(form('NumX'))) },
    numy: { get: () => this.numY, put: (form) => (this.numY = integer(form('NumY'))) },
    readoutmode: { get: () => 0, put: (form) => inRange(integer(form('ReadoutMode')), { min: 0, max: 0 }, 'ReadoutMode') },

    gain: { get: () => this.gain, put: (form) => (this.gain = inRange(integer(form('Gain')), GAIN, 'Gain')) },
    gainmin: { get: () => GAIN.min },
    gainmax: { get: () => GAIN.max },
    offset: { get: () => this.offset, put: (form) => (this.offset = inRange(integer(form('Offset')), OFFSET, 'Offset')) },
    offsetmin: { get: () => OFFSET.min },
    offsetmax: { get: () => OFFSET.max },

    ccdtemperature: { get: () => round(this.temperature) },
    coolerpower: { get: () => this.coolerPower },
    cooleron: { get: () => this.coolerOn, put: (form) => (this.coolerOn = bool(form('CoolerOn'))) },
    heatsinktemperature: { get: () => round(this.ambient + this.coolerPower / 10) },
    setccdtemperature: {
      get: () => this.setpoint,
      put: (form) => (this.setpoint = inRange(number(form('SetCCDTemperature')), SETPOINT, 'SetCCDTemperature')),
    },

    camerastate: { get: () => this.cameraState },
    imageready: { get: () => this.image !== null },
    percentcompleted: { get: () => this.percentCompleted },
    lastexposureduration: { get: () => this.#lastExposure().duration },
    lastexposurestarttime: { get: () => this.#lastExposure().startTime },
    imagearray: { image: () => this.readImage() },
    imagearrayvariant: { image: () => this.readImage() },
    startexposure: { put: (form) => this.startExposure(number(form('Duration')), bool(form('Light'))) },
    abortexposure: { put: () => (this.running = null) },
    stopexposure: { put: () => this.stopExposure() },
  };

  /** What DeviceState of interface version 4 contains. The client is strict about the casing. */
  stateMembers = ['CameraState', 'CCDTemperature', 'CoolerPower', 'HeatSinkTemperature', 'ImageReady', 'PercentCompleted'];

  /** What POST /sim/set accepts. */
  settable = {
    temperature: (value) => (this.temperature = number(value)),
    ambient: (value) => (this.ambient = number(value)),
    coolingRate: (value) => (this.coolingRate = Math.abs(number(value))),
    coolerOn: (value) => (this.coolerOn = bool(value)),
    coolerPower: (value) => (this.forcedCoolerPower = value === null ? null : limit(number(value), 0, 100)),
    connected: (value) => this.setConnected(bool(value)),
  };

  snapshot() {
    const { ambient, coolingRate, coolerOn, setpoint, coolerPower, gain, offset, binning, percentCompleted, last } = this;
    return {
      cameraState: StateName[this.cameraState],
      percentCompleted,
      imageReady: this.image !== null,
      lastExposure: last,
      temperature: round(this.temperature),
      setpoint, coolerOn, coolerPower, ambient, coolingRate, gain, offset, binning,
    };
  }
}
