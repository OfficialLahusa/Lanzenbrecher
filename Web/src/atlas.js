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
  const data = ctx.getImageData(0, 0, rect.w, rect.h);
  const p = data.data;
  for (let i = 0; i < p.length; i += 4) {
    p[i] = (p[i] * tint.r) / 255;
    p[i + 1] = (p[i + 1] * tint.g) / 255;
    p[i + 2] = (p[i + 2] * tint.b) / 255;
  }
  ctx.putImageData(data, 0, 0);
  cache.set(key, canvas);
  return canvas;
}
