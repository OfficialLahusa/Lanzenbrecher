// Tinting the atlas's sprites (atlas.js): every channel multiplied by the tint's as the client's vertex colors do, the alpha
// kept. The fast way (a table per channel over 32-bit pixels) has to give exactly the bytes of the plain formula, which the
// parity with the client was measured with.
import { test } from "node:test";
import assert from "node:assert/strict";
import { tintPixels, spriteBucket } from "../src/atlas.js";

test("a moving board draws each sprite from the smallest kept size at least as large as on the screen", () => {
  assert.equal(spriteBucket(10), 32);
  assert.equal(spriteBucket(32), 32);
  assert.equal(spriteBucket(32.5), 64);
  assert.equal(spriteBucket(100), 128);
  assert.equal(spriteBucket(200), 256);
  assert.equal(spriteBucket(256), 256);
  // Larger than the largest kept size: the cell itself
  assert.equal(spriteBucket(257), 512);
  assert.equal(spriteBucket(1400), 512);
});

// The plain formula: each channel times the tint's over 255, stored as a clamped byte (rounded to the nearest, halves to
// the even neighbor)
function reference(bytes, tint) {
  const out = new Uint8ClampedArray(bytes);
  for (let i = 0; i < out.length; i += 4) {
    out[i] = (bytes[i] * tint.r) / 255;
    out[i + 1] = (bytes[i + 1] * tint.g) / 255;
    out[i + 2] = (bytes[i + 2] * tint.b) / 255;
  }
  return out;
}

// Pixels of every byte value in every channel, and random ones
function pixels() {
  const data = new Uint8ClampedArray(4 * (256 + 4096));
  for (let v = 0; v < 256; v++) data.set([v, 255 - v, (v * 7) & 255, v], 4 * v);
  let seed = 12345;
  for (let i = 4 * 256; i < data.length; i++) {
    seed = (seed * 1103515245 + 12345) & 0x7fffffff;
    data[i] = seed >> 16;
  }
  return data;
}

test("the fast tint gives exactly the bytes of the plain formula, for the game's colors and odd ones", () => {
  const tints = [{ r: 0, g: 0, b: 255 }, { r: 255, g: 0, b: 0 }, { r: 0, g: 255, b: 0 }, { r: 255, g: 165, b: 0 }, { r: 159, g: 176, b: 216 },
    { r: 1, g: 128, b: 254 }, { r: 0, g: 0, b: 0 }, { r: 127, g: 129, b: 85 }];
  for (const tint of tints) {
    const data = pixels();
    const expected = reference(data, tint);
    tintPixels(data, tint);
    assert.deepEqual(data, expected, JSON.stringify(tint));
  }
});

test("a white tint leaves every byte as it was, the alpha untouched by any tint", () => {
  const data = pixels();
  const before = new Uint8ClampedArray(data);
  tintPixels(data, { r: 255, g: 255, b: 255 });
  assert.deepEqual(data, before);
  tintPixels(data, { r: 10, g: 20, b: 30 });
  for (let i = 3; i < data.length; i += 4) assert.equal(data[i], before[i]);
});
