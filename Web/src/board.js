// The board, ported from the client's BoardRenderer.cs and the roll rings of BoardOverlay.cs. The view gives the geometry in
// map coordinates (tile centers, road points, building spots) and the map view's center and size, which map it onto the
// screen as the client's SFML view does.

import { Sprite, spriteRect, tinted, tintedAt } from "./atlas.js";
import { css, rgba, withAlpha, Palette, Theme, tileColor, tileIconColor, portIconColor, playerColor, roundEven, RobberColor, RobberGhost } from "./theme.js";

const TokenFace = rgba(230, 230, 120), TokenRim = rgba(200, 196, 100);

const dir = (degrees) => ({ x: Math.cos((degrees / 180) * Math.PI), y: Math.sin((degrees / 180) * Math.PI) });
const add = (p, d, k = 1) => ({ x: p.x + d.x * k, y: p.y + d.y * k });
const pt = (a) => ({ x: a[0], y: a[1] });

function polygon(ctx, points) {
  ctx.moveTo(points[0].x, points[0].y);
  for (let i = 1; i < points.length; i++) ctx.lineTo(points[i].x, points[i].y);
  ctx.closePath();
}

function hexPoints(center, radius) {
  return [0, 1, 2, 3, 4, 5].map((i) => add(center, dir(30 + 60 * i), radius));
}

// Whether the frame's board moves (atlas.js tintedAt): its sprites then come from sizes near the screen's
let fastSprites = false;

// A sprite stretched over a rect in map coordinates, tinted (the board's RectangleShapes and overlay quads)
function sprite(ctx, id, x, y, size, tint) {
  ctx.save();
  ctx.globalAlpha = tint.a / 255;
  ctx.imageSmoothingEnabled = true;
  if (fastSprites) {
    // From the kept size at most twice the screen's, which the plain filter scales well enough while it moves
    const m = ctx.getTransform();
    const source = tintedAt(id, tint, size * Math.hypot(m.a, m.b));
    ctx.imageSmoothingQuality = "low";
    ctx.drawImage(source, 0, 0, source.width, source.height, x, y, size, size);
  } else {
    const rect = spriteRect(id);
    ctx.imageSmoothingQuality = "high";
    ctx.drawImage(tinted(id, tint), 0, 0, rect.w, rect.h, x, y, size, size);
  }
  ctx.restore();
}

// SFML's CircleShape with an outline: the ring lies outside the radius
function ring(ctx, center, radius, thickness, color) {
  ctx.beginPath();
  ctx.arc(center.x, center.y, radius + thickness / 2, 0, 2 * Math.PI);
  ctx.strokeStyle = css(color);
  ctx.lineWidth = thickness;
  ctx.stroke();
}

function disc(ctx, center, radius, color) {
  ctx.beginPath();
  ctx.arc(center.x, center.y, radius, 0, 2 * Math.PI);
  ctx.fillStyle = css(color);
  ctx.fill();
}

// A quarter of the offset of a number's ink centroid from the middle of its ink box, measured once from a large rendering
// (BoardRenderer.OpticalShift)
const opticalShifts = new Map();

// Measures every number a tile can carry ahead of the first game, while the page waits (once the fonts are there): about
// 28 ms the game's first frame no longer spends
export function prewarmBoard() {
  for (const number of [2, 3, 4, 5, 6, 8, 9, 10, 11, 12]) opticalShift(number);
}
function opticalShift(number) {
  if (opticalShifts.has(number)) return opticalShifts.get(number);
  const size = 200;
  const canvas = document.createElement("canvas");
  canvas.width = 400;
  canvas.height = 300;
  const ctx = canvas.getContext("2d", { willReadFrequently: true });
  ctx.font = `${size}px "OS Bold"`;
  ctx.fillStyle = "white";
  ctx.textBaseline = "alphabetic";
  const m = ctx.measureText(String(number));
  ctx.fillText(String(number), 20, 250);
  const data = ctx.getImageData(0, 0, canvas.width, canvas.height).data;
  let weight = 0, sum = 0;
  for (let y = 0; y < canvas.height; y++) {
    for (let x = 0; x < canvas.width; x++) {
      const alpha = data[4 * (y * canvas.width + x) + 3];
      weight += alpha;
      sum += alpha * (x + 0.5);
    }
  }
  const left = 20 - m.actualBoundingBoxLeft, right = 20 + m.actualBoundingBoxRight;
  const centroid = weight > 0 ? sum / weight : (left + right) / 2;
  const shift = (0.25 * (centroid - (left + right) / 2)) / size;
  opticalShifts.set(number, shift);
  return shift;
}

// The ghosts of the human's clickable spots (BoardOverlay): one pulse for all, light gray so they stand out from the pieces,
// the hovered spot as the piece in the player's color
const PulsePeriod = 1.6, MinOpacity = 0.45, MaxOpacity = 0.9, MinScale = 0.94, MaxScale = 1.06, MinRoadOpacity = 0.45, MaxRoadOpacity = 0.95;
const GhostColor = rgba(222, 224, 230);
const pulseAt = (seconds) => 0.5 - 0.5 * Math.cos((2 * Math.PI * seconds) / PulsePeriod);
const same = (a, b) => a && b && a.kind === b.kind && a.index === b.index;

function roadShape(ctx, road, color) {
  const p = Object.fromEntries(["left", "right", "leftInset", "rightInset", "leftOutset", "rightOutset"].map((n) => [n, pt(road[n])]));
  ctx.beginPath();
  polygon(ctx, [p.leftInset, p.leftOutset, p.rightInset]);
  polygon(ctx, [p.leftOutset, p.rightOutset, p.rightInset]);
  polygon(ctx, [p.left, p.leftInset, p.leftOutset]);
  polygon(ctx, [p.right, p.rightInset, p.rightOutset]);
  ctx.fillStyle = css(color);
  ctx.fill();
}

function drawRoadGhosts(ctx, overlay) {
  if (!overlay) return;
  const opacity = MinRoadOpacity + (MaxRoadOpacity - MinRoadOpacity) * pulseAt(overlay.time);
  for (const ghost of overlay.ghosts.filter((g) => g.kind === "road"))
    roadShape(ctx, ghost, same(ghost, overlay.hovered) ? overlay.color : withAlpha(GhostColor, opacity));
}

function drawPiece(ctx, ghost, overlay, side, iconSize, opacity, scale, hovered) {
  const c = pt(ghost.center);
  if (ghost.kind === "robber") {
    // A ring around the token, the robber itself where it would stand, faint until hovered
    ring(ctx, c, side * 0.42 * scale, hovered ? 6 : 4, withAlpha(Theme.White, hovered ? 1 : opacity * 0.75));
    const offset = side / 2.5 + iconSize / 3.25, s = side * 0.5 * 0.93;
    const alpha = hovered ? 1 : opacity * 0.35;
    sprite(ctx, Sprite.Robber, c.x - offset - s / 2, c.y - s / 2, s, withAlpha(RobberGhost, alpha));
    sprite(ctx, Sprite.Robber, c.x + offset - s / 2, c.y - s / 2, s, withAlpha(RobberGhost, alpha));
    return;
  }
  const radius = side * 0.17;
  if (hovered) {
    // The piece itself in the player's color
    const s = side * 0.5 * 1.1;
    sprite(ctx, ghost.kind === "city" ? Sprite.City : Sprite.Settlement, c.x - s / 2, c.y - s / 2, s, overlay.color);
  } else if (ghost.kind === "city") {
    // A ring around the settlement that would become a city
    disc(ctx, c, radius * 1.45 * scale + 2, rgba(8, 25, 76, Math.trunc(160 * opacity)));
    disc(ctx, c, radius * 1.45 * scale, withAlpha(GhostColor, 0.3 + 0.4 * opacity));
    ring(ctx, c, radius * 1.45 * scale, 5, withAlpha(GhostColor, 0.35 + 0.45 * opacity));
  } else {
    // A disc on the free spot, with a dark edge so it reads on light tiles as well
    disc(ctx, c, radius * scale + 2, rgba(8, 25, 76, Math.trunc(160 * opacity)));
    disc(ctx, c, radius * scale, withAlpha(GhostColor, opacity * 0.8));
  }
}

function drawGhosts(ctx, overlay, side, iconSize) {
  if (!overlay) return;
  const pulse = pulseAt(overlay.time);
  const opacity = MinOpacity + (MaxOpacity - MinOpacity) * pulse, scale = MinScale + (MaxScale - MinScale) * pulse;
  const seen = new Set();
  for (const ghost of overlay.ghosts) {
    // One ghost per spot (several victims share a tile), the hovered one solid on top
    const key = `${ghost.kind}:${ghost.index}`;
    if (ghost.kind === "road" || seen.has(key) || same(ghost, overlay.hovered)) continue;
    seen.add(key);
    drawPiece(ctx, ghost, overlay, side, iconSize, opacity, scale, false);
  }
  if (overlay.hovered && overlay.hovered.kind !== "road") drawPiece(ctx, overlay.hovered, overlay, side, iconSize, 1, 1.1, true);
}

// The board's geometry on the screen: the map view's transform onto the window and the sizes its parts are drawn at
function frameOf(view) {
  const board = view.board;
  const [width, height] = view.display;
  const center = pt(view.mapView.center), size = pt(view.mapView.size);
  const k = width / size.x;
  const zoom = size.x / width;
  const toScreen = (p) => ({ x: (p.x - (center.x - size.x / 2)) * k, y: (p.y - (center.y - size.y / 2)) * (height / size.y) });
  const side = board.sideLength;
  return {
    board, k, zoom, toScreen, side, border: board.borderWidth, iconSize: (side * 7) / 15, tokenRadius: side / 3,
    mapTransform: [k, 0, 0, height / size.y, -(center.x - size.x / 2) * k, -(center.y - size.y / 2) * (height / size.y)],
  };
}

// The whole board: its lower layer and what lies over it
export function drawBoard(ctx, view, overlay = null) {
  drawBoardBase(ctx, view, overlay);
  drawBoardTop(ctx, view, overlay);
}

// The board's lower layer: the tiles, their borders, the ports' bridges, the roads, the icons and the number tokens. It stays
// the same until the board or the view changes, so the page keeps it as a bitmap (frames.js); the overlay only says whether
// the board moves (its sprites then come from smaller sizes)
export function drawBoardBase(ctx, view, overlay = null) {
  fastSprites = overlay?.moving === true;
  const { board, zoom, toScreen, side, border, iconSize, tokenRadius, mapTransform } = frameOf(view);

  ctx.save();
  ctx.setTransform(...mapTransform);

  // Tiles, then the beige borders around the land. Each tile's edge is also stroked in its own color, a device pixel and a
  // half wide: the canvas smooths every hex's edge on its own, which left a faint seam between two tiles of one color (the
  // client fills its hexes without smoothing, so its water is one surface)
  ctx.lineWidth = 1.5 * zoom;
  ctx.lineJoin = "round";
  for (const tile of board.tiles) {
    const color = tileColor(tile.type);
    if (!color) continue;
    ctx.beginPath();
    polygon(ctx, hexPoints(pt(tile.center), side));
    ctx.fillStyle = css(color);
    ctx.fill();
    ctx.strokeStyle = css(color);
    ctx.stroke();
  }
  ctx.beginPath();
  for (const tile of board.tiles) {
    if (tile.type === "Water" || tile.type === "NonPlayable") continue;
    polygon(ctx, hexPoints(pt(tile.center), side + border / 2));
    polygon(ctx, hexPoints(pt(tile.center), side - border / 2).reverse());
  }
  ctx.fillStyle = css(Palette.TileBorder);
  ctx.fill("nonzero");

  // Port bridges from the coast to the port's tile
  ctx.beginPath();
  for (const port of board.ports) {
    const c = pt(port.center), l = dir(port.leftAngle), r = dir(port.rightAngle);
    polygon(ctx, [add(c, l, side - border / 2), add(c, r, side - border / 2), add(c, r, side * 0.75), add(c, l, side * 0.75)]);
  }
  ctx.fillStyle = css(Palette.PortBrown);
  ctx.fill();

  // Roads, with pointed ends that meet the neighboring roads
  for (const road of board.roads) {
    const p = Object.fromEntries(["left", "right", "leftInset", "rightInset", "leftOutset", "rightOutset"].map((n) => [n, pt(road[n])]));
    ctx.beginPath();
    polygon(ctx, [p.leftInset, p.leftOutset, p.rightInset]);
    polygon(ctx, [p.leftOutset, p.rightOutset, p.rightInset]);
    polygon(ctx, [p.left, p.leftInset, p.leftOutset]);
    polygon(ctx, [p.right, p.rightInset, p.rightOutset]);
    ctx.fillStyle = css(playerColor(road.owner));
    ctx.fill();
  }

  // Icons: two per land tile, then each port's ship below and its type above
  for (const tile of board.tiles) {
    if (tile.type === "Water" || tile.type === "NonPlayable") continue;
    const c = pt(tile.center);
    const id = Sprite[tile.type];
    for (const i of [-1, 1]) sprite(ctx, id, c.x - iconSize / 2, c.y - iconSize / 2 + i * (side / 1.75), iconSize, tileIconColor(tile.type));
  }
  for (const port of board.ports) {
    const c = pt(port.center);
    sprite(ctx, Sprite.Port, c.x - iconSize / 2, c.y - iconSize / 2 + side / 2.5, iconSize, Palette.PortBrown);
    sprite(ctx, port.type === "Generic" ? Sprite.QuestionMark : Sprite[port.type], c.x - iconSize / 2, c.y - iconSize / 2 - side / 2.5, iconSize, portIconColor(port.type));
  }

  // Number tokens: a soft shadow, a rim and the face
  const tokens = [];
  for (const tile of board.tiles) {
    if (tile.number == null) continue;
    const c = pt(tile.center);
    disc(ctx, { x: c.x + 3, y: c.y + 3 }, tokenRadius + 1, rgba(0, 0, 0, 70));
    disc(ctx, c, tokenRadius, TokenRim);
    disc(ctx, c, tokenRadius - 2, TokenFace);
    tokens.push({ center: c, number: tile.number, pips: tile.pips, ink: tile.number === 6 || tile.number === 8 ? rgba(255, 0, 0) : rgba(0, 0, 0) });
  }

  // The numbers and pips in screen pixels, snapped to whole pixels
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  const characterSize = Math.max(1, roundEven((side * 0.35) / zoom));
  const pipSize = Math.max(2, 2 * roundEven(side / 42 / zoom));
  const pipSpacing = Math.max(pipSize + 2, 2 * roundEven(tokenRadius / 12 / zoom));
  ctx.font = `${characterSize}px "OS Bold"`;
  ctx.fontKerning = "none";
  ctx.textBaseline = "alphabetic";
  for (const token of tokens) {
    const s = toScreen(token.center);
    const cx = roundEven(s.x);
    const numberY = roundEven(s.y - (token.pips > 0 ? (tokenRadius * 0.08) / zoom : 0));
    const text = String(token.number);
    const m = ctx.measureText(text);
    // SFML's text bounds are the ink box; it is centered on the point, shifted toward the ink's centroid
    const left = -m.actualBoundingBoxLeft, inkWidth = m.actualBoundingBoxLeft + m.actualBoundingBoxRight;
    const top = -m.actualBoundingBoxAscent, inkHeight = m.actualBoundingBoxAscent + m.actualBoundingBoxDescent;
    const originX = roundEven(left + inkWidth / 2 + opticalShift(token.number) * characterSize);
    const originY = roundEven(top + inkHeight / 2);
    ctx.fillStyle = css(token.ink);
    ctx.fillText(text, cx - originX, numberY - originY);
    if (token.pips === 0) continue;
    const pipLeft = cx - ((token.pips - 1) * pipSpacing + pipSize) / 2;
    const pipTop = roundEven(s.y + (tokenRadius * 0.64) / zoom - pipSize / 2);
    for (let i = 0; i < token.pips; i++) {
      if (pipSize <= 2) {
        ctx.fillRect(pipLeft + i * pipSpacing, pipTop, pipSize, pipSize);
      } else {
        ctx.beginPath();
        ctx.arc(pipLeft + i * pipSpacing + pipSize / 2, pipTop + pipSize / 2, pipSize / 2, 0, 2 * Math.PI);
        ctx.fill();
      }
    }
  }
  ctx.restore();
}

// What lies over the lower layer and changes from frame to frame: the road ghosts (under the buildings), the buildings, the
// robber, the ports' ratios, the last roll's rings, the placement rings and the other ghosts
export function drawBoardTop(ctx, view, overlay = null) {
  fastSprites = overlay?.moving === true;
  const { board, side, iconSize, mapTransform } = frameOf(view);

  ctx.save();
  ctx.setTransform(...mapTransform);

  // Under the buildings: the road ghosts
  drawRoadGhosts(ctx, overlay);

  // Buildings, the robber twice beside its tile's token, the ports' trade ratios
  for (const building of board.buildings) {
    const c = pt(building.center), s = side * 0.5;
    sprite(ctx, building.type === "City" ? Sprite.City : Sprite.Settlement, c.x - s / 2, c.y - s / 2, s, playerColor(building.owner));
  }
  if (board.robber) {
    const c = pt(board.robber);
    const offset = side / 2.5 + iconSize / 3.25;
    sprite(ctx, Sprite.Robber, c.x - offset - iconSize / 2, c.y - iconSize / 2, iconSize, RobberColor);
    sprite(ctx, Sprite.Robber, c.x + offset - iconSize / 2, c.y - iconSize / 2, iconSize, RobberColor);
  }
  // The ratios in the numbers' text settings (no kerning, the alphabetic baseline), which this part used to inherit from them
  ctx.font = `${roundEven((side * 8) / 30)}px "OS Regular"`;
  ctx.fontKerning = "none";
  ctx.textBaseline = "alphabetic";
  ctx.fillStyle = "white";
  for (const port of board.ports) {
    const text = port.type === "Generic" ? "3:1" : "2:1";
    const m = ctx.measureText(text);
    const c = pt(port.center);
    const originX = -m.actualBoundingBoxLeft + (m.actualBoundingBoxLeft + m.actualBoundingBoxRight) / 2;
    const originY = -m.actualBoundingBoxAscent + (m.actualBoundingBoxAscent + m.actualBoundingBoxDescent) / 2;
    ctx.fillText(text, c.x - 2 - originX, c.y - originY);
  }

  // The last roll's tiles: a flash right after the roll that settles into a steady ring
  const flash = board.rollAge == null ? 0 : Math.max(0, 1 - board.rollAge / 0.8);
  const radius = side / 3 + 7 + 10 * flash;
  for (const rolled of board.rolled) {
    ring(ctx, pt(rolled), radius + 6, 6, withAlpha(Theme.Highlight, 0.18 + 0.3 * flash));
    ring(ctx, pt(rolled), radius, 4, withAlpha(Theme.Highlight, 0.95));
  }
  // A piece just placed or the robber just moved: a ring spreading from it in the player's color, white for the robber
  // (BoardOverlay.ShowPlacement, the rings come from effects.js in board units)
  for (const r of overlay?.rings ?? []) ring(ctx, pt(r.at), r.radius, r.width, withAlpha(r.seat == null ? Theme.White : playerColor(r.seat), r.alpha));
  drawGhosts(ctx, overlay, side, iconSize);
  ctx.restore();
}
