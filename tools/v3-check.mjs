// What the check tools of the v3 contract share: requests, waiting for jobs, and the refusal to touch anything but simulators.
import { V3Client, exit, getJson, sleep } from './v3-client.mjs';

export const text = (value) => JSON.stringify(value);

const DEVICES = ['camera', 'guidecamera', 'mount', 'focuser', 'filterwheel', 'rotator', 'dome', 'switch', 'flatdevice', 'weather', 'safetymonitor'];

export async function until(condition, seconds = 15) {
  for (let i = 0; i < seconds * 20; i++) {
    const result = await condition();
    if (result) return result;
    await sleep(50);
  }
  return null;
}

/** Connects to a running NINA or PINS. Ends the program if a connected device is no simulator. */
export async function startCheck(host) {
  const address = `${host}:5000`;
  const ninaApi = `http://${host}:${await getJson(`http://${address}/api/get-api-port`)}/v2/api`;
  const client = new V3Client(address);
  let failed = 0;
  let requests = 0;

  function check(name, ok, detail = '') {
    if (!ok) failed++;
    console.log(`${ok ? 'ok      ' : 'WRONG   '} ${name}${detail === '' ? '' : `: ${detail}`}`);
  }

  async function call(method, path, body = {}, requestId = `check-${Date.now()}-${++requests}`) {
    const response = await fetch(`http://${address}/api/v3/${path}`, {
      method,
      signal: AbortSignal.timeout(60000),
      ...(method === 'GET' ? {} : { headers: { 'Content-Type': 'application/json' }, body: text({ requestId, ...body }) }),
    });
    return { status: response.status, ...(await response.json().catch(() => ({}))) };
  }
  const topic = (name) => client.live?.topics[name];
  const job = (id) => topic('jobs')?.find((entry) => entry.id === id);

  /** The end of a job as text, such as "succeeded" or "failed dome.notReached". */
  async function ending(started, seconds = 60) {
    if (!started.jobId) return `${started.status} ${started.code ?? ''}`.trim();
    const ended = await until(() => job(started.jobId)?.state !== 'running' && job(started.jobId), seconds);
    if (!ended) return `${job(started.jobId)?.state ?? 'unknown'} after ${seconds} s`;
    return [ended.state, ended.error?.code].filter(Boolean).join(' ');
  }

  async function expectEnd(name, started, expected, seconds) {
    const end = await ending(started, seconds);
    check(name, end === expected, end === expected ? text(job(started.jobId)?.result ?? '') : `${end} instead of ${expected}; ${text(job(started.jobId) ?? started)}`);
    return job(started.jobId)?.result;
  }

  client.start();
  if (!(await until(() => topic('jobs')))) {
    console.error('no v3 state with jobs');
    await exit(2);
  }
  const real = DEVICES.filter((name) => topic(name)?.Connected && !/simulat/i.test(`${topic(name).Name} ${topic(name).DisplayName} ${topic(name).Description}`));
  if (real.length > 0) {
    console.error(`not a simulator: ${real.map((name) => `${name} "${topic(name).Name}"`).join(', ')}`);
    await exit(2);
  }

  return {
    address, ninaApi, client, check, call, topic, job, ending, expectEnd,
    get: (path) => call('GET', path),
    post: (path, body) => call('POST', path, body),
    put: (path, body) => call('PUT', path, body),
    remove: (path) => call('DELETE', path),
    cancel: (id) => call('DELETE', `jobs/${id}`),
    old: async (path) => (await fetch(`${ninaApi}/${path}`, { signal: AbortSignal.timeout(60000) })).json(),
    expectRefusal: (name, answer, code) =>
      check(name, answer.code === code && answer.status >= 400, answer.code === code ? answer.status : text(answer).slice(0, 300)),
    /** Runs the parts one after the other and ends the program. */
    async run(parts, wanted) {
      for (const name of wanted.split(',')) {
        await parts[name]().catch((error) => check(`${name}: ran to its end`, false, error.stack));
      }
      const running = topic('jobs').filter(({ state }) => state === 'running');
      check('no job is left running', running.length === 0, text(running));
      check('no gap in the events', client.problems.length === 0, client.problems.join('; '));
      client.stop();
      console.log(failed === 0 ? 'RESULT: everything as expected' : `RESULT: ${failed} wrong`);
      await exit(failed === 0 ? 0 : 1);
    },
  };
}
