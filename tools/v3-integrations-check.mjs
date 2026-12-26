// Checks TPPA and Livestack through the v3 contract against a running rig which has both plugins.
// MOVES THE MOUNT, takes pictures and SAVES some of them (target "v3 check"; it deletes them again): it only accepts simulators.
//
//   node tools/v3-integrations-check.mjs <host> <part,part…> [command that stands in for ASTAP, see v3-goto-check.mjs]
//
// Parts: refusals, align, mountstop, manual, nina, shutdown, livestack.
import { sleep } from './v3-client.mjs';
import { startCheck, text, until } from './v3-check.mjs';

const [host, wanted, astap] = process.argv.slice(2);
if (!wanted) {
  console.error('usage: node tools/v3-integrations-check.mjs <host> <part,part…> [ASTAP]');
  process.exit(2);
}
const c = await startCheck(host);
const { check, get, post, put, remove, topic, job, expectEnd, expectRefusal } = c;
const tppa = () => topic('tppa');
const livestack = () => topic('livestack');

async function withSolver(part) {
  if (!astap) throw new Error('needs the command that stands in for ASTAP');
  const before = (await get('profile')).PlateSolveSettings;
  const settings = { ASTAPLocation: astap, ExposureTime: 1, DownSampleFactor: 2 };
  try {
    for (const [name, value] of Object.entries(settings)) await put('profile/value', { path: `PlateSolveSettings-${name}`, value });
    await part();
  } finally {
    for (const name of Object.keys(settings)) await put('profile/value', { path: `PlateSolveSettings-${name}`, value: before[name] });
  }
}
/** Away from the pole and the meridian, where TPPA can turn to the east. */
async function ready() {
  if (topic('mount').AtPark) await expectEnd('  unparked', await post('mount/unpark'), 'succeeded', 30);
  await until(() => !topic('mount').AtPark, 8);
  const goal = { rightAscension: (topic('mount').SiderealTime * 15 + 330) % 360, declination: topic('mount').SiteLatitude > 30 ? 50 : 10 };
  await expectEnd('  in place', await post('mount/slew', { ...goal, center: false }), 'succeeded', 120);
}
const settings = { manualMode: false, startFromCurrentPosition: true, eastDirection: true, exposureTime: 1, binning: 1 };
const start = (more = {}) => post('tppa/start', { ...settings, ...more });
const isIdle = () => until(() => tppa().state === 'idle', 30);
async function begin(more) {
  const started = await start(more);
  check('it starts', started.status === 202 && (await until(() => tppa().state === 'running', 20)), text(started));
  return started;
}
async function stands() {
  await sleep(2500);
  const place = () => [topic('mount').RightAscension * 15, topic('mount').Declination];
  const [ra, dec] = place();
  await sleep(3000);
  const [ra2, dec2] = place();
  return Math.abs(ra - ra2) < 0.2 && Math.abs(dec - dec2) < 0.1;
}

const parts = {
  async refusals() {
    const plugins = topic('plugins');
    check('both plugins are there', ['tppa', 'livestack'].every((name) => plugins[name].status === 'ready'), text(plugins));
    await ready();
    expectRefusal('a start without the mode', await post('tppa/start', { startFromCurrentPosition: true }), 'request.invalid');
    expectRefusal('an unknown filter', await start({ filter: 'no such filter' }), 'filterwheel.noSuchFilter');
    expectRefusal('a pause without an alignment', await post('tppa/pause'), 'tppa.notRunning');
    check('a stop without an alignment', (await post('tppa/stop')).status === 200);
    await expectEnd('  parked', await post('mount/park'), 'succeeded', 120);
    await until(() => topic('mount').AtPark, 8);
    expectRefusal('a start with a parked mount', await start(), 'mount.parked');
    await ready();
  },

  align: () => withSolver(async () => {
    await ready();
    const started = await begin();
    check('  the result of the last one is gone', !tppa().result && !tppa().inSequence);
    expectRefusal('  a second start', await start(), 'tppa.busy');
    expectRefusal('  a slew', await post('mount/slew', { rightAscension: 1, declination: 1, center: false }), 'mount.busy');
    expectRefusal('  a picture', await post('camera/capture', { duration: 1, save: false }), 'camera.busy');
    expectRefusal('  a filter', await post('filterwheel/change-filter', { filter: 1 }), 'filterwheel.busy');
    expectRefusal('  a sequence', await post('sequence/start', { skipValidation: true }), 'sequence.busy');
    check('  it says what it does', await until(() => tppa().status, 30), tppa().status);
    const measured = await until(() => tppa().last, 90);
    check('  it measures', measured && Number.isFinite(measured.TotalError), text(measured));

    check('a pause', (await post('tppa/pause')).status === 200);
    check('  the topic says so', await until(() => tppa().state === 'paused', 30), tppa().state);
    // As an app that was closed and opened again
    const seen = (await get('state')).topics;
    check('  a client that comes back sees it', seen.tppa.state === 'paused' && seen.jobs.some(({ id, state }) => id === started.jobId && state === 'running') && !!seen.tppa.last);
    const { number } = tppa().last;
    await sleep(6000);
    check('  and nothing is measured', tppa().last.number === number);
    check('it resumes', (await post('tppa/resume')).status === 200 && (await until(() => tppa().state === 'running', 20)));
    check('  and measures again', await until(() => tppa().last.number > number, 60), tppa().last.number);

    const began = Date.now();
    const stopped = await post('tppa/stop');
    check('it stops', stopped.status === 200, `${stopped.status} ${stopped.code ?? ''} after ${Date.now() - began} ms`);
    await expectEnd('  the job says so', started, 'canceled', 20);
    check('  the topic too, and keeps the last values', (await isIdle()) && tppa().result === 'stopped' && !!tppa().last, text(tppa()));
    check('  the mount stands', await stands());
    await expectEnd('  the camera is free again', await post('camera/capture', { duration: 0.1, save: false }), 'succeeded', 40);
  }),

  mountstop: () => withSolver(async () => {
    await ready();
    let started = await begin();
    const answer = await post('mount/stop');
    check('the stop of the mount', answer.status === 200, text(answer));
    await expectEnd('  ends the alignment', started, 'canceled', 60);
    check('  and the mount stands', await stands());
    // Right after the start: TPPA may not have begun yet
    await isIdle();
    started = await start();
    const early = await post('tppa/stop');
    check('a stop right after the start', early.status === 200, text(early));
    await expectEnd('  ends it', started, 'canceled', 30);
    check('  for good', !(await until(() => tppa().state !== 'idle', 6)) && (await stands()));
  }),

  manual: () => withSolver(async () => {
    await ready();
    const started = await begin({ manualMode: true });
    // It waits for the user to turn the mount after its first picture
    await sleep(12000);
    check('the manual mode waits for the user', job(started.jobId).state === 'running', tppa().status);
    check('the stop of the mount leaves it alone', (await post('mount/stop')).status === 200 && !(await until(() => job(started.jobId).state !== 'running', 4)));
    const began = Date.now();
    const stopped = await post('tppa/stop');
    check('it stops', stopped.status === 200, `${stopped.status} ${stopped.code ?? ''} after ${Date.now() - began} ms`);
    await expectEnd('  the job says so', started, 'canceled', 30);
    check('  the topic too', await isIdle(), text(tppa()));
  }),

  nina: () => withSolver(async () => {
    await ready();
    // The message of the ninaAPI reaches TPPA as if it had been started elsewhere
    const socket = new WebSocket(`ws://${c.address}/ws/nina/tppa`);
    await new Promise((resolve, reject) => Object.assign(socket, { onopen: resolve, onerror: reject }));
    socket.send(text({ Action: 'start-alignment', ManualMode: false, StartFromCurrentPosition: true, ExposureTime: 1, Binning: 1 }));
    check('one that was started elsewhere is seen', await until(() => tppa().state === 'running', 20), text(tppa()));
    check('  without a job', !topic('jobs').some(({ type, state }) => type === 'tppa.align' && state === 'running'));
    expectRefusal('  a start', await start(), 'tppa.busy');
    expectRefusal('  a slew', await post('mount/slew', { rightAscension: 1, declination: 1, center: false }), 'mount.busy');
    const stopped = await post('tppa/stop');
    check('  and stopped', stopped.status === 200 && (await isIdle()), text(stopped));

    const started = await begin();
    socket.send(text({ Action: 'stop-alignment' }));
    await expectEnd('a stop elsewhere ends the job', started, 'canceled', 60);
    socket.close();
  }),

  shutdown: () => withSolver(async () => {
    await ready();
    const started = await begin();
    const address = `http://${c.address}/api/secure-observatory`;
    const run = async (method, body) => (await fetch(address, { method, ...(body && { body: text(body) }), signal: AbortSignal.timeout(20000) })).json();
    await run('POST', { park: true, closeDome: false, closeCover: false, warmCamera: false, disconnect: false });
    const status = await until(async () => {
      const now = await run('GET');
      return now.state !== 'running' && now;
    }, 120);
    check('the shutdown gets through', status?.state === 'done', text(status?.steps?.map(({ id, state, message }) => `${id} ${state} ${message}`)));
    await expectEnd('  and has ended the alignment', started, 'canceled', 20);
    await sleep(5000);
    check('  the mount stays parked', topic('mount').AtPark === true);
    await ready();
  }),

  async livestack() {
    const saved = [];
    const filters = topic('filterwheel').AvailableFilters.slice(0, 3);
    const stacks = () => livestack().targets.find(({ target }) => target === 'v3 check')?.stacks ?? [];
    async function light(id) {
      if (topic('filterwheel').SelectedFilter?.Id !== id) await expectEnd('  filter', await post('filterwheel/change-filter', { filter: id }), 'succeeded', 60);
      const started = await post('camera/capture', { duration: 1, save: true, targetName: 'v3 check' });
      const result = await expectEnd('  a picture', started, 'succeeded', 90);
      if (result) saved.push(`${started.jobId.split('-')[0]}-${result.save.result.number}`);
    }
    const reset = async () => expectEnd('all stacks are removed', await post('livestack/reset'), 'succeeded', 60);
    try {
      if (livestack().targets.length > 0) await reset();
      check('it starts', (await post('livestack/start')).status === 200 && (await until(() => livestack().state === 'running', 10)));
      check('  a second time is fine', (await post('livestack/start')).status === 200);
      for (const { Id, Name } of filters) {
        await light(Id);
        check(`  is stacked for ${Name}`, await until(() => stacks().some(({ filter }) => filter === Name), 60), text(livestack()));
      }
      const [red, green, blue] = filters.map(({ Name }) => Name);
      const first = stacks()[0];
      const picture = await fetch(`http://${c.address}/api/v3/livestack/images/${first?.imageId}?maxDimension=600`, { signal: AbortSignal.timeout(60000) });
      check('the picture of a stack', picture.status === 200 && picture.headers.get('content-type')?.startsWith('image/jpeg'), `${(await picture.arrayBuffer()).byteLength} bytes`);
      await light(filters[0].Id);
      check('  another one after another frame', await until(() => stacks()[0].imageId !== first.imageId && stacks()[0].count === 2, 60), text(stacks()));
      expectRefusal('  the old one is gone', await get(`livestack/images/${first.imageId}`), 'livestack.notFound');

      expectRefusal('a combination of what is not there', await post('livestack/combine', { target: 'v3 check', red, green, blue: 'no such filter' }), 'livestack.noSuchStack');
      await expectEnd('a color combination', await post('livestack/combine', { target: 'v3 check', red, green, blue }), 'succeeded', 120);
      const color = await until(() => stacks().find(({ isColor, imageId }) => isColor && imageId), 20);
      check('  with the right counts', color?.redCount === 2 && color?.greenCount === 1 && color?.blueCount === 1, text(color));
      const rgb = await fetch(`http://${c.address}/api/v3/livestack/images/${color?.imageId}`, { signal: AbortSignal.timeout(60000) });
      check('  and a picture', rgb.status === 200, `${(await rgb.arrayBuffer()).byteLength} bytes`);
      await expectEnd('  it is removed', await post('livestack/remove-combination', { target: 'v3 check' }), 'succeeded', 60);
      check('  and gone', await until(() => !stacks().some(({ isColor }) => isColor), 10));

      check('it stops', (await post('livestack/stop')).status === 200 && (await until(() => livestack().state === 'stopped', 60)), livestack().state);
      check('  and keeps the stacks', stacks().length === 3);
      await reset();
      check('  none is left', await until(() => livestack().targets.length === 0, 5), text(livestack()));
    } finally {
      await post('livestack/stop');
      for (const id of saved) check('  the test picture is deleted', (await remove(`images/${id}`)).status === 200);
    }
  },
};

await c.run(parts, wanted);
