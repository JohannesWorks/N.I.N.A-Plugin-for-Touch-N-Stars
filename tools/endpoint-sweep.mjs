// Asks every GET address without parameters that a plugin source tree declares, and writes status and shape of the
// answers to a file. Two such files show what changed between two plugin versions. Leaves out what changes something.
//
//   node tools/endpoint-sweep.mjs <host:port> <folder with controllers> <output.json>
//   node tools/endpoint-sweep.mjs --compare <old.json> <new.json>
import { readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

// These GETs carry something out, or call servers on the internet.
const LEFT_OUT = /\/(stop|discard|load|shutdown|restart|connect|disconnect|start|reload|debug[^/]*|confirm-cover)$|telescopius|hips|download/i;

/** Field names with their types, to a depth of three; values differ from moment to moment. */
function shape(value, depth = 0) {
  if (value === null) return 'null';
  if (Array.isArray(value)) return value.length && depth < 3 ? [shape(value[0], depth + 1)] : 'array';
  if (typeof value !== 'object') return typeof value;
  if (depth === 3) return 'object';
  return Object.fromEntries(Object.keys(value).sort().map((key) => [key, shape(value[key], depth + 1)]));
}

if (process.argv[2] === '--compare') {
  const [before, after] = process.argv.slice(3).map((file) => JSON.parse(readFileSync(file, 'utf8')));
  let different = 0;
  for (const path of [...new Set([...Object.keys(before), ...Object.keys(after)])].sort()) {
    const [a, b] = [JSON.stringify(before[path]), JSON.stringify(after[path])];
    if (a === b) continue;
    different++;
    console.log(`${path}\n  old ${a?.slice(0, 400)}\n  new ${b?.slice(0, 400)}`);
  }
  console.log(`${Object.keys(before).length} addresses before, ${Object.keys(after).length} after, ${different} different`);
} else {
  const [address, folder, output] = process.argv.slice(2);
  const paths = new Set();
  for (const file of readdirSync(folder, { recursive: true }).filter((name) => name.endsWith('.cs'))) {
    for (const [, path] of readFileSync(join(folder, file), 'utf8').matchAll(/\[Route\(HttpVerbs\.Get,\s*"([^"{]*)"\)\]/g)) {
      if (!LEFT_OUT.test(path)) paths.add(path);
    }
  }
  const answers = {};
  const queue = [...paths].sort();
  const worker = async () => {
    for (let path; (path = queue.shift());) {
      try {
        const response = await fetch(`http://${address}/api${path}`, { signal: AbortSignal.timeout(20000) });
        const type = (response.headers.get('content-type') ?? '').split(';')[0];
        const text = await response.text();
        let body = 'no JSON';
        try {
          body = shape(JSON.parse(text));
        } catch {}
        answers[path] = { status: response.status, type, body };
      } catch (error) {
        answers[path] = { status: error.name };
      }
    }
  };
  await Promise.all(Array.from({ length: 4 }, worker));
  writeFileSync(output, JSON.stringify(answers, null, 1));
  const counts = {};
  for (const { status } of Object.values(answers)) counts[status] = (counts[status] ?? 0) + 1;
  console.log(`${paths.size} addresses`, counts);
}
