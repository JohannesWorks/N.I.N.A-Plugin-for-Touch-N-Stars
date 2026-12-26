// Checks profile, application, flat panel, flats and guider of the v3 contract against a running NINA or PINS.
// MOVES THE COVER, TAKES FLATS, GUIDES AND SWITCHES THE PROFILE: it refuses to start unless every connected device is a simulator.
// Changes only a copy of the active profile and deletes it again.
//
//   node tools/v3-rig-check.mjs <host> <part,part…>
//
// Parts: application, profile, cover, flats, guider, night, sequence. `guider` needs PHD2 or tools/phd2-sim.mjs where the profile looks for it.
// `sequence` builds a sequence of its own, starts it and clears it. Exit code 0: everything as expected. 1: something differs. 2: not started.
import { startCheck, text, until } from './v3-check.mjs';
import { getJson, sleep } from './v3-client.mjs';

const [host, wanted] = process.argv.slice(2);
if (!host || !wanted) {
  console.error('usage: node tools/v3-rig-check.mjs <host> <part,part…>');
  process.exit(2);
}
const { address, client, check, get, post, put, remove, cancel, old, topic, job, ending, expectEnd, expectRefusal, run } = await startCheck(host);
const PINS = client.live.capabilities.guideCamera;

/** Every path at which two answers differ, without the fields a rule names. */
function differing(ours, theirs, ignore = [], path = '') {
  if (ours === null || theirs === null || typeof ours !== 'object' || typeof theirs !== 'object') {
    return Object.is(ours ?? null, theirs ?? null) || (typeof ours === 'number' && Math.abs(ours - theirs) < 1e-6) ? [] : [`${path}: ${text(ours)} | ${text(theirs)}`];
  }
  return [...new Set([...Object.keys(ours), ...Object.keys(theirs)])]
    .filter((key) => !ignore.includes(key))
    .flatMap((key) => differing(ours[key], theirs[key], ignore, `${path}${path && '.'}${key}`));
}

async function checkApplication() {
  const info = await get('application');
  const apart = Math.abs(Date.parse(info.time) - Date.now());
  check('application', info.version && Date.parse(info.startedAt) < Date.now() && apart < 5000, `${text(info)}, clocks ${apart} ms apart`);
  check('application: version as the old one', (await old('version/nina')).Response === info.version, info.version);
  const { plugins } = await get('application/plugins');
  const known = (await old('application/plugins').catch(() => ({}))).Response;
  check('application: plugins', plugins.length > 0 && (!known || [...plugins].sort().join() === [...known].sort().join()), `${plugins.length}, old ${known?.length}`);
  const { events, session } = await get('application/events');
  check('application: events', session === client.live.session && events.some(({ Event }) => Event === 'CAMERA-CONNECTED'), `${events.length}`);
  const last = events.at(-1).id;
  await expectEnd('application: a filter wheel comes and goes', await post('filterwheel/disconnect'), 'succeeded');
  await expectEnd('application: and is back', await post('filterwheel/connect'), 'succeeded');
  const news = (await get(`application/events?after=${last}`)).events.map(({ Event }) => Event);
  // NINA itself tells a disconnect twice
  check('application: only what is new', [...new Set(news)].join() === 'FILTERWHEEL-DISCONNECTED,FILTERWHEEL-CONNECTED', news.join());
  const history = (await old('event-history')).Response.map(({ Event }) => Event).filter((name) => /-(DIS)?CONNECTED$/.test(name));
  const ours = (await get('application/events')).events.map(({ Event }) => Event).filter((name) => /-(DIS)?CONNECTED$/.test(name));
  // On PINS the old history knows nothing of rotator, switch and weather
  const told = ours.filter((name) => history.includes(name));
  check('application: connections as in the old history', history.slice(-8).join() === told.slice(-8).join(), `${told.slice(-4)} | ${history.slice(-4)}`);
}

async function checkProfile() {
  const profile = await get('profile');
  const { revision, status, ...ours } = profile;
  const theirs = (await old('profile/show?active=true')).Response;
  const wrong = differing(ours, theirs, ['AstrometryAPIKey', 'PinPointAllSkyApiKey', 'PluginSettings', 'LastUsed']);
  check('profile: as the ninaAPI', wrong.length === 0, `${Object.keys(ours).length} sections; ${wrong.slice(0, 5).join('; ')}`);
  check('profile: the topic', topic('profile').id === ours.Id && topic('profile').revision >= revision, text(topic('profile')));
  check('profile: no secrets', !('AstrometryAPIKey' in ours.PlateSolveSettings) && !('PinPointAllSkyApiKey' in ours.PlateSolveSettings));
  const horizon = await get('profile/horizon');
  check('profile: horizon', horizon.Azimuths?.length === horizon.Altitudes?.length, `${horizon.Azimuths?.length} points`);
  const { profiles } = await get('profile/list');
  check('profile: list', profiles.filter(({ IsActive }) => IsActive).length === 1, profiles.map(({ Name }) => Name).join());

  const original = ours.Id;
  const { id: copy } = await post('profile/clone', { id: original });
  check('profile: clone', copy && copy !== original, copy);
  try {
    expectRefusal('profile: remove the active one', await remove(`profile/${original}`), 'profile.isActive');
    await expectEnd('profile: switch to the copy', await put('profile/active', { id: copy }), 'succeeded', 30);
    check('profile: the topic follows', await until(() => topic('profile').id === copy, 5), topic('profile').name);
    check('profile: devices stay connected', topic('camera').Connected && topic('mount').Connected);
    const before = topic('profile').revision;
    const set = await put('profile/value', { path: 'TelescopeSettings-FocalLength', value: 777 });
    check('profile: set a value', set.status === 200 && set.value === 777, text(set));
    // NINA saves a second later and drops what it has not saved
    await expectEnd('profile: switch away at once', await put('profile/active', { id: original }), 'succeeded', 30);
    check('profile: the other one is untouched', (await get('profile')).TelescopeSettings.FocalLength === ours.TelescopeSettings.FocalLength);
    await expectEnd('profile: and back', await put('profile/active', { id: copy }), 'succeeded', 30);
    check('profile: the value is still there', (await get('profile')).TelescopeSettings.FocalLength === 777, (await get('profile')).TelescopeSettings.FocalLength);
    check('profile: the revision grows', topic('profile').revision > before, `${before} > ${topic('profile').revision}`);
    expectRefusal('profile: a number as text', await put('profile/value', { path: 'TelescopeSettings-FocalLength', value: '500' }), 'request.invalid');
    expectRefusal('profile: no such value', await put('profile/value', { path: 'TelescopeSettings-Nonsense', value: 1 }), 'profile.noSuchSetting');
    expectRefusal('profile: a secret', await put('profile/value', { path: 'PlateSolveSettings-AstrometryAPIKey', value: 'x' }), 'profile.noSuchSetting');
    expectRefusal('profile: horizon that does not exist', await put('profile/value', { path: 'AstrometrySettings-HorizonFilePath', value: '/not/there.hrz' }), 'profile.horizonNotLoaded');
    for (const [path, value] of [['CameraSettings-Gain', null], ['CameraSettings-Gain', 120], ['FocuserSettings-AutoFocusStepSize', 33], ['Description', 'v3 check'], ['PlateSolveSettings-Filter', null]]) {
      const answer = await put('profile/value', { path, value });
      check(`profile: ${path} = ${text(value)}`, answer.status === 200 && answer.value === value, text(answer));
    }
    const revisionNow = topic('profile').revision;
    await old('profile/change-value?settingpath=TelescopeSettings-FocalRatio&newValue=6.5');
    check('profile: a change over the old way is told', await until(() => topic('profile').revision > revisionNow, 5) && (await get('profile')).TelescopeSettings.FocalRatio === 6.5);
    const { index } = await post('flats/add-trained-setting');
    const trained = { Filter: 0, Gain: 100, Offset: 10, Brightness: 50, Time: 1.5, Binning: { X: 2, Y: 2 } };
    const written = await put('flats/trained-setting', { index, ...trained });
    const read = (await get('flats/trained-settings')).settings[index];
    check('profile: trained flats', written.status === 200 && read?.Time === 1.5 && read.Binning.X === 2, `${text(written)} ${text(read)}`);
    check('profile: remove trained flats', (await post('flats/remove-trained-setting', { index })).status === 200 && (await get('flats/trained-settings')).settings.length === index);
    const camera = await post('camera/capture', { duration: 5 });
    expectRefusal('profile: switch during a job', await put('profile/active', { id: original }), 'profile.busy');
    await cancel(camera.jobId);
    await ending(camera);
  } finally {
    await expectEnd('profile: back to the first', await put('profile/active', { id: original }), 'succeeded', 40);
    const gone = await remove(`profile/${copy}`);
    check('profile: remove the copy', gone.status === 200 && !(await get('profile/list')).profiles.some(({ Id }) => Id === copy), text(gone));
  }
}

const cover = () => topic('flatdevice').CoverState;
async function checkCover() {
  await expectEnd('cover: open', await post('flatdevice/open'), 'succeeded', 60);
  check('cover: the topic', await until(() => cover() === 'Open', 5), cover());
  const closing = await post('flatdevice/close');
  await sleep(300);
  const light = await put('flatdevice/light', { enabled: true });
  await expectEnd('cover: closed', closing, 'succeeded', 60);
  await expectEnd('cover: light meanwhile', light, 'succeeded', 30);
  check('cover: the topic', await until(() => cover() === 'Closed' && topic('flatdevice').LightOn, 5), `${cover()} ${topic('flatdevice').LightOn}`);
  const { MinBrightness: least, MaxBrightness: most } = topic('flatdevice');
  const middle = Math.round((Math.max(1, least) + most) / 2);
  const result = await expectEnd('cover: brightness', await put('flatdevice/brightness', { brightness: middle }), 'succeeded', 30);
  check('cover: the brightness in the topic', await until(() => topic('flatdevice').Brightness === result?.brightness, 5), `${middle} > ${result?.brightness}`);
  expectRefusal('cover: too bright', await put('flatdevice/brightness', { brightness: most + 1 }), 'flatdevice.outOfRange');
  await expectEnd('cover: light off', await put('flatdevice/light', { enabled: false }), 'succeeded', 30);
  const opening = await post('flatdevice/open');
  await sleep(200);
  const again = await post('flatdevice/close');
  const first = await ending(opening, 40);
  check('cover: closing ends an opening', ['canceled', 'succeeded'].includes(first), first);
  await expectEnd('cover: and closes', again, 'succeeded', 60);
  check('cover: closed', await until(() => cover() === 'Closed', 5), cover());
  const canceled = await post('flatdevice/open');
  await sleep(200);
  await cancel(canceled.jobId);
  const end = await ending(canceled, 30);
  await sleep(2500);
  check('cover: cancel an opening', ['canceled', 'succeeded'].includes(end), `${end}, now ${cover()}`);
  const settings = await get('flatdevice/settings');
  check('cover: settings of the driver', settings.status === 200, text(settings));
  await expectEnd('cover: closed at the end', await post('flatdevice/close'), 'succeeded', 60);
}

async function checkFlats() {
  // The profile may hold values the simulator does not take
  const filter = (filterId, count) => ({ filterId, count, gain: 100, offset: 10, meanTolerance: 100, minExposure: 0.1, maxExposure: 0.3 });
  const started = await post('flats/start', { mode: 'AutoExposure', filters: [filter(0, 2), filter(1, 2)], keepClosed: true, targetName: 'v3 check' });
  check('flats: the topic', await until(() => topic('flats').State === 'Running', 5), text(topic('flats')).slice(0, 200));
  expectRefusal('flats: a second run', await post('flats/start', { mode: 'AutoExposure', filters: [filter(0, 1)] }), 'flats.busy');
  expectRefusal('flats: a capture meanwhile', await post('camera/capture', { duration: 1 }), 'camera.busy');
  const result = await expectEnd('flats: finished', started, 'succeeded', 150);
  check('flats: the run of the topic', result?.runId && topic('flats').RunId === result.runId && topic('flats').State === 'Finished', text(topic('flats')).slice(0, 300));
  for (const [name, stop] of [['stop', () => post('flats/stop')], ['cancel', (id) => cancel(id)], ['the old stop', async () => (await fetch(`http://${address}/api/flats/stop`)).json()]]) {
    const long = await post('flats/start', { mode: 'AutoExposure', filters: [filter(0, 200)] });
    await sleep(3000);
    await stop(long.jobId);
    await expectEnd(`flats: ended by ${name}`, long, 'canceled', 60);
    check(`flats: ${name}: nothing is left on`, await until(() => !topic('camera').IsExposing && !topic('flatdevice').LightOn, 8), `exposing ${topic('camera').IsExposing}, light ${topic('flatdevice').LightOn}`);
  }
  expectRefusal('flats: stop without a run is no error', { ...(await post('flats/stop')), status: 400, code: 'fine' }, 'fine');
  expectRefusal('flats: no mode', await post('flats/start', { filters: [filter(0, 1)] }), 'request.invalid');
  expectRefusal('flats: no such filter', await post('flats/start', { mode: 'AutoExposure', filters: [filter(99, 1)] }), 'request.invalid');
}

const guider = () => topic('guider');
async function checkGuider() {
  if (guider().Connected) await expectEnd('guider: disconnect', await post('guider/disconnect'), 'succeeded');
  expectRefusal('guider: start without one', await post('guider/start', { calibrate: false }), 'guider.notConnected');
  await expectEnd('guider: connect PHD2', await post('guider/connect', { deviceId: 'PHD2_Single' }), 'succeeded', 90);
  await expectEnd('guider: start', await post('guider/start', { calibrate: false }), 'succeeded', 240);
  check('guider: guides', guider().State === 'Guiding', guider().State);
  await sleep(6000);
  const { Steps: steps, session, PixelScale } = await get('guider/history');
  check('guider: history', session === client.live.session && steps.length >= 3 && steps.every(({ id }, i) => i === 0 || id === steps[i - 1].id + 1), `${steps.length} steps, ${PixelScale}, ${text(steps.at(-1))}`);
  const later = (await get(`guider/history?after=${steps.at(-1).id}`)).Steps;
  check('guider: only new steps', later.every(({ id }) => id > steps.at(-1).id) && later.length <= 3, `${later.length}`);
  const [graph, theirs] = await Promise.all([get('guider/graph'), old('equipment/guider/graph')]);
  const { status, ...ours } = graph;
  check('guider: graph has the fields of the old one', Object.keys(ours).sort().join() === Object.keys(theirs.Response).sort().join() && Math.abs(ours.GuideSteps.length - theirs.Response.GuideSteps.length) <= 1,
    `${ours.GuideSteps.length} | ${theirs.Response.GuideSteps.length} ${Object.keys(ours)}`);
  expectRefusal('guider: calibrate while it guides', await post('guider/start', { calibrate: true }), 'guider.isGuiding');
  await expectEnd('guider: start while it guides', await post('guider/start', { calibrate: false }), 'succeeded', 20);
  const from = Date.now();
  const stop = await post('guider/stop');
  check('guider: stop', stop.status === 200 && (await until(() => guider().State !== 'Guiding', 3)), `${text(stop)} after ${Date.now() - from} ms, ${guider().State}`);
  check('guider: stop again is no error', (await post('guider/stop')).status === 200);
  for (const [name, end] of [['cancel', (id) => cancel(id)], ['stop', () => post('guider/stop')]]) {
    const start = await post('guider/start', { calibrate: true });
    await until(() => guider().State !== 'Stopped', 20);
    await sleep(1500);
    const state = guider().State;
    const since = Date.now();
    const answer = await end(start.jobId);
    await expectEnd(`guider: ${name} during a start (${state})`, start, 'canceled', 45);
    await sleep(3000);
    check(`guider: PHD2 has really stopped after ${name}`, guider().State === 'Stopped', `${guider().State}, ${text(answer)}, ${Date.now() - since - 3000} ms`);
  }
  check('guider: clear the graph', (await post('guider/clear-graph')).status === 200 && (await get('guider/graph')).GuideSteps.length <= 1);
  check('guider: the history stays', (await get('guider/history')).Steps.length >= steps.length);
  await expectEnd('guider: guides again', await post('guider/start', { calibrate: false }), 'succeeded', 240);
}

/** The shutdown at the end of the night ends what the commands of this contract have started. */
async function checkNight() {
  const url = `http://${address}/api/secure-observatory`;
  const shutdown = async (options) => {
    await fetch(url, { method: 'POST', body: text({ Park: true, CloseDome: false, CloseCover: true, WarmCamera: false, Disconnect: false, ...options }) });
    return until(async () => {
      const status = await getJson(url);
      return !/running/i.test(status.state ?? status.State) && status;
    }, 200);
  };
  await expectEnd('night: cool first', await post('camera/cool', { temperature: topic('camera').Temperature - 5, minutes: 0 }), 'succeeded', 120);
  const capture = await post('camera/capture', { duration: 120 });
  const ramp = await post('camera/warm', { minutes: 60 });
  await post('flatdevice/open');
  await until(() => topic('camera').IsExposing, 8);
  const start = guider()?.Connected && (await post('guider/start', { calibrate: true }));
  if (start) await until(() => guider().State === 'Calibrating', 8);
  const end = await shutdown({ WarmCamera: true, WarmMinutes: 0 });
  if (start) await expectEnd('night: the start of the guider is canceled', start, 'canceled', 10);
  await expectEnd('night: the capture is canceled', capture, 'canceled', 10);
  check('night: the slow warming made way', !/running/.test(await ending(ramp, 10)), await ending(ramp, 1));
  check('night: done', (end?.state ?? end?.State) === 'done' || /done/i.test(text(end)), text(end)?.slice(0, 900));
  await until(() => cover() === 'Closed' && !topic('camera').CoolerOn, 8);
  check('night: cover closed, cooler off, parked', cover() === 'Closed' && !topic('camera').CoolerOn && topic('mount').AtPark, `${cover()} ${topic('camera').CoolerOn} ${topic('mount').AtPark}`);
  check('night: does not guide', !guider()?.Connected || guider().State === 'Stopped', guider()?.State);
  await old('equipment/mount/unpark').catch(() => {});
}

/** A sequence may be started while a client takes a picture; neither loses its exposure. Needs an empty sequence. */
async function checkSequence() {
  const call = async (method, path, query) => {
    const response = await fetch(`http://${address}/api/sequence/${path}${query ? `?${new URLSearchParams(query)}` : ''}`, { method, ...(method === 'POST' ? { body: '' } : {}) });
    const answer = await response.json();
    if (!response.ok || answer?.Success === false) throw new Error(`${path}: ${response.status} ${answer?.Error ?? ''}`);
    return answer;
  };
  const add = async (targetId, type) => (await call('POST', 'add', { targetId, type: `NINA.Sequencer.${type}` })).Response.id;
  const set = (id, propertyName, value) => call('POST', 'set', { id, propertyName, value: String(value) });
  const set2 = (id, name, value) => set(id, `${name}Definition`, value).catch(() => set(id, name, value));
  const area = (await call('GET', 'current')).find(({ FullTypeName }) => FullTypeName?.endsWith('TargetAreaContainer'));
  if (area.Items.length > 0) return check('sequence: needs an empty one', false);
  const group = await add(area.Id, 'Container.SequentialContainer');
  await set2(await add(group, 'Conditions.LoopCondition'), 'Iterations', 2);
  // New steps go to the top, so the last one comes first
  await set2(await add(group, 'SequenceItem.Utility.WaitForTimeSpan'), 'Time', 9);
  const exposure = await add(group, 'SequenceItem.Imaging.TakeExposure');
  for (const [name, value] of [['ExposureTime', 7], ['Gain', 100], ['Offset', 10]]) await set2(exposure, name, value);

  const waits = () => topic('sequence').running && !topic('camera').IsExposing && topic('sequence').runningItems.some(({ id }) => id !== exposure);
  try {
    const before = topic('images').count;
    const capture = await post('camera/capture', { duration: 12, save: true, targetName: 'v3 check' });
    await until(() => topic('camera').IsExposing, 8);
    // Not awaited: on NINA it answers when the sequence has ended
    call('POST', 'start', { skipValidation: true }).catch(() => {});
    check('sequence: starts during a capture', await until(() => topic('sequence').running, 8));
    await expectEnd('sequence: the capture is not disturbed', capture, 'succeeded', 60);
    check('sequence: then it takes its own', await until(() => topic('camera').IsExposing, 30));
    await sleep(700);
    expectRefusal('sequence: its exposure is left alone', await post('camera/abort-exposure'), 'camera.exposureOfOthers');
    const second = await post('camera/capture', { duration: 1 });
    check('sequence: a capture during its exposure', second.code === 'camera.busy' || (await ending(second)) === 'failed camera.busy', text(second));
    expectRefusal('sequence: no other profile meanwhile', await put('profile/active', { id: topic('profile').id }), 'profile.busy');
    check('sequence: it waits', await until(waits, 30));
    await expectEnd('sequence: a capture between two exposures', await post('camera/capture', { duration: 1 }), 'succeeded', 20);
    const late = await post('camera/capture', { duration: 60 });
    check('sequence: its exposure and a long capture', await until(() => topic('sequence').runningItems.some(({ id }) => id === exposure), 20));
    await sleep(1500);
    await cancel(late.jobId);
    await expectEnd('sequence: the long capture is canceled', late, 'canceled', 20);
    check('sequence: ends by itself', await until(() => !topic('sequence').running, 60));
    check('sequence: no exposure is lost', topic('images').count - before === 3, `${topic('images').count - before} saved, 1 of them ours`);
    check('sequence: nothing failed', !Object.values(topic('sequence').status).includes('FAILED'), text(topic('sequence').status));
  } finally {
    if (topic('sequence').running) await call('GET', 'stop').catch(() => call('POST', 'stop'));
    await until(() => !topic('sequence').running, 20);
    await call('POST', 'clear');
  }
}

await run({ application: checkApplication, profile: checkProfile, cover: checkCover, flats: checkFlats, guider: checkGuider, night: checkNight, sequence: checkSequence }, wanted);
