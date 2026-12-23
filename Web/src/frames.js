// What each frame of the game redraws, and the layers that spare the rest. A whole frame (the board, the HUD, the dialogs)
// costs several milliseconds on a phone at its full pixel density, and the page drew one for every frame the screen showed
// while anything moved: the cards in flight, the ghosts' pulse, a thinking agent's spinner. Now the board's lower layer
// (tiles to the numbers) is kept as a bitmap until the board or its view changes, the cards in flight have a canvas of
// their own over the game's, which a frame redraws alone while only they move, what moves on its own redraws at most about
// 60 times a second, and a dense screen is drawn at twice its CSS pixels at most.

// The canvas's pixels per CSS pixel: the device's, at most 2. A phone's 3 asks for 2.25 times the pixels of 2, which its GPU
// fills too slowly while things move, and the text stays sharp at 2
export const MaxRenderDpr = 2;
export const renderDpr = (dpr) => Math.min(Number.isFinite(dpr) && dpr > 0 ? dpr : 1, MaxRenderDpr);

// The shortest time between two whole frames that only move on their own (a pulse, a spinner, a flash, in ms): a screen
// that refreshes 120 times a second redraws them every other frame, one at 60 every frame (with room for a late one)
export const AmbientInterval = 12.5;

// What a frame redraws: "main" (the board, the HUD and the cards in flight), "flights" (only the cards' canvas) or null.
// interactive: input, a moving camera, the HUD's own animations, texts still drawn plain; ambient: what moves on its own;
// flights: cards in flight or their flashes; sinceMain: the time since the last whole frame (ms)
export function frameWork({ interactive = false, ambient = false, flights = false, sinceMain = Infinity }) {
  if (interactive || (ambient && sinceMain >= AmbientInterval)) return "main";
  return flights ? "flights" : null;
}

// What the board's lower layer depends on: the board's tiles, ports and roads (their arrays stay while they hold the same, see
// keepBoard, and a frame's copy of the board keeps them), its sizes, the window and the map view. Buildings, the robber, the
// last roll and the ghosts are drawn over the layer each frame
export function baseKey(view) {
  const board = view.board;
  return [board.tiles, board.ports, board.roads, board.sideLength, board.borderWidth, ...view.display, ...view.mapView.center, ...view.mapView.size];
}

// A new view's board with the arrays of the last one's where they hold the same. The server sends new ones with every view,
// also when nothing was built, and the lower layer would be painted anew for each
export function keepBoard(last, next) {
  if (!last || !next) return next;
  const same = (name) => JSON.stringify(last[name]) === JSON.stringify(next[name]);
  return { ...next, ...Object.fromEntries(["tiles", "ports", "roads"].filter(same).map((name) => [name, last[name]])) };
}

export const sameKey = (a, b) => a != null && b != null && a.length === b.length && a.every((value, i) => Object.is(value, b[i]));

// The board's lower layer as a bitmap of the screen's size: painted anew when its key changes, otherwise laid on the screen
// with one copy. makeCanvas gives the canvas (null without a document)
export function createBoardLayer(makeCanvas) {
  let canvas = null, key = null;
  return {
    // Lays the layer on ctx (in device pixels from its corner) and says whether it did. While the board moves it is drawn
    // straight onto the screen instead (a camera that moves every frame would paint the layer every frame), as it is
    // without a canvas. paint(g) paints the layer, the background included, onto g
    draw(ctx, view, moving, paint) {
      // A window of no size (a hidden frame) has nothing to keep, and a canvas without pixels can't be copied
      if (moving || !(view.display[0] > 0 && view.display[1] > 0)) return false;
      if (!canvas) {
        canvas = makeCanvas();
        if (!canvas) return false;
        // A restored context has lost its pixels
        canvas.addEventListener?.("contextrestored", () => (key = null));
      }
      const g = canvas.getContext("2d");
      if (!g) return false;
      const [width, height] = view.display;
      const next = baseKey(view);
      // The key holds the window's size, so a resized window paints anew
      if (!sameKey(key, next)) {
        // A new size clears the canvas and resets its context
        if (canvas.width !== width) canvas.width = width;
        if (canvas.height !== height) canvas.height = height;
        g.setTransform(1, 0, 0, 1, 0, 0);
        paint(g);
        key = next;
      }
      ctx.drawImage(canvas, 0, 0);
      return true;
    },
    // Lets the bitmap go (its memory is given back at once); the next frame paints it anew
    clear() {
      if (canvas) canvas.width = canvas.height = 0;
      key = null;
    },
  };
}

// Runs pieces of work one by one, each in an idle moment of the page (soon asks for one), so none of them holds up a frame
export function inSpareTime(jobs, soon) {
  const left = [...jobs];
  const next = () => {
    const job = left.shift();
    if (left.length > 0) soon(next);
    job();
  };
  if (left.length > 0) soon(next);
}

// How far a frame moves the cards in flight, the flashes and the rings on (in seconds) after the time since the last one: at
// most a short step, so a late frame doesn't make a card jump, and null after a gap no stall explains (a hidden page gets no
// frames), when all that moved is long over
export const MaxEffectStep = 0.05;
export const effectStep = (elapsed) => (elapsed > 1 ? null : Math.min(Math.max(elapsed, 0), MaxEffectStep));

// The cards in flight on a canvas of their own over the game's: cleared and drawn while cards fly or flash, cleared once
// after the last. draw(ctx, frame, view) draws a frame's cards in HUD units
export function createFlightsLayer(canvas, draw) {
  let drawn = false;
  return {
    // frame: the effects' frame (effects.frame), or null for none
    paint(view, frame) {
      const [width, height] = view.display;
      if (canvas.width !== width) canvas.width = width;
      if (canvas.height !== height) canvas.height = height;
      const busy = frame != null && (frame.cards.length > 0 || frame.flashes.length > 0);
      if (!busy && !drawn) return;
      const ctx = canvas.getContext("2d");
      if (!ctx) return;
      ctx.setTransform(1, 0, 0, 1, 0, 0);
      ctx.clearRect(0, 0, width, height);
      drawn = false;
      if (!busy) return;
      ctx.setTransform(view.uiScale, 0, 0, view.uiScale, 0, 0);
      draw(ctx, frame, view);
      drawn = true;
    },
  };
}

// The frames of the last window of time for ?perf: how many of each kind, their mean and worst time in milliseconds, and
// how many animation frames came with the longest gap between two (a frame the browser dropped shows as a gap)
export function createFrameStats(windowMs = 1000) {
  let frames = [], ticks = [];
  const recent = (list, now) => list.filter((entry) => now - entry.at <= windowMs);
  return {
    // A frame drawn: its kind ("main" or "flights") and how long it took
    record(kind, ms, at) {
      frames.push({ kind, ms, at });
    },
    // The browser's animation frame came
    tick(at) {
      ticks.push({ at });
    },
    summary(now) {
      frames = recent(frames, now);
      ticks = recent(ticks, now);
      const of = (kind) => {
        const times = frames.filter((f) => f.kind === kind).map((f) => f.ms);
        return { count: times.length, mean: times.length ? times.reduce((a, b) => a + b, 0) / times.length : 0, worst: times.length ? Math.max(...times) : 0 };
      };
      let longestGap = 0;
      for (let i = 1; i < ticks.length; i++) longestGap = Math.max(longestGap, ticks[i].at - ticks[i - 1].at);
      return { main: of("main"), flights: of("flights"), ticks: ticks.length, longestGap };
    },
  };
}
