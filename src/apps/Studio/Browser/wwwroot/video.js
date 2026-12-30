// One low-delay Annex B access unit per chunk. Keep the decoder across batches:
// flushing would require the next picture to be a keyframe.
export const video = {
  async available() {
    if (!globalThis.isSecureContext || typeof VideoDecoder !== 'function' ||
        typeof EncodedVideoChunk !== 'function' || typeof OffscreenCanvas !== 'function') return false;
    try {
      const probe = await VideoDecoder.isConfigSupported({
        codec: 'avc1.42e01f', hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true,
      });
      return probe.supported && !!new OffscreenCanvas(1, 1).getContext('2d');
    } catch { return false; }
  },

  open() {
    const state = { sequence: 0 };
    state.decoder = new VideoDecoder({
      output(frame) {
        state.frame?.close();
        state.frame = frame;
        if (frame.timestamp === state.sequence) state.resolve?.();
      },
      error(error) {
        state.error = error;
        state.reject?.(error);
      },
    });
    return state;
  },

  push(state, bytes) {
    if (state.error) throw state.error;
    const data = bytes.slice();
    let key = false;
    for (let i = 3; i < data.length; i++) {
      if (data[i-3] || data[i-2] || data[i-1] !== 1) continue;
      const type = data[i] & 31;
      if (type === 7 && i + 3 < data.length) {
        const codec = 'avc1.' + Array.from(data.subarray(i+1, i+4), x => x.toString(16).padStart(2, '0')).join('');
        if (state.codec !== codec) {
          state.decoder.configure({ codec, hardwareAcceleration: 'prefer-hardware', optimizeForLatency: true });
          state.codec = codec;
        }
      }
      if (type === 5) key = true;
      if (type === 1 || type === 5) break;
    }
    if (!state.codec) throw new Error('Missing H.264 sequence parameters.');
    state.decoder.decode(new EncodedVideoChunk({
      type: key ? 'key' : 'delta', timestamp: ++state.sequence, data,
    }));
  },

  async ready(state) {
    if (state.error) throw state.error;
    if (state.frame?.timestamp !== state.sequence) {
      let timer;
      try {
        await new Promise((resolve, reject) => {
          state.resolve = resolve;
          state.reject = reject;
          timer = setTimeout(() => reject(new Error('H.264 decoder timed out.')), 5000);
        });
      } finally {
        clearTimeout(timer);
        state.resolve = state.reject = null;
      }
    }
    const { displayWidth: w, displayHeight: h } = state.frame;
    if (!w || !h || w > 3840 || h > 3840 || w*h > 3840*2160) throw new Error('Invalid picture size.');
    return (w << 16) | h;
  },

  copy(state, pixels, stride) {
    const frame = state.frame;
    const { displayWidth: w, displayHeight: h } = frame;
    try {
      if (state.canvas?.width !== w || state.canvas.height !== h) {
        state.canvas = new OffscreenCanvas(w, h);
        state.context = state.canvas.getContext('2d', { alpha: false, willReadFrequently: true });
      }
      state.context.drawImage(frame, 0, 0, w, h);
      const rgba = new Uint8Array(state.context.getImageData(0, 0, w, h).data.buffer);
      if (stride === w*4) pixels.set(rgba);
      else for (let y = 0; y < h; y++) pixels.set(rgba.subarray(y*w*4, (y+1)*w*4), y*stride);
    } finally {
      frame.close();
      state.frame = null;
    }
  },

  close(state) {
    state.reject?.(new Error("Video decoder closed."));
    state.frame?.close();
    if (state.decoder.state !== 'closed') state.decoder.close();
  },
};
