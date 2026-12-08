// The client's texture atlas (res/atlas.png, TextureAtlas.cs): 512 x 512 cells, eight to a row, white or gray icons that the
// client tints by multiplying with a vertex color. Here each icon is tinted once per color into a canvas of its own.

export const Sprite = {
  Lumber: 0, Brick: 1, Wool: 2, Grain: 3, Ore: 4, Development: 5, QuestionMark: 6, Settlement: 8, City: 9, Road: 10, Desert: 11,
  Port: 12, Robber: 13, ThumbsUp: 14, ThumbsDown: 15, Knight: 16, Monopoly: 17, YearOfPlenty: 18, VictoryPoint: 19, ArmySize: 20,
  Bank: 21, Checkmark: 22, Crossmark: 23, DiceOne: 24, DiceTwo: 25, DiceThree: 26, DiceFour: 27, DiceFive: 28, DiceSix: 29,
  Hourglass: 30, Skip: 31,
};

const Cell = 512;
let atlas = null;
const cache = new Map();

export async function loadAtlas(base) {
  const image = new Image();
  image.src = `${base}/atlas.png`;
  await image.decode();
  atlas = image;
}

export const spriteRect = (sprite) => ({ x: (sprite % 8) * Cell, y: Math.floor(sprite / 8) * Cell, w: Cell, h: Cell });

// The sprite's cell with each channel multiplied by the tint's (the alpha is left to the caller's globalAlpha)
export function tinted(sprite, tint) {
  const key = `${sprite}:${tint.r},${tint.g},${tint.b}`;
  let canvas = cache.get(key);
  if (canvas) return canvas;
  const rect = spriteRect(sprite);
  canvas = document.createElement("canvas");
  canvas.width = rect.w;
  canvas.height = rect.h;
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  ctx.drawImage(atlas, rect.x, rect.y, rect.w, rect.h, 0, 0, rect.w, rect.h);
  // A white tint changes nothing: no pixels read back
  if (!isWhite(tint)) {
    const data = ctx.getImageData(0, 0, rect.w, rect.h);
    tintPixels(data.data, tint);
    ctx.putImageData(data, 0, 0);
  }
  cache.set(key, canvas);
  return canvas;
}

// The sizes a sprite is also kept at, each half the one before: a moving board (a pinch, a drag, the wheel) draws each
// sprite from the smallest of them at least as large as on the screen, scaled once with the best filter, instead of
// filtering the whole 512 pixel cell anew for every sprite in every frame. A board at rest draws from the cell as before
export const SpriteBuckets = [32, 64, 128, 256];
export const spriteBucket = (pixels) => SpriteBuckets.find((bucket) => bucket >= pixels) ?? Cell;
const scaled = new Map();

export function tintedAt(sprite, tint, pixels) {
  const source = tinted(sprite, tint);
  const bucket = spriteBucket(pixels);
  if (bucket >= Cell) return source;
  const key = `${sprite}:${tint.r},${tint.g},${tint.b}:${bucket}`;
  let canvas = scaled.get(key);
  if (canvas) return canvas;
  canvas = document.createElement("canvas");
  canvas.width = canvas.height = bucket;
  const g = canvas.getContext("2d");
  g.imageSmoothingEnabled = true;
  g.imageSmoothingQuality = "high";
  g.drawImage(source, 0, 0, Cell, Cell, 0, 0, bucket, bucket);
  scaled.set(key, canvas);
  return canvas;
}

const isWhite = (tint) => tint.r === 255 && tint.g === 255 && tint.b === 255;

// Pixels as 32-bit words put red in the low byte on every platform the page runs on (little-endian)
const littleEndian = new Uint8Array(new Uint32Array([1]).buffer)[0] === 1;

// Pixels (RGBA bytes) with each color channel times the tint's and the alpha kept, byte for byte as `channel * tint / 255`
// stored in a clamped array: through a table per channel, over 32-bit words where the platform allows. Tinting the first
// frame's sprites so took about 58 ms on a fast desktop
export function tintPixels(data, tint) {
  if (isWhite(tint)) return;
  // A clamped array's store rounds as the plain formula's does (to the nearest, halves to the even neighbor)
  const table = (t) => {
    const out = new Uint8ClampedArray(256);
    for (let v = 0; v < 256; v++) out[v] = (v * t) / 255;
    return out;
  };
  const r = table(tint.r), g = table(tint.g), b = table(tint.b);
  if (littleEndian && data.byteOffset % 4 === 0 && data.length % 4 === 0) {
    const words = new Uint32Array(data.buffer, data.byteOffset, data.length / 4);
    for (let i = 0; i < words.length; i++) {
      const p = words[i];
      words[i] = (p & 0xff000000) | (b[(p >>> 16) & 255] << 16) | (g[(p >>> 8) & 255] << 8) | r[p & 255];
    }
    return;
  }
  for (let i = 0; i < data.length; i += 4) {
    data[i] = r[data[i]];
    data[i + 1] = g[data[i + 1]];
    data[i + 2] = b[data[i + 2]];
  }
}
