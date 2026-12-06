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
import { drawMobileHUD, fitBoardIn, MobileWidth } from "./mobile.js";
import { drawDialogs, drawEndScreen } from "./dialogs.js";
import { UIState, beginFrame, overHUD, clickable, hitTest, mapPoint, click, key, clearInput, enabledAreas } from "./input.js";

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
  if (view.layout === "mobile") {
    UI.scale = view.uiScale;
    ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
    drawMobileHUD(ctx, view, { x: width / UI.scale, y: height / UI.scale });
    // The dialogs keep their size: drawn at the scale that fits the widest of them (620 units and a margin)
    UI.scale = width / 640;
    ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
    drawDialogs(ctx, view, { x: 640, y: height / UI.scale });
    drawEndScreen(ctx, view, { x: 640, y: height / UI.scale });
    return;
  }
  drawDice(ctx, view);

  UI.scale = view.uiScale;
  ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
  drawHUD(ctx, view, { x: width / UI.scale, y: height / UI.scale });
}

// A portrait window gets the phone's layout, everything else the client's
export const isPortrait = (width, height) => width < height;

// The view laid out for a window in device pixels: the client's layout and fit, or the phone's
export function layoutFor(view, width, height) {
  if (isPortrait(width, height)) {
    const uiScale = width / MobileWidth;
    return { ...view, display: [width, height], uiScale, layout: "mobile", mapView: fitBoardIn(view.board, width, height, uiScale) };
  }
  const uiScale = uiScaleFor(height);
  return { ...view, display: [width, height], uiScale, layout: "desktop", mapView: fitBoard(view.board, width, height, uiScale) };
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
  let view = await (await fetch(url)).json();
  // ?mobile=W,H draws the exported view at a phone's size in the phone's layout
  const mobile = new URLSearchParams(location.search).get("mobile");
  if (mobile) {
    const [w, h] = mobile.split(",").map(Number);
    view = layoutFor(view, w, h);
  }
  // The exported view has the client's map view: the page's own fit must give the same, or a live page would sit elsewhere
  if (!mobile) {
    const fit = fitBoard(view.board, view.display[0], view.display[1], view.uiScale);
    const off = Math.max(...fit.center.map((v, i) => Math.abs(v - view.mapView.center[i])), ...fit.size.map((v, i) => Math.abs(v - view.mapView.size[i])));
    document.body.dataset.fitOff = off.toFixed(3);
  }
  // A phone's view at its CSS size (?mobile gives device pixels, the screenshot's device scale factor maps them back)
  const dpr = window.devicePixelRatio || 1;
  canvas.style.width = `${view.display[0] / (mobile ? dpr : 1)}px`;
  canvas.style.height = `${view.display[1] / (mobile ? dpr : 1)}px`;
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
    const view = layoutFor(latest, width, height);
    const uiScale = view.uiScale;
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

  // ?selftest: the page plays its seat itself through its own clicks (like the client's --selftest), choosing at random
  // among the enabled HUD areas and the board's ghosts, and counts what goes wrong: moves the server refuses, script
  // errors, turns where nothing can be clicked
  const selfTest = new URLSearchParams(location.search).has("selftest")
    ? { clicks: 0, moves: 0, refused: 0, refusedMoves: [], unanswered: 0, errors: 0, stuck: 0, maxStuck: 0, waiting: false, sentAt: 0, lastMove: null, done: false } : null;
  window.lanzenbrecher.selfTest = selfTest;
  if (selfTest) {
    window.addEventListener("error", () => selfTest.errors++);
    const clickAt = (x, y) => {
      UIState.mouse = { x, y };
      render();
      click(current);
      selfTest.clicks++;
      render();
    };
    setInterval(() => {
      // After a move, the next click waits for the view it brings (a move that brings none within 5 s is counted)
      if (selfTest.waiting && performance.now() - selfTest.sentAt > 5000) {
        selfTest.unanswered++;
        selfTest.waiting = false;
      }
      if (!current || selfTest.done || selfTest.waiting) return;
      if (current.end) return (selfTest.done = true);
      const ours = current.legal || UIState.dialog;
      if (!ours) return (selfTest.stuck = 0);
      const candidates = enabledAreas().map((a) => [a.x, a.y]);
      if (current.legal && !UIState.dialog && !current.pendingTrade)
        for (const p of clickable(current.legal)) {
          const point = p.kind === "road" ? [(p.left[0] + p.right[0]) / 2, (p.left[1] + p.right[1]) / 2] : p.center;
          const [cx, cy] = window.lanzenbrecher.screenOf(point);
          const dpr = window.devicePixelRatio || 1;
          candidates.push([cx * dpr, cy * dpr]);
        }
      if (candidates.length === 0) {
        selfTest.stuck++;
        selfTest.maxStuck = Math.max(selfTest.maxStuck, selfTest.stuck);
        return;
      }
      selfTest.stuck = 0;
      const [x, y] = candidates[Math.floor(Math.random() * candidates.length)];
      clickAt(x, y);
    }, 150);
  }

  const socket = new WebSocket(`${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/web`);
  socket.addEventListener("open", () => socket.send(JSON.stringify(hello)));
  UIState.send = (move) => {
    if (selfTest) {
      selfTest.moves++;
      selfTest.waiting = true;
      selfTest.sentAt = performance.now();
      selfTest.lastMove = move;
    }
    socket.send(JSON.stringify({ type: "move", move }));
  };
  socket.addEventListener("message", (message) => {
    const data = JSON.parse(message.data);
    if (data.type === "view") {
      latest = data.view;
      if (selfTest) selfTest.waiting = false;
      // The human's input belongs to the turn it was made in
      if (!latest.legal) clearInput();
      showMessage("");
      render();
    } else if (data.type === "ErrorEvent" || data.type === "error") {
      showMessage(data.message);
      // A refused move is a passing note, a refused connection stays
      if (data.type === "error") {
        if (selfTest) {
          selfTest.refused++;
          selfTest.refusedMoves.push(JSON.stringify(selfTest.lastMove));
          selfTest.waiting = false;
        }
        setTimeout(() => showMessage(""), 2500);
      }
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
