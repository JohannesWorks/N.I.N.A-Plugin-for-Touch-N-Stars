// Compares the topics sequence, images, autofocus and flats of the v3 contract with the old endpoints while the rig
// works. SENDS COMMANDS: it only accepts simulators, which have to be connected. Needs an empty sequence and leaves it
// empty again; the images it takes stay on the host.
//
//   node tools/v3-work-check.mjs <host> [sequence,images,autofocus,flats] [pluginPort=5000]
//
// Exit code 0: everything as expected. 1: something differs. 2: not started.
import { V3Client, exit, getJson, sleep } from './v3-client.mjs';

const [host, wanted = 'sequence,images,autofocus,flats', port = '5000'] = process.argv.slice(2);
if (!host) {
  console.error('usage: node tools/v3-work-check.mjs <host> [sequence,images,autofocus,flats] [pluginPort]');
  process.exit(2);
}
const address = `${host}:${port}`;
const nina = `http://${host}:${await getJson(`http://${address}/api/get-api-port`)}/v2/api`;
const NS = 'NINA.Sequencer.';
const NOTE = `${NS}SequenceItem.Utility.Annotation`;
const WAIT = `${NS}SequenceItem.Utility.WaitForTimeSpan`;
const EXPOSURE = `${NS}SequenceItem.Imaging.TakeExposure`;
const GROUP = `${NS}Container.SequentialContainer`;
const PARALLEL = `${NS}Container.ParallelContainer`;
const LOOP = `${NS}Conditions.LoopCondition`;
const TIMED = `${NS}Conditions.TimeSpanCondition`;

let failed = 0;
function check(name, ok, detail = '') {
  if (!ok) failed++;
  console.log(`${ok ? 'ok      ' : 'WRONG   '} ${name}${detail === '' ? '' : `: ${detail}`}`);
}
async function call(method, path, { query, body } = {}) {
  const response = await fetch(`http://${address}/api/${path}${query ? `?${new URLSearchParams(query)}` : ''}`, {
    method,
    signal: AbortSignal.timeout(60000),
    ...(method === 'POST' ? { body: body ? JSON.stringify(body) : '' } : {}),
  });
  const answer = await response.json();
  if (!response.ok || answer?.Success === false) throw new Error(`${path}: ${response.status} ${answer?.Error ?? ''}`);
  return answer;
}
const sequence = (method, path, query) => call(method, `sequence/${path}`, { query });
const add = async (targetId, type) => (await sequence('POST', 'add', { targetId, type })).Response.id;
const set = (id, propertyName, value) => sequence('POST', 'set', { id, propertyName, value });
// Not awaited: on NINA it answers when the sequence has ended
const start = () => sequence('POST', 'start', { skipValidation: true }).catch(() => {});
const areas = async () => (await sequence('GET', 'current')).filter((area) => area.Items);
const target = async () => (await areas()).find((area) => area.FullTypeName.endsWith('TargetAreaContainer')).Id;

const client = new V3Client(address);
const events = [];
client.onEvent = (event) => events.push({ at: Date.now(), ...event });
const topic = (name) => client.live?.topics[name];
async function until(condition, seconds = 15) {
  for (let i = 0; i < seconds * 10; i++) {
    const result = await condition();
    if (result) return result;
    await sleep(100);
  }
  return null;
}
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

/** What /api/sequence/status and the topic say differently, as one text per id and field. */
function sequenceDifferences(old, topic) {
  const found = [];
  const note = (what, ours, theirs) => ours !== theirs && found.push(`${what}: v3 ${ours}, old ${theirs}`);
  note('revision', topic.revision, old.Revision);
  note('running', topic.running, old.Running);
  for (const item of old.Items) {
    note(`${item.Id} status`, topic.status[item.Id] ?? 'CREATED', item.Status);
    const values = topic.values[item.Id] ?? {};
    if (item.CompletedIterations !== undefined) note(`${item.Id} loops`, values.CompletedIterations, item.CompletedIterations);
    if (item.RemainingTime && values.remainingUntil) {
      const [h, m, s] = item.RemainingTime.split(':').map(Number);
      const apart = (Date.parse(values.remainingUntil) - Date.now()) / 1000 - (h * 3600 + m * 60 + s);
      if (Math.abs(apart) > 2) found.push(`${item.Id} time left: ${apart.toFixed(1)} s apart`);
    }
  }
  const ids = new Set(old.Items.map((item) => item.Id));
  for (const id of [...Object.keys(topic.status), ...Object.keys(topic.values)]) if (!ids.has(id)) found.push(`${id} is unknown`);
  return found;
}
/** Until the sequence has ended. What differs in only one sample is a change on its way. */
async function watchSequence(during = async () => {}) {
  await until(() => topic('sequence')?.running, 10);
  const lasting = new Set();
  let before = [];
  let samples = 0;
  for (let end = Date.now() + 180000; Date.now() < end; samples++) {
    const old = await sequence('GET', 'status');
    const ours = topic('sequence');
    if (ours) {
      const now = sequenceDifferences(old, ours);
      for (const text of now) if (before.includes(text)) lasting.add(text);
      before = now;
      await during(ours);
      if (!old.Running && !ours.running) break;
    }
    // More than the second the topic may be behind
    await sleep(1300);
  }
  await sleep(1500);
  const last = sequenceDifferences(await sequence('GET', 'status'), topic('sequence'));
  check('sequence: the same as the old status all along', lasting.size === 0, `${samples} samples ${[...lasting].slice(0, 5).join('; ')}`);
  check('sequence: the same at the end', last.length === 0, last.slice(0, 5).join('; '));
}

async function checkSequence() {
  // New steps go to the top, so the last one comes first
  const area = await target();
  const side = await add(area, PARALLEL);
  const left = await add(side, WAIT);
  const right = await add(side, WAIT);
  await set(left, 'TimeDefinition', '4');
  await set(right, 'TimeDefinition', '7');
  const group = await add(area, GROUP);
  const loop = await add(group, LOOP);
  await set(loop, 'IterationsDefinition', '3').catch(() => set(loop, 'Iterations', '3'));
  await add(group, TIMED);
  const wait = await add(group, WAIT);
  await set(wait, 'TimeDefinition', '3');
  const off = await add(group, NOTE);
  await sequence('POST', 'enable', { id: off, enabled: false }).catch((error) => console.log(`  not disabled: ${error.message}`));
  const revision = (await sequence('GET', 'status')).Revision;
  check('sequence: edits arrive', await until(() => topic('sequence')?.revision === revision && topic('sequence').loaded, 3), revision);

  const running = new Set();
  const conditions = new Set();
  let edited = false;
  start();
  await watchSequence(async (ours) => {
    running.add(ours.runningItems.map(({ id }) => id).sort().join('+'));
    ours.activeConditions.forEach(({ id }) => conditions.add(id));
    if (edited || !ours.runningItems.some(({ id }) => id === wait)) return;
    edited = true;
    await add(area, NOTE);
    const changed = (await sequence('GET', 'status')).Revision;
    check('sequence: an edit while it runs arrives', changed !== revision && (await until(() => topic('sequence')?.revision === changed, 3)));
  });
  check('sequence: the running step was named', running.has(wait), [...running].join(', '));
  check('sequence: two steps side by side', running.has([left, right].sort().join('+')));
  check('sequence: the loop was named as active', conditions.has(loop));
  check('sequence: the loop has run three times', topic('sequence').values[loop]?.CompletedIterations === 3, JSON.stringify(topic('sequence').values[loop]));
  check('sequence: disabled step', topic('sequence').status[off] === 'DISABLED', topic('sequence').status[off]);
  const changes = events.filter((event) => event.topic === 'sequence').map((event) => event.at);
  await sleep(6000);
  const later = events.filter((event) => event.topic === 'sequence').length - changes.length;
  check('sequence: silent afterwards', later === 0, `${changes.length} events while it ran, ${later} after`);
  await sequence('POST', 'clear');
  check('sequence: clearing arrives', await until(() => topic('sequence')?.loaded === false, 3));
}

const IMAGE_FIELDS = ['Filename', 'ImageType', 'Filter', 'ExposureTime', 'CameraName', 'Temperature', 'Gain', 'Offset', 'TelescopeName', 'FocalLength', 'RmsText', 'Stars', 'HFR', 'HFRStDev', 'Mean', 'Median', 'StDev', 'Min', 'Max', 'IsBayered', 'TargetName'];
async function checkImages() {
  const before = topic('images').count;
  const from = events.length;
  const group = await add(await target(), GROUP);
  const loop = await add(group, LOOP);
  await set(loop, 'IterationsDefinition', '4').catch(() => set(loop, 'Iterations', '4'));
  const exposure = await add(group, EXPOSURE);
  await set(exposure, 'ExposureTimeDefinition', '1').catch(() => set(exposure, 'ExposureTime', '1'));
  start();
  await watchSequence();
  await until(() => topic('images').count === before + 4, 20);
  const saved = events.slice(from).filter((event) => event.topic === 'images' && event.type === 'saved').map((event) => event.data);
  check('images: every image is announced once', same(saved.map(({ number }) => number), [1, 2, 3, 4].map((i) => before + i)), saved.map(({ number }) => number).join(' '));
  check('images: the topic has the last one', topic('images').count === before + 4 && same(topic('images').last, saved.at(-1)));
  const history = (await getJson(`${nina}/image-history?all=true`)).Response;
  for (const image of saved) {
    const old = history.find(({ Filename }) => Filename === image.Filename);
    const differing = old && IMAGE_FIELDS.filter((field) => {
      const [a, b] = [image[field], old[field]];
      return a === undefined ? !(b === undefined || b === null || b === '' || b === 'NaN' || b === -1 || b === 0) : !same(a, b);
    });
    check(`images: ${image.Filename} as in the ninaAPI`, old && differing.length === 0, old ? differing.map((f) => `${f} v3 ${image[f]}, old ${old[f]}`).join('; ') : 'missing there');
  }
  await sequence('POST', 'clear');
}

async function autofocus(name, expected, during = async () => {}) {
  const before = topic('autofocus').lastRun;
  await call('GET', 'autofocus/start');
  const run = await until(() => topic('autofocus')?.run, 30);
  check(`autofocus ${name}: seen running`, run, JSON.stringify(run));
  check(`autofocus ${name}: started by the app`, run?.startedBy === 'app', run?.startedBy);
  let most = 0;
  const watch = setInterval(() => (most = Math.max(most, topic('autofocus')?.run?.points.length ?? 0)), 100);
  await during();
  const ended = await until(() => topic('autofocus')?.running === false, 300);
  clearInterval(watch);
  await until(() => !same(topic('autofocus').lastRun, before), 5);
  await sleep(4000);
  const { lastRun } = topic('autofocus');
  check(`autofocus ${name}: ${expected}`, ended && lastRun?.result === expected, `${most} points live; ${JSON.stringify(lastRun)?.slice(0, 700)}`);
  const old = await call('GET', 'autofocus/info');
  console.log(`         old: running ${old.autofocus_running}, error ${old.afError} ${old.afErrorText}`);
  return lastRun;
}
async function checkAutofocus() {
  const run = await autofocus('to its end', process.env.AF_RESULT ?? 'succeeded');
  if (run?.result === 'succeeded') {
    const report = (await getJson(`${nina}/equipment/focuser/last-af`)).Response;
    const equal = report.MeasurePoints.every(({ Position, Value }, i) => run.points[i]?.position === Position && Math.abs(run.points[i].value - Value) < 0.001);
    check('autofocus: the points of the report', equal && run.points.length === report.MeasurePoints.length, `${run.points.length} and ${report.MeasurePoints.length}`);
    check('autofocus: its position', Math.abs(run.position - report.CalculatedFocusPoint.Position) < 1, `${run.position} and ${report.CalculatedFocusPoint.Position}`);
  }
  await sleep(3000);
  await autofocus('stopped', 'canceled', async () => {
    await until(() => topic('autofocus')?.run?.points.length >= 1, 60);
    await call('GET', 'autofocus/stopp');
  });
}

async function checkFlats() {
  const from = events.length;
  const mismatches = new Set();
  let before = '';
  await call('POST', 'flats/multimode', { body: { mode: 'AutoExposure', filters: [{ filterId: 0, count: 3, meanTolerance: 100, minExposure: 0.1, maxExposure: 0.2 }, { filterId: 1, count: 2, meanTolerance: 100, minExposure: 0.1, maxExposure: 0.2 }] } });
  check('flats: seen running', await until(() => topic('flats')?.State === 'Running', 5));
  for (let end = Date.now() + 120000; Date.now() < end; ) {
    const old = (await call('GET', 'flats/status')).Response;
    const ours = topic('flats');
    const now = Object.keys(old)
      .filter((key) => !/At$/.test(key) && key !== 'Filters' && !same(old[key] ?? undefined, ours[key]))
      .map((key) => `${key}: v3 ${ours[key]}, old ${old[key]}`)
      .join('; ');
    if (now && now === before) mismatches.add(now);
    before = now;
    if (old.State !== 'Running' && ours.State !== 'Running') break;
    await sleep(1300);
  }
  check('flats: the same as the old status all along', mismatches.size === 0, [...mismatches].slice(0, 3).join(' | '));
  const { State, Error, Filters } = topic('flats');
  check('flats: finished', State === 'Finished' && !Error, `${State} ${Error ?? ''} ${JSON.stringify(Filters)}`);
  check('flats: events', true, events.slice(from).filter((event) => event.topic === 'flats').length);
}

const status = await sequence('GET', 'status');
if (status.Running || (await areas()).some((area) => area.Items.length + area.Triggers.length > 0)) {
  console.error('The sequence is running or not empty, nothing was changed.');
  await exit(2);
}
const { topics } = await getJson(`http://${address}/api/v3/state`);
for (const device of ['camera', 'focuser', 'filterwheel', 'flatdevice', 'mount']) {
  const { Connected, Name, DisplayName } = topics[device];
  if (Connected && !/simulator|manual/i.test(`${Name} ${DisplayName}`)) {
    console.error(`${device} "${Name}" is no simulator, nothing was changed.`);
    await exit(2);
  }
}
client.start();
await until(() => client.live);
for (const [name, run] of Object.entries({ sequence: checkSequence, images: checkImages, autofocus: checkAutofocus, flats: checkFlats })) {
  if (!wanted.split(',').includes(name)) continue;
  try {
    await run();
  } catch (error) {
    check(`${name}: ran to its end`, false, error.stack);
    if (name === 'sequence' || name === 'images') {
      await sequence('POST', 'stop').catch(() => {});
      await sleep(2000);
      await sequence('POST', 'clear').catch(() => {});
    }
  }
}
check('no gap in the events', client.problems.length === 0, client.problems.join('; '));
client.stop();
console.log(failed ? `RESULT: ${failed} wrong` : 'RESULT: ok');
await exit(failed ? 1 : 0);
