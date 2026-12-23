// The human's input, ported from the client's GameScreen.Input.cs: the build mode and the open dialog with its choices,
// hit areas the HUD registers while it draws (as ImGui's invisible buttons, the last one drawn on top), panels that keep
// the mouse off the board (as ImGui's windows capture it), the board's spots under the mouse, the keys, and the moves sent
// to the server as descriptions (see Simulation.WebMoves).

import { UI } from "./theme.js";
import { createScrolls } from "./scroll.js";
import { emptyCards } from "./trade.js";
import { renderDpr } from "./frames.js";

// The scrollable areas the HUD draws (the log, the phone's log sheet), see scroll.js
// The log's scrolling yields to whatever was drawn over it since (a dialog, the menu), with the tap's slop in CSS pixels
export const Scrolls = createScrolls({
  mark: () => items.length,
  covered: (mark, point) => items.slice(mark).some((item) => {
    const x = point.x / item.scale, y = point.y / item.scale;
    return x >= item.min.x && y >= item.min.y && x < item.min.x + item.size.x && y < item.min.y + item.size.y;
  }),
  slop: () => renderDpr(globalThis.devicePixelRatio),
});

export const UIState = {
  buildMode: null, // "road", "settlement" or "city"
  dialog: null, // "discard", "victim", "trade", "development", "plenty", "monopoly"
  discard: { Lumber: 0, Brick: 0, Wool: 0, Grain: 0, Ore: 0 },
  victimTile: -1,
  // The end screen closed with "Look at the board"
  endDismissed: false,
  tradeGive: null,
  tradeGet: null,
  plentyFirst: null,
  plentySecond: null,
  // The mouse in screen pixels, and in HUD units
  mouse: { x: -1, y: -1 },
  hud: { x: -1, y: -1 },
  hovered: null,
  send: null,
  // An offer to players being put together (cards by type, the seats addressed), and a counteroffer from the answering side
  offerGive: null,
  offerGet: null,
  offerTo: [],
  counter: null,
  // The menu's open page ("main", "settings", "keys"), and the roll chart pinned by a click on the dice
  menu: null,
  rollChartPinned: false,
  // The room's code hidden in the network chip (a setting), and what keeps the settings when the chip changes it. Whether
  // the room's game is public, whose code shows anyway
  hideCode: false,
  roomPublic: false,
  // In a room: the log window's tabs (chat.js Tabs: which shows, what came on the other), null elsewhere; and the rect the
  // chat tab's body takes this frame (HUD units at its scale), for the chat laid over it
  tabs: null,
  chatRect: null,
  settingsChanged: null,
};

// Rebuilt every frame by the HUD while it draws: its panels and hit areas in the order drawn, each with the UI scale it was
// drawn at (the phone's dialogs have their own). What is drawn later lies on top, as ImGui's windows: a dialog's panel keeps
// the mouse off the HUD under it, a panel's buttons lie on the panel.
let items = [], previous = [];

export function beginFrame() {
  previous = items;
  items = [];
  Scrolls.beginFrame();
}

// Whether the mouse (in device pixels) is over a rect in HUD units drawn at a scale
const inside = (rect) => {
  const p = { x: UIState.mouse.x / rect.scale, y: UIState.mouse.y / rect.scale };
  return p.x >= rect.min.x && p.y >= rect.min.y && p.x < rect.min.x + rect.size.x && p.y < rect.min.y + rect.size.y;
};

const sameRect = (a, b) => a.scale === b.scale && a.min.x === b.min.x && a.min.y === b.min.y && a.size.x === b.size.x && a.size.y === b.size.y;

// The item on top under the mouse: the last drawn that holds it
const topmost = (list) => list.findLast(inside) ?? null;

// An invisible button over a rect in HUD units: whether the mouse is over it and nothing lies on top of it (as ImGui, by
// the last frame, whose items are complete); a click calls the action. "view" marks an area that only changes what the
// page shows (the phone's log), which the self-test doesn't count as something to do.
export function hitArea(min, size, action, scale = UI.scale, kind = "move") {
  const area = { min, size, action, scale, kind };
  items.push(area);
  if (!inside(area)) return false;
  const top = topmost(previous);
  return top === null || sameRect(top, area);
}

// A HUD panel: the board and the HUD drawn before it get no hover or clicks under it
export function block(min, size) {
  items.push({ min, size, scale: UI.scale });
}

// The areas of the last frame that do something when clicked and lie on top at their centers, with the centers in device
// pixels (for the self-test)
export function enabledAreas() {
  const centers = [];
  for (const [i, a] of items.entries()) {
    if (!a.action || a.kind !== "move") continue;
    const x = (a.min.x + a.size.x / 2) * a.scale, y = (a.min.y + a.size.y / 2) * a.scale;
    const covers = (b) => x / b.scale >= b.min.x && y / b.scale >= b.min.y && x / b.scale < b.min.x + b.size.x && y / b.scale < b.min.y + b.size.y;
    if (!items.slice(i + 1).some(covers)) centers.push({ x, y });
  }
  return centers;
}

export const overHUD = () => items.some(inside);

// Whether the last frame's panels and hit areas lie where the frame before had them. The hover goes by the frame before
// (hitArea, overHUD), so after a change the next frame may hover something else, and one more has to be drawn
export const layoutSettled = () => items.length === previous.length && items.every((item, i) => sameRect(item, previous[i]));

export function clearInput() {
  UIState.buildMode = null;
  if (UIState.dialog !== "newgame") UIState.dialog = null;
  for (const key of Object.keys(UIState.discard)) UIState.discard[key] = 0;
  UIState.victimTile = -1;
  UIState.tradeGive = UIState.tradeGet = null;
  UIState.plentyFirst = UIState.plentySecond = null;
  UIState.counter = null;
}

export function sendMove(move) {
  UIState.send?.(move);
}

// The placements the human can click now (ClickableMoves): the setup's and the robber's always, building moves in their
// build mode, roads also while Road Building's free roads are placed
export function clickable(legal) {
  if (!legal) return [];
  return legal.placements.filter((p) => p.setup || p.kind === "robber"
    || (p.kind === "road" && (UIState.buildMode === "road" || legal.freeRoads > 0))
    || (p.kind === "settlement" && UIState.buildMode === "settlement")
    || (p.kind === "city" && UIState.buildMode === "city"));
}

// The ghosts a view's board shows now: none under a dialog or an open offer
export const ghostsOf = (view) => (view.legal && !UIState.dialog && !view.pendingTrade ? clickable(view.legal) : []);

const length = (dx, dy) => Math.sqrt(dx * dx + dy * dy);
function segmentDistance(p, a, b) {
  const dx = b[0] - a[0], dy = b[1] - a[1];
  const t = Math.max(0, Math.min(1, ((p.x - a[0]) * dx + (p.y - a[1]) * dy) / (dx * dx + dy * dy || 1)));
  return length(p.x - (a[0] + t * dx), p.y - (a[1] + t * dy));
}

// The spot under a point in map coordinates (BoardOverlay.HitTest): intersections first, then edges, then tiles
export function hitTest(point, candidates, side, fingerCatch = 0) {
  let best = null, bestScore = Infinity;
  for (const c of candidates) {
    let distance, limit, priority;
    // A finger's catch (catchRadius) widens a spot's and a road's area, never to a neighbor's: the nearest still wins, and a
    // spot's area ends at half a side, a road's a little before
    if (c.kind === "road") {
      distance = segmentDistance(point, c.left, c.right);
      limit = Math.max(side * 0.2, Math.min(fingerCatch, side * 0.45));
      priority = 1000;
    } else if (c.kind === "robber") {
      distance = length(point.x - c.center[0], point.y - c.center[1]);
      limit = side * 0.8;
      priority = 2000;
    } else {
      distance = length(point.x - c.center[0], point.y - c.center[1]);
      limit = Math.max(side * 0.28, Math.min(fingerCatch, side * 0.5));
      priority = 0;
    }
    if (distance > limit) continue;
    if (priority + distance < bestScore) {
      bestScore = priority + distance;
      best = c;
    }
  }
  return best;
}

// How far a fingertip reaches, in CSS pixels
export const TouchCatchCss = 22;

// The catch of a tap on the board in board units: a fingertip through the frame's map view for a touch (and in a phone's
// layouts, where the spots are far smaller than a finger), none for the mouse at the client's size (the client's areas)
export function catchRadius(view, dpr, touch) {
  if (!touch && view.layout !== "mobile" && view.layout !== "wide") return 0;
  return TouchCatchCss * dpr * (view.mapView.size[0] / view.display[0]);
}

// The board point under the mouse, through the frame's map view
export function mapPoint(view) {
  const [width, height] = view.display;
  const [cx, cy] = view.mapView.center, [sx, sy] = view.mapView.size;
  return { x: cx - sx / 2 + (UIState.mouse.x / width) * sx, y: cy - sy / 2 + (UIState.mouse.y / height) * sy };
}

// A click: the hit area on top under the mouse (none if a panel lies on top), or the board spot under it (HandlePlayClick)
export function click(view) {
  const top = topmost(items);
  if (top) {
    top.action?.();
    return;
  }
  if (UIState.dialog || !view?.legal) return;
  const hovered = UIState.hovered;
  if (!hovered) return;
  const atSpot = clickable(view.legal).filter((p) => p.kind === hovered.kind && p.index === hovered.index);
  if (atSpot.length === 1) {
    const p = atSpot[0];
    sendMove(p.kind === "robber" ? { kind: "robber", index: p.index, victim: p.victim } : { kind: p.kind, index: p.index });
    if (p.kind !== "road" || view.legal.freeRoads <= 1) UIState.buildMode = null;
  } else if (atSpot.length > 1 && atSpot.every((p) => p.kind === "robber")) {
    // Several players to steal from on this tile
    UIState.victimTile = hovered.index;
    UIState.dialog = "victim";
  }
}

// Space rolls or ends the turn, 1-3 pick a build mode, 4 buys a development card, T opens the trades (openTrade), Esc clears the
// input but the discard and the choice whom to rob, which the rules ask for (Window_KeyPressed). A held key repeats as more
// presses, which play nothing: holding Space rolled and then ended the turn, holding 4 bought a card per repeat.
export function key(view, event) {
  if (event.key === " ") event.preventDefault();
  if (event.repeat) return;
  // The menu takes the keys, Escape goes back a page (menu.js)
  if (UIState.menu) {
    if (event.key === "Escape") UIState.menu = UIState.menu === "main" ? null : "main";
    return;
  }
  if (event.key === "Escape") {
    // With nothing to cancel it opens the menu
    if (!UIState.buildMode && !UIState.dialog) UIState.menu = "main";
    else if (UIState.dialog !== "discard" && UIState.dialog !== "victim") clearInput();
    return;
  }
  const legal = view?.legal;
  if (!legal) return;
  const build = { 1: "road", 2: "settlement", 3: "city" }[event.key];
  if (event.key === " ") {
    if (UIState.dialog) return;
    if (legal.roll) sendMove({ kind: "roll" });
    else if (legal.end) sendMove({ kind: "end" });
  } else if (build) toggleBuildMode(view, build);
  else if (event.key === "4" && legal.buy) sendMove({ kind: "buy" });
  else if ((event.key === "t" || event.key === "T") && (legal.trades.length > 0 || legal.offer)) openTrade(view);
}

// The trade dialog for the player on turn: with the bank if possible, otherwise the offer to the other players
// (OpenTradeDialog)
export function openTrade(view) {
  if ((view?.legal?.trades.length ?? 0) > 0) UIState.dialog = "trade";
  else if (view?.legal?.offer) openOffer(view);
}

// The offer dialog with everyone else addressed and nothing chosen yet (OpenOfferDialog)
export function openOffer(view) {
  UIState.offerGive = emptyCards();
  UIState.offerGet = emptyCards();
  UIState.offerTo = [...(view.legal.offer?.to ?? [])];
  UIState.dialog = "offer";
}

export function toggleBuildMode(view, mode) {
  const legal = view?.legal;
  if (!legal) return;
  const available = legal.placements.some((p) => p.kind === mode && !p.setup);
  UIState.buildMode = UIState.buildMode === mode || !available ? null : mode;
}
