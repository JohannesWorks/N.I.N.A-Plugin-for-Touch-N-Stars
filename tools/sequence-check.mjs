// Checks load, clear and reset-status of the sequence on a running host. Needs an empty sequence and refuses
// otherwise; it only adds a constant, annotations and a short wait, so no device is touched. Leaves the
// sequence empty again.
//
//   node tools/sequence-check.mjs <host> <test file> <damaged file>[,<damaged file>...] [pluginPort=5000]
//
// The files are paths on the host inside its sequence folder. The test file must not exist: it is written
// and deleted again. The damaged files have to be there already.
//
// Exit code 0: everything as expected. 1: something differs. 2: not started.
const [host, testFile, damaged, port = '5000'] = process.argv.slice(2);
if (!damaged) {
  console.error('usage: node tools/sequence-check.mjs <host> <test file> <damaged file>[,...] [pluginPort]');
  process.exit(2);
}

const NS = 'NINA.Sequencer.';
const CONSTANT = `${NS}SequenceItem.Expressions.GlobalConstant`;
const WAIT = `${NS}SequenceItem.Utility.WaitForTimeSpan`;
const NOTE = `${NS}SequenceItem.Utility.Annotation`;
const CONTAINER = `${NS}Container.SequentialContainer`;

async function call(method, path, query = {}) {
  const response = await fetch(`http://${host}:${port}/api/sequence/${path}?${new URLSearchParams(query)}`, {
    method,
    signal: AbortSignal.timeout(30000),
    ...(method === 'POST' ? { body: '' } : {}),
  });
  const text = await response.text();
  let body = null;
  try {
    body = JSON.parse(text);
  } catch {
    // An error page of the web server
  }
  return { status: response.status, body };
}
async function must(method, path, query) {
  const { status, body } = await call(method, path, query);
  if (status !== 200 || body?.Success === false) throw new Error(`${path}: ${status} ${body?.Error ?? ''}`);
  return body;
}
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

let failed = 0;
function check(name, ok, detail = '') {
  if (!ok) failed++;
  console.log(`${ok ? 'ok      ' : 'WRONG   '} ${name}${detail ? `: ${detail}` : ''}`);
}

const areas = async () => (await must('GET', 'current')).filter((area) => area.Items);
const target = async () => (await areas()).find((area) => area.FullTypeName.endsWith('TargetAreaContainer'));
const add = async (to, type) => (await must('POST', 'add', { targetId: to, type })).Response.id;
const set = (id, propertyName, value) => must('POST', 'set', { id, propertyName, value });
const info = (id) => must('GET', 'info', { id });
const statuses = async () => new Map((await must('GET', 'status')).Items.map((item) => [item.Id, item.Status]));

// What a step that uses the constant makes of it now
async function valueOf(id, definition) {
  await set(id, 'TimeDefinition', definition);
  return (await info(id)).Time;
}
async function sequenceWithConstant() {
  const { Id } = await target();
  const constant = await add(Id, CONSTANT);
  await set(constant, 'Identifier', 'tnsnight');
  await set(constant, 'Expr.Definition', '4');
  return add(Id, WAIT);
}

const before = await must('GET', 'status');
if (before.Running || (await areas()).some((area) => area.Items.length + area.Triggers.length > 0)) {
  console.error('The sequence is running or not empty, nothing was changed.');
  process.exit(2);
}
if ((await call('GET', 'files')).body.Sequences.some((file) => file.FilePath === testFile)) {
  console.error('The test file exists, nothing was changed.');
  process.exit(2);
}

let saved = false;
try {
  // Load
  let wait = await sequenceWithConstant();
  let value = await valueOf(wait, 'tnsnight + 1');
  check('a step uses the global constant', value === 5, `4 + 1 = ${value}`);
  await must('POST', 'save', { filePath: testFile });
  saved = true;

  let offset = 2;
  for (const file of damaged.split(',')) {
    const { status } = await call('GET', 'load', { filePath: file });
    check(`damaged file ${file.split(/[\\/]/).pop()} is refused`, status === 400 || status === 500, `status ${status}`);
    const items = (await target())?.Items.length;
    check('  the old sequence is still loaded', items === 2, `${items} steps`);
    value = await valueOf(wait, `tnsnight + ${offset}`);
    check('  and still knows its constant', value === 4 + offset, `4 + ${offset} = ${value}`);
    offset++;
  }

  await must('GET', 'load', { filePath: testFile });
  const items = (await target()).Items;
  check('the saved file loads', items.length === 2, `${items.length} steps`);
  value = await valueOf(items.find((item) => item.FullTypeName === WAIT).Id, 'tnsnight + 9');
  check('  with its constant', value === 13, `4 + 9 = ${value}`);

  // Clear
  await must('POST', 'clear');
  check('clear leaves an empty sequence', (await areas()).every((area) => area.Items.length === 0));
  wait = await add((await target()).Id, WAIT);
  const { status: setStatus } = await call('POST', 'set', { id: wait, propertyName: 'TimeDefinition', value: 'tnsnight + 1' });
  value = (await info(wait)).Time;
  check('  without the old constant', value !== 5, `status ${setStatus}, value ${value}`);
  await must('POST', 'clear');

  // Reset
  const { Id } = await target();
  const first = await add(Id, NOTE);
  const group = await add(Id, CONTAINER);
  const inside = [await add(group, NOTE), await add(group, NOTE)];
  const last = await add(Id, NOTE);
  const all = [first, group, ...inside, last];
  await must('POST', 'start', { skipValidation: true });
  for (let i = 0; i < 40; i++) {
    await sleep(500);
    if (i > 1 && !(await must('GET', 'status')).Running) break;
  }
  const show = (map) => all.map((id) => map.get(id)).join(' ');
  const is = (map, expected) => all.every((id, i) => (map.get(id) === 'FINISHED') === expected[i]);
  let map = await statuses();
  check('all steps ran', is(map, [true, true, true, true, true]), show(map));
  await must('POST', 'reset-status', { id: first });
  map = await statuses();
  check('reset of the first step leaves the following ones', is(map, [false, true, true, true, true]), show(map));
  await must('POST', 'reset-status', { id: group });
  map = await statuses();
  check('reset of a container includes its steps only', is(map, [false, false, false, false, true]), show(map));
} catch (error) {
  check('the check ran to its end', false, error.message);
} finally {
  await call('POST', 'clear');
  if (saved) await call('DELETE', 'delete', { filePath: testFile });
}
const left = (await areas()).reduce((sum, area) => sum + area.Items.length, 0);
check('the sequence is empty again', left === 0);
console.log(failed ? `RESULT: ${failed} wrong` : 'RESULT: ok');
process.exitCode = failed ? 1 : 0;
