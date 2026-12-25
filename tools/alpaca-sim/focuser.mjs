// The simulated focuser. The camera asks it how far it is out of focus, so an autofocus finds a real curve.
import { AlpacaError, ErrorCode, integer, notImplemented, number } from './protocol.mjs';

const MAX_STEP = 100000;
const STEPS_PER_SECOND = 2000;
const clock = () => performance.now();

export class Focuser {
  type = 'Focuser';
  number = 0;
  name = 'TNS Simulator Focuser';
  uniqueId = '0b8e6a34-2f0d-4f6c-8c1e-544e5353494d';
  description = 'Simulator focuser for automated tests of the Touch-N-Stars plugin';
  connected = false;

  constructor(interfaceVersion) {
    this.interfaceVersion = interfaceVersion;
    this.reset();
  }

  /** Stays connected, like the camera. */
  reset() {
    Object.assign(this, { position: 5000, target: 5000, bestPosition: 5000, blurSteps: 100, temperature: 10, updatedAt: clock() });
  }

  advance() {
    const now = clock();
    const step = ((now - this.updatedAt) / 1000) * STEPS_PER_SECOND;
    this.updatedAt = now;
    const left = this.target - this.position;
    this.position = Math.abs(left) <= step ? this.target : this.position + Math.sign(left) * step;
  }

  /** How many times wider than in focus a star is. A focuser nobody has connected changes nothing. */
  get blur() {
    if (!this.connected) return 1;
    this.advance();
    return Math.hypot(1, (this.position - this.bestPosition) / this.blurSteps);
  }

  setConnected(value) {
    if (!value) this.target = this.position;
    this.connected = value;
  }

  #move(position) {
    if (position < 0 || position > MAX_STEP) throw new AlpacaError(ErrorCode.invalidValue, `Position ${position} is not within 0 to ${MAX_STEP}`);
    this.target = position;
  }

  members = {
    absolute: { get: () => true },
    ismoving: { get: () => this.position !== this.target },
    maxincrement: { get: () => MAX_STEP },
    maxstep: { get: () => MAX_STEP },
    position: { get: () => Math.round(this.position) },
    stepsize: { get: notImplemented('StepSize') },
    tempcomp: { get: () => false, put: notImplemented('TempComp') },
    tempcompavailable: { get: () => false },
    temperature: { get: () => this.temperature },
    halt: { put: () => (this.target = this.position = Math.round(this.position)) },
    move: { put: (form) => this.#move(integer(form('Position'))) },
  };
  stateMembers = ['IsMoving', 'Position', 'Temperature'];

  /** What POST /sim/set accepts. */
  settable = {
    position: (value) => (this.target = this.position = integer(value)),
    bestPosition: (value) => (this.bestPosition = integer(value)),
    blurSteps: (value) => (this.blurSteps = Math.max(1, number(value))),
    temperature: (value) => (this.temperature = number(value)),
  };

  snapshot() {
    const { target, bestPosition, blurSteps, temperature } = this;
    return { position: Math.round(this.position), target, bestPosition, blurSteps, temperature, blur: this.blur };
  }
}
