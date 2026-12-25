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
  stats = { events: 0, heartbeats: 0, changes: {}, connects: 0, resyncs: [] };
  problems = [];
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

// Deliberate differences: the ninaAPI never copies HasBattery and always answers false.
const IGNORED = new Set(['camera.HasBattery']);
const DATES = new Set(['camera.ExposureEndTime']);
export const TOPICS = { camera: 'equipment/camera/info' };

/** Map of field name to text for everything v3 and the ninaAPI say differently. */
export function differences(topic, ours, theirs) {
  const found = new Map();
  for (const key of new Set([...Object.keys(ours), ...Object.keys(theirs)])) {
    const name = `${topic}.${key}`;
    if (IGNORED.has(name)) continue;
    let [a, b] = [ours[key], theirs[key]];
    if (DATES.has(name)) [a, b] = [Date.parse(a), Date.parse(b)];
    [a, b] = [JSON.stringify(a), JSON.stringify(b)];
    if (a !== b) found.set(name, `v3 ${a}, ninaAPI ${b}`);
  }
  return found;
}
