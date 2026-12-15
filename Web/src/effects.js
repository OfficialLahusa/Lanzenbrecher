// What a move does on screen, as the C# client shows it: cards flying in an arc with a fading streak and a flash on arrival
// (UI/Particles.cs), the ring spreading from a placed piece or the robber (BoardOverlay.ShowPlacement), and the move's sound
// (GameScreen.PlaySoundForAction). The server says what each move does (the view's effects, Simulation/WebEffects.cs): the
// sound, the ring and the flights with their start, target and delay. The page plays those of moves it hasn't seen yet and
// works out where each end lies every frame, since the board and the panels may move while a card flies.

import { Palette, rgba, cardColor, withAlpha, line, circle, resourceCard, developmentCard, card as plainCard, cardBack } from "./theme.js";
import { Sprite } from "./atlas.js";

export const FlightSeconds = 1.1, FlashSeconds = 0.35, Streak = 0.12, PlacementSeconds = 1.2;
const StreakSegments = 12;

// A point on the arc above the straight line, higher for longer flights
export function bezier(from, to, t) {
  const distance = Math.hypot(to.x - from.x, to.y - from.y);
  const control = { x: (from.x + to.x) / 2, y: (from.y + to.y) / 2 - 0.35 * distance };
  const a = (1 - t) * (1 - t), b = 2 * (1 - t) * t, c = t * t;
  return { x: a * from.x + b * control.x + c * to.x, y: a * from.y + b * control.y + c * to.y };
}

// A card at a share u of its flight: eased along the arc, opaque until the last 12 %, growing on the way up and shrinking
// into its target
export function flight(u) {
  const eased = 0.5 - 0.5 * Math.cos(Math.PI * u);
  const opacity = u < 0.88 ? 1 : (1 - u) / 0.12;
  const scale = u < 0.45 ? 0.5 + 0.75 * Math.sin((Math.PI * u) / 0.9) : 1.25 - (0.65 * (u - 0.45)) / 0.55;
  return { eased, opacity, scale };
}

// The placement's ring at a share t of its time: spreading from a piece (a fifth of a side) or a tile (half a side)
export function placementRing(t, side, tile) {
  const eased = 1 - (1 - t) * (1 - t);
  return { radius: side * (tile ? 0.5 : 0.2) * (1 + 1.4 * eased), width: 5 * (1 - t) + 1, alpha: 0.9 * (1 - t) };
}

// The effects of a view to play: those of moves after the history the page saw last. None for the first view (a page that
// joins late doesn't replay the past) and none after the history shrank (an undo or a new game), which also ends what still
// flies, as the client clears its particles on an undo and a snapshot
export function newEffects(seenHistory, view) {
  const history = view.history ?? 0;
  if (seenHistory == null) return { play: [], clear: false };
  if (history < seenHistory) return { play: [], clear: true };
  return { play: (view.effects ?? []).filter((e) => e.index >= seenHistory), clear: false };
}

// A point of the board in HUD units: through the view's map view to device pixels, then by its UI scale
// (GameScreen.ScreenPosition)
export function boardToHUD(view, [x, y]) {
  const [w, h] = view.display, [cx, cy] = view.mapView.center, [sx, sy] = view.mapView.size;
  return { x: (((x - (cx - sx / 2)) / sx) * w) / view.uiScale, y: (((y - (cy - sy / 2)) / sy) * h) / view.uiScale };
}

// Where the HUD drew what cards fly to and from, in HUD units, filled while it draws a frame: each seat's card icon, the
// viewer's hand (its anchor and each stack's front card), the bank's slots
export const Anchors = { viewer: null, seats: [], hand: null, stacks: {}, devStacks: {}, bank: {}, bankDev: null };
export function beginAnchors(viewer) {
  Anchors.viewer = viewer;
  Anchors.seats = [];
  Anchors.hand = null;
  Anchors.stacks = {};
  Anchors.devStacks = {};
  Anchors.bank = {};
  Anchors.bankDev = null;
}

// Where a card flies to or from at a seat: the stack in the own hand when the seat is the viewer's, its panel otherwise
// (GameScreen.CardPosition)
export function cardPosition(seat, card, anchors = Anchors) {
  if (anchors.viewer !== seat) return anchors.seats[seat] ?? null;
  if (card.startsWith("dev:") && anchors.devStacks[card.slice(4)]) return anchors.devStacks[card.slice(4)];
  if (anchors.stacks[card]) return anchors.stacks[card];
  return anchors.hand ?? anchors.seats[seat] ?? null;
}

// An end of a flight as a point in HUD units: a seat, the bank's slot of a card (development and face-down development cards
// at the deck's), or a point of the board through the page's map view; null while it isn't laid out
export function endpoint(end, card, boardToHUD, anchors = Anchors) {
  if (end.at) return boardToHUD(end.at);
  if (end.seat != null) return cardPosition(end.seat, card, anchors);
  if (end.bank === "dev") return anchors.bankDev;
  return anchors.bank[end.bank] ?? anchors.bankDev;
}

// The color of a card's streak and flash (FlyingCard.Color)
export function flyingColor(card) {
  if (card.startsWith("dev:") || card === "hiddenDev") return Palette.DevelopmentPurple;
  if (card === "hidden") return rgba(201, 214, 245);
  return cardColor(card);
}

// The flights, flashes and rings of the moves the page plays, aged by the frames' times
export function createEffects() {
  let cards = [], flashes = [], rings = [];
  return {
    // Off in the settings: no card starts flying (the rings stay, as in the client)
    flying: true,
    get busy() {
      return cards.length + flashes.length + rings.length > 0;
    },
    // Cards in flight or their flashes (the cards' own canvas), rings (drawn on the board)
    get flightsBusy() {
      return cards.length + flashes.length > 0;
    },
    get ringsBusy() {
      return rings.length > 0;
    },
    play(effect) {
      if (this.flying) for (const f of effect.flights ?? []) cards.push({ card: f.card, from: f.from, to: f.to, delay: f.delay ?? 0, age: 0 });
      if (effect.ring) rings.push({ at: effect.ring.at, seat: effect.ring.seat ?? null, age: 0 });
    },
    clear() {
      cards = [];
      flashes = [];
      rings = [];
    },
    // A frame's time passes: a card at its target leaves a flash there, flashes and rings fade out
    update(seconds, place) {
      for (const c of cards) c.age += seconds;
      for (const f of flashes) f.age += seconds;
      for (const r of rings) r.age += seconds;
      for (const c of cards.filter((c) => c.age - c.delay >= FlightSeconds)) {
        const at = place(c.to, c.card);
        if (at) flashes.push({ at, card: c.card, age: 0 });
      }
      cards = cards.filter((c) => c.age - c.delay < FlightSeconds);
      flashes = flashes.filter((f) => f.age < FlashSeconds);
      rings = rings.filter((r) => r.age < PlacementSeconds);
    },
    // What to draw now: each card in flight with its streak, each flash, in HUD units (place maps an end to a point)
    frame(place) {
      const flying = [];
      for (const c of cards) {
        const u = (c.age - c.delay) / FlightSeconds;
        if (u < 0) continue;
        const from = place(c.from, c.card), to = place(c.to, c.card);
        if (!from || !to) continue;
        const { eased, opacity, scale } = flight(u);
        const streak = [];
        for (let i = 0; i < StreakSegments; i++) {
          const a = Math.max(0, eased - (Streak * (i + 1)) / StreakSegments), b = Math.max(0, eased - (Streak * i) / StreakSegments);
          const fade = 1 - i / StreakSegments;
          streak.push({ from: bezier(from, to, a), to: bezier(from, to, b), width: 7 * fade + 1, alpha: 0.55 * opacity * fade });
        }
        const size = { x: 24 * scale, y: 32 * scale };
        const center = bezier(from, to, eased);
        flying.push({ card: c.card, min: { x: center.x - size.x / 2, y: center.y - size.y / 2 }, size, opacity, streak });
      }
      return {
        cards: flying,
        flashes: flashes.map((f) => {
          const v = f.age / FlashSeconds;
          return { card: f.card, at: f.at, radius: 8 + 26 * v, alpha: 0.9 * (1 - v) };
        }),
      };
    },
    // The rings on the board, in board units (the board draws them under its ghosts, as the client's overlay)
    rings(side) {
      return rings.map((r) => ({ at: r.at, seat: r.seat, ...placementRing(r.age / PlacementSeconds, side, r.seat == null) }));
    },
  };
}

// A card as it flies (FlyingCard.Draw)
export function drawFlyingCard(ctx, card, min, size, alpha) {
  if (card.startsWith("dev:")) developmentCard(ctx, card.slice(4), min, size, true, alpha);
  else if (card === "hiddenDev") plainCard(ctx, Palette.DevelopmentPurple, Palette.DevelopmentDarkPurple, Sprite.Development, min, size, true, alpha);
  else if (card === "hidden") cardBack(ctx, min, size, alpha);
  else resourceCard(ctx, card, min, size, true, alpha);
}

// The cards in flight over everything else, in HUD units (the client's foreground draw list)
export function drawFlights(ctx, frame) {
  for (const c of frame.cards) {
    const color = flyingColor(c.card);
    for (const s of c.streak) line(ctx, s.from.x, s.from.y, s.to.x, s.to.y, withAlpha(color, s.alpha), s.width);
    drawFlyingCard(ctx, c.card, c.min, c.size, c.opacity);
  }
  for (const f of frame.flashes) circle(ctx, f.at.x, f.at.y, f.radius, withAlpha(flyingColor(f.card), f.alpha), 4);
}
