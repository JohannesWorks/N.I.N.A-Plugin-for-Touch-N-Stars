// Stands in for ASTAP with the simulators, whose pictures have no real stars. Put it behind a .cmd or a shell script and enter
// that as the location of ASTAP; v3-goto-check.mjs does so. Only for tests.
//
// It takes the hint for the place, and for the angle what the rotator says, 10° off. The first picture of a target is 0.2° off, so
// the mount has something to correct. A file "tns-fake-astap.fail" in the temporary folder lets every solve fail.
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const argument = (name) => process.argv[process.argv.indexOf(name) + 1];
const image = argument('-f');
const out = image.replace(/\.[^.\\/]*$/, '.ini');
const place = { ra: Number(argument('-ra')) * 15, dec: Number(argument('-spd')) - 90 };
if (!process.argv.includes('-ra') || existsSync(join(tmpdir(), 'tns-fake-astap.fail'))) {
  writeFileSync(out, 'PLTSOLVD=F\r\nERROR=No solution found!\r\n');
  process.exit(1);
}

const memory = join(tmpdir(), 'tns-fake-astap.json');
let last = {};
try {
  last = JSON.parse(readFileSync(memory, 'utf8'));
} catch {
  // The first call
}
const isNew = last.ra !== place.ra || last.dec !== place.dec || Date.now() - last.at > 60000;
writeFileSync(memory, JSON.stringify({ ...place, at: Date.now() }));

const state = await (await fetch('http://127.0.0.1:5000/api/v3/state', { signal: AbortSignal.timeout(5000) })).json();
const angle = (state.topics.rotator.MechanicalPosition ?? 0) + 10;
const rotation = ((180 - angle) * Math.PI) / 180;
const scale = 1.5 / 3600;
const values = {
  PLTSOLVD: 'T',
  CRPIX1: 500, CRPIX2: 500,
  CRVAL1: place.ra, CRVAL2: place.dec + (isNew ? 0.2 : 0),
  CDELT1: -scale, CDELT2: scale, CROTA1: 0, CROTA2: 0,
  CD1_1: -scale * Math.cos(rotation), CD1_2: -scale * Math.sin(rotation),
  CD2_1: -scale * Math.sin(rotation), CD2_2: scale * Math.cos(rotation),
};
writeFileSync(out, Object.entries(values).map(([key, value]) => `${key}=${value}`).join('\r\n') + '\r\n');
