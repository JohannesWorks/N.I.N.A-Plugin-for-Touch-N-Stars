// The simulated dome, with a shutter as slow as a real one. As ASCOM says, Slewing includes the shutter and AbortSlew stops it
// too: whoever aborts while the roof closes finds it half open. That is what the tests of the plugin are after.
import { AlpacaError, ErrorCode, bool, notImplemented, number } from './protocol.mjs';

const DEGREES_PER_SECOND = 20;
const Shutter = { open: 0, closed: 1, opening: 2, closing: 3, error: 4 };
const clock = () => performance.now();
const turn = (degrees) => ((degrees % 360) + 360) % 360;

export class Dome {
  type = 'Dome';
  number = 0;
  name = 'TNS Simulator Dome';
  uniqueId = '3c5d7e90-6b1a-4d2e-9f47-544e5353494d';
  description = 'Simulator dome for automated tests of the Touch-N-Stars plugin';
  connected = false;

  constructor(interfaceVersion) {
    // Version 3 is the newest one of domes
    this.interfaceVersion = Math.min(interfaceVersion, 3);
    this.reset();
  }

  /** Stays connected, like the camera. `opened` is how far the roof is open, from 0 to 1. */
  reset() {
    Object.assign(this, { azimuth: 0, target: 0, goal: null, homeAt: 0, parkAt: 90, atHome: false, atPark: false });
    Object.assign(this, { opened: 0, shutter: Shutter.closed, shutterSeconds: 12, aborts: 0, abortedShutter: 0, updatedAt: clock() });
  }

  advance() {
    const now = clock();
    const seconds = (now - this.updatedAt) / 1000;
    this.updatedAt = now;

    const left = turn(this.target - this.azimuth + 180) - 180;
    const step = seconds * DEGREES_PER_SECOND;
    this.azimuth = Math.abs(left) <= step ? this.target : turn(this.azimuth + Math.sign(left) * step);
    if (this.azimuth === this.target && this.goal) {
      this.atHome = this.goal === 'home';
      this.atPark = this.goal === 'park';
      this.goal = null;
    }

    const way = { [Shutter.opening]: 1, [Shutter.closing]: -1 }[this.shutter];
    if (!way) return;
    this.opened = Math.min(1, Math.max(0, this.opened + (way * seconds) / this.shutterSeconds));
    if (this.opened === 1) this.shutter = Shutter.open;
    if (this.opened === 0) this.shutter = Shutter.closed;
  }

  get shutterMoves() {
    return this.shutter === Shutter.opening || this.shutter === Shutter.closing;
  }

  setConnected(value) {
    if (!value) this.target = this.azimuth;
    this.connected = value;
  }

  #turnTo(azimuth, goal = 'azimuth') {
    if (azimuth < 0 || azimuth >= 360) throw new AlpacaError(ErrorCode.invalidValue, `Azimuth ${azimuth} is not within 0 to 360`);
    Object.assign(this, { target: azimuth, goal, atHome: false, atPark: false });
  }

  #abort() {
    this.aborts++;
    Object.assign(this, { target: this.azimuth, goal: null });
    if (!this.shutterMoves) return;
    this.abortedShutter++;
    this.shutter = Shutter.error;
  }

  members = {
    altitude: { get: notImplemented('Altitude') },
    athome: { get: () => this.atHome },
    atpark: { get: () => this.atPark },
    azimuth: { get: () => this.azimuth },
    canfindhome: { get: () => true },
    canpark: { get: () => true },
    cansetaltitude: { get: () => false },
    cansetazimuth: { get: () => true },
    cansetpark: { get: () => true },
    cansetshutter: { get: () => true },
    canslave: { get: () => false },
    cansyncazimuth: { get: () => true },
    shutterstatus: { get: () => this.shutter },
    slaved: {
      get: () => false,
      put: (form) => {
        if (bool(form('Slaved'))) notImplemented('Slaved')();
      },
    },
    slewing: { get: () => this.goal !== null || this.shutterMoves },
    abortslew: { put: () => this.#abort() },
    closeshutter: { put: () => this.opened > 0 && (this.shutter = Shutter.closing) },
    openshutter: { put: () => this.opened < 1 && (this.shutter = Shutter.opening) },
    findhome: { put: () => this.#turnTo(this.homeAt, 'home') },
    park: { put: () => this.#turnTo(this.parkAt, 'park') },
    setpark: { put: () => (this.parkAt = this.azimuth) },
    slewtoaltitude: { put: notImplemented('SlewToAltitude') },
    slewtoazimuth: { put: (form) => this.#turnTo(number(form('Azimuth'))) },
    synctoazimuth: { put: (form) => (this.target = this.azimuth = turn(number(form('Azimuth')))) },
  };
  stateMembers = ['AtHome', 'AtPark', 'Azimuth', 'ShutterStatus', 'Slewing'];

  /** What POST /sim/set accepts. */
  settable = {
    azimuth: (value) => (this.target = this.azimuth = turn(number(value))),
    shutterSeconds: (value) => (this.shutterSeconds = Math.max(0.1, number(value))),
    open: (value) => Object.assign(this, bool(value) ? { opened: 1, shutter: Shutter.open } : { opened: 0, shutter: Shutter.closed }),
  };

  snapshot() {
    const { azimuth, target, goal, atHome, atPark, opened, shutterSeconds, aborts, abortedShutter } = this;
    const shutter = Object.keys(Shutter).find((name) => Shutter[name] === this.shutter);
    return { azimuth, target, goal, atHome, atPark, shutter, opened, shutterSeconds, aborts, abortedShutter };
  }
}
