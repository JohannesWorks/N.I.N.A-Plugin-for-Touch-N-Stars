// S8 of docs/rebuild/TESTING.md (app repository): switches the profile and back while an app is open and once while
// it is closed, and compares the state with the ninaAPI each time. SENDS COMMANDS: it changes the active profile, so
// it only runs while every connected device is a simulator, and it goes back to the first profile at the end.
//
//   node tools/v3-profile-check.mjs <host> <name of the other profile> [pluginPort=5000]
//
// Exit code 0: every state was right. 1: at least one was not. 2: could not run.
import { V3Client, differences, exit, getJson, now, sleep } from './v3-client.mjs';

const [host, other, port = '5000'] = process.argv.slice(2);
if (!other) {
  console.error('usage: node tools/v3-profile-check.mjs <host> <name of the other profile> [pluginPort]');
  process.exit(2);
}
const plugin = `http://${host}:${port}`;
const api = `http://${host}:${await getJson(`${plugin}/api/get-api-port`)}/v2/api`;
const profiles = async () => (await getJson(`${api}/profile/show?active=false`)).Response;
const camera = async () => (await getJson(`${api}/equipment/camera/info`)).Response;

const DEVICES = ['camera', 'mount', 'focuser', 'filterwheel', 'rotator', 'dome', 'switch', 'flatdevice', 'weather', 'safetymonitor'];
for (const device of DEVICES) {
  const { Connected, Name } = (await getJson(`${api}/equipment/${device}/info`)).Response ?? {};
  if (Connected && !/simulator/i.test(Name)) {
    console.error(`${device} "${Name}" is connected and no simulator, nothing was changed`);
    await exit(2);
  }
}
const list = await profiles();
const home = list.find((profile) => profile.IsActive);
const away = list.find((profile) => profile.Name === other && !profile.IsActive);
if (!home || !away) {
  console.error(`there is no other profile "${other}"`);
  await exit(2);
}

let wrong = 0;
const app = new V3Client(`${host}:${port}`, (text) => console.log(`${now()} ${text}`));
app.start();
for (let i = 0; i < 50 && !app.live; i++) await sleep(100);

// Same as the ninaAPI in two samples; v3 may be a second behind
async function agrees(what) {
  let found = ['no data'];
  for (let i = 0; i < 15; i++) {
    await sleep(1000);
    const theirs = await camera();
    found = app.live ? [...differences('camera', app.live.topics.camera, theirs)].map(([, text]) => text) : ['not live'];
    if (found.length === 0 && i > 1) break;
  }
  if (found.length) wrong++;
  const { Connected, Name, TargetTemp } = app.live?.topics.camera ?? {};
  console.log(`${now()} ${found.length ? 'WRONG' : 'ok   '} ${what} (camera ${Connected ? `"${Name}"` : 'not connected'}, target ${TargetTemp}) ${found.join('; ')}`);
}
async function change(profile) {
  await getJson(`${api}/profile/switch?profileid=${profile.Id}`);
  for (let i = 0; i < 40; i++) {
    if ((await profiles()).find((candidate) => candidate.IsActive)?.Id === profile.Id) return;
    await sleep(500);
  }
  throw new Error(`the profile did not change to "${profile.Name}"`);
}

try {
  await agrees('before');
  await change(away);
  await agrees(`profile "${away.Name}" while the app is open`);
  app.stop();
  await change(home);
  app.start();
  await agrees(`back to "${home.Name}" while the app was closed`);
} catch (error) {
  wrong++;
  console.log(`${now()} WRONG ${error.message}`);
} finally {
  if ((await profiles()).find((profile) => profile.IsActive)?.Id !== home.Id) await change(home);
  app.stop();
}
for (const problem of app.problems) console.log(`problem: ${problem}`);
wrong += app.problems.length;
console.log(wrong ? `RESULT: ${wrong} wrong` : 'RESULT: ok');
await exit(wrong ? 1 : 0);
