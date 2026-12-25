// What Alpaca prescribes for every device: error numbers, form values and the binary image format.
export const ErrorCode = {
  notImplemented: 0x400,
  invalidValue: 0x401,
  notConnected: 0x407,
  invalidOperation: 0x40b,
  actionNotImplemented: 0x40c,
  driver: 0x500,
};

/** The device says no: HTTP 200 with an error number. */
export class AlpacaError extends Error {
  constructor(errorNumber, message) {
    super(message);
    this.errorNumber = errorNumber;
  }
}

export const notImplemented = (name) => () => {
  throw new AlpacaError(ErrorCode.notImplemented, `${name} is not implemented`);
};

/** The request itself is wrong: HTTP 400. */
export class BadRequest extends Error {}

export function number(value) {
  const text = String(value ?? '').trim();
  if (text === '' || !Number.isFinite(Number(text))) throw new BadRequest(`"${value}" is not a number`);
  return Number(text);
}
export function integer(value) {
  const parsed = number(value);
  if (!Number.isInteger(parsed)) throw new BadRequest(`"${value}" is not an integer`);
  return parsed;
}
export function bool(value) {
  const text = String(value).toLowerCase();
  if (text !== 'true' && text !== 'false') throw new BadRequest(`"${value}" is not True or False`);
  return text === 'true';
}

const Int32 = 2;
const UInt16 = 8;
const HEADER_LENGTH = 44;

/** ImageBytes, metadata version 1. The array is an Int32 one, as ASCOM demands, and travels as UInt16. */
export function imageBytes({ width, height, pixels }, clientTransaction, serverTransaction) {
  const body = Buffer.alloc(HEADER_LENGTH + pixels.length * 2);
  const header = [1, 0, clientTransaction, serverTransaction, HEADER_LENGTH, Int32, UInt16, 2, width, height, 0];
  header.forEach((value, i) => body.writeUInt32LE(value, i * 4));
  pixels.forEach((value, i) => body.writeUInt16LE(value, HEADER_LENGTH + i * 2));
  return body;
}

export function imageJson({ width, height, pixels }) {
  const columns = Array.from({ length: width }, (_, x) => Array.from(pixels.subarray(x * height, (x + 1) * height)));
  return { Type: Int32, Rank: 2, Value: columns };
}
