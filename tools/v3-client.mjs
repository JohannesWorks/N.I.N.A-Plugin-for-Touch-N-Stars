// A client of the v3 contract for the test tools: connects, notices gaps and starts over as CONTRACT.md demands.
export const SILENCE_MS = 12000;
export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
export const now = () => new Date().toISOString().slice(11, 23);

export async function getJson(url) {
  const response = await fetch(url, { signal: AbortSignal.timeout(5000) });
  if (!response.ok) throw new Error(`${response.status} ${url}`);
  return response.json();
}

// process.exit() right after a request crashes Node on Windows, so give it a moment to close its handles.
export async function exit(code) {
  await sleep(300);
  process.exit(code);
}

export class V3Client {
  live = null;
  stats = { events: 0, heartbeats: 0, changes: {}, bytes: 0, connects: 0, resyncs: [] };
  problems = [];
  /** Called with every event but the heartbeats. */
  onEvent = () => {};
  #socket = null;
  #lastMessageAt = 0;
  #stopped = false;
  #watchdog;

  constructor(address, log = () => {}) {
    this.address = address;
    this.log = log;
  }

  start() {
    this.#stopped = false;
    this.#watchdog = setInterval(() => {
      if (this.#socket && Date.now() - this.#lastMessageAt > SILENCE_MS) this.#resync('no message for 12 s');
    }, 500);
    this.#connect();
    return this;
  }

  stop() {
    this.#stopped = true;
    clearInterval(this.#watchdog);
    this.live = null;
    const old = this.#socket;
    this.#socket = null;
    old?.close();
  }

  #apply(event) {
    if (event.session !== this.live.session) return this.#resync('session changed');
    const expected = event.type === 'heartbeat' ? this.live.seq : this.live.seq + 1;
    if (event.seq !== expected) {
      this.problems.push(`${now()} gap: expected ${expected}, got ${event.seq} (${event.type})`);
      return this.#resync('gap');
    }
    this.live.seq = event.seq;
    if (event.type === 'heartbeat') {
      this.stats.heartbeats++;
      return;
    }
    this.stats.events++;
    if (event.type === 'changed') {
      this.stats.changes[event.topic] = (this.stats.changes[event.topic] ?? 0) + 1;
      this.live.topics[event.topic] = event.data;
    }
    this.onEvent(event);
  }

  #resync(reason) {
    if (this.#stopped) return;
    this.stats.resyncs.push(`${now()} ${reason}`);
    this.log(`resync: ${reason}`);
    this.live = null;
    const old = this.#socket;
    this.#socket = null;
    old?.close();
    setTimeout(() => this.#connect(), 1000);
  }

  // "Connecting" in CONTRACT.md: open the socket, buffer, read the state, drop what it already contains.
  #connect() {
    if (this.#stopped || this.#socket) return;
    const mine = new WebSocket(`ws://${this.address}/ws/events`);
    this.#socket = mine;
    let buffer = [];
    this.#lastMessageAt = Date.now();

    mine.onmessage = async ({ data }) => {
      if (this.#socket !== mine) return;
      this.#lastMessageAt = Date.now();
      this.stats.bytes += Buffer.byteLength(data);
      const event = JSON.parse(data);
      if (this.live) return this.#apply(event);
      buffer.push(event);
      if (buffer.length > 1) return;
      try {
        const state = await getJson(`http://${this.address}/api/v3/state`);
        if (this.#socket !== mine) return;
        this.live = state;
        this.stats.connects++;
        this.log(`live: session ${state.session}, seq ${state.seq}, topics ${Object.keys(state.topics).join(', ') || '-'}`);
        const pending = buffer;
        buffer = [];
        for (const waiting of pending) {
          if (!this.live) return;
          if (waiting.session !== this.live.session || waiting.seq > this.live.seq) this.#apply(waiting);
        }
      } catch (error) {
        if (this.#socket === mine) this.#resync(`state: ${error.message}`);
      }
    };
    mine.onerror = () => {};
    mine.onclose = ({ code }) => this.#socket === mine && this.#resync(`socket closed (${code})`);
  }
}

/** Topic to address below /v2/api; guidecamera exists on PINS only. */
export const TOPICS = Object.fromEntries(
  ['camera', 'guidecamera', 'mount', 'focuser', 'filterwheel', 'rotator', 'dome', 'switch', 'flatdevice', 'weather', 'safetymonitor', 'guider']
    .map((topic) => [topic, `equipment/${topic}/info`]),
);

// How far a value that moves with the sky may be apart: v3 is up to a second behind, the poll of NINA up to two.
const HOURS = 0.003; // 10 s of the sky
const DEGREES = 0.1; // the azimuth is faster than the sky, close to the zenith much more
const SECONDS = 10;
const position = { RA: HOURS, RAString: HOURS, RADegrees: DEGREES, Dec: DEGREES, DecString: DEGREES };
const under = (parent, rules) => Object.fromEntries(Object.entries(rules).map(([key, value]) => [`${parent}.${key}`, value]));

const CAMERA = {
  ignored: ['HasBattery'], // the ninaAPI never copies it and always answers false
  times: { ExposureEndTime: 0 },
};
/**
 * Differences that are intended, see CONTRACT.md: `ignored` fields, `times` written in another time zone with the seconds
 * they may be apart, `moving` numbers and sexagesimal texts with their tolerance.
 */
const RULES = {
  camera: CAMERA,
  guidecamera: CAMERA,
  mount: {
    // Empty objects in the ninaAPI, which does not serialize fields
    ignored: ['TrackingRate', 'PrimaryAxisRates', 'SecondaryAxisRates'],
    times: {
      UTCDate: SECONDS,
      // v3: when the coordinates were read, ninaAPI: when it was asked
      ...under('Coordinates.DateTime', { Now: SECONDS, UtcNow: SECONDS }),
      ...under('TargetCoordinates.DateTime', { Now: SECONDS, UtcNow: SECONDS }),
    },
    moving: {
      RightAscension: HOURS,
      RightAscensionString: HOURS,
      Declination: DEGREES,
      DeclinationString: DEGREES,
      Altitude: DEGREES,
      AltitudeString: DEGREES,
      Azimuth: DEGREES,
      AzimuthString: DEGREES,
      SiderealTime: HOURS,
      SiderealTimeString: HOURS,
      HoursToMeridianString: HOURS,
      TimeToMeridianFlip: HOURS,
      TimeToMeridianFlipString: HOURS,
      ...under('Coordinates', position),
    },
  },
  dome: {
    // Not copied by the ninaAPI: always NaN, false and "Off"
    ignored: ['Altitude', 'AltitudeDMS', 'ApplicationFollowing', 'FollowingType'],
  },
};

/** "-05° 15' 30\"" and "05:15:30" as a number; NaN for anything else. */
function sexagesimal(value) {
  if (typeof value !== 'string') return value;
  const [, sign, ...parts] = /^\s*(-?)(\d+)\D+(\d+)\D+(\d+(?:[.,]\d+)?)\D*$/.exec(value) ?? [];
  const [whole, minutes, seconds] = parts.map((part) => Number(part.replace(',', '.')));
  return (sign ? -1 : 1) * (whole + minutes / 60 + seconds / 3600);
}

// A time without a zone comes from a driver that does not say that it is UTC.
const milliseconds = (time) => Date.parse(/(Z|[+-]\d\d:\d\d)$/.test(time) ? time : `${time}Z`);

function differs(path, a, b, { times = {}, moving = {} }, slewing) {
  if (JSON.stringify(a) === JSON.stringify(b)) return null;
  const text = `v3 ${JSON.stringify(a)}, ninaAPI ${JSON.stringify(b)}`;
  if (a === undefined || b === undefined) return text;
  // The text has no values here: they are different in every sample, and only the same text twice in a row counts.
  if (path in times) {
    const apart = Math.abs(milliseconds(a) - milliseconds(b));
    return apart <= times[path] * 1000 ? null : times[path] ? `more than ${times[path]} s apart` : text;
  }
  if (path in moving) {
    const apart = Math.abs(sexagesimal(a) - sexagesimal(b));
    if (Number.isNaN(apart)) return text;
    return slewing || apart <= moving[path] ? null : `more than ${moving[path]} apart`;
  }
  return text;
}

function isIntended(topic, path, ours, theirs) {
  if (RULES[topic]?.ignored?.includes(path)) return true;
  // Without a clock v3 leaves the time out, the ninaAPI delivers the year 1.
  if (topic === 'mount' && path === 'UTCDate') return ours.UTCDate === undefined && /^0001-/.test(theirs.UTCDate);
  // The ninaAPI for NINA keeps the last step of a guider that was disconnected.
  if (topic === 'guider' && path === 'LastGuideStep') return !ours.LastGuideStep && ours.State !== 'Guiding';
  // v3 has these only while connected.
  if (topic === 'guider' && ['State', 'RMSError'].includes(path)) return !ours.Connected && ours[path] === undefined;
  return false;
}

/** Map of field name to text for everything v3 and the ninaAPI say differently, except for what is intended. */
export function differences(topic, ours, theirs) {
  const found = new Map();
  const slewing = ours.Slewing || theirs.Slewing;
  const isObject = (value) => typeof value === 'object' && value !== null;
  const compare = (a, b, prefix) => {
    for (const key of new Set([...Object.keys(a), ...Object.keys(b)])) {
      const path = prefix + key;
      if (isIntended(topic, path, ours, theirs)) continue;
      const nested = isObject(a[key]) && isObject(b[key]) && a[key].length === b[key].length;
      if (nested) {
        compare(a[key], b[key], `${path}.`);
        continue;
      }
      const text = differs(path, a[key], b[key], RULES[topic] ?? {}, slewing);
      if (text) found.set(`${topic}.${path}`, text);
    }
  };
  compare(ours, theirs, '');
  return found;
}
