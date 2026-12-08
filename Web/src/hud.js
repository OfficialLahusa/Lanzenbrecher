// The HUD around the board, ported from the client's GameScreen.HUD.cs (Play mode so far): the top bar, the seat panels in
// turn order on the left, the banner on top, the log, the bank and the actions on the right, the hand at the bottom left.
// Everything is in HUD units: the canvas is scaled by the UI scale, as the client scales ImGui's vertices.

import { Sprite, spriteRect, tinted } from "./atlas.js";
import { UIState, hitArea, block, sendMove, toggleBuildMode, clearInput, Scrolls, clickable, openTrade } from "./input.js";
import { drawDialogs, drawEndScreen, developmentPlayable, playDevelopment } from "./dialogs.js";
import { presenceText, chipText, codeHidden } from "./roomlogic.js";
import { Tabs } from "./chat.js";
import { Anchors, boardToHUD } from "./effects.js";
import {
  Theme, Fonts, UI, rgba, withAlpha, lerp, playerColor, textOnPlayer, Palette, ResourceTypes, DevelopmentTypes,
  drawPanel, glow, roundRectFilled, roundRect, circleFilled, circle, arc, line, drawText, textSize, textCentered, textRight,
  icon, iconCentered, card, resourceCard, developmentCard, cardBack, unknownCard, costRow, pill, Corners, opticalBaseline, topForBaseline, roundEven,
} from "./theme.js";

const Margin = 20, ColumnWidth = 380, SeatHeight = 112, SeatGap = 12, SeatTop = 92;
const DiceSize = 120, DiceGap = 20;
const v2 = (x, y) => ({ x, y });

// The names the client gives cards in its texts (CardTypeExtensions.GetName)
const DevelopmentNames = { Knight: "Knight", RoadBuilding: "Road Building", YearOfPlenty: "Year Of Plenty", Monopoly: "Monopoly", VictoryPoint: "Victory Point" };
const PlayerNames = ["Blue", "Red", "Green", "Orange"];

// A count of cards in words, e.g. "1 resource card" or "9 resource cards" (GameScreen.CardsText)
export const cardsText = (count, card) => (count === 1 ? `1 ${card}` : `${count} ${card}s`);

// A hand's known resource cards by type, e.g. "7 lumber, 6 brick" (ResourceCardsText)
export const resourceCardsText = (cards) => ResourceTypes.filter((t) => cards[t] > 0).map((t) => `${cards[t]} ${t.toLowerCase()}`).join(", ");

// A seat's development cards by type, the ones bought this turn after them (DevelopmentCardsText)
export function developmentCardsText(entries) {
  const text = (count) => entries.filter((e) => count(e) > 0)
    .map((e) => `${count(e)} ${DevelopmentNames[e.type].toLowerCase()} card${count(e) === 1 ? "" : "s"}`).join(", ");
  const all = text((e) => e.count);
  return entries.some((e) => e.new > 0) ? `${all} (bought this turn: ${text((e) => e.new)})` : all;
}

// What a click on a spot does and costs (DrawGhostTooltip): its placements as the legal moves list them
export function ghostTip(moves, legal) {
  const move = moves[0];
  let title, cost = [];
  if (move.kind === "road" && move.setup) title = "Place your road here";
  else if (move.kind === "road" && legal.freeRoads > 0) title = "Place a free road";
  else if (move.kind === "road") [title, cost] = ["Build a road here", ["Lumber", "Brick"]];
  else if (move.kind === "settlement" && move.setup) title = "Place your settlement here";
  else if (move.kind === "settlement") [title, cost] = ["Build a settlement here", ["Lumber", "Brick", "Wool", "Grain"]];
  else if (move.kind === "city") [title, cost] = ["Upgrade to a city", ["Grain", "Grain", "Ore", "Ore", "Ore"]];
  else title = "Move the robber here";
  const detail = move.kind === "robber"
    ? moves.every((m) => m.victim == null) ? "nobody to rob" : "rob " + moves.filter((m) => m.victim != null).map((m) => PlayerNames[m.victim]).join(" or ")
    : cost.length > 0 ? "click to pay" : "click";
  return { title, detail, cost };
}

// The frame's tooltips, drawn over everything at its end (the client's foreground draw list)
let tips = [];
const tooltip = (bottomCenter, text) => tips.push({ bottomCenter, text });

// Whether the mouse is over a rect, whatever lies on top (ImGui.IsMouseHoveringRect)
const mouseOver = (min, max) => {
  const x = UIState.mouse.x / UI.scale, y = UIState.mouse.y / UI.scale;
  return x >= min.x && y >= min.y && x < max.x && y < max.y;
};

// A tooltip above a group of a seat's stats while the mouse is over it (SeatStatTooltip)
function seatStatTooltip(min, max, text) {
  if (mouseOver(min, max)) tooltip(v2((min.x + max.x) / 2, min.y + 5), text);
}

// DrawTooltip: a dark box with the text, its bottom center at a point, kept on the screen
function drawTooltip(ctx, display, bottomCenter, text) {
  const textBox = textSize(ctx, Fonts.SemiBold15, text);
  const size = v2(textBox.x + 18, textBox.y + 8);
  const min = v2(bottomCenter.x - size.x / 2, bottomCenter.y - size.y);
  min.x = Math.max(8, Math.min(min.x, Math.max(8, display.x - size.x - 8)));
  roundRectFilled(ctx, min, v2(min.x + size.x, min.y + size.y), rgba(11, 22, 64, 240), 6);
  roundRect(ctx, min, v2(min.x + size.x, min.y + size.y), Theme.BorderLight, 6);
  textCentered(ctx, Fonts.SemiBold15, min.x + size.x / 2, min.y + size.y / 2, Theme.Text, text);
}

// Next to the hovered spot on the board: what a click does there and what it costs
function drawGhostTooltip(ctx, view, display) {
  const hovered = UIState.hovered;
  if (!view.legal || UIState.dialog || view.pendingTrade || !hovered) return;
  const moves = clickable(view.legal).filter((p) => p.kind === hovered.kind && p.index === hovered.index);
  if (moves.length === 0) return;
  const { title, detail, cost } = ghostTip(moves, view.legal);
  const spot = hovered.kind === "road" ? [(hovered.left[0] + hovered.right[0]) / 2, (hovered.left[1] + hovered.right[1]) / 2] : hovered.center;
  const anchor = boardToHUD(view, spot);
  const costWidth = cost.length * 19;
  const detailWidth = textSize(ctx, Fonts.Regular13, detail).x;
  const width = Math.max(textSize(ctx, Fonts.Bold15, title).x, detailWidth + (cost.length > 0 ? costWidth + 6 : 0)) + 28;
  const min = v2(anchor.x + 22, anchor.y - 48);
  if (min.x + width > display.x - Margin - ColumnWidth - 8) min.x = anchor.x - 22 - width;
  drawPanel(ctx, min, v2(min.x + width, min.y + 52), Theme.BorderLight, 8, rgba(15, 33, 86, 245));
  drawText(ctx, Fonts.Bold15, min.x + 14, min.y + 6, Theme.Text, title);
  drawText(ctx, Fonts.Regular13, min.x + 14, min.y + 28, Theme.TextMuted, detail);
  if (cost.length > 0) costRow(ctx, cost, min.x + 14 + detailWidth + 6 + costWidth / 2, min.y + 37, 16);
}

// How far each stack of the hand is lifted (0 to 1, the client's _stackHover), moving at 5 a second toward whether the
// mouse is over it; resources first, then development cards
const stackHover = new Array(ResourceTypes.length + DevelopmentTypes.length).fill(0);
const stackHovered = new Array(stackHover.length).fill(false);
let hoverAt = null, handDrawn = false;
const expOut = (x) => (x >= 1 ? 1 : 1 - Math.pow(2, -10 * x));
// Whether a stack is still rising or settling, so the page keeps drawing
export const hudAnimating = () => stackHover.some((h, i) => (stackHovered[i] ? h < 1 : h > 0));
// The stacks' lift as the client exported it with a frame (by card type, 0 to 1), for drawing that frame's hover
export function setStackHover(byType) {
  [...ResourceTypes, ...DevelopmentTypes].forEach((type, i) => {
    stackHover[i] = byType[type] ?? 0;
    stackHovered[i] = stackHover[i] > 0;
  });
  handDrawn = true;
  hoverAt = null;
}

// A frame starts: a hand panel the last frame didn't draw (no hand any more, the phone's layout) lifts nothing, so the
// page doesn't keep drawing for it
export function beginHUDFrame() {
  if (!handDrawn) {
    stackHover.fill(0);
    stackHovered.fill(false);
    hoverAt = null;
  }
  handDrawn = false;
}

export function drawHUD(ctx, view, display) {
  tips = [];
  drawTopBar(ctx, view);
  drawSeatPanels(ctx, view);
  drawBanner(ctx, view, display);
  if (view.mode === "play") {
    drawLogPanel(ctx, view, display, Margin, display.y - 532);
    drawBank(ctx, view, display, display.y - 520);
    drawActionPanel(ctx, view, display);
    drawHandPanel(ctx, view, display);
  }
  drawRollLabel(ctx, view, display);
  drawDialogs(ctx, view, display);
  drawEndScreen(ctx, view, display);
  drawGhostTooltip(ctx, view, display);
  drawRollChart(ctx, view, display);
  for (const tip of tips) drawTooltip(ctx, display, tip.bottomCenter, tip.text);
}

// The expected count of a total in some rolls of two dice
export const expectedRolls = (total, rolls) => (rolls * (6 - Math.abs(total - 7))) / 36;

// The bars' heights in the chart's units: each total's count and the expected counts against the tallest of either
export function rollChartScale(counts) {
  const rolls = counts.reduce((s, c) => s + c, 0);
  let scale = 1;
  counts.forEach((count, i) => (scale = Math.max(scale, count, expectedRolls(i + 2, rolls))));
  return { rolls, scale };
}

// Over the dice, or pinned by a click on them: how often each total came against the expected counts (DrawRollChart)
function drawRollChart(ctx, view, display) {
  const diceTop = display.y - Margin - DiceSize;
  const area = v2(display.x - Margin - ColumnWidth / 2 - DiceSize - DiceGap / 2, diceTop - 32);
  const mouse = v2(UIState.mouse.x / UI.scale, UIState.mouse.y / UI.scale);
  const hovered = mouse.x >= area.x && mouse.y >= area.y && mouse.x <= display.x - Margin - ColumnWidth / 2 + DiceSize + DiceGap / 2 && mouse.y <= display.y - Margin;
  if (!hovered && !UIState.rollChartPinned && !view.rollChartPinned) return;

  const counts = view.rollCounts ?? new Array(11).fill(0);
  const { rolls, scale } = rollChartScale(counts);
  const size = v2(ColumnWidth, 220);
  const min = v2(display.x - Margin - ColumnWidth, area.y - 10 - size.y);
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), Theme.BorderLight, 12, rgba(15, 33, 86));
  drawText(ctx, Fonts.Bold15, min.x + 16, min.y + 12, Theme.Text, "Rolls");
  drawText(ctx, Fonts.Regular13, min.x + 22 + textSize(ctx, Fonts.Bold15, "Rolls").x, min.y + 14, Theme.TextMuted, `(${rolls} so far)`);
  // The legend of the expected counts
  const legendX = min.x + size.x - 16 - textSize(ctx, Fonts.Regular13, "expected").x;
  drawText(ctx, Fonts.Regular13, legendX, min.y + 14, Theme.TextMuted, "expected");
  line(ctx, legendX - 26, min.y + 23, legendX - 6, min.y + 23, withAlpha(Theme.White, 0.75), 2);

  const left = min.x + 16, baseline = min.y + size.y - 34, top = min.y + 60;
  const slot = (size.x - 32) / 11;
  if (rolls === 0) textCentered(ctx, Fonts.Regular15, min.x + size.x / 2, (top + baseline) / 2, Theme.TextMuted, "No rolls yet");
  const red = rgba(232, 64, 64);
  for (let total = 2; total <= 12; total++) {
    const x = left + (total - 2) * slot;
    const count = counts[total - 2];
    // The 7 in gray: those rolls moved the robber instead of paying out
    const color = total === 7 ? rgba(150, 158, 180) : total === 6 || total === 8 ? red : rgba(88, 140, 255);
    const height = ((baseline - top) * count) / scale;
    const expected = roundEven(baseline - ((baseline - top) * expectedRolls(total, rolls)) / scale);
    if (count > 0) roundRectFilled(ctx, v2(x + 6, baseline - height), v2(x + slot - 6, baseline), color, 3, Corners.Top);
    if (rolls > 0) line(ctx, x + 2, expected, x + slot - 2, expected, withAlpha(Theme.White, 0.75), 2);
    // The count above the bar, and above the expected line where that is close to the bar's top
    let labelY = baseline - height - 10;
    if (rolls > 0 && labelY + 8 > expected - 1) labelY = Math.min(labelY, expected - 10);
    if (count > 0) textCentered(ctx, Fonts.Bold13, x + slot / 2, labelY, Theme.Text, String(count));
    textCentered(ctx, Fonts.Bold15, x + slot / 2, baseline + 16, total === 6 || total === 8 ? red : Theme.TextSoft, String(total));
  }
  line(ctx, left, baseline + 0.5, left + 11 * slot, baseline + 0.5, Theme.BorderLight, 1);
}

function drawTopBar(ctx, view) {
  const o = v2(Margin, Margin);
  // Menu button
  drawPanel(ctx, o, v2(o.x + 46, o.y + 46), Theme.Border, 12);
  for (let i = 0; i < 3; i++) line(ctx, o.x + 12, o.y + 13 + 10 * i, o.x + 34, o.y + 13 + 10 * i, rgba(223, 231, 255), 3.5);

  // Where the match runs. The client's switch between Play, Spectate and Edit stands between them, the browser has none
  // (the one deliberate difference)
  const chip = v2(o.x + 58, o.y + 7);
  const width = networkChipWidth(ctx, view);
  block(o, v2(chip.x - o.x + width, 50));
  // The menu (menu.js), as Escape opens it
  hitArea(o, v2(46, 46), () => { UIState.menu = "main"; }, UI.scale, "view");
  drawNetworkChip(ctx, view, chip, width, 32, true);
}

// The chip that says where the game runs (GameScreen.DrawNetworkChip): its dot and its text, centered to the eye. A room's
// code (after its #) hides at a click on it, kept with the settings, except a public game's, which shows anyway
export const networkChipText = (view) => chipText(view.topBar.network, codeHidden(UIState.hideCode, UIState.roomPublic));
export const chipTogglesCode = (view) => /#\S/.test(view.topBar.network) && !UIState.roomPublic;
export const networkChipWidth = (ctx, view) => textSize(ctx, Fonts.SemiBold15, networkChipText(view)).x + 40;

export function drawNetworkChip(ctx, view, at, width, height, withTooltip) {
  const hovered = chipTogglesCode(view) && hitArea(at, v2(width, height), () => {
    UIState.hideCode = !UIState.hideCode;
    UIState.settingsChanged?.();
  }, UI.scale, "view");
  roundRectFilled(ctx, at, v2(at.x + width, at.y + height), hovered ? Theme.PanelRaised : Theme.Panel, height / 2);
  roundRect(ctx, at, v2(at.x + width, at.y + height), Theme.Border, height / 2);
  const [r, g, b, a] = view.topBar.networkDot;
  circleFilled(ctx, at.x + 17, at.y + height / 2, 5, rgba(r, g, b, a));
  const font = Fonts.SemiBold15;
  drawText(ctx, font, at.x + 29, topForBaseline(font, opticalBaseline(font, at.y + height / 2)), Theme.TextSoft, networkChipText(view));
  // Below the chip, which sits at the top of the window
  if (hovered && withTooltip) tooltip(v2(at.x + width / 2, at.y + height + 31), UIState.hideCode ? "Click to show the game's code" : "Click to hide the game's code");
}

function drawSeatPanels(ctx, view) {
  view.seats.forEach((seat, index) => {
    const min = v2(Margin, SeatTop + index * (SeatHeight + SeatGap));
    const max = v2(min.x + ColumnWidth, min.y + SeatHeight);
    const color = playerColor(index);
    block(min, v2(ColumnWidth, SeatHeight));

    if (seat.acting) glow(ctx, min, max, color, Theme.Rounding, 1.2);
    const border = seat.acting ? color : seat.selected ? Theme.White : Theme.Border;
    drawPanel(ctx, min, max, border, Theme.Rounding, seat.acting ? Theme.PanelRaised : null, seat.acting || seat.selected ? 2.5 : 1);
    // The color tab: the panel's own shape cut to its left edge
    ctx.save();
    ctx.beginPath();
    ctx.rect(min.x - 4, min.y - 4, 13, max.y - min.y + 8);
    ctx.clip();
    roundRectFilled(ctx, min, max, color, Theme.Rounding);
    ctx.restore();

    // Avatar with the seat number
    circleFilled(ctx, min.x + 48, min.y + 40, 20, color);
    circle(ctx, min.x + 48, min.y + 40, 20, Theme.White, 2);
    textCentered(ctx, Fonts.Bold20, min.x + 48, min.y + 40, textOnPlayer(index), String(index + 1));

    drawText(ctx, Fonts.Bold22, min.x + 80, min.y + 10, Theme.Text, seat.name);
    // A player who left the game: how long until a bot takes the seat, or that one plays (the room's view, roomlogic.js)
    const presence = view.presence?.[index];
    if (presence) drawText(ctx, Fonts.SemiBold15, min.x + 80, min.y + 41, rgba(255, 196, 120), presenceText(presence));
    else drawText(ctx, Fonts.Regular15, min.x + 80, min.y + 41, Theme.TextMuted, seat.who);
    if (seat.tag) {
      const x = 80 + textSize(ctx, Fonts.Bold22, seat.name).x + 10;
      const w = textSize(ctx, Fonts.Bold13, seat.tag).x + 20;
      pill(ctx, v2(min.x + x, min.y + 10), v2(min.x + x + w, min.y + 34), color, Fonts.Bold13, textOnPlayer(index), seat.tag);
    }

    textRight(ctx, Fonts.ExtraBold36, max.x - 24, max.y - SeatHeight + 4, Theme.Text, String(seat.victoryPoints));
    textRight(ctx, Fonts.Regular13, max.x - 24, max.y - SeatHeight + 50, Theme.TextMuted, `/ ${seat.victoryPointGoal} VP`);

    drawSeatStats(ctx, seat, v2(min.x + 28, min.y + 78));
    // Where cards fly to and from this seat for anyone but its own player (the client's seat card anchor)
    Anchors.seats[index] = v2(min.x + 28 + 14, min.y + 78 + 12);

    // Turn order: from one seat to the next
    if (index < view.seats.length - 1) {
      const ax = min.x + ColumnWidth / 2, ay = max.y + 2;
      ctx.beginPath();
      ctx.moveTo(ax - 8, ay);
      ctx.lineTo(ax + 8, ay);
      ctx.lineTo(ax, ay + 8);
      ctx.closePath();
      ctx.fillStyle = `rgba(${Theme.TextFaint.r},${Theme.TextFaint.g},${Theme.TextFaint.b},1)`;
      ctx.fill();
    }
  });
}

function drawSeatStats(ctx, seat, pos) {
  // Hand: mini cards when visible, otherwise a card back with the count; up to 5 fanned 11 apart, more merged per type
  const cards = seat.hand.count;
  if (seat.hand.shown && cards > 0) {
    const mini = v2(15, 22);
    const grouped = cards > 5;
    let i = 0;
    const stack = (count, draw) => {
      if (grouped) {
        for (let layer = Math.min(count, 4) - 1; layer > 0; layer--) draw(v2(pos.x + i * 11, pos.y + 1 - layer * 3), false);
        draw(v2(pos.x + i * 11, pos.y + 1), true);
        i++;
      } else {
        for (let n = 0; n < count; n++, i++) draw(v2(pos.x + i * 11, pos.y + 1), true);
      }
    };
    for (const type of ResourceTypes) {
      const count = seat.hand.cards[type];
      if (count > 0) stack(count, (at, top) => resourceCard(ctx, type, at, mini, top));
    }
    const unknown = seat.hand.cards.Unknown;
    if (unknown > 0) stack(unknown, (at, top) => (top ? unknownCard(ctx, at, mini) : cardBack(ctx, at, mini)));
    const width = (i - 1) * 11 + mini.x;
    drawText(ctx, Fonts.Regular15, pos.x + width + 5, pos.y + 2, Theme.TextSoft, String(cards));
    // The exact makeup at any size, the unknown cards of a tracked hand as one more entry ("1 lumber, 2 unknown")
    const tip = [];
    if (cards > unknown) tip.push(resourceCardsText(seat.hand.cards));
    if (unknown > 0) tip.push(`${unknown} unknown`);
    seatStatTooltip(v2(pos.x, pos.y - 9), v2(pos.x + width + 5 + textSize(ctx, Fonts.Regular15, String(cards)).x, pos.y + 24), tip.join(", "));
  } else {
    cardBack(ctx, v2(pos.x, pos.y + 2), v2(15, 21));
    cardBack(ctx, v2(pos.x + 6, pos.y), v2(15, 21));
    drawText(ctx, Fonts.Regular15, pos.x + 28, pos.y + 2, Theme.TextSoft, String(cards));
    seatStatTooltip(v2(pos.x, pos.y - 9), v2(pos.x + 28 + textSize(ctx, Fonts.Regular15, String(cards)).x, pos.y + 24),
      cards === 0 ? "No resource cards" : `${cardsText(cards, "resource card")}, types hidden`);
  }

  // Development cards, knights and road length; the holders of the bonuses in yellow
  let x = 92;
  const dev = seat.development;
  if (dev.shown && dev.count > 0) {
    const grouped = dev.count > 5;
    let i = 0;
    for (const type of DevelopmentTypes) {
      const entry = dev.cards.find((c) => c.type === type);
      if (!entry) continue;
      const playable = entry.count - entry.new;
      if (grouped) {
        for (let layer = Math.min(entry.count, 4) - 1; layer > 0; layer--)
          developmentCard(ctx, type, v2(pos.x + x + i * 11, pos.y + 1 - layer * 3), v2(15, 22), false, 1, playable === 0);
        developmentCard(ctx, type, v2(pos.x + x + i * 11, pos.y + 1), v2(15, 22), true, 1, playable === 0);
        i++;
      } else {
        for (let n = 0; n < entry.count; n++, i++) developmentCard(ctx, type, v2(pos.x + x + i * 11, pos.y + 1), v2(15, 22), true, 1, n >= playable);
      }
    }
    const width = (i - 1) * 11 + 15;
    drawText(ctx, Fonts.Regular15, pos.x + x + width + 5, pos.y + 2, Theme.TextSoft, String(dev.count));
    seatStatTooltip(v2(pos.x + x, pos.y - 9), v2(pos.x + x + width + 5 + textSize(ctx, Fonts.Regular15, String(dev.count)).x, pos.y + 24), developmentCardsText(dev.cards));
  } else {
    card(ctx, Palette.DevelopmentPurple, Palette.DevelopmentDarkPurple, Sprite.Development, v2(pos.x + x, pos.y), v2(17, 24), true, 1);
    drawText(ctx, Fonts.Regular15, pos.x + x + 24, pos.y + 2, Theme.TextSoft, String(dev.count));
    seatStatTooltip(v2(pos.x + x, pos.y - 9), v2(pos.x + x + 24 + textSize(ctx, Fonts.Regular15, String(dev.count)).x, pos.y + 24),
      dev.count === 0 ? "No development cards" : `${cardsText(dev.count, "development card")}, types hidden`);
  }

  x += 84;
  icon(ctx, Sprite.Knight, v2(pos.x + x, pos.y - 1), v2(pos.x + x + 26, pos.y + 25), seat.largestArmy ? Theme.Highlight : Theme.TextSoft);
  drawText(ctx, seat.largestArmy ? Fonts.Bold15 : Fonts.Regular15, pos.x + x + 30, pos.y + 2, seat.largestArmy ? Theme.Highlight : Theme.TextSoft, String(seat.knights));
  x += 56;
  icon(ctx, Sprite.Road, v2(pos.x + x, pos.y - 1), v2(pos.x + x + 26, pos.y + 25), seat.longestRoad ? Theme.Highlight : Theme.TextSoft);
  drawText(ctx, seat.longestRoad ? Fonts.Bold15 : Fonts.Regular15, pos.x + x + 30, pos.y + 2, seat.longestRoad ? Theme.Highlight : Theme.TextSoft, String(seat.roadLength));
}

// The prompt for the human with this page's own input (GameScreen.HumanPrompt): the build mode, the victim's choice
export function bannerContent(view) {
  let { headline, detail, colorSeat, chip } = view.banner;
  if (view.legal && headline === "Your turn") {
    const prompt = UIState.dialog === "victim" ? "Choose whom to rob"
      : { road: "Build a road: pick a highlighted edge", settlement: "Build a settlement: pick a highlighted spot", city: "Build a city: pick one of your settlements" }[UIState.buildMode];
    if (prompt && detail === " | Build, trade or end your turn" || UIState.dialog === "victim") detail = " | " + prompt;
    if (UIState.buildMode) chip = "Esc";
  }
  return { headline, detail, colorSeat, chip };
}

function drawBanner(ctx, view, display) {
  const { headline, detail, colorSeat, chip } = bannerContent(view);
  const head = textSize(ctx, Fonts.Bold20, headline);
  const det = textSize(ctx, Fonts.Regular17, detail);
  const chipWidth = chip != null ? textSize(ctx, Fonts.Regular13, chip).x + 22 : 0;
  const width = 70 + head.x + det.x + (chip != null ? chipWidth + 14 : 0);
  const min = v2(display.x / 2 - width / 2, 8);
  const color = playerColor(colorSeat);
  block(min, v2(width, 50));
  drawPanel(ctx, min, v2(min.x + width, min.y + 50), color, 25, null, 2.5);
  circleFilled(ctx, min.x + 30, min.y + 25, 11, color);
  circle(ctx, min.x + 30, min.y + 25, 11, Theme.White, 2);
  // A spinner around the dot while an agent thinks, turning with the thinking clock
  if (view.banner.thinking) {
    const start = ((view.banner.thinkingTime ?? 0) * 6) % (2 * Math.PI);
    arc(ctx, min.x + 30, min.y + 25, 17, start, start + 2.2, color, 3);
  }
  // Headline and detail on one baseline, which centers the line to the eye
  const baseline = opticalBaseline(Fonts.Bold20, min.y + 25);
  drawText(ctx, Fonts.Bold20, min.x + 54, topForBaseline(Fonts.Bold20, baseline), Theme.Text, headline);
  drawText(ctx, Fonts.Regular17, min.x + 54 + head.x, topForBaseline(Fonts.Regular17, baseline), Theme.TextMuted, detail);
  if (chip != null) {
    const c = v2(min.x + width - 16 - chipWidth, min.y + 12);
    roundRectFilled(ctx, c, v2(c.x + chipWidth, c.y + 26), rgba(34, 51, 106), 6);
    roundRect(ctx, c, v2(c.x + chipWidth, c.y + 26), Theme.BorderLight, 6);
    textCentered(ctx, Fonts.Regular13, c.x + chipWidth / 2, c.y + 13, Theme.TextSoft, chip);
  }
}

// The log window's tabs in a room (the game's log and the chat, as the C# client's): the one shown in white and underlined,
// the other muted with a mark for what came there meanwhile (a count of chat lines, a dot for the log). Clicking one shows it
export function drawLogTabs(ctx, at, baseline) {
  const tabs = UIState.tabs;
  let x = at.x;
  for (const [which, label] of [["log", "Game log"], ["chat", "Chat"]]) {
    const width = textSize(ctx, Fonts.Bold17, label).x;
    const active = tabs.active === which;
    hitArea(v2(x - 6, at.y - 6), v2(width + 12, baseline - at.y + 10), () => { UIState.tabs = Tabs.show(UIState.tabs, which); }, UI.scale, "view");
    drawText(ctx, Fonts.Bold17, x, at.y, active ? Theme.Text : Theme.TextMuted, label);
    if (active) line(ctx, x, baseline - 1.5, x + width, baseline - 1.5, Theme.AccentBorder, 3);
    const count = which === "chat" ? tabs.chatUnread : 0, dot = which === "log" && tabs.logUnread;
    if (!active && (count > 0 || dot)) {
      const badge = v2(x + width + 6, at.y + 2);
      if (count > 0) {
        const text = count > 99 ? "99+" : String(count);
        const w = Math.max(18, textSize(ctx, Fonts.Bold13, text).x + 10);
        roundRectFilled(ctx, badge, v2(badge.x + w, badge.y + 18), rgba(214, 74, 74), 9);
        textCentered(ctx, Fonts.Bold13, badge.x + w / 2, badge.y + 9, Theme.Text, text);
        x += w + 6;
      } else {
        circleFilled(ctx, badge.x + 4, badge.y + 5, 4, rgba(214, 74, 74));
        x += 12;
      }
    }
    x += width + 22;
  }
}

function drawLogPanel(ctx, view, display, top, bottom) {
  const x = display.x - Margin - ColumnWidth;
  bottom = Math.max(top + 160, bottom);
  const min = v2(x, top), size = v2(ColumnWidth, bottom - top);
  block(min, size);
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y));
  // In a room the window has the chat as a second tab, elsewhere it is the log's alone
  if (UIState.tabs) drawLogTabs(ctx, v2(min.x + 20, min.y + 14), min.y + 46);
  else drawText(ctx, Fonts.Bold17, min.x + 20, min.y + 14, Theme.Text, "Game log");
  textRight(ctx, Fonts.Regular13, min.x + size.x - 20, min.y + 18, Theme.TextMuted, `Round ${view.log.round}`);
  line(ctx, min.x + 16, min.y + 46 + 0.5, min.x + size.x - 16, min.y + 46 + 0.5, Theme.Border, 1);

  // The log's child window: lines 15 high with 5 between, separators taking no height, a scrollbar on the right when the
  // lines don't fit. The wheel and the scrollbar move it, new lines bring it to the end (scroll.js)
  const child = v2(min.x + 16, min.y + 54), childSize = v2(size.x - 24, size.y - 64);
  // The chat tab: its body is the chat's (laid over it by chat.js), the log isn't drawn
  if (UIState.tabs?.active === "chat") {
    UIState.chatRect = { x: child.x, y: child.y, w: childSize.x - 8, h: childSize.y - 4, scale: UI.scale };
    return;
  }
  const lineHeight = 15, spacing = 5, scrollbar = 14;
  let content = 0;
  const items = [];
  for (const entry of view.log.lines) {
    items.push({ entry, y: content });
    content += (entry.separator ? 0 : lineHeight) + spacing;
  }
  content -= spacing;
  const overflow = content > childSize.y;
  const scroll = Scrolls.area("log", child, childSize, Math.max(content, 0), view.log.lines.length, UI.scale);
  const innerWidth = childSize.x - (overflow ? scrollbar : 0);

  ctx.save();
  ctx.beginPath();
  ctx.rect(child.x, child.y, innerWidth, childSize.y);
  ctx.clip();
  for (const { entry, y } of items) {
    const top = child.y + y - scroll;
    if (top > child.y + childSize.y || top + lineHeight < child.y) continue;
    if (entry.separator) {
      line(ctx, child.x, Math.floor(top) + 0.5, child.x + innerWidth, Math.floor(top) + 0.5, Theme.Border, 1);
      continue;
    }
    if (entry.segments) {
      let cursor = child.x;
      for (const [text, [r, g, b, a]] of entry.segments) {
        drawText(ctx, Fonts.Regular15, cursor, top, rgba(r, g, b, a), text);
        cursor += textSize(ctx, Fonts.Regular15, text).x;
      }
    } else {
      const [r, g, b, a] = entry.color;
      drawText(ctx, Fonts.Regular15, child.x, top, rgba(r, g, b, a), entry.wrapped);
    }
  }
  ctx.restore();

  if (overflow) {
    // ImGui's scrollbar: a track the child's height, the grab inset by 3 and as long as the visible share
    const track = v2(child.x + childSize.x - scrollbar, child.y);
    const inset = 3;
    const trackHeight = childSize.y - 2 * inset;
    const grab = Math.max(trackHeight * (childSize.y / content), 10);
    const grabTop = track.y + inset + (trackHeight - grab) * (scroll / (content - childSize.y));
    roundRectFilled(ctx, v2(track.x + inset, grabTop), v2(track.x + scrollbar - inset, grabTop + grab), Theme.Border, 8);
    Scrolls.bar("log", v2(track.x, track.y + inset), v2(scrollbar, trackHeight), grab);
  }
}

function drawBank(ctx, view, display, top) {
  const cardWidth = 15;
  const slots = ResourceTypes.length + 1;
  const labelWidth = textSize(ctx, Fonts.SemiBold15, "Bank").x + 14;
  const size = v2(ColumnWidth, 40);
  const slot = (size.x - 22 - labelWidth) / slots;
  const min = v2(display.x - Margin - ColumnWidth, top);
  block(min, size);
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), Theme.Border, 10, rgba(15, 33, 86, 235));
  const midY = min.y + size.y / 2;
  drawText(ctx, Fonts.SemiBold15, min.x + 14, midY - textSize(ctx, Fonts.SemiBold15, "Bank").y / 2, Theme.TextMuted, "Bank");

  let x = min.x + 14 + labelWidth;
  const cardSize = v2(cardWidth, (cardWidth * 4) / 3);
  const slotDraw = (count, draw, name) => {
    const cardMin = v2(x, midY - cardSize.y / 2);
    const hovered = hitArea(v2(x - 4, min.y), v2(slot - 4, size.y), null, UI.scale, "view");
    draw(cardMin, count === 0 ? 0.35 : 1);
    center = v2(cardMin.x + cardSize.x / 2, cardMin.y + cardSize.y / 2);
    const color = count === 0 ? Theme.TextFaint : count <= 3 ? rgba(255, 110, 110) : Theme.Text;
    drawText(ctx, Fonts.Bold15, x + cardWidth + 7, midY - textSize(ctx, Fonts.Bold15, String(count)).y / 2, color, String(count));
    if (hovered) tooltip(v2(x + cardWidth / 2, min.y - 6), `${count} ${name} left in the bank`);
    x += slot;
  };
  // Each slot's card is where a card of its kind flies to and from the bank
  let center = null;
  for (const type of ResourceTypes) {
    slotDraw(view.bank.resources[type], (at, alpha) => resourceCard(ctx, type, at, cardSize, true, alpha), type.toLowerCase());
    Anchors.bank[type] = center;
  }
  slotDraw(view.bank.development, (at, alpha) => card(ctx, Palette.DevelopmentPurple, Palette.DevelopmentDarkPurple, Sprite.Development, at, cardSize, true, alpha), "development cards");
  Anchors.bankDev = center;
}

export function drawButton(ctx, min, size, label, enabled, fill, border, font, key = null, action = null) {
  const hovered = hitArea(min, size, enabled ? action : null);
  const alpha = enabled ? 1 : 0.42;
  const f = hovered && enabled ? lerp(fill, Theme.White, 0.08) : fill;
  // Disabled: dimmed but opaque, so the board doesn't show through
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), enabled ? border : lerp(border, Theme.Panel, 0.6), 12, enabled ? f : lerp(f, rgba(15, 33, 86), 0.6));
  textCentered(ctx, font, min.x + size.x / 2, min.y + size.y / 2, withAlpha(Theme.Text, alpha), label);
  if (key != null) {
    const kw = textSize(ctx, Fonts.Regular13, key).x + 18;
    const k = v2(min.x + size.x - kw - 14, min.y + size.y / 2 - 12);
    roundRectFilled(ctx, k, v2(k.x + kw, k.y + 24), withAlpha(rgba(30, 70, 173), alpha), 6);
    textCentered(ctx, Fonts.Regular13, k.x + kw / 2, k.y + 12, withAlpha(rgba(207, 220, 255), alpha), key);
  }
}

function drawActionPanel(ctx, view, display) {
  const actions = view.actions;
  const x = display.x - Margin - ColumnWidth;
  const diceTop = display.y - Margin - DiceSize;
  const endTop = diceTop - 40 - 64;
  const tradeTop = endTop - 12 - 48;
  const buildTop = tradeTop - 12 - 132;
  textCentered(ctx, Fonts.Regular13, x + ColumnWidth / 2, buildTop - 12, Theme.TextFaint, "Build (keys 1-4)");

  const buttons = [
    { label: "Road", sprite: Sprite.Road, cost: ["Lumber", "Brick"] },
    { label: "Settlement", sprite: Sprite.Settlement, cost: ["Lumber", "Brick", "Wool", "Grain"] },
    { label: "City", sprite: Sprite.City, cost: ["Grain", "Grain", "Ore", "Ore", "Ore"] },
    { label: "Dev card", sprite: Sprite.Development, cost: ["Wool", "Grain", "Ore"] },
  ];
  const w = (ColumnWidth - 3 * 9) / 4;
  const modes = ["road", "settlement", "city", null];
  buttons.forEach((button, i) => {
    const state = { ...actions.build[i], active: actions.build[i].active || (modes[i] != null && UIState.buildMode === modes[i]) };
    const min = v2(x + i * (w + 9), buildTop), size = v2(w, 132);
    const onClick = i < 3 ? () => toggleBuildMode(view, modes[i]) : () => sendMove({ kind: "buy" });
    const hovered = hitArea(min, size, state.available || state.active ? onClick : null);
    const alpha = state.available || state.active ? 1 : 0.42;
    const fill = state.active ? Theme.PanelActive : hovered && state.available ? rgba(32, 52, 112) : Theme.PanelRaised;
    const dimmed = lerp(fill, rgba(15, 33, 86), 0.6);
    drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), state.active ? playerColor(actions.player) : alpha < 1 ? Theme.Border : Theme.BorderLight, 12, alpha < 1 ? dimmed : fill, state.active ? 3 : 1);
    const iconColor = withAlpha(i === 3 ? rgba(200, 160, 230) : playerColor(actions.player), alpha);
    iconCentered(ctx, button.sprite, min.x + w / 2, min.y + 34, 42, iconColor);
    textCentered(ctx, Fonts.Bold15, min.x + w / 2, min.y + 82, withAlpha(Theme.Text, alpha), button.label);
    costRow(ctx, button.cost, min.x + w / 2, min.y + 108, 15, alpha);
  });

  const half = (ColumnWidth - 10) / 2;
  // Trade opens the bank's trades if there are any, otherwise the offer to the other players
  const canTrade = (view.legal?.trades.length ?? 0) > 0 || !!view.legal?.offer;
  drawButton(ctx, v2(x, tradeTop), v2(half, 48), "Trade", canTrade, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold17, null, () => openTrade(view));
  drawButton(ctx, v2(x + half + 10, tradeTop), v2(half, 48), "Play dev card", actions.canPlayDevelopment, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold17, null, () => { UIState.dialog = "development"; });
  drawButton(ctx, v2(x, endTop), v2(ColumnWidth, 64), actions.mustRoll ? "Roll dice" : "End turn", actions.canEnd || actions.mustRoll, Theme.Accent, Theme.AccentBorder, Fonts.Bold22, "Space",
    () => { clearInput(); sendMove({ kind: actions.mustRoll ? "roll" : "end" }); });
}

function drawRollLabel(ctx, view, display) {
  if (!view.roll.who) return;
  const cx = display.x - Margin - ColumnWidth / 2, cy = display.y - Margin - DiceSize - 18;
  const text = `${view.roll.who} rolled `, number = String(view.roll.total);
  const tw = textSize(ctx, Fonts.Regular17, text).x, nw = textSize(ctx, Fonts.Bold17, number).x;
  drawText(ctx, Fonts.Regular17, cx - (tw + nw) / 2, cy - 11, rgba(223, 231, 255), text);
  drawText(ctx, Fonts.Bold17, cx - (tw + nw) / 2 + tw, cy - 11, Theme.Highlight, number);
}

function drawHandPanel(ctx, view, display) {
  const hand = view.hand;
  if (!hand) return;
  const min = v2(Margin, display.y - Margin - 194);
  const size = v2(590, 194);
  // Cards of the viewer's that have no stack yet fly here (the client's hand anchor)
  Anchors.hand = v2(min.x + 120, min.y + 110);
  const cardSize = v2(80, 120);
  const gap = 12;
  const counts = [...ResourceTypes.map((t) => hand.cards[t]), ...DevelopmentTypes.map((t) => hand.development.find((d) => d.type === t)?.count ?? 0)];
  const anyDev = hand.development.length > 0;
  const stacks = counts.filter((c) => c > 0).length;
  const extra = counts.filter((c) => c > 0).reduce((s, c) => s + c - 1, 0);
  const fixedWidth = 32 + stacks * (cardSize.x + gap) + (anyDev ? 0 : 88);
  const maxWidth = Math.max(size.x, display.x - 3 * Margin - ColumnWidth - 12);
  const shift = extra === 0 ? 16 : Math.max(4, Math.min(16, (maxWidth - fixedWidth) / extra));
  size.x = Math.max(size.x, Math.min(maxWidth, fixedWidth + extra * shift));

  const color = playerColor(hand.seat);
  block(min, size);
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), color, 16, null, 2);
  circleFilled(ctx, min.x + 26, min.y + 28, 10, color);
  circle(ctx, min.x + 26, min.y + 28, 10, Theme.White, 2);
  drawText(ctx, Fonts.Bold20, min.x + 44, min.y + 15, Theme.Text, "Your hand");
  const total = ResourceTypes.reduce((s, t) => s + hand.cards[t], 0);
  drawText(ctx, Fonts.Regular17, min.x + 44 + textSize(ctx, Fonts.Bold20, "Your hand").x, min.y + 17, Theme.TextMuted, total === 1 ? " (1 card)" : ` (${total} cards)`);
  const stock = hand.stock;
  textRight(ctx, Fonts.Regular13, min.x + size.x - 16, min.y + 21, Theme.TextMuted, `${stock.roads} roads, ${stock.settlements} settlements, ${stock.cities} cities left`);

  let x = min.x + 16;
  const top = min.y + 56;
  // A stack under the mouse rises (eased out, up to 12 units) and names its cards
  handDrawn = true;
  const now = performance.now(), dt = hoverAt === null ? 0 : Math.min(0.1, (now - hoverAt) / 1000);
  hoverAt = now;
  const lifted = (index, hovered) => {
    stackHovered[index] = hovered;
    stackHover[index] = Math.max(0, Math.min(1, stackHover[index] + (hovered ? 5 : -5) * dt));
    return expOut(stackHover[index]) * 12;
  };
  let stackIndex = 0;
  for (const type of ResourceTypes) {
    const count = hand.cards[type];
    const index = stackIndex++;
    if (count === 0) {
      stackHover[index] = 0;
      stackHovered[index] = false;
      continue;
    }
    const width = cardSize.x + (count - 1) * shift;
    const hovered = hitArea(v2(x, top - 10), v2(width, cardSize.y + 10), null, UI.scale, "view");
    const lift = lifted(index, hovered);
    for (let i = 0; i < count; i++) resourceCard(ctx, type, v2(x + i * shift, top - lift), cardSize, i === count - 1);
    if (hovered) tooltip(v2(x + width / 2, top - lift - 16), count > 1 ? `${count} ${type}` : type);
    // The stack's front card: where its cards fly to and from in the viewer's own hand
    Anchors.stacks[type] = v2(x + width - cardSize.x / 2, top + cardSize.y / 2);
    x += width + gap;
  }
  // Development cards: the ones bought this turn are muted, a click on a playable stack plays it as the dialog does
  const canPlay = view.legal ? developmentPlayable(view.legal) : {};
  for (const type of DevelopmentTypes) {
    const entry = hand.development.find((d) => d.type === type);
    const index = stackIndex++;
    if (!entry) {
      stackHover[index] = 0;
      stackHovered[index] = false;
      continue;
    }
    const playable = entry.count - entry.new;
    const legalNow = !!canPlay[type];
    const width = cardSize.x + (entry.count - 1) * shift;
    const hovered = hitArea(v2(x, top - 10), v2(width, cardSize.y + 10), legalNow ? () => playDevelopment(type) : null, UI.scale, legalNow ? "move" : "view");
    const lift = lifted(index, hovered);
    const front = v2(x + (entry.count - 1) * shift, top - lift);
    if (hovered && legalNow) glow(ctx, front, v2(front.x + cardSize.x, front.y + cardSize.y), Theme.White, 6, 1);
    for (let i = 0; i < entry.count; i++) developmentCard(ctx, type, v2(x + i * shift, top - lift), cardSize, i === entry.count - 1, 1, i >= playable);
    if (hovered) {
      const notes = [entry.new > 0 ? `${entry.new} new` : null, legalNow ? "click to play" : null].filter(Boolean);
      tooltip(v2(x + width / 2, top - lift - 16), notes.length > 0 ? `${DevelopmentNames[type]} (${notes.join(", ")})` : DevelopmentNames[type]);
    }
    Anchors.devStacks[type] = v2(front.x + cardSize.x / 2, front.y + cardSize.y / 2);
    x += width + gap;
  }
  if (!anyDev && x + 88 < min.x + size.x) {
    const slot = v2(x + 8, top);
    roundRect(ctx, slot, v2(slot.x + cardSize.x, slot.y + cardSize.y), rgba(91, 74, 143), 2, 2);
    card(ctx, Palette.DevelopmentPurple, Palette.DevelopmentDarkPurple, Sprite.Development, v2(slot.x + 24, slot.y + 22), v2(32, 44), true, 0.5);
    textCentered(ctx, Fonts.Regular13, slot.x + 40, slot.y + 84, rgba(159, 143, 208), "No dev");
    textCentered(ctx, Fonts.Regular13, slot.x + 40, slot.y + 101, rgba(159, 143, 208), "cards");
  }
}

// The dice at the bottom of the right column, in screen pixels (DiceWidget.cs): white while they may be rolled
export function drawDice(ctx, view) {
  const [width, height] = view.display;
  const u = view.uiScale;
  const size = DiceSize * u, gap = 20 * u, margin = Margin * u;
  const columnCenter = width - margin - (ColumnWidth * u) / 2;
  const left = roundEven(columnCenter - size - gap / 2);
  const alpha = view.roll.diceActive ? 1 : 85 / 255;
  const die = (value, x) => {
    const rect = spriteRect(Sprite.DiceOne + value - 1);
    ctx.save();
    ctx.globalAlpha = alpha;
    ctx.imageSmoothingEnabled = true;
    ctx.imageSmoothingQuality = "high";
    ctx.drawImage(tinted(Sprite.DiceOne + value - 1, rgba(255, 255, 255)), 0, 0, rect.w, rect.h, x, height - size - margin, size, size);
    ctx.restore();
  };
  const [first, second] = view.roll.dice;
  die(first, left);
  die(second, left + size + gap);
  // The dice roll for a human who has to roll (in device pixels, under the HUD's panels), otherwise a click pins the roll
  // chart or takes it away
  if (view.legal?.roll) hitArea(v2(left, height - size - margin), v2(2 * size + gap, size), () => sendMove({ kind: "roll" }), 1);
  else hitArea(v2(left, height - size - margin), v2(2 * size + gap, size), () => { UIState.rollChartPinned = !UIState.rollChartPinned; }, 1, "view");
}
