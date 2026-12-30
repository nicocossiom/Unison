// Exercise WebCodecs lifecycle and capability checks without a display or browser.
import assert from 'node:assert/strict';
import { video } from '../../src/apps/Studio/Browser/wwwroot/video.js';

globalThis.isSecureContext = false;
assert.equal(await video.available(), false);
let closed = 0;
globalThis.VideoDecoder = class {
  static async isConfigSupported(config) {
    assert.equal(config.hardwareAcceleration, 'prefer-hardware');
    return { supported: true };
  }
  constructor({ output }) { this.output = output; }
  configure(config) { this.config = config; }
  decode({timestamp}) {
    if (!this.stall) queueMicrotask(() => this.output({
      timestamp, displayWidth: 1280, displayHeight: 720, close() { closed++; }
    }));
  }
  close() { this.state = 'closed'; }
};
globalThis.EncodedVideoChunk = class { constructor(init) { Object.assign(this, init); } };
globalThis.OffscreenCanvas = class { getContext() { return {}; } };
globalThis.isSecureContext = true;
assert.equal(await video.available(), true);
const state = video.open();
const delta = Uint8Array.of(0,0,1,65,1);
assert.throws(() => video.push(state, delta), /sequence parameters/);
video.push(state, Uint8Array.of(0,0,0,1,103,66,224,31,0,0,1,101,1));
video.push(state, delta);
assert.equal(await video.ready(state), (1280 << 16) | 720);
assert.equal(state.decoder.config.codec, 'avc1.42e01f');
assert.equal(closed, 1);
state.decoder.stall = true;
video.push(state, delta);
const waiting = video.ready(state);
video.close(state);
await assert.rejects(waiting, /closed/);
assert.equal(closed, 2);
VideoDecoder.isConfigSupported = async () => ({ supported: false });
assert.equal(await video.available(), false);
