// Checks the commands of the camera and the images of the v3 contract against a running NINA or PINS.
// TAKES PICTURES, COOLS AND DELETES the picture it has saved itself: it refuses to start unless every connected device is a simulator.
//
//   node tools/v3-camera-check.mjs <host> <part,part…>
//
// Parts: capture, abort, cooling, settings, images, guidecamera.
// Exit code 0: everything as expected. 1: something differs. 2: not started.
import { startCheck, text, until } from './v3-check.mjs';
import { sleep } from './v3-client.mjs';

const [host, wanted] = process.argv.slice(2);
if (!host || !wanted) {
  console.error('usage: node tools/v3-camera-check.mjs <host> <part,part…>');
  process.exit(2);
}
const { address, client, check, get, post, put, remove, cancel, old, topic, job, ending, expectEnd, expectRefusal, run } = await startCheck(host);
const camera = () => topic('camera');
const isExposing = () => camera().IsExposing;

/** Collects the steps a job goes through. */
function watch(id) {
  const steps = [];
  const look = setInterval(() => {
    const step = job(id)?.progress?.step;
    if (step && steps.at(-1) !== step) steps.push(step);
  }, 20);
  return () => (clearInterval(look), steps);
}

async function picture(path, headers = {}) {
  const from = Date.now();
  const response = await fetch(`http://${address}/api/v3/images/${path}`, { headers, signal: AbortSignal.timeout(90000) });
  const bytes = Buffer.from(await response.arrayBuffer());
  return { status: response.status, bytes, etag: response.headers.get('etag'), cache: response.headers.get('cache-control'), ms: Date.now() - from };
}
const isJpeg = ({ status, bytes }) => status === 200 && bytes[0] === 0xff && bytes[1] === 0xd8;
const about = ({ status, bytes, ms }) => `${status}, ${Math.round(bytes.length / 1024)} KB in ${ms} ms`;

async function saveOne(name = 'v3 check') {
  const started = await post('camera/capture', { duration: 1, save: true, targetName: name });
  await ending(started, 90);
  return job(started.jobId)?.result;
}

async function checkCapture() {
  const before = topic('images').count;
  const started = await post('camera/capture', { duration: 4, save: true, solve: true, detectStars: true, targetName: 'v3 check' });
  // The stars of a simulator are not in the sky: the blind solver would look for many minutes
  const steps = watch(started.jobId);
  check('capture: the topic says exposing', await until(isExposing, 8));
  expectRefusal('capture: a second one', await post('camera/capture', { duration: 1 }), 'camera.busy');
  // As an app that was closed and comes back: all it has is the state
  const state = await (await fetch(`http://${address}/api/v3/state`)).json();
  const found = state.topics.jobs.find(({ id }) => id === started.jobId);
  check('capture: a client that comes back finds it', found?.state === 'running', text(found));
  await until(() => job(started.jobId)?.progress?.step === 'solving', 60);
  await sleep(1500);
  await cancel(started.jobId);
  const end = await ending(started, 200);
  const { result } = job(started.jobId) ?? {};
  check('capture: succeeded', end === 'succeeded', `${end}, ${text(result)}`);
  check('capture: its steps', ['exposing', 'solving'].every((step) => steps().includes(step)), steps().join(' > '));
  check('capture: saved', result?.save?.state === 'succeeded' && topic('images').count === before + 1, `${before} > ${topic('images').count}, last ${topic('images').last?.Filename}`);
  check('capture: solved or a reason', ['succeeded', 'canceled'].includes(result?.solve?.state) || /^images\./.test(result?.solve?.error?.code ?? ''), text(result?.solve));
  check('capture: stars', result?.stars?.state === 'succeeded', text(result?.stars));
  check('capture: it is the prepared picture', topic('images').prepared?.id === result?.image, `${topic('images').prepared?.id} ${result?.image}`);
  const full = await picture(result.image);
  check('capture: the picture', isJpeg(full), about(full));
  await expectEnd('capture: the shortest there is', await post('camera/capture', { duration: 0 }), 'succeeded', 60);
  if (camera().CanSetGain) expectRefusal('capture: gain out of range', await post('camera/capture', { duration: 1, gain: 999999 }), 'camera.outOfRange');
  expectRefusal('capture: nonsense', await post('camera/capture', { duration: -1 }), 'request.invalid');
  expectRefusal('capture: without a duration', await post('camera/capture'), 'request.invalid');
}

async function checkAbort() {
  const nothing = await post('camera/abort-exposure');
  check('abort: nothing to abort', nothing.status === 200, text(nothing));
  for (const [name, stop] of [
    ['abort', () => post('camera/abort-exposure')],
    ['cancel', (id) => cancel(id)],
  ]) {
    const started = await post('camera/capture', { duration: 40 });
    await until(isExposing, 8);
    await sleep(1000);
    const from = Date.now();
    const answer = await stop(started.jobId);
    check(`abort: ${name} answers`, answer.status === 200, `${text(answer)} after ${Date.now() - from} ms`);
    await expectEnd(`abort: ${name} ends the job`, started, 'canceled', 15);
    check(`abort: ${name} ends the exposure`, await until(() => !isExposing(), 6), `${Date.now() - from} ms`);
    await expectEnd(`abort: a new capture right after ${name}`, await post('camera/capture', { duration: 1 }), 'succeeded', 30);
  }
  // Somebody else: the ninaAPI
  old('equipment/camera/capture?duration=30&waitForResult=true&omitImage=true').catch(() => {});
  check("abort: the other's exposure runs", await until(isExposing, 10));
  expectRefusal("abort: the other's is left alone", await post('camera/abort-exposure'), 'camera.exposureOfOthers');
  check('abort: and goes on', (await sleep(2500), isExposing()));
  const asked = await post('camera/abort-exposure', { others: true });
  check('abort: unless it is asked for', asked.status === 200 && (await until(() => !isExposing(), 6)), text(asked));
  await sleep(1500);
  await expectEnd('abort: then a capture works', await post('camera/capture', { duration: 1 }), 'succeeded', 40);
}

async function checkCooling() {
  const ambient = camera().Temperature;
  const cool = await post('camera/cool', { temperature: ambient - 10, minutes: 0 });
  check('cooling: the topic says so', await until(() => camera().TempChangeRunning && camera().CoolerOn, 10), `${camera().TempChangeRunning} ${camera().CoolerOn}`);
  await expectEnd('cooling: capture during it', await post('camera/capture', { duration: 1 }), 'succeeded', 40);
  await expectEnd('cooling: reached', cool, 'succeeded', 180);
  check('cooling: the temperature', Math.abs(camera().Temperature - (ambient - 10)) < 1.5, `${ambient} > ${camera().Temperature}`);
  check('cooling: no ramp any more', await until(() => camera().TempChangeRunning === false, 6), text(camera().TempChangeRunning));

  const slow = await post('camera/cool', { temperature: ambient - 20, minutes: 10 });
  await until(() => job(slow.jobId)?.progress?.done > 0, 30);
  check('cooling: progress', job(slow.jobId)?.progress?.done >= 0, text(job(slow.jobId)?.progress));
  const stop = await post('camera/stop-temperature-change');
  check('cooling: stop', stop.status === 200, text(stop));
  await expectEnd('cooling: the job is over', slow, 'canceled', 20);
  await sleep(3000);
  check('cooling: the cooler stays on at the present temperature', camera().CoolerOn && Math.abs(camera().TemperatureSetPoint - camera().Temperature) < 2,
    `on ${camera().CoolerOn}, ${camera().Temperature}, set point ${camera().TemperatureSetPoint}`);

  const replaced = await post('camera/cool', { temperature: ambient - 20, minutes: 10 });
  await sleep(2500);
  const warm = await post('camera/warm', { minutes: 0 });
  await expectEnd('cooling: warming replaces it', replaced, 'canceled', 20);
  await expectEnd('cooling: warm', warm, 'succeeded', 240);
  check('cooling: the cooler is off', await until(() => !camera().CoolerOn, 6), `${camera().Temperature}`);
  expectRefusal('cooling: nonsense', await post('camera/cool', { temperature: 300 }), 'request.invalid');
}

async function checkSettings() {
  const { BinX, BinningModes } = camera();
  const other = BinningModes.find(({ X }) => X !== BinX);
  const binned = await put('camera/binning', { x: other.X, y: other.Y });
  check('settings: binning', binned.status === 200 && (await until(() => camera().BinX === other.X && camera().BinY === other.Y, 5)), `${text(binned)} ${camera().BinX}x${camera().BinY}`);
  await put('camera/binning', { x: BinX, y: BinX });
  check('settings: and back', await until(() => camera().BinX === BinX && camera().BinY === BinX, 5), `${camera().BinX}x${camera().BinY}`);
  expectRefusal('settings: no such binning', await put('camera/binning', { x: 77, y: 77 }), 'camera.outOfRange');
  for (const path of ['readout-mode', 'readout-mode/images', 'readout-mode/snapshots']) {
    const answer = await put(`camera/${path}`, { mode: 0 });
    check(`settings: ${path}`, answer.status === 200, text(answer));
    expectRefusal(`settings: ${path} that does not exist`, await put(`camera/${path}`, { mode: 99 }), 'camera.outOfRange');
  }
  if (!camera().HasDewHeater) expectRefusal('settings: no dew heater', await put('camera/dew-heater', { enabled: true }), 'camera.notSupported');
  if (!camera().CanSetUSBLimit) expectRefusal('settings: no USB limit', await put('camera/usb-limit', { limit: 40 }), 'camera.notSupported');
  const settings = await get('camera/settings');
  check('settings: of the driver', settings.status === 200, text(settings));
  expectRefusal('settings: no such one', await put('camera/settings', { name: 'Nonsense', value: 1 }), 'camera.noSuchSetting');
  const exposing = await post('camera/capture', { duration: 8 });
  await until(isExposing, 8);
  expectRefusal('settings: binning during an exposure', await put('camera/binning', { x: other.X, y: other.Y }), 'camera.busy');
  await cancel(exposing.jobId);
  await ending(exposing);
}

async function checkImages() {
  const idOf = ({ number }) => `${client.live.session}-${number}`;
  const saved = (await saveOne())?.save?.result;
  const { images } = await get('images');
  const image = { ...images.at(-1), id: idOf(images.at(-1)) };
  check('images: the list has the new one', image?.number === saved?.number && image.Filename === saved?.filename, `${images.length} images, ${text(image)?.slice(0, 200)}`);
  const small = await picture(`${image.id}?maxDimension=600`);
  check('images: made smaller', isJpeg(small), `${about(small)}, ${small.cache}`);
  const again = await picture(`${image.id}?maxDimension=600`, { 'If-None-Match': small.etag });
  check('images: not sent twice', again.status === 304 && again.bytes.length === 0, `${again.status} ${small.etag}`);
  const thumbnail = await picture(`${image.id}/thumbnail`);
  check('images: thumbnail', isJpeg(thumbnail) && thumbnail.bytes.length < 100000, `${about(thumbnail)}, ${thumbnail.cache}`);
  const many = await Promise.all(images.slice(-8).map((one) => picture(`${idOf(one)}?maxDimension=800&quality=70`)));
  check('images: several at once', many.every(isJpeg), many.map(about).join('; '));
  const statistics = await get(`images/${topic('images').prepared.id}/statistics`);
  check('images: statistics', statistics.Width > 0 && statistics.Histogram?.length > 0, `${statistics.Width}x${statistics.Height}, mean ${statistics.Mean}, ${statistics.Histogram?.length} bars`);

  const { count, revision = 0 } = topic('images');
  const renamed = await post(`images/${image.id}/prefix`, { prefix: 'BAD_' });
  check('images: prefix', renamed.status === 200 && (await until(() => topic('images').revision > revision, 5)), text(renamed));
  check('images: the list has the new name', (await get('images')).images.at(-1).Filename.startsWith('BAD_'), (await get('images')).images.at(-1).Filename);
  for (const prefix of ['../', 'a/b', '']) expectRefusal(`images: prefix ${text(prefix)}`, await post(`images/${image.id}/prefix`, { prefix }), 'request.invalid');
  check('images: still shown after the new name', isJpeg(await picture(`${image.id}?maxDimension=300`)));
  const deleted = await remove(`images/${image.id}`);
  check('images: delete', deleted.status === 200, text(deleted));
  check('images: gone from the list', !(await get('images')).images.some((one) => idOf(one) === image.id) && topic('images').count === count);
  check('images: delete again', (await remove(`images/${image.id}`)).status === 404);
  check('images: and no picture', (await picture(image.id)).status === 404);
  check('images: of another session', (await remove('images/000000000000-1')).status === 404);
  check('images: a path as id', [400, 404].includes((await remove(`images/${encodeURIComponent('../../x.fits')}`)).status));
}

async function checkGuideCamera() {
  if (!client.live.capabilities.guideCamera) {
    expectRefusal('guidecamera: not on NINA', await post('guidecamera/capture', { duration: 1 }), 'guidecamera.notAvailable');
    return;
  }
  if (!topic('guidecamera').Connected) {
    expectRefusal('guidecamera: not connected', await post('guidecamera/capture', { duration: 1 }), 'guidecamera.notConnected');
    return;
  }
  const result = await expectEnd('guidecamera: capture', await post('guidecamera/capture', { duration: 2 }), 'succeeded', 40);
  check('guidecamera: picture', isJpeg(await picture(result.image)));
  expectRefusal('guidecamera: solve', await post(`images/${result.image}/solve`), 'images.guideScopeUnknown');
  const [one, two] = [await post('guidecamera/capture', { duration: 3 }), await post('camera/capture', { duration: 3 })];
  await expectEnd('guidecamera: together with the camera', one, 'succeeded', 40);
  await expectEnd('camera: together with the guide camera', two, 'succeeded', 40);
}

await run({ capture: checkCapture, abort: checkAbort, cooling: checkCooling, settings: checkSettings, images: checkImages, guidecamera: checkGuideCamera }, wanted);
