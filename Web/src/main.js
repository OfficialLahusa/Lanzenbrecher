// The web client's entry: loads the fonts and the atlas, then draws views of the game the way the client draws its frame: the
// board through the map view, the dice, then the HUD scaled by the UI scale.
//  - ?view=URL draws a view the C# client wrote with --export-view once, at the size it was written for (the comparison
//    with the client's screenshots)
//  - on a server with rooms (the configuration the server puts in the page says so), and in the Discord activity, the
//    rooms take over (rooms.js): the start page, a room's link, the lobby, then the game
//  - otherwise the page connects to the server that served it (/web) and draws each view it sends, laid out for the
//    window in device pixels as the client lays out its window. The URL's fragment names the role and the token
//    (#role=player&token=...; without a token a spectator, if the match lets anyone watch). It is cleared at once and kept
//    in the tab's session storage, so a reload logs in again.

import { loadAtlas, tinted } from "./atlas.js";
import { loadFonts, UI, css, rgba, TextRender, beginTextFrame, textBehind, gameIcons } from "./theme.js";
import { drawBoardBase, drawBoardTop, prewarmBoard } from "./board.js";
import { drawHUD, drawDice, beginHUDFrame, setStackHover } from "./hud.js";
import { drawMobileHUD, fitBoardIn, MobileWidth, NoInsets } from "./mobile.js";
import { drawDialogs, drawEndScreen, DialogFit, fittedDialogScale } from "./dialogs.js";
import { UIState, beginFrame, overHUD, layoutSettled, clickable, ghostsOf, hitTest, catchRadius, mapPoint, click, key, clearInput, enabledAreas, Scrolls } from "./input.js";
import { Tabs } from "./chat.js";
import { startRooms } from "./rooms.js";
import { debugSwitches } from "./debug.js";
import { seatPresence, presenceKey, endChoice } from "./roomlogic.js";
import { createEffects, newEffects, endpoint, beginAnchors, drawFlights, boardToHUD } from "./effects.js";
import { createSounds } from "./sounds.js";
import { createCamera, moveDirection, isDoubleTap } from "./camera.js";
import { drawMenu, Sliders, MenuWidth, Heights, MenuArt } from "./menu.js";
import { loadSettings, saveSettings } from "./settings.js";
import { hudAnimating } from "./hud.js";
import { chooseLayout, uiScaleFor, dialogScaleFor, isPhoneLayout } from "./layout.js";
import { renderDpr, frameWork, keepBoard, effectStep, createBoardLayer, createFlightsLayer, createFrameStats, inSpareTime } from "./frames.js";

const Background = rgba(8, 25, 75);
const Margin = 20, ColumnWidth = 380;
const ProtocolVersion = 4;
// New text bitmaps a live frame makes at most, and the time (in ms) after which it begins none (theme.js): a resized window
// needs all of them anew, and a dialog's took a slow phone 40 ms at once
const NewTextsPerFrame = 24, NewTextsTime = 4;
// Where the page's sounds lie: next to it, or under Discord's proxy (main)
const Assets = { sounds: "sounds" };
// The live page's canvas pixels per CSS pixel: the device's, at most 2 (frames.js)
const deviceScale = () => renderDpr(window.devicePixelRatio);
// The device's own ratio, which only ?perf shows
const deviceRatio = () => window.devicePixelRatio || 1;
// The board's lower layer, kept as a bitmap while the board rests (frames.js)
const boardLayer = createBoardLayer(() => (typeof document === "undefined" ? null : document.createElement("canvas")));

// The frame: the board, then the HUD. The cards in flight lie on a canvas of their own over it (drawFlightsLayer)
export function drawFrame(canvas, view, overlay = null) {
  const [width, height] = view.display;
  if (canvas.width !== width || canvas.height !== height) {
    canvas.width = width;
    canvas.height = height;
  }
  const ctx = canvas.getContext("2d");
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  // The background and the board's lower layer: copied from the kept bitmap while the board rests, painted straight onto the
  // screen while it moves
  const paintBase = (g) => {
    g.fillStyle = css(Background);
    g.fillRect(0, 0, width, height);
    drawBoardBase(g, view, overlay);
  };
  if (!boardLayer.draw(ctx, view, overlay?.moving === true, paintBase)) paintBase(ctx);
  drawBoardTop(ctx, view, overlay);
  // The HUD notes where cards fly to and from as it draws: the viewer's hand, the seats, the bank
  beginAnchors(view.hand?.seat ?? null);
  beginHUDFrame();
  if (isPhoneLayout(view.layout)) {
    UI.scale = view.uiScale;
    ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
    drawMobileHUD(ctx, view, { x: width / UI.scale, y: height / UI.scale });
    // The dialogs keep their layout: each drawn as large as it fits (beginDialog), the menu as large as its page fits. The
    // scale that fits the widest of them (620 units and a margin) and the tallest is the frame's around them
    const dialogScale = dialogScaleFor(width, height);
    const dialogs = { x: width / dialogScale, y: height / dialogScale };
    const atDialogScale = () => {
      UI.scale = dialogScale;
      ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
    };
    atDialogScale();
    Object.assign(DialogFit, { on: true, width, height });
    try {
      drawDialogs(ctx, view, dialogs);
      drawEndScreen(ctx, view, dialogs);
    } finally {
      DialogFit.on = false;
    }
    // The menu as large as its page fits, as each dialog
    if (overlay?.menu && UIState.menu) {
      UI.scale = fittedDialogScale(width, height, { x: MenuWidth, y: Heights[UIState.menu] ?? Heights.main });
      ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
      drawMenu(ctx, { x: width / UI.scale, y: height / UI.scale }, overlay.menu.settings, overlay.menu.change, UI.scale, overlay.menu.center);
    }
    atDialogScale();
    return;
  }
  drawDice(ctx, view);

  UI.scale = view.uiScale;
  ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
  drawHUD(ctx, view, { x: width / UI.scale, y: height / UI.scale });
  if (overlay?.menu) drawMenu(ctx, { x: width / UI.scale, y: height / UI.scale }, overlay.menu.settings, overlay.menu.change, UI.scale, overlay.menu.center);
}

// The cards in flight and their flashes over everything, in HUD units, placed where the last frame's HUD and board put
// their ends (the client's foreground draw list)
export const drawFlightsLayer = (ctx, frame, view) => {
  UI.scale = view.uiScale;
  drawFlights(ctx, frame);
};

// The view laid out for a window in device pixels (layout.js): the client's layout and fit where it fits at a readable
// size, otherwise the phone's, or the one asked for
// insets: a safe area's in device pixels (Discord's on a phone), which the phone's layouts keep clear of
export function layoutFor(view, width, height, dpr = 1, forced = null, insets = NoInsets) {
  const chosen = chooseLayout(width, height, dpr, insets);
  const layout = forced ?? chosen.layout;
  const uiScale = layout === chosen.layout ? chosen.uiScale : layout === "mobile" ? width / MobileWidth : uiScaleFor(height);
  // The insets in the layout's units, for its rows
  const units = { top: insets.top / uiScale, right: insets.right / uiScale, bottom: insets.bottom / uiScale, left: insets.left / uiScale };
  const mapView = isPhoneLayout(layout) ? fitBoardIn(view.board, width, height, uiScale, layout, units) : fitBoard(view.board, width, height, uiScale);
  return { ...view, display: [width, height], uiScale, layout, mapView, insets: units };
}

// A safe area's insets in CSS pixels: Discord's on a phone (its own variables, with the browser's as in the lobby's style),
// none elsewhere (the page doesn't reach under a notch without viewport-fit=cover). Read as a hidden element's padding,
// which the browser resolves to pixels whatever the variable holds (pixels, calc() or env())
const Sides = ["top", "right", "bottom", "left"];
let insetProbe = null;
function safeInsets() {
  if (typeof document === "undefined" || !document.body) return NoInsets;
  if (!insetProbe) {
    insetProbe = document.createElement("div");
    insetProbe.style.cssText = "position:fixed;left:0;top:0;width:0;height:0;visibility:hidden;pointer-events:none;" +
      Sides.map((side) => `padding-${side}:var(--discord-safe-area-inset-${side},env(safe-area-inset-${side},0px))`).join(";");
    document.body.appendChild(insetProbe);
  }
  const style = getComputedStyle(insetProbe);
  const px = (side) => Math.max(0, parseFloat(style.getPropertyValue(`padding-${side}`)) || 0);
  return { top: px("top"), right: px("right"), bottom: px("bottom"), left: px("left") };
}
const sameInsets = (a, b) => Sides.every((side) => a[side] === b[side]);

export { uiScaleFor };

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

// The note over the page: a refused move passes after a while, a refused or closed connection stays. A passing note is
// cleared only by its own timer, so it can't clear a later one.
let noteId = 0, noteSticky = false;
export function showMessage(text, { sticky = false, passing = false } = {}) {
  let box = document.getElementById("message");
  if (!box) {
    box = document.createElement("div");
    box.id = "message";
    document.body.appendChild(box);
  }
  // A new view clears passing notes, never the reason a connection ended
  if (!text && noteSticky) return;
  const id = ++noteId;
  noteSticky = sticky;
  box.textContent = text;
  box.hidden = !text;
  if (passing) setTimeout(() => { if (noteId === id) showMessage(""); }, 2500);
}

async function drawOnce(canvas, url) {
  let view = await (await fetch(url)).json();
  // ?mobile=W,H draws the exported view at a phone's size in the phone's layout, ?window=W,H,DPR at a window's size (device
  // pixels) in the layout a live page picks for it
  const mobile = Switches.mobile ?? Switches.window;
  if (Switches.mobile) {
    const [w, h] = Switches.mobile;
    view = layoutFor(view, w, h, 3, "mobile");
  } else if (Switches.window) {
    const [w, h, dpr] = Switches.window;
    view = layoutFor(view, w, h, dpr || 1);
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
  // The client's own input of that frame: its dialog with the choices in it, its build mode, its ghosts at their pulse. Its
  // fixed mouse counts inside its window only (HoveredTarget), and not in another layout, where it would point elsewhere
  const exported = view.ui ?? {};
  const inside = (m) => m && !mobile && m[0] >= 0 && m[1] >= 0 && m[0] < view.display[0] && m[1] < view.display[1];
  const ui = { ...exported, mouse: inside(exported.mouse) ? exported.mouse : null, stackHover: mobile ? null : exported.stackHover };
  Object.assign(UIState, {
    buildMode: ui.buildMode ?? null, dialog: ui.dialog ?? null, discard: { ...UIState.discard, ...(ui.discard ?? {}) }, victimTile: ui.victimTile ?? -1,
    tradeGive: ui.tradeGive ?? null, tradeGet: ui.tradeGet ?? null, plentyFirst: ui.plentyFirst ?? null, plentySecond: ui.plentySecond ?? null,
    endDismissed: ui.endDismissed ?? false,
    // The offer being put together and a counteroffer from the answering side
    offerGive: ui.offerGive ?? null, offerGet: ui.offerGet ?? null, offerTo: ui.offerTo ?? [], counter: ui.counter ?? null,
    // The client's fixed mouse (--mouse) and its stacks' lift, for the frame's hover states
    mouse: ui.mouse ? { x: ui.mouse[0], y: ui.mouse[1] } : { x: -1, y: -1 }, hud: { x: -1, y: -1 },
  });
  if (ui.stackHover) setStackHover(ui.stackHover);
  const ghosts = ghostsOf(view);
  const overlay = { ghosts, hovered: null, color: [rgba(0, 0, 255), rgba(255, 0, 0), rgba(0, 255, 0), rgba(255, 165, 0)][view.actions.player], time: ui.pulseTime ?? 0 };
  // Two frames, as a live page draws them: the second knows the panels of the first, so what lies under the mouse is
  // hovered only where nothing covers it
  beginFrame();
  drawFrame(canvas, view, overlay);
  UIState.hovered = overlay.hovered = ui.mouse && ghosts.length > 0 && !overHUD() ? hitTest(mapPoint(view), ghosts, view.board.sideLength) : null;
  if (ui.stackHover) setStackHover(ui.stackHover);
  beginFrame();
  drawFrame(canvas, view, overlay);
  document.body.dataset.drawn = "true";
}

// The role, seat, name and token the page logs in with: from the URL's fragment, which is cleared at once so the token
// stays out of the address bar and the history, and kept in this tab's session storage, so a reload logs in again (the
// storage is this tab's and this server's alone, and goes with the tab)
const LoginKey = "lanzenbrecher.login";
function takeLogin() {
  if (location.hash.length > 1) {
    const params = new URLSearchParams(location.hash.slice(1));
    history.replaceState(null, "", location.pathname + location.search);
    const login = { role: params.get("role"), seat: params.get("seat"), name: params.get("name"), token: params.get("token") };
    try {
      sessionStorage.setItem(LoginKey, JSON.stringify(login));
    } catch {
      // Without storage a reload comes back as a spectator
    }
    return login;
  }
  try {
    return JSON.parse(sessionStorage.getItem(LoginKey) ?? "null") ?? {};
  } catch {
    return {};
  }
}

// The game on the canvas: draws each view it is given, takes the mouse and keys, and sends the human's moves with sendMove.
// The connection around it is the caller's (/web with a token here, a room in rooms.js). While inactive (a room's lobby
// over it) it draws nothing and takes no keys.
// roomCommand: a room's command (the way back to the lobby after a game), for a game in a room
export function createGame(canvas, sendMove, roomCommand = null, requestSave = null) {
  let latest = null, current = null, closed = false, closingReason = null, active = true, shown = null;
  // Told when the end screen closes or opens again, for the room's button under the board
  let onEndScreen = null, shownDismissed = false;
  // Told after every frame with its layout, for what the page lays over the canvas (the room's chat)
  let onFrame = null;
  let rolledKey = "", rolledAt = 0, thinkingKey = "", thinkingSince = 0, stateVersion = null;
  // A room's last view and when it came: who left the game and since when (the seat panels count down to the bot)
  let room = null, roomAt = 0, presenceDrawn = "";
  // When the position on screen came: a decision's time counts from there (the server's clock starts at the same move)
  let decisionSince = performance.now();
  // Who the game waits on and for how long (all who discard after a seven), from views older than that the acting seat; null
  // outside a room's game
  const presenceNow = () => (room?.phase === "playing"
    ? seatPresence(room, roomAt, latest.waitingOn ?? [latest.seats.findIndex((s) => s.acting)], performance.now(), { since: decisionSince, seconds: room.decisionTime ?? 0 }) : null);
  // What the moves do on screen: the cards in flight, the placement rings and the sounds of moves after the history seen
  // last (effects.js), aged by the time between frames
  const effects = createEffects(), sounds = createSounds(Assets.sounds);
  // The menu's settings, kept in the browser (settings.js); a sandboxed frame may refuse the storage, then they last a visit
  const storage = (() => {
    try {
      return window.localStorage;
    } catch {
      return null;
    }
  })();
  let settings = loadSettings(storage);
  const applySettings = () => {
    effects.flying = settings.flying;
    sounds.enabled = settings.sounds;
    sounds.volume = settings.volume;
    UIState.hideCode = settings.hideCode;
  };
  applySettings();
  const changeSettings = (next) => {
    settings = next;
    saveSettings(storage, settings);
    applySettings();
    render();
  };
  // A click on the network chip hides or shows the room's code (hud.js)
  UIState.settingsChanged = () => changeSettings({ ...settings, hideCode: UIState.hideCode });
  let seenHistory = null, effectsAt = performance.now(), effectsNew = false;
  const place = (end, card) => (current ? endpoint(end, card, (at) => boardToHUD(current, at)) : null);
  // The frame moves on what the moves do on screen (effectStep in frames.js). What began on a still screen begins with its
  // first frame, however late that comes
  const ageEffects = (now) => {
    const step = effectStep((now - effectsAt) / 1000);
    if (step == null) effects.clear();
    else effects.update(effectsNew ? 0 : step, place);
    effectsAt = now;
    effectsNew = false;
  };
  // The cards in flight on a canvas of their own over the game's (frames.js): while only they move, a frame redraws it alone
  const flightsCanvas = document.createElement("canvas");
  flightsCanvas.style.cssText = "position:fixed;left:0;top:0;pointer-events:none";
  canvas.after(flightsCanvas);
  const flightsLayer = createFlightsLayer(flightsCanvas, drawFlightsLayer);
  // ?perf: the last second's frames in a corner (frames.js), and when a whole frame was drawn last
  const stats = Switches.perf ? createFrameStats() : null;
  let perfBox = null, perfAt = -Infinity, mainAt = -Infinity;
  // The board's camera (camera.js) over the layout's fit of the last frame, and W, A, S and D while held
  const camera = createCamera(), held = new Set();
  let fit = null, movedAt = performance.now();
  // A pinch, a drag, the wheel or a message of the server ask for the next frame instead of drawing at once: a phone's touch
  // screen reports each finger at 120 times a second or more, and a move comes as two or three messages, which drew several
  // whole frames per frame the screen shows. While the board moves (and a moment after) its sprites come from sizes near the
  // screen's (board.js), and the frame after that draws them as at rest
  let renderDue = false, cameraMovedAt = -Infinity, wasAmbient = false;
  const MovingFor = 150, SettledAfter = 300;
  const renderSoon = (camera = true) => {
    renderDue = true;
    if (camera) cameraMovedAt = performance.now();
    // After the connection closed no frame comes by itself (loop)
    if (closed) render();
  };
  // The safe area's insets in CSS pixels, read again on every resize (a phone turned) and once a second (Discord may set them
  // later)
  let insets = safeInsets(), insetsSecond = -1;
  const started = performance.now();
  // The view and the mouse of the last whole frame, and whether a finger moved it
  let drawnView = null, drawnMouse = null, drawnTouch = false;
  const render = () => {
    if (!latest || !active) return;
    renderDue = false;
    drawnView = latest;
    drawnMouse = UIState.mouse;
    drawnTouch = UIState.touch;
    const begun = performance.now();
    const dpr = deviceScale();
    const width = Math.round(window.innerWidth * dpr), height = Math.round(window.innerHeight * dpr);
    const laid = layoutFor(latest, width, height, dpr, null, { top: insets.top * dpr, right: insets.right * dpr, bottom: insets.bottom * dpr, left: insets.left * dpr });
    fit = laid.mapView;
    // W, A, S and D move the board while held, unless a dialog takes the keys (the client: while ImGui has them)
    const nowMoved = performance.now(), direction = moveDirection(held);
    if ((direction.x || direction.y) && !UIState.dialog && !UIState.menu) {
      camera.move(direction, Math.min(0.1, (nowMoved - movedAt) / 1000), fit, width, dpr);
      cameraMovedAt = nowMoved;
    }
    movedAt = nowMoved;
    const view = { ...laid, mapView: camera.mapView(fit, width, height) };
    const uiScale = view.uiScale;
    current = view;
    UIState.hud = { x: UIState.mouse.x / uiScale, y: UIState.mouse.y / uiScale };
    // The board's ghosts and the spot under the mouse, unless a panel of the last frame or a dialog is over the board
    const ghosts = ghostsOf(view);
    UIState.hovered = ghosts.length > 0 && !overHUD() ? hitTest(mapPoint(view), ghosts, view.board.sideLength, catchRadius(view, dpr, UIState.touch)) : null;
    const now = performance.now();
    ageEffects(now);
    const overlay = { ghosts, hovered: UIState.hovered, color: [rgba(0, 0, 255), rgba(255, 0, 0), rgba(0, 255, 0), rgba(255, 165, 0)][view.actions.player], time: (now - started) / 1000,
      rings: effects.rings(view.board.sideLength), menu: { settings, change: changeSettings, center: () => camera.reset() },
      moving: now - cameraMovedAt < MovingFor };
    canvas.style.cursor = UIState.hovered ? "pointer" : "default";
    beginFrame();
    // The roll's rings flash on arrival, the thinking agent's time counts up in the banner's chip
    const key = JSON.stringify(view.board.rolled);
    if (key !== rolledKey) {
      rolledKey = key;
      rolledAt = performance.now();
    }
    view.board = { ...view.board, rollAge: (performance.now() - rolledAt) / 1000 };
    const presence = presenceNow();
    if (presence) view.presence = presence;
    presenceDrawn = presenceKey(presence);
    // The thinking clock starts again for every agent that starts thinking: a new position or another seat (the client
    // restarts it at each ThinkingEvent; a view may bring a move and the next agent's start at once)
    if (view.banner.thinking) {
      const key = `${view.stateVersion}/${view.banner.colorSeat}`;
      if (key !== thinkingKey) {
        thinkingKey = key;
        thinkingSince = performance.now();
      }
      const seconds = (performance.now() - thinkingSince) / 1000;
      view.banner = { ...view.banner, chip: `${seconds.toFixed(1)} s`, thinkingTime: seconds };
    } else thinkingKey = "";
    canvas.style.width = flightsCanvas.style.width = `${window.innerWidth}px`;
    canvas.style.height = flightsCanvas.style.height = `${window.innerHeight}px`;
    // In a room the end screen's way on is the room's (the host's back to the lobby)
    view.roomEnd = room ? { ...endChoice(room), back: () => roomCommand?.("lobby"), save: requestSave } : null;
    beginTextFrame(NewTextsPerFrame, NewTextsTime);
    UIState.chatRect = null;
    const dialog = UIState.dialog;
    drawFrame(canvas, view, overlay);
    // A dialog that opened or closed itself while it was drawn (one the rules ask for, one with nothing left to pick): the
    // board and the HUD under it were drawn as before it, so the next frame draws them again
    if (UIState.dialog !== dialog) renderDue = true;
    // The cards over it, where this frame's HUD and board put their ends
    flightsLayer.paint(view, effects.frame(place));
    mainAt = performance.now();
    stats?.record("main", mainAt - begun, begun);
    if (UIState.endDismissed !== shownDismissed) {
      shownDismissed = UIState.endDismissed;
      onEndScreen?.();
    }
    onFrame?.(view, dpr, { menu: Boolean(UIState.menu), dialog: Boolean(UIState.dialog), end: Boolean(view.end) && !UIState.endDismissed });
  };
  // Before input: the frame it goes by, drawn now unless the screen shows the newest view with the mouse where it is (a tap
  // moves it twice to the same point, and a finger catches a spot from further away) and its panels have settled
  const catchUp = () => {
    const mouse = UIState.mouse;
    const moved = drawnMouse?.x !== mouse.x || drawnMouse?.y !== mouse.y || drawnTouch !== UIState.touch;
    if (renderDue || moved || drawnView !== latest || !layoutSettled()) render();
  };
  // A frame of the cards alone: they fly on over the board and the HUD as the last whole frame drew them
  const renderFlights = () => {
    if (!current || !active) return;
    const begun = performance.now();
    ageEffects(begun);
    flightsLayer.paint(current, effects.frame(place));
    stats?.record("flights", performance.now() - begun, begun);
  };
  // ?perf: the last second's frames, twice a second
  const showStats = (now) => {
    if (!stats || now - perfAt < 500) return;
    perfAt = now;
    if (!perfBox) {
      perfBox = document.createElement("div");
      perfBox.style.cssText = "position:fixed;left:4px;top:4px;z-index:50;padding:4px 8px;background:rgba(0,0,0,0.75);color:#fff;" +
        "font:12px ui-monospace,monospace;white-space:pre;pointer-events:none";
      document.body.appendChild(perfBox);
    }
    const s = stats.summary(now), [w, h] = current?.display ?? [0, 0];
    perfBox.textContent = `screen ${s.ticks}/s, longest gap ${s.longestGap.toFixed(0)} ms\n` +
      `whole ${s.main.count}/s, ${s.main.mean.toFixed(1)} ms (worst ${s.main.worst.toFixed(1)})\n` +
      `cards ${s.flights.count}/s, ${s.flights.mean.toFixed(1)} ms (worst ${s.flights.worst.toFixed(1)})\n` +
      `${w}x${h} at ${deviceScale()}x (device ${deviceRatio()})`;
  };
  const loop = () => {
    // The next frame first, so a frame that throws doesn't end the animation; after the connection closed nothing moves
    if (!closed) requestAnimationFrame(loop);
    const now = performance.now();
    stats?.tick(now);
    showStats(now);
    const second = Math.floor(now / 1000);
    // Insets that changed without a resize fit the board again, as a resize does
    if (second !== insetsSecond) {
      insetsSecond = second;
      const read = safeInsets();
      if (!sameInsets(read, insets)) {
        insets = read;
        camera.reset();
        render();
      }
    }
    if (!latest) return;
    // What moves on its own (the roll's flash, the rings, a thinking agent's spinner, the ghosts' pulse) redraws the whole
    // frame at most about 60 times a second, and cards in flight alone only their own canvas (frames.js)
    const ambient = (now - rolledAt) / 1000 < 0.9 || effects.ringsBusy || latest.banner.thinking || ghostsOf(latest).length > 0;
    // Input, a moving board, the HUD's own animations, texts drawn plain until their bitmaps are made, a hover that goes by
    // panels since changed, a seat's countdown (when its text changes) and the end of what moved on its own (its last frame
    // came before it ended) redraw it at once. Nothing else does: while nothing moves, nothing is drawn
    const interactive = held.size > 0 || hudAnimating() || textBehind() || renderDue || now - cameraMovedAt < SettledAfter
      || !layoutSettled() || presenceKey(presenceNow()) !== presenceDrawn || (wasAmbient && !ambient);
    wasAmbient = ambient;
    const work = frameWork({ interactive, ambient, flights: effects.flightsBusy, sinceMain: now - mainAt });
    if (work === "main") render();
    else if (work === "flights") renderFlights();
  };
  requestAnimationFrame(loop);
  // A window that changes its size fits the board again (the client's FitBoard on a resize)
  window.addEventListener("resize", () => {
    insets = safeInsets();
    camera.reset();
    render();
  });

  // The mouse in device pixels, as the client's window sees it
  const mouseAt = (event) => {
    const dpr = deviceScale(), rect = canvas.getBoundingClientRect();
    return { x: (event.clientX - rect.left) * dpr, y: (event.clientY - rect.top) * dpr };
  };
  canvas.addEventListener("mousemove", (event) => {
    UIState.mouse = mouseAt(event);
    render();
  });
  canvas.addEventListener("mouseleave", () => {
    UIState.mouse = { x: -1, y: -1 };
    render();
  });
  // The log scrolls under the mouse wheel and its scrollbar's grab, the phone's log sheet under a finger (scroll.js). A
  // drag that moved swallows the click that ends it
  let swallowClick = false;
  canvas.addEventListener("wheel", (event) => {
    UIState.mouse = mouseAt(event);
    // The client scrolls five of its 15-unit lines a notch: a notch is 100 pixels here, or 3 lines in a browser that counts lines
    const dy = event.deltaMode === 1 ? event.deltaY * 25 : event.deltaMode === 2 ? event.deltaY * 400 : event.deltaY * 0.75;
    if (Scrolls.wheel(UIState.mouse, dy)) {
      event.preventDefault();
      render();
      return;
    }
    // Elsewhere off the panels the wheel zooms the board, a notch a step (100 pixels, or 3 lines, in browsers)
    if (!current || overHUD()) return;
    event.preventDefault();
    const notches = event.deltaMode === 1 ? -event.deltaY / 3 : event.deltaMode === 2 ? -event.deltaY : -event.deltaY / 100;
    camera.zoom(notches, fit, current.display[0], deviceScale());
    renderSoon();
  }, { passive: false });
  // The right mouse button drags the board, so the browser's menu stays shut over it
  canvas.addEventListener("contextmenu", (event) => event.preventDefault());
  // A drag of the board: the right mouse button's, or a finger's once it moved past the tap's slop; two fingers pinch
  let pan = null, pinch = null, lastTap = null;
  const touches = new Map();
  const spread = () => {
    const [a, b] = [...touches.values()];
    return { distance: Math.hypot(a.x - b.x, a.y - b.y), middle: { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 } };
  };
  canvas.addEventListener("pointerdown", (event) => {
    // A drag that no click followed (browsers often send none after one) doesn't swallow this press's click
    swallowClick = false;
    const at = mouseAt(event), touch = event.pointerType === "touch";
    // Whether a finger or the mouse acts now: a finger's tap catches the board's spots from further away (catchRadius)
    UIState.touch = touch;
    if (touch) touches.set(event.pointerId, at);
    // A second finger: the two pinch the board
    if (touch && touches.size === 2) {
      pan = null;
      pinch = spread();
      return;
    }
    UIState.mouse = at;
    // A pointer the browser no longer tracks (or a synthetic one) can't be captured, the drag works without it
    const capture = () => {
      try {
        canvas.setPointerCapture?.(event.pointerId);
      } catch {}
    };
    // The menu's volume follows a press and a drag (menu.js), the log a finger and its scrollbar (scroll.js)
    if (Sliders.press(at) || Scrolls.press(at, touch)) {
      capture();
      render();
      return;
    }
    // Off the panels the right mouse button or a finger drags the board
    if (current && !overHUD() && (event.button === 2 || touch)) {
      pan = { x: at.x, y: at.y, moved: event.button === 2, touch };
      capture();
    }
  });
  canvas.addEventListener("pointermove", (event) => {
    const at = mouseAt(event), dpr = deviceScale();
    if (touches.has(event.pointerId)) touches.set(event.pointerId, at);
    if (pinch && touches.size === 2 && current) {
      const now = spread();
      camera.pinch(now.distance / Math.max(1, pinch.distance), pinch.middle, now.middle, current.display, fit, dpr);
      pinch = now;
      swallowClick = true;
      renderSoon();
      return;
    }
    if (pan && current) {
      // A finger moves the board once it went past the slop a tap may wobble
      if (!pan.moved && Math.hypot(at.x - pan.x, at.y - pan.y) >= 6 * dpr) pan.moved = true;
      if (pan.moved) {
        camera.drag(at.x - pan.x, at.y - pan.y, fit, current.display[0], dpr);
        pan.x = at.x;
        pan.y = at.y;
        renderSoon();
      }
      return;
    }
    if (Sliders.move(at) || Scrolls.move(at)) renderSoon(false);
  });
  const release = (event) => {
    touches.delete(event.pointerId);
    if (touches.size < 2) pinch = null;
    // The volume let go: the click that follows the release lands wherever the pointer drifted, so it does nothing
    if (Sliders.release()) {
      swallowClick = true;
      return;
    }
    if (pan) {
      // A finger that dragged the board swallows its tap, one that didn't taps where it lifted. Two taps off the spots to
      // build on center the board (and do nothing else)
      if (pan.moved && pan.touch) swallowClick = true;
      else if (pan.touch && current) {
        UIState.mouse = mouseAt(event);
        catchUp();
        const tap = { t: performance.now(), x: UIState.mouse.x, y: UIState.mouse.y, onSpot: UIState.hovered != null };
        if (isDoubleTap(lastTap, tap, deviceScale())) {
          camera.reset();
          swallowClick = true;
          lastTap = null;
          render();
        } else lastTap = tap;
      }
      pan = null;
      return;
    }
    if (Scrolls.release().moved) swallowClick = true;
  };
  canvas.addEventListener("pointerup", release);
  canvas.addEventListener("pointercancel", release);
  canvas.addEventListener("click", (event) => {
    if (swallowClick) {
      swallowClick = false;
      return;
    }
    UIState.mouse = mouseAt(event);
    catchUp();
    click(current);
    renderSoon(false);
  });
  window.addEventListener("keydown", (event) => {
    if (!active) return;
    // Typing in a field over the game (the room's chat) is the field's, not the game's
    if (event.target instanceof Element && event.target.closest("input, textarea, [contenteditable]")) return;
    // Home centers the board again (the client's FitBoard), unless the menu takes the keys
    if (event.key === "Home" && !UIState.menu) {
      event.preventDefault();
      camera.reset();
      render();
      return;
    }
    // W, A, S and D move the board while held (camera.js), without modifiers so shortcuts stay the browser's
    const lower = event.key.length === 1 ? event.key.toLowerCase() : "";
    if ("wasd".includes(lower) && lower && !event.ctrlKey && !event.metaKey && !event.altKey) {
      if (!held.has(lower)) movedAt = performance.now();
      held.add(lower);
    }
    catchUp();
    key(current, event);
    renderSoon(false);
  });
  window.addEventListener("keyup", (event) => held.delete(event.key.length === 1 ? event.key.toLowerCase() : ""));
  window.addEventListener("blur", () => held.clear());

  // For tests and debugging in the browser's console: the view drawn last and the input's state; screenOf maps a point
  // of the board to the page's CSS pixels
  window.lanzenbrecher = {
    get view() { return current; },
    input: UIState,
    screenOf([x, y]) {
      const dpr = deviceScale(), [w, h] = current.display, [cx, cy] = current.mapView.center, [sx, sy] = current.mapView.size;
      return [((x - (cx - sx / 2)) / sx) * w / dpr, ((y - (cy - sy / 2)) / sy) * h / dpr];
    },
  };

  // ?selftest: the page plays its seat itself (like the client's --selftest) through the same mouse and key events a person
  // makes: clicks at random among the enabled HUD areas on top and the board's ghosts, now and then a key, some of them
  // held (a repeat, which must play nothing), and Escape while the rules hold a dialog open (which must stay). It counts
  // what goes wrong: moves the server refuses or doesn't answer, script errors, moves from held keys, dialogs Escape closed,
  // and stretches of three seconds on its turn with nothing to click; done once the game ends or the connection closes.
  // ?selftest=touch plays with a finger instead of the mouse: each tap a press and a lift of a touch pointer (the board's
  // drag and double tap see it) followed by the click a phone sends, a few pixels off the target as a finger lands (up to
  // 10 CSS pixels off a spot on the board, 3 off a button)
  const touchTest = Switches.selftest === "touch";
  const selfTest = Switches.selftest
    ? { clicks: 0, keys: 0, moves: 0, refused: 0, refusedMoves: [], unanswered: 0, errors: 0, repeatMoves: 0, escapeClosed: 0, stuck: 0,
        stuckTicks: 0, waiting: false, sentAt: 0, sentVersion: null, lastMove: null, done: false, closed: false } : null;
  window.lanzenbrecher.selfTest = selfTest;
  if (selfTest) {
    window.addEventListener("error", () => selfTest.errors++);
    const dpr = () => deviceScale();
    const clickAt = (x, y, wobble = 0) => {
      const rect = canvas.getBoundingClientRect();
      const angle = Math.random() * 2 * Math.PI, off = touchTest ? wobble * Math.random() : 0;
      const at = { clientX: rect.left + x / dpr() + off * Math.cos(angle), clientY: rect.top + y / dpr() + off * Math.sin(angle), bubbles: true };
      if (touchTest) {
        const finger = { ...at, cancelable: true, pointerId: 1000 + selfTest.clicks, pointerType: "touch", isPrimary: true, button: 0 };
        canvas.dispatchEvent(new PointerEvent("pointerdown", finger));
        canvas.dispatchEvent(new PointerEvent("pointerup", finger));
      }
      canvas.dispatchEvent(new MouseEvent("mousemove", at));
      canvas.dispatchEvent(new MouseEvent("click", at));
      selfTest.clicks++;
    };
    const press = (key, repeat) => {
      window.dispatchEvent(new KeyboardEvent("keydown", { key, repeat, bubbles: true, cancelable: true }));
      selfTest.keys++;
    };
    setInterval(() => {
      if (selfTest.done) return;
      // After a move, the next click waits for its answer: a view of a new position or a refusal (a move that brings
      // neither within 5 s is counted)
      if (selfTest.waiting && performance.now() - selfTest.sentAt > 5000) {
        selfTest.unanswered++;
        selfTest.waiting = false;
      }
      if (!current || selfTest.waiting) return;
      if (current.end) return (selfTest.done = true);
      const ours = current.legal || UIState.dialog;
      if (!ours) return (selfTest.stuckTicks = 0);

      // Now and then a key: a held one must play nothing, Escape must leave the discard and the robbing open
      if (Math.random() < 0.15) {
        const key = [" ", "1", "2", "3", "4", "t", "T", "Escape"][Math.floor(Math.random() * 8)];
        const moves = selfTest.moves, dialog = UIState.dialog;
        press(key, true);
        if (selfTest.moves !== moves) selfTest.repeatMoves++;
        if (key === "Escape") {
          press(key, false);
          if ((dialog === "discard" || dialog === "victim") && UIState.dialog !== dialog) selfTest.escapeClosed++;
        } else if (Math.random() < 0.5) press(key, false);
        return;
      }

      const candidates = enabledAreas().map((a) => [a.x, a.y, 3]);
      if (current.legal && !UIState.dialog && !current.pendingTrade)
        for (const p of clickable(current.legal)) {
          const point = p.kind === "road" ? [(p.left[0] + p.right[0]) / 2, (p.left[1] + p.right[1]) / 2] : p.center;
          const [cx, cy] = window.lanzenbrecher.screenOf(point);
          candidates.push([cx * dpr(), cy * dpr(), 10]);
        }
      if (candidates.length === 0) {
        if (++selfTest.stuckTicks === 20) selfTest.stuck++;
        return;
      }
      selfTest.stuckTicks = 0;
      const [x, y, wobble] = candidates[Math.floor(Math.random() * candidates.length)];
      clickAt(x, y, wobble);
    }, 150);
    // The counts also on the page itself, for a harness that sees only the page's elements
    setInterval(() => (document.body.dataset.selftest = JSON.stringify({ ...selfTest, refusedMoves: selfTest.refusedMoves.slice(-5), touch: touchTest })), 1000);
  }

  UIState.send = (move) => {
    if (selfTest) {
      selfTest.moves++;
      selfTest.waiting = true;
      selfTest.sentAt = performance.now();
      selfTest.sentVersion = latest?.stateVersion ?? null;
      selfTest.lastMove = move;
    }
    sendMove(move);
  };
  return {
    // A view of the game
    view(view) {
      // The log grew: news for its tab while the chat shows (a new game's log starts over and marks nothing)
      if (UIState.tabs && latest && view.log && latest.log) UIState.tabs = Tabs.logLines(UIState.tabs, view.log.lines.length - latest.log.lines.length);
      latest = { ...view, board: keepBoard(latest?.board, view.board) };
      // The moves since the last view: their cards, rings and sounds; an undo or a new game ends what still flies
      const { play, clear } = newEffects(seenHistory, view);
      if (clear) effects.clear();
      // Time stood still since the last frame (nothing moved): the new cards start with the next one
      if (play.length > 0 && !effects.busy) {
        effectsAt = performance.now();
        effectsNew = true;
      }
      for (const effect of play) {
        effects.play(effect);
        if (effect.sound) sounds.play(effect.sound);
      }
      seenHistory = view.history ?? null;
      // The human's input belongs to the position it was made in: a move, an undo or a new game drops it, as in the
      // client (AfterPositionChanged); the end screen closed with "Look at the board" opens again for the next game
      if (latest.stateVersion !== stateVersion) {
        stateVersion = latest.stateVersion;
        decisionSince = performance.now();
        clearInput();
        if (selfTest && latest.stateVersion !== selfTest.sentVersion) selfTest.waiting = false;
      }
      if (!latest.end) UIState.endDismissed = false;
      showMessage("");
      renderSoon(false);
    },
    // A refused move or the match's error: a passing note
    refused(message) {
      showMessage(message, { passing: true });
      if (selfTest && selfTest.waiting) {
        selfTest.refused++;
        selfTest.refusedMoves.push(JSON.stringify(selfTest.lastMove));
        selfTest.waiting = false;
      }
    },
    // Why the connection is ending (a refused login, a kick, the server stopping), kept after it closed
    ending(reason) {
      closingReason = reason;
      showMessage(closingReason, { sticky: true });
    },
    closed() {
      closed = true;
      if (selfTest) selfTest.closed = selfTest.done = true;
      // The reason the server gave stays, with what to do
      const reason = closingReason ? `${closingReason.replace(/\.$/, "")}.` : "The connection to the match closed.";
      showMessage(`${reason} Reload the page to connect again.`, { sticky: true });
      render();
    },
    // The room's view: who is gone from the game, for the seat panels
    room(view) {
      // Another room (Connect again found a different game): its moves are not this page's to replay
      if (room && view.code !== room.code) {
        seenHistory = null;
        effects.clear();
      }
      room = view;
      roomAt = performance.now();
      UIState.roomPublic = view.public === true;
      renderSoon(false);
    },
    // Shown with the game, or hidden under a room's lobby. The room says so with every message, and only a change does
    // something (the first one always: the start page hides the canvas)
    setActive(on) {
      if (on === shown) return;
      shown = active = on;
      canvas.hidden = flightsCanvas.hidden = !on;
      // Under the lobby the board's kept bitmap only takes memory: the next frame paints it anew
      if (!on) boardLayer.clear();
      if (on) renderSoon(false);
    },
    get latest() {
      return latest;
    },
    // Whether the end screen was closed with "Look at the board", and who is told when that changes
    get endDismissed() {
      return UIState.endDismissed;
    },
    set onEndScreen(listener) {
      onEndScreen = listener;
    },
    set onFrame(listener) {
      onFrame = listener;
    },
    // A frame soon, after something outside the game changed what it shows (the log window's tab)
    redraw() {
      renderSoon(false);
    },
  };
}

// The page's own connection to the server's one match (/web), with the token of its fragment
function connect(canvas, login) {
  const role = { player: "Player", admin: "Admin", spectator: "Spectator" }[login.role ?? "spectator"] ?? "Spectator";
  const seat = login.seat != null ? Number(login.seat) - 1 : null;
  const hello = { type: "Hello", name: login.name ?? "Browser", token: login.token ?? null, role, seat, sessionId: null, version: ProtocolVersion };
  const socket = new WebSocket(`${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/web`);
  const game = createGame(canvas, (move) => {
    if (socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ type: "move", move }));
  });
  socket.addEventListener("open", () => socket.send(JSON.stringify(hello)));
  socket.addEventListener("message", (message) => {
    const data = JSON.parse(message.data);
    if (data.type === "view") {
      // The server builds the next view only once this one is taken, so a slow connection gets the latest position next
      // instead of a backlog of old ones
      socket.send(JSON.stringify({ type: "seen" }));
      game.view(data.view);
    } else if (data.type === "error") game.refused(data.message);
    // A refused login or a view the server couldn't build, which the server closes the connection after
    else if (data.type === "ErrorEvent") game.ending(data.message);
    // A kick, a revoked token, the server stopping
    else if (data.type === "ClosedEvent") game.ending(`The match closed the connection: ${data.reason}`);
  });
  socket.addEventListener("close", () => game.closed());
}

// What the server tells the page in the page itself (WebPage): the build, whether there are rooms, the room of a link, the
// Discord app. Empty for a page opened otherwise (the comparison's harness).
// The page's switches for tests (debug.js): none until main has read the server's config
let Switches = debugSwitches({ hostname: "", search: "" }, {});

function pageConfig() {
  try {
    return JSON.parse(document.getElementById("lanzenbrecher-config")?.textContent ?? "{}");
  } catch {
    return {};
  }
}

async function main() {
  const params = new URLSearchParams(location.search);
  // The login first, before anything can fail: the token leaves the address bar even if the fonts don't load
  const login = takeLogin();
  const config = pageConfig();
  // The switches for tests, only where a link from someone else can't bring them (debug.js)
  Switches = debugSwitches(location, config);
  // Discord opens the activity with its frame's ID in the query
  const discord = params.has("frame_id");
  // In Discord the fonts and the atlas come through Discord's proxy, under its prefix
  const res = Switches.res ?? (discord ? "/.proxy/res" : "res");
  if (Switches.ss != null) TextRender.supersample = Switches.ss;
  Assets.sounds = discord ? "/.proxy/sounds" : "sounds";
  MenuArt.emblem = discord ? "/.proxy/img/emblem.png" : "/img/emblem.png";
  await Promise.all([loadFonts(res), loadAtlas(res)]);
  // What the game's first frame would measure and the icons it shows, done while the page waits (Safari has no idle callback)
  const whenIdle = window.requestIdleCallback ? (work) => window.requestIdleCallback(work) : (work) => setTimeout(work, 50);
  inSpareTime([prewarmBoard, ...gameIcons().map(([sprite, color]) => () => tinted(sprite, color))], whenIdle);
  const canvas = document.getElementById("screen");
  const viewUrl = Switches.view;
  // ?view=URL&live: an exported view through the game's own code, with the mouse, the wheel and the keys, for trying the
  // HUD without a server (moves only go to the console)
  if (viewUrl && Switches.live) {
    // The game too, so the console can hand it a room's view (who left) and more
    const game = createGame(canvas, (move) => console.log("move", move));
    window.lanzenbrecher.game = game;
    game.view(await (await fetch(viewUrl)).json());
  }
  else if (viewUrl) await drawOnce(canvas, viewUrl);
  // A token in the fragment (or kept from one) still opens the server's own match
  else if ((config.rooms || discord) && !login.token) startRooms(canvas, config, discord);
  else connect(canvas, login);
}

main();
