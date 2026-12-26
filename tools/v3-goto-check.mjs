// Checks the commands of the mount and of the sequence of the v3 contract against a running rig.
// MOVES THE MOUNT, takes pictures and runs sequences: it only accepts simulators, and needs an empty sequence for the part
// "sequence". Leaves the mount unparked and standing, and the profile as it was.
//
//   node tools/v3-goto-check.mjs <host> <part,part…> [command that stands in for ASTAP]
//
// Parts: slew, park, stop, roof, center, rotate, centerstop, sequence. The three with "center" and rotate need the command, a
// file on that host which calls fake-astap.mjs.
import { sleep } from './v3-client.mjs';
import { startCheck, text, until } from './v3-check.mjs';

const [host, wanted, astap] = process.argv.slice(2);
if (!wanted) {
  console.error('usage: node tools/v3-goto-check.mjs <host> <part,part…> [ASTAP]');
  process.exit(2);
}
const c = await startCheck(host);
const { check, get, post, put, cancel, old, topic, job, ending, expectEnd, expectRefusal } = c;
const mount = () => topic('mount');

/** Degrees on the sky between two places; the mount tells its own in hours. */
function distance(a, b) {
  const [ra1, dec1, ra2, dec2] = [a.ra, a.dec, b.ra, b.dec].map((x) => (x * Math.PI) / 180);
  return (Math.acos(Math.min(1, Math.sin(dec1) * Math.sin(dec2) + Math.cos(dec1) * Math.cos(dec2) * Math.cos(ra1 - ra2))) * 180) / Math.PI;
}
async function position() {
  const { Response: info } = await old('equipment/mount/info');
  return { ra: info.RightAscension * 15, dec: info.Declination };
}
async function stands() {
  // NINA only asks the mount every 2 s
  await sleep(2500);
  const a = await position();
  await sleep(2500);
  return distance(a, await position()) < 0.1;
}
let turn = 0;
/** High in the sky, and far from where the mount is. In the epoch of J2000, half a degree from what the mount says at most. */
function target() {
  const now = { ra: mount().RightAscension * 15, dec: mount().Declination };
  for (;;) {
    const away = [-30, 30, -45, 45][turn++ % 4];
    const goal = { rightAscension: Math.round(((mount().SiderealTime * 15 + away + 360) % 360) * 1000) / 1000, declination: mount().SiteLatitude > 30 ? 50 : 10 };
    if (distance({ ra: goal.rightAscension, dec: goal.declination }, now) > 25) return goal;
  }
}
const near = (goal, place) => distance({ ra: goal.rightAscension, dec: goal.declination }, place) < 1;
const slew = (goal, more = {}) => post('mount/slew', { ...goal, center: false, ...more });
const moves = () => until(() => mount().Slewing, 8);
async function ready() {
  if (mount().AtPark) await expectEnd('  unparked', await post('mount/unpark'), 'succeeded', 30);
  await until(() => !mount().AtPark && !mount().Slewing, 8);
}
async function expectStop(name, how, started) {
  const began = Date.now();
  const answer = await how();
  check(name, answer.status === 200, `${answer.status} ${answer.code ?? ''} after ${Date.now() - began} ms`);
  await expectEnd('  the job says so', started, 'canceled', 20);
  check('  the mount stands', await stands());
}

/** Settings of the profile for the time of a part. */
async function withSettings(settings, part) {
  const profile = await get('profile');
  const before = [];
  try {
    for (const [path, value] of settings) {
      const [group, name] = path.split('-');
      before.push([path, profile[group][name]]);
      const answer = await put('profile/value', { path, value });
      if (answer.status !== 200) throw new Error(`${path}: ${text(answer)}`);
    }
    await part();
  } finally {
    for (const [path, value] of before) await put('profile/value', { path, value });
  }
}
const withSolver = (part) => {
  if (!astap) throw new Error('needs the command that stands in for ASTAP');
  return withSettings([['PlateSolveSettings-ASTAPLocation', astap], ['PlateSolveSettings-ExposureTime', 1], ['PlateSolveSettings-DownSampleFactor', 2],
    // NINA turns the dome along, and cannot compute it without a radius
    ['DomeSettings-DomeRadius_mm', 2000]], part);
};

/** The sequence is built with the old addresses, which stay for that. */
async function edit(method, path, query = {}) {
  const response = await fetch(`http://${c.address}/api/sequence/${path}?${new URLSearchParams(query)}`, { method, signal: AbortSignal.timeout(30000), ...(method === 'POST' && { body: '' }) });
  const body = await response.json().catch(() => null);
  if (!response.ok || body?.Success === false) throw new Error(`${path}: ${response.status} ${body?.Error ?? ''}`);
  return body;
}
const NS = 'NINA.Sequencer.';
const add = async (targetId, type) => (await edit('POST', 'add', { targetId, type: NS + type })).Response.id;
const area = async (name) => (await edit('GET', 'current')).find((entry) => entry.FullTypeName?.endsWith(`${name}AreaContainer`));

const parts = {
  async slew() {
    await ready();
    const goal = target();
    const requestId = `goto-${Date.now()}`;
    const started = await post('mount/slew', { ...goal, center: false, requestId });
    check('a slew is a job', started.status === 202, text(started));
    const again = await post('mount/slew', { ...goal, center: false, requestId });
    check('the same request again is the same job', again.jobId === started.jobId);
    await moves();
    expectRefusal('a second slew', await slew(target()), 'mount.busy');
    for (const command of ['park', 'home', 'unpark']) expectRefusal(command, await post(`mount/${command}`), 'mount.busy');
    expectRefusal('sync', await post('mount/sync', { rightAscension: 1, declination: 1 }), 'mount.busy');
    expectRefusal('a sequence', await post('sequence/start', { skipValidation: true }), 'sequence.busy');
    await expectEnd('it arrives', started, 'succeeded', 120);
    const place = await position();
    check('the mount is there', near(goal, place), `${text(goal)} ${text(place)}`);
    check('  and tracks', await until(() => mount().TrackingEnabled, 8));
    for (const mode of ['Stopped', 'Sidereal']) {
      const { status } = await put('mount/tracking', { mode });
      check(`tracking ${mode}`, status === 200 && (await until(() => mount().TrackingMode === mode, 8)));
    }
    expectRefusal('a tracking mode that does not exist', await put('mount/tracking', { mode: 'Fast' }), 'request.invalid');
    expectRefusal('a place that does not exist', await slew({ rightAscension: 361, declination: 0 }), 'request.invalid');
    expectRefusal('an angle without centering', await slew(goal, { positionAngle: 10 }), 'request.invalid');
    const { status } = await post('mount/sync', { rightAscension: goal.rightAscension, declination: goal.declination + 0.3 });
    const after = await position();
    check('a sync', status === 200 && near({ ...goal, declination: goal.declination + 0.3 }, after), text(after));
  },

  async park() {
    await ready();
    await expectEnd('  away from the park position', await slew(target()), 'succeeded', 120);
    const result = await expectEnd('it parks', await post('mount/park'), 'succeeded', 120);
    check('  and says so', result?.atPark === true && (await until(() => mount().AtPark, 8)));
    expectRefusal('a slew of the parked mount', await slew(target()), 'mount.parked');
    expectRefusal('home', await post('mount/home'), 'mount.parked');
    await expectEnd('parking again changes nothing', await post('mount/park'), 'succeeded', 10);
    await expectEnd('it unparks', await post('mount/unpark'), 'succeeded', 30);
    check('  and says so', await until(() => !mount().AtPark, 8));
    await expectEnd('  away from home', await slew(target()), 'succeeded', 120);
    await expectEnd('it goes home', await post('mount/home'), 'succeeded', 150);
    check('  and says so', await until(() => mount().AtHome, 8));
    await expectEnd('  and stays there', await post('mount/home'), 'succeeded', 10);
  },

  async stop() {
    for (const command of ['slew', 'park', 'home']) {
      await ready();
      if (command !== 'slew') await expectEnd(`  away before ${command}`, await slew(target()), 'succeeded', 120);
      const goal = target();
      const begin = () => (command === 'slew' ? slew(goal) : post(`mount/${command}`));
      let started = await begin();
      await moves();
      await expectStop(`the stop ends ${command}`, () => post('mount/stop'), started);
      if (command === 'slew') check('  before it was there', !near(goal, await position()));
      if (command === 'park') check('  and it is not parked', !mount().AtPark);
      started = await begin();
      await sleep(700);
      await expectStop(`canceling the job ends ${command}`, () => cancel(started.jobId), started);
    }
    // At once: the driver may not have begun yet
    let started = await slew(target());
    await expectStop('a stop right after the start', () => post('mount/stop'), started);
    started = await slew(target());
    await moves();
    const socket = new WebSocket(`ws://${c.address}/ws/mount`);
    await new Promise((resolve) => (socket.onmessage = resolve));
    await expectStop('the stop of /ws/mount', async () => {
      socket.send(text({ type: 'stop' }));
      return { status: 200 };
    }, started);
    socket.close();
    started = await slew(target());
    await moves();
    await old('equipment/mount/slew/stop');
    const end = await ending(started, 60);
    check('a stop in NINA is no success', ['failed mount.notReached', 'failed mount.slewFailed', 'canceled'].includes(end), end);
    check('  and the mount stands', await stands());
    const answer = await post('mount/stop');
    check('a stop of a mount that stands', answer.status === 200, text(answer));
  },

  async roof() {
    if (topic('dome').ShutterStatus !== 'ShutterClosed') await expectEnd('  the roof is closed', await post('dome/close'), 'succeeded', 90);
    await expectEnd('  the mount is parked', await post('mount/park'), 'succeeded', 120);
    await until(() => mount().AtPark, 8);
    await withSettings([['DomeSettings-RefuseUnparkWithoutShutterOpen', true]], async () => {
      expectRefusal('unparking below a closed roof', await post('mount/unpark'), 'mount.shutterNotOpen');
      await expectEnd('  the roof opens', await post('dome/open'), 'succeeded', 90);
      await until(() => topic('dome').ShutterStatus === 'ShutterOpen', 8);
      await expectEnd('unparking below an open roof', await post('mount/unpark'), 'succeeded', 30);
    });
    await until(() => !mount().AtPark, 8);
    const closing = await post('dome/close');
    expectRefusal('a slew while the roof closes', await slew(target()), 'mount.busy');
    await expectEnd('parking while the roof closes', await post('mount/park'), 'succeeded', 120);
    await expectEnd('  the roof closes', closing, 'succeeded', 120);
    await ready();
  },

  center: () => withSolver(async () => {
    await ready();
    const goal = target();
    const started = await slew(goal, { center: true });
    const steps = [];
    let isRefused = false;
    await until(async () => {
      const now = job(started.jobId);
      const step = now?.progress?.step;
      if (step && step !== steps.at(-1)) steps.push(step);
      if (step === 'solving' && !isRefused) {
        isRefused = true;
        expectRefusal('a capture meanwhile', await post('camera/capture', { duration: 1, save: false }), 'camera.busy');
        expectRefusal('a sequence meanwhile', await post('sequence/start', { skipValidation: true }), 'sequence.busy');
      }
      return now && now.state !== 'running';
    }, 150);
    await expectEnd('it centers', started, 'succeeded', 5);
    check('  with all its steps', ['slewing', 'solving', 'centering'].every((step) => steps.includes(step)), steps.join(' '));
    check('  and is there', near(goal, await position()), text(await position()));
    await expectEnd('  the camera is free again', await post('camera/capture', { duration: 0.1, save: false }), 'succeeded', 40);
  }),

  rotate: () => withSolver(async () => {
    await ready();
    const positionAngle = (Math.round(topic('rotator').MechanicalPosition) + 10 + 40) % 360;
    const before = topic('rotator').MechanicalPosition;
    await expectEnd('it centers and rotates', await slew(target(), { center: true, positionAngle }), 'succeeded', 180);
    await sleep(2500);
    const turned = (topic('rotator').MechanicalPosition - before + 360) % 180;
    check('  by the angle', Math.abs(turned - 40) < 2, `${turned}°`);
  }),

  centerstop: () => withSolver(async () => {
    await ready();
    for (const wantedStep of ['slewing', 'solving', 'centering']) {
      const started = await slew(target(), { center: true });
      const reached = await until(() => job(started.jobId)?.progress?.step === wantedStep || (job(started.jobId)?.state ?? 'running') !== 'running', 90);
      if (wantedStep === 'slewing') await moves();
      check(`  during ${wantedStep}`, reached && job(started.jobId).state === 'running');
      await expectStop(`the stop during ${wantedStep}`, () => post('mount/stop'), started);
      const place = await position();
      await sleep(6000);
      check('  and nothing sends it off again', distance(place, await position()) < 0.1);
    }
    await expectEnd('the camera is free again', await post('camera/capture', { duration: 0.1, save: false }), 'succeeded', 40);
    const started = await slew(target(), { center: true });
    await moves();
    await old('equipment/mount/slew/stop');
    const end = await ending(started, 90);
    check('a stop in NINA ends the centering', ['failed mount.notReached', 'failed mount.slewFailed'].includes(end), end);
  }),

  async sequence() {
    const now = topic('sequence');
    const areas = (await edit('GET', 'current')).filter((entry) => entry.Items);
    if (now.running || areas.some((entry) => entry.Items.length > 0)) throw new Error('the sequence is not empty');
    const names = async () => (await get('sequence/available')).sequences;
    const name = `v3 check ${Date.now()}`;
    let saved = null;
    try {
      expectRefusal('an empty sequence', await post('sequence/start', { skipValidation: false }), 'sequence.empty');
      expectRefusal('a stop of what does not run is fine, skipping', await post('sequence/skip', { to: 'next' }), 'sequence.notRunning');
      const targets = (await area('Target')).Id;
      const dso = await add(targets, 'Container.DeepSkyObjectContainer');
      const waits = [];
      for (let i = 0; i < 2; i++) {
        const wait = await add(dso, 'SequenceItem.Utility.WaitForTimeSpan');
        await edit('POST', 'set', { id: wait, propertyName: 'TimeDefinition', value: '60' });
        waits.push(wait);
      }
      const last = await add((await area('End')).Id, 'SequenceItem.Utility.WaitForTimeSpan');
      await edit('POST', 'set', { id: last, propertyName: 'TimeDefinition', value: '4' });

      const goal = { name: 'M 31', rightAscension: 10.6847, declination: 41.269, positionAngle: 35.5 };
      const set = await put('sequence/target', { index: 0, ...goal });
      check('the target is set', set.status === 200, text(set));
      expectRefusal('a target that is not there', await put('sequence/target', { index: 7, ...goal }), 'sequence.noSuchTarget');

      const folder = (await get('profile')).SequenceSettings.DefaultSequenceFolder;
      saved = `${folder.replace(/[\\/]$/, '')}${folder.includes('\\') ? '\\' : '/'}${name}.json`;
      await edit('POST', 'save', { filePath: saved });
      check('the saved file is available', (await names()).includes(name));
      await edit('POST', 'clear');
      const loaded = await post('sequence/load', { name });
      check('it loads by name', loaded.status === 200 && (await until(() => topic('sequence').targetCount === 1, 8)), text(loaded));
      expectRefusal('a name that is not there', await post('sequence/load', { name: 'no such sequence' }), 'sequence.notFound');
      expectRefusal('content that is none', await post('sequence/load', { content: { a: 1 } }), 'sequence.notLoaded');
      check('  the one before stays', topic('sequence').targetCount === 1);

      const running = () => topic('sequence').running;
      let started = await post('sequence/start', { skipValidation: true });
      check('it starts', started.status === 200, text(started));
      check('  and the topic says so', await until(running, 8));
      expectRefusal('a second start', await post('sequence/start', { skipValidation: true }), 'sequence.running');
      expectRefusal('a reset while it runs', await post('sequence/reset'), 'sequence.running');
      expectRefusal('loading while it runs', await post('sequence/load', { name }), 'sequence.running');
      await sleep(1500);
      const first = text(topic('sequence').runningItems);
      const skipped = await post('sequence/skip', { to: 'next' });
      check('it skips to the next', skipped.status === 200 && (await until(() => topic('sequence').runningItems.length > 0 && text(topic('sequence').runningItems) !== first, 8)), text(skipped));
      const toEnd = await post('sequence/skip', { to: 'end' });
      check('it skips to the end', toEnd.status === 200 && (await until(() => !running(), 25)), text(toEnd));

      const reset = await post('sequence/reset');
      check('it is reset', reset.status === 200, text(reset));
      started = await post('sequence/start', { skipValidation: true });
      check('it starts again', started.status === 200 && (await until(running, 8)), text(started));
      await expectEnd('it stops', await post('sequence/stop'), 'succeeded', 30);
      check('  and the topic says so', await until(() => !running(), 8));
      await expectEnd('a stop without a run', await post('sequence/stop'), 'succeeded', 10);

      // The camera is there, so what is missing is a filter or a guider
      const dither = await add((await area('Target')).Id, 'SequenceItem.Guider.Dither');
      const issues = await post('sequence/start', { skipValidation: false });
      check('a start with issues names them', issues.code === 'sequence.hasIssues' && issues.message.length > 5, text(issues));
      check('  and does not run', !running());
      await edit('POST', 'remove', { id: dither }).catch(() => {});
    } finally {
      await post('sequence/stop').then((stopping) => ending(stopping, 30));
      await edit('POST', 'clear');
      if (saved) await edit('DELETE', 'delete', { filePath: saved });
    }
    check('the file is gone', !(await names()).includes(name));
  },
};

await c.run(parts, wanted);
