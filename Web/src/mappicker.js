// The map of a game on the page: its seed, a button for a random one, whether the desert lies in the center, and a preview
// the page draws by itself with the game's own board drawing (mapgen.js makes the map as the server will), so choosing a
// map costs the server nothing. On the start page before a game opens, and in the lobby, where the host may change it and
// the others see it. The element stays the same through the lobby's redraws, so the seed being typed keeps its place.

import { classicMap, previewBoard, parseSeed, randomSeed } from "./mapgen.js";
import { drawBoard } from "./board.js";

const Style = `
.map-picker { display: flex; flex-direction: column; gap: 8px; }
.map-picker [hidden] { display: none !important; }
.map-picker .map-row { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; }
.map-picker .map-row input.seed { flex: 1; min-width: 120px; letter-spacing: 1px; font-family: "OS SemiBold", system-ui, sans-serif; }
.map-picker canvas { width: 100%; aspect-ratio: 1.12; display: block; border-radius: 12px; background: rgb(11, 28, 79); }
.map-picker.small canvas { aspect-ratio: 1.5; }
.map-picker .map-note { color: rgb(159, 176, 216); font-size: 14px; }
.map-picker .map-error { color: rgb(255, 150, 150); font-size: 14px; min-height: 18px; }
`;

// The board's land and water in the canvas, with a little room around
function fit(board, width, height) {
  const side = board.sideLength, flat = (Math.sqrt(3) / 2) * side;
  let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
  for (const tile of board.tiles) {
    if (tile.type === "NonPlayable") continue;
    const [x, y] = tile.center;
    minX = Math.min(minX, x - flat);
    maxX = Math.max(maxX, x + flat);
    minY = Math.min(minY, y - side);
    maxY = Math.max(maxY, y + side);
  }
  const zoom = Math.max((maxX - minX) / width, (maxY - minY) / height) * 1.02;
  return { center: [(minX + maxX) / 2, (minY + maxY) / 2], size: [width * zoom, height * zoom] };
}

// The map of a seed drawn into a canvas at its size on screen
export function drawPreview(canvas, seed, centerDesert) {
  const dpr = window.devicePixelRatio || 1;
  const width = Math.max(1, Math.round(canvas.clientWidth * dpr)), height = Math.max(1, Math.round(canvas.clientHeight * dpr));
  if (canvas.width !== width || canvas.height !== height) Object.assign(canvas, { width, height });
  const ctx = canvas.getContext("2d");
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.clearRect(0, 0, width, height);
  const board = previewBoard(classicMap(seed, centerDesert));
  drawBoard(ctx, { board, display: [width, height], mapView: fit(board, width, height) });
}

let styled = false;

// A picker: the map now ({seed, centerDesert}), and who is told when it changes (null: the map is only shown)
export function createMapPicker(map, onChange, { small = false } = {}) {
  if (!styled) {
    const style = document.createElement("style");
    style.textContent = Style;
    document.head.append(style);
    styled = true;
  }
  const el = (tag, className, text) => {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text != null) node.textContent = text;
    return node;
  };
  let current = { ...map }, editable = Boolean(onChange), change = onChange;
  const box = el("div", small ? "map-picker small" : "map-picker");
  const seedField = el("input", "seed");
  seedField.inputMode = "numeric";
  seedField.maxLength = 13;
  seedField.setAttribute("aria-label", "Map seed");
  const random = el("button", "small", "Randomize");
  random.type = "button";
  const desert = el("input");
  desert.type = "checkbox";
  const desertLabel = el("label", "toggle");
  desertLabel.append(desert, el("span", null, "Desert in the center"));
  const controls = el("div", "map-row");
  controls.append(el("span", "muted", "Seed"), seedField, random, desertLabel);
  const note = el("div", "map-note");
  const error = el("div", "map-error");
  const canvas = el("canvas");
  canvas.setAttribute("aria-label", "Preview of the map");
  box.append(controls, note, error, canvas);

  const redraw = () => requestAnimationFrame(() => drawPreview(canvas, current.seed, current.centerDesert));
  const show = () => {
    if (document.activeElement !== seedField) seedField.value = String(current.seed);
    desert.checked = current.centerDesert;
    controls.hidden = !editable;
    note.hidden = editable;
    note.textContent = `Seed ${current.seed}, desert ${current.centerDesert ? "in the center" : "anywhere"}`;
    redraw();
  };
  const choose = (next) => {
    current = next;
    show();
    change?.({ ...current });
  };
  // A seed as typed counts once it is one, and is told after a short pause in typing
  let typing = null;
  seedField.addEventListener("input", () => {
    const seed = parseSeed(seedField.value);
    error.textContent = seed === null && seedField.value.trim() !== "" ? "A seed is a whole number from 0 to 4294967295." : "";
    clearTimeout(typing);
    if (seed !== null && seed !== current.seed) typing = setTimeout(() => choose({ ...current, seed }), 350);
  });
  seedField.addEventListener("blur", () => {
    if (parseSeed(seedField.value) === null) {
      seedField.value = String(current.seed);
      error.textContent = "";
    }
  });
  random.addEventListener("click", () => {
    error.textContent = "";
    seedField.value = "";
    choose({ ...current, seed: randomSeed() });
    seedField.value = String(current.seed);
  });
  desert.addEventListener("change", () => choose({ ...current, centerDesert: desert.checked }));
  new ResizeObserver(redraw).observe(canvas);
  show();

  return {
    element: box,
    get map() {
      return { ...current };
    },
    // The map as the room has it now, and whether this page may change it (the host)
    set(map, mayChange, onChangeNow = change) {
      change = onChangeNow;
      const differs = map.seed !== current.seed || map.centerDesert !== current.centerDesert || mayChange !== editable;
      current = { ...map };
      editable = mayChange;
      if (differs) show();
    },
  };
}
