// Plays the dialogs of the v3 contract through on a running host: message boxes of a test sequence are answered over
// v3, by two clients at once, with a repeated request, over the old path and by stopping the sequence. No device is
// touched. Needs an empty sequence and refuses otherwise; leaves it empty again.
//
//   node tools/v3-dialogs-check.mjs <host> [pluginPort=5000]
//
// Exit code 0: everything as expected. 1: something differs. 2: not started.
import { V3Client, exit, getJson, sleep } from './v3-client.mjs';

const [host, port = '5000'] = process.argv.slice(2);
if (!host) {
  console.error('usage: node tools/v3-dialogs-check.mjs <host> [pluginPort]');
  process.exit(2);
}
const address = `${host}:${port}`;
const BOX = 'NINA.Sequencer.SequenceItem.Utility.MessageBox';
const TEXTS = ['first <b>box</b> "ä€"', 'second box', 'third box', 'fourth box', 'fifth box'];

let failed = 0;
function check(name, ok, detail = '') {
  if (!ok) failed++;
  console.log(`${ok ? 'ok      ' : 'WRONG   '} ${name}${detail === '' ? '' : `: ${detail}`}`);
}
async function request(method, path, { query, body } = {}) {
  const response = await fetch(`http://${address}/api/${path}${query ? `?${new URLSearchParams(query)}` : ''}`, {
    method,
    signal: AbortSignal.timeout(30000),
    ...(method === 'POST' ? { body: body === undefined ? '' : JSON.stringify(body), headers: { 'Content-Type': 'application/json' } } : {}),
  });
  const text = await response.text();
  let json = null;
  try {
    json = JSON.parse(text);
  } catch {
    // An error page of the web server
  }
  return { status: response.status, body: json };
}
const sequence = async (method, path, query) => {
  const { status, body } = await request(method, `sequence/${path}`, { query });
  if (status !== 200 || body?.Success === false) throw new Error(`${path}: ${status} ${body?.Error ?? ''}`);
  return body;
};
let requests = 0;
const newId = () => `dialogs-check-${Date.now()}-${++requests}`;
const answer = (id, button, requestId = newId()) => request('POST', `v3/dialogs/${id}/answer`, { body: { requestId, button } });
const close = (id, requestId = newId()) => request('POST', `v3/dialogs/${id}/close`, { body: { requestId } });
const said = ({ status, body }) => `${status} ${body?.error?.code ?? body?.code ?? ''}`.trim();

async function until(condition, seconds = 8) {
  for (let i = 0; i < seconds * 10; i++) {
    const result = await condition();
    if (result) return result;
    await sleep(100);
  }
  return null;
}
// Not awaited: on NINA it answers when the sequence has ended
const start = () => sequence('POST', 'start', { skipValidation: true }).catch(() => {});
const client = new V3Client(address);
const open = (of = client) => of.live?.topics.dialogs ?? [];
const box = (text, of) => until(() => open(of).find((dialog) => dialog.text === text));
const gone = (id, of) => until(() => of?.live !== null && !open(of).some((dialog) => dialog.id === id));
// The texts are in the language of the host, but the button to stop comes first there and NINA marks none as cancel
const goOn = (dialog) => (dialog.buttons.find((button) => /^continue$/i.test(button.text)) ?? dialog.buttons.at(-1))?.id;
const stop = (dialog) => dialog.buttons.find((button) => button.id !== goOn(dialog))?.id;

const areas = async () => (await sequence('GET', 'current')).filter((area) => area.Items);
if ((await sequence('GET', 'status')).Running || (await areas()).some((area) => area.Items.length + area.Triggers.length > 0)) {
  console.error('The sequence is running or not empty, nothing was changed.');
  await exit(2);
}
if (!(await getJson(`http://${address}/api/v3/state`)).topics.dialogs) {
  console.error('This host has no topic "dialogs", nothing was changed.');
  await exit(2);
}

client.start();
const second = new V3Client(address).start();
try {
  await until(() => client.live && second.live);
  check('no dialog is open at the start', open().length === 0, open().length);

  const target = (await areas()).find((area) => area.FullTypeName.endsWith('TargetAreaContainer')).Id;
  // A new step goes to the top
  for (const text of TEXTS.toReversed()) {
    const { id } = (await sequence('POST', 'add', { targetId: target, type: BOX })).Response;
    await sequence('POST', 'set', { id, propertyName: 'Text', value: text });
  }
  start();

  // Reading
  let dialog = await box(TEXTS[0]);
  check('the first message box is in the state, with its text', !!dialog);
  if (!dialog) throw new Error(`open: ${JSON.stringify(open())}`);
  console.log(`         ${JSON.stringify(dialog)}`);
  check('it has a button to go on and one to stop', dialog.buttons.length === 2 && !!goOn(dialog) && !!stop(dialog));
  check('the second client sees the same', (await box(TEXTS[0], second))?.id === dialog.id);
  const reopened = new V3Client(address).start();
  check('a client that starts later sees it too', (await box(TEXTS[0], reopened))?.id === dialog.id);
  reopened.stop();
  const changes = client.stats.changes.dialogs;
  await sleep(3000);
  check('an open dialog causes no further events', client.stats.changes.dialogs === changes);

  // What must not press anything
  check('unknown button', (await answer(dialog.id, 'nonsense')).status === 409);
  check('unknown dialog', (await answer(`${dialog.id}0`, goOn(dialog))).status === 404);
  check('no requestId', (await request('POST', `v3/dialogs/${dialog.id}/answer`, { body: { button: goOn(dialog) } })).status === 400);
  check('no button', (await request('POST', `v3/dialogs/${dialog.id}/answer`, { body: { requestId: newId() } })).status === 400);
  if (!dialog.canClose) check('close of a dialog without a close button', (await close(dialog.id)).status === 409);
  await sleep(1000);
  check('the dialog is still open', open().some((item) => item.id === dialog.id));

  // Once, and only this dialog
  const repeated = newId();
  const first = await answer(dialog.id, goOn(dialog), repeated);
  check('the answer is accepted', first.status === 200, said(first));
  const previous = dialog;
  dialog = await box(TEXTS[1]);
  if (!dialog) throw new Error('no second message box');
  check('the second message box follows', !!dialog && dialog.id !== previous.id);
  check('the first one is gone', !open().some((item) => item.id === previous.id));
  const again = await answer(previous.id, goOn(previous), repeated);
  check('the same request again gets the first answer', again.status === 200, said(again));
  const late = await answer(previous.id, goOn(previous));
  check('a new request for the first box is refused', late.status === 404, said(late));
  const misused = await answer(dialog.id, goOn(dialog), repeated);
  check('the requestId for another dialog is refused', misused.status === 400, said(misused));
  await sleep(1500);
  check('the second message box is still open', open().some((item) => item.id === dialog.id));

  // Two at the same moment
  const both = await Promise.all([answer(dialog.id, goOn(dialog)), answer(dialog.id, goOn(dialog))]);
  check('of two answers at once exactly one is accepted', both.filter(({ status }) => status === 200).length === 1, both.map(said).join(', '));
  dialog = await box(TEXTS[2]);
  check('the third message box is open and was not answered along', !!dialog);
  await sleep(1500);
  check('  and stays open', open().some((item) => item.id === dialog.id));

  // Answered elsewhere
  const button = dialog.buttons.find((item) => item.id === goOn(dialog));
  const old = await request('POST', 'dialogs/click-button', { query: { button: button.text }, body: { Button: button.text } });
  console.log(`         old path: ${old.status} ${JSON.stringify(old.body)}`);
  let next = await until(() => open().find((item) => item.text === TEXTS[3]), 5);
  if (!next) {
    console.log('         the old path did not press the button, v3 does');
    await answer(dialog.id, goOn(dialog));
    next = await box(TEXTS[3]);
  }
  check('the fourth message box follows', !!next);
  check('the third one is gone for both clients', !!(await gone(dialog.id)) && !!(await gone(dialog.id, second)));

  // Closed by the application itself
  await sequence('POST', 'stop');
  check('stopping the sequence closes the dialog', !!(await until(() => open().length === 0)), JSON.stringify(open()));
  check('nothing runs any more', !!(await until(async () => !(await sequence('GET', 'status')).Running)));

  // Stop ends the sequence, so the last box must not appear
  start();
  dialog = await box(TEXTS[3]);
  check('after a new start the fourth box is open, with a new id', !!dialog && dialog.id !== next?.id);
  const stopped = await answer(dialog.id, stop(dialog));
  check('stop is accepted', stopped.status === 200, said(stopped));
  check('stop ends the sequence', !!(await until(async () => !(await sequence('GET', 'status')).Running)));
  check('no dialog is left', !!(await until(() => open().length === 0)));

  check('no gap and no new start of a client', client.stats.resyncs.length + second.stats.resyncs.length === 0, client.stats.resyncs.join('; '));
} catch (error) {
  check('the check ran to its end', false, error.message);
} finally {
  await request('POST', 'sequence/stop').catch(() => {});
  await sleep(1500);
  for (const dialog of open()) if (TEXTS.includes(dialog.text)) await answer(dialog.id, stop(dialog));
  await request('POST', 'sequence/clear');
}
check('the sequence is empty again', (await areas()).every((area) => area.Items.length === 0));
client.stop();
second.stop();
console.log(failed ? `RESULT: ${failed} wrong` : 'RESULT: ok');
await exit(failed ? 1 : 0);
