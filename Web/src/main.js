// The web client's entry: loads the fonts and the atlas, then draws views of the game the way the client draws its frame: the
// board through the map view, the dice, then the HUD scaled by the UI scale.
//  - ?view=URL draws a view the C# client wrote with --export-view once, at the size it was written for (the comparison
//    with the client's screenshots)
//  - otherwise the page connects to the server that served it (/web) and draws each view it sends, laid out for the
//    window in device pixels as the client lays out its window. The URL's fragment names the role and the token
//    (#role=player&token=...; without a token a spectator, if the match lets anyone watch), and is cleared at once.

import { loadAtlas } from "./atlas.js";
import { loadFonts, UI, css, rgba } from "./theme.js";
import { drawBoard } from "./board.js";
import { drawHUD, drawDice } from "./hud.js";
import { UIState, beginFrame, overHUD, clickable, hitTest, mapPoint, click, key, clearInput } from "./input.js";

const Background = rgba(8, 25, 75);
const Margin = 20, ColumnWidth = 380;
const ProtocolVersion = 4;

export function drawFrame(canvas, view, overlay = null) {
  const [width, height] = view.display;
  if (canvas.width !== width || canvas.height !== height) {
    canvas.width = width;
    canvas.height = height;
  }
  const ctx = canvas.getContext("2d");
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.fillStyle = css(Background);
  ctx.fillRect(0, 0, width, height);

  drawBoard(ctx, view, overlay);
  drawDice(ctx, view);

  UI.scale = view.uiScale;
  ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
  drawHUD(ctx, view, { x: width / UI.scale, y: height / UI.scale });
}

// The HUD is laid out for a window about 1100 pixels high and scaled to it in quarter steps (Window.cs)
export const uiScaleFor = (height) => Math.min(2, Math.max(0.75, Math.round((height / 1100) * 4) / 4));

// Zooms and centers the board between the panel columns (GameScreen.FitBoard): the map view's center and size
export function fitBoard(board, width, height, scale) {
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
  const columns = 2 * (Margin + ColumnWidth + 8) * scale;
  const w = Math.max(200, width - columns), h = Math.max(200, height - 16 * scale);
  const zoom = Math.max((maxX - minX) / w, (maxY - minY) / h);
  return { center: [(minX + maxX) / 2, (minY + maxY) / 2], size: [width * zoom, height * zoom] };
}

function showMessage(text) {
  let box = document.getElementById("message");
  if (!box) {
    box = document.createElement("div");
    box.id = "message";
    document.body.appendChild(box);
  }
  box.textContent = text;
  box.hidden = !text;
}

async function drawOnce(canvas, url) {
  const view = await (await fetch(url)).json();
  // The exported view has the client's map view: the page's own fit must give the same, or a live page would sit elsewhere
  const fit = fitBoard(view.board, view.display[0], view.display[1], view.uiScale);
  const off = Math.max(...fit.center.map((v, i) => Math.abs(v - view.mapView.center[i])), ...fit.size.map((v, i) => Math.abs(v - view.mapView.size[i])));
  document.body.dataset.fitOff = off.toFixed(3);
  canvas.style.width = `${view.display[0]}px`;
  canvas.style.height = `${view.display[1]}px`;
  // The client's own input of that frame: its dialog with the choices in it, its build mode, its ghosts at their pulse
  const ui = view.ui ?? {};
  Object.assign(UIState, {
    buildMode: ui.buildMode ?? null, dialog: ui.dialog ?? null, discard: { ...UIState.discard, ...(ui.discard ?? {}) }, victimTile: ui.victimTile ?? -1,
    tradeGive: ui.tradeGive ?? null, tradeGet: ui.tradeGet ?? null, plentyFirst: ui.plentyFirst ?? null, plentySecond: ui.plentySecond ?? null,
    endDismissed: ui.endDismissed ?? false,
    mouse: { x: -1, y: -1 }, hud: { x: -1, y: -1 },
  });
  const ghosts = view.legal && !UIState.dialog && !view.pendingTrade ? clickable(view.legal) : [];
  const overlay = { ghosts, hovered: null, color: [rgba(0, 0, 255), rgba(255, 0, 0), rgba(0, 255, 0), rgba(255, 165, 0)][view.actions.player], time: ui.pulseTime ?? 0 };
  beginFrame();
  drawFrame(canvas, view, overlay);
  document.body.dataset.drawn = "true";
}

function connect(canvas) {
  const params = new URLSearchParams(location.hash.slice(1));
  // The token stays out of the address bar and the history
  if (location.hash) history.replaceState(null, "", location.pathname + location.search);
  const role = { player: "Player", admin: "Admin", spectator: "Spectator" }[params.get("role") ?? "spectator"] ?? "Spectator";
  const seat = params.has("seat") ? Number(params.get("seat")) - 1 : null;
  const hello = { type: "Hello", name: params.get("name") ?? "Browser", token: params.get("token"), role, seat, sessionId: null, version: ProtocolVersion };

  let latest = null, current = null;
  let rolledKey = "", rolledAt = 0, thinkingSince = null;
  const started = performance.now();
  const render = () => {
    if (!latest) return;
    const dpr = window.devicePixelRatio || 1;
    const width = Math.round(window.innerWidth * dpr), height = Math.round(window.innerHeight * dpr);
    const uiScale = uiScaleFor(height);
    const view = { ...latest, display: [width, height], uiScale, mapView: fitBoard(latest.board, width, height, uiScale) };
    current = view;
    UIState.hud = { x: UIState.mouse.x / uiScale, y: UIState.mouse.y / uiScale };
    // The board's ghosts and the spot under the mouse, unless a panel of the last frame or a dialog is over the board
    const ghosts = view.legal && !UIState.dialog && !view.pendingTrade ? clickable(view.legal) : [];
    UIState.hovered = ghosts.length > 0 && !overHUD() ? hitTest(mapPoint(view), ghosts, view.board.sideLength) : null;
    const overlay = { ghosts, hovered: UIState.hovered, color: [rgba(0, 0, 255), rgba(255, 0, 0), rgba(0, 255, 0), rgba(255, 165, 0)][view.actions.player], time: (performance.now() - started) / 1000 };
    canvas.style.cursor = UIState.hovered ? "pointer" : "default";
    beginFrame();
    // The roll's rings flash on arrival, the thinking agent's time counts up in the banner's chip
    const key = JSON.stringify(view.board.rolled);
    if (key !== rolledKey) {
      rolledKey = key;
      rolledAt = performance.now();
    }
    view.board = { ...view.board, rollAge: (performance.now() - rolledAt) / 1000 };
    if (view.banner.thinking) {
      thinkingSince ??= performance.now();
      view.banner = { ...view.banner, chip: `${((performance.now() - thinkingSince) / 1000).toFixed(1)} s` };
    } else thinkingSince = null;
    canvas.style.width = `${window.innerWidth}px`;
    canvas.style.height = `${window.innerHeight}px`;
    drawFrame(canvas, view, overlay);
  };
  const loop = () => {
    // Redraw while something moves: the roll's flash, the thinking clock, the ghosts' pulse
    if (latest && ((performance.now() - rolledAt) / 1000 < 0.9 || latest.banner.thinking || (latest.legal && !UIState.dialog))) render();
    requestAnimationFrame(loop);
  };
  requestAnimationFrame(loop);
  window.addEventListener("resize", render);

  // The mouse in device pixels, as the client's window sees it
  canvas.addEventListener("mousemove", (event) => {
    const dpr = window.devicePixelRatio || 1;
    UIState.mouse = { x: event.offsetX * dpr, y: event.offsetY * dpr };
    render();
  });
  canvas.addEventListener("mouseleave", () => {
    UIState.mouse = { x: -1, y: -1 };
    render();
  });
  canvas.addEventListener("click", () => {
    click(current);
    render();
  });
  window.addEventListener("keydown", (event) => {
    key(current, event);
    render();
  });

  // For tests and debugging in the browser's console: the view drawn last and the input's state; screenOf maps a point
  // of the board to the page's CSS pixels
  window.lanzenbrecher = {
    get view() { return current; },
    input: UIState,
    screenOf([x, y]) {
      const dpr = window.devicePixelRatio || 1, [w, h] = current.display, [cx, cy] = current.mapView.center, [sx, sy] = current.mapView.size;
      return [((x - (cx - sx / 2)) / sx) * w / dpr, ((y - (cy - sy / 2)) / sy) * h / dpr];
    },
  };

  const socket = new WebSocket(`${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/web`);
  socket.addEventListener("open", () => socket.send(JSON.stringify(hello)));
  UIState.send = (move) => socket.send(JSON.stringify({ type: "move", move }));
  socket.addEventListener("message", (message) => {
    const data = JSON.parse(message.data);
    if (data.type === "view") {
      latest = data.view;
      // The human's input belongs to the turn it was made in
      if (!latest.legal) clearInput();
      showMessage("");
      render();
    } else if (data.type === "ErrorEvent" || data.type === "error") {
      showMessage(data.message);
      // A refused move is a passing note, a refused connection stays
      if (data.type === "error") setTimeout(() => showMessage(""), 2500);
    }
  });
  socket.addEventListener("close", () => showMessage("The connection to the match closed. Reload the page to connect again."));
}

async function main() {
  const params = new URLSearchParams(location.search);
  const res = params.get("res") ?? "res";
  await Promise.all([loadFonts(res), loadAtlas(res)]);
  const canvas = document.getElementById("screen");
  const viewUrl = params.get("view");
  if (viewUrl) await drawOnce(canvas, viewUrl);
  else connect(canvas);
}

main();
