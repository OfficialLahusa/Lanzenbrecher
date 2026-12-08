// The layouts for phones (and Discord on a phone): the C# client's look (its colors, panels, icons, fonts) arranged for a
// small screen. Upright ("mobile"): the seats in a strip on top under the banner, the board in the middle, and at the bottom
// the hand, the build menu, trade and development cards, rolling or ending the turn beside the dice. Held sideways or in a
// low window ("wide"): the same panels in a column at the right edge, the board on the left. The log and the bank open as a
// sheet. The desktop layout (hud.js) is untouched. The panels are 384 units wide, so a unit is about a CSS pixel on a
// phone; the dialogs keep their size and are drawn at a scale that fits them.

import { Sprite, spriteRect, tinted } from "./atlas.js";
import { UIState, hitArea, block, sendMove, toggleBuildMode, clearInput, Scrolls, openTrade } from "./input.js";
import { bannerContent, drawButton, drawNetworkChip, networkChipWidth, drawLogTabs } from "./hud.js";
import { presenceShort } from "./roomlogic.js";
import { Anchors } from "./effects.js";
import {
  Theme, Fonts, UI, rgba, withAlpha, lerp, playerColor, textOnPlayer, Palette, ResourceTypes, DevelopmentTypes,
  drawPanel, glow, roundRectFilled, roundRect, circleFilled, circle, arc, line, drawText, textSize, textCentered, textRight,
  icon, iconCentered, card, resourceCard, developmentCard, cardBack, costRow, opticalBaseline, topForBaseline,
} from "./theme.js";

export const MobileWidth = 400;
// The wide layout's column: the phone's panels, as wide as they are upright
export const WideColumn = 384;
const M = 8;
const v2 = (x, y) => ({ x, y });

// The hand, the build menu, trading and the end of the turn, from the bottom up (their tops in units)
function bottomRows(height) {
  const endHeight = 52, tradeHeight = 40, buildHeight = 66, handHeight = 84;
  const endTop = height - M - endHeight;
  const tradeTop = endTop - 8 - tradeHeight;
  const buildTop = tradeTop - 8 - buildHeight;
  const handTop = buildTop - 8 - handHeight;
  return { handTop, handHeight, buildTop, buildHeight, tradeTop, tradeHeight, endTop, endHeight };
}

// A safe area's insets in units (Discord's on a phone: the status bar, a notch, the home bar), none by default
export const NoInsets = { top: 0, right: 0, bottom: 0, left: 0 };

// The upright layout's rows, top to bottom, in units, inside the insets: the top row (its top and its left end, the right
// end at the log's button), the column of panels (the whole width), the banner, the seats, the hand and the buttons, the rect
// the board fits into and the log's sheet
export function mobileRows(display, insets = NoInsets) {
  const seatsTop = 92 + insets.top, seatsHeight = 70;
  const bottom = bottomRows(display.y - insets.bottom);
  const width = display.x - 2 * M - insets.left - insets.right;
  return { topY: M + insets.top, topLeft: M + insets.left, colX: M + insets.left, colW: width, bannerTop: 48 + insets.top,
    logRight: display.x - M - insets.right, seatsTop, seatsHeight, ...bottom,
    boardLeft: 4 + insets.left, boardRight: display.x - 4 - insets.right, boardTop: seatsTop + seatsHeight + 6, boardBottom: bottom.handTop - 6,
    sheet: { x: M + insets.left, y: seatsTop, w: width, h: display.y - seatsTop - M - insets.bottom } };
}

// The wide layout's rows: the column at the right edge with the banner and the seats on top and the hand and the buttons
// at the bottom, as upright; the menu, the chip and the log's button in a row above the board on the left, the log's sheet
// over the board. Inside the insets
export function wideRows(display, insets = NoInsets) {
  const topY = M + insets.top, colX = display.x - M - insets.right - WideColumn;
  const seatsTop = topY + 38 + 8, seatsHeight = 70, boardTop = topY + 32 + 8, left = M + insets.left;
  return { topY, topLeft: left, colX, colW: WideColumn, bannerTop: topY, logRight: colX - 8, seatsTop, seatsHeight, ...bottomRows(display.y - insets.bottom),
    boardLeft: left, boardRight: colX - 8, boardTop, boardBottom: display.y - M - insets.bottom,
    sheet: { x: left, y: boardTop, w: colX - 8 - left, h: display.y - M - insets.bottom - boardTop } };
}

export const layoutRows = (layout, display, insets = NoInsets) => (layout === "wide" ? wideRows(display, insets) : mobileRows(display, insets));

// The map view that fits the board into the layout's rect for it (GameScreen.FitBoard for another rect)
export function fitBoardIn(board, width, height, scale, layout = "mobile", insets = NoInsets) {
  const rows = layoutRows(layout, { x: width / scale, y: height / scale }, insets);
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
  const areaW = (rows.boardRight - rows.boardLeft) * scale, areaH = (rows.boardBottom - rows.boardTop) * scale;
  const zoom = Math.max((maxX - minX) / areaW, (maxY - minY) / Math.max(100, areaH));
  // The board's middle on the area's middle, which lies below the window's (and left of it in the wide layout)
  const areaMiddleX = ((rows.boardLeft + rows.boardRight) / 2) * scale, areaMiddleY = ((rows.boardTop + rows.boardBottom) / 2) * scale;
  const center = [(minX + maxX) / 2 - (areaMiddleX - width / 2) * zoom, (minY + maxY) / 2 - (areaMiddleY - height / 2) * zoom];
  return { center, size: [width * zoom, height * zoom] };
}

export function drawMobileHUD(ctx, view, display) {
  const rows = layoutRows(view.layout, display, view.insets ?? NoInsets);
  drawTopRow(ctx, view, display, rows);
  drawMobileBanner(ctx, view, display, rows);
  drawSeatStrip(ctx, view, display, rows);
  if (view.mode === "play") {
    drawHandStrip(ctx, view, display, rows);
    drawBuildRow(ctx, view, display, rows);
    drawTurnRows(ctx, view, display, rows);
  }
  if (UIState.logOpen) drawLogSheet(ctx, view, display, rows);
}

function drawTopRow(ctx, view, display, rows) {
  const width = networkChipWidth(ctx, view);
  // The menu (menu.js), a phone has no Escape key
  const menu = v2(rows.topLeft, rows.topY);
  const menuHovered = hitArea(menu, v2(32, 32), () => { UIState.menu = "main"; }, UI.scale, "view");
  roundRectFilled(ctx, menu, v2(menu.x + 32, menu.y + 32), menuHovered ? Theme.PanelRaised : Theme.Panel, 16);
  roundRect(ctx, menu, v2(menu.x + 32, menu.y + 32), Theme.Border, 16);
  for (let i = 0; i < 3; i++) line(ctx, menu.x + 9, menu.y + 10 + 6 * i, menu.x + 23, menu.y + 10 + 6 * i, rgba(223, 231, 255), 2.5);
  const chip = v2(rows.topLeft + 40, rows.topY);
  block(chip, v2(width, 32));
  drawNetworkChip(ctx, view, chip, width, 32, false);

  // The log and the bank as a sheet
  const label = UIState.logOpen ? "Close log" : "Log";
  const w = textSize(ctx, Fonts.Bold15, label).x + 32;
  const min = v2(rows.logRight - w, rows.topY);
  // The bank lives in the log's sheet: closed, cards fly to and from this button
  Anchors.bankDev = v2(min.x + w / 2, min.y + 16);
  const hovered = hitArea(min, v2(w, 32), () => { UIState.logOpen = !UIState.logOpen; }, UI.scale, "view");
  roundRectFilled(ctx, min, v2(min.x + w, min.y + 32), hovered ? Theme.PanelRaised : Theme.Panel, 16);
  roundRect(ctx, min, v2(min.x + w, min.y + 32), UIState.logOpen ? Theme.AccentBorder : Theme.Border, 16);
  textCentered(ctx, Fonts.Bold15, min.x + w / 2, min.y + 16, Theme.TextSoft, label);
  // Chat lines nobody has seen yet: a red dot on the button
  if (!UIState.logOpen && UIState.tabs?.chatUnread > 0) circleFilled(ctx, min.x + w - 6, min.y + 6, 5, rgba(214, 74, 74));
  // The round left of it, where it fits beside the chip
  const round = `Round ${view.log.round}`;
  if (min.x - 10 - textSize(ctx, Fonts.Regular13, round).x >= chip.x + width + 8) textRight(ctx, Fonts.Regular13, min.x - 10, rows.topY + 9, Theme.TextMuted, round);
}

// The text cut to a width, with an ellipsis
function fit(ctx, font, text, width) {
  if (textSize(ctx, font, text).x <= width) return text;
  while (text.length > 1 && textSize(ctx, font, text + "…").x > width) text = text.slice(0, -1);
  return text + "…";
}

function drawMobileBanner(ctx, view, display, rows) {
  const { headline, detail, colorSeat, chip } = bannerContent(view);
  const min = v2(rows.colX, rows.bannerTop), size = v2(rows.colW, 38);
  block(min, size);
  const color = playerColor(colorSeat);
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), color, 19, null, 2.5);
  circleFilled(ctx, min.x + 22, min.y + 19, 9, color);
  circle(ctx, min.x + 22, min.y + 19, 9, Theme.White, 2);
  if (view.banner.thinking) {
    const start = ((view.banner.thinkingTime ?? 0) * 6) % (2 * Math.PI);
    arc(ctx, min.x + 22, min.y + 19, 14, start, start + 2.2, color, 2.5);
  }
  const head = textSize(ctx, Fonts.Bold17, headline);
  // Headline and detail on one baseline, centered to the eye (as the desktop's banner)
  const baseline = opticalBaseline(Fonts.Bold17, min.y + 19);
  drawText(ctx, Fonts.Bold17, min.x + 40, topForBaseline(Fonts.Bold17, baseline), Theme.Text, headline);
  const chipText = chip ?? "";
  const chipWidth = chipText ? textSize(ctx, Fonts.Regular13, chipText).x + 16 : 0;
  const room = size.x - 40 - head.x - 12 - (chipWidth ? chipWidth + 8 : 0);
  const rest = fit(ctx, Fonts.Regular15, detail, room);
  drawText(ctx, Fonts.Regular15, min.x + 40 + head.x, topForBaseline(Fonts.Regular15, baseline), Theme.TextMuted, rest);
  if (chipText) {
    const c = v2(min.x + size.x - 10 - chipWidth, min.y + 7);
    roundRectFilled(ctx, c, v2(c.x + chipWidth, c.y + 24), rgba(34, 51, 106), 6);
    roundRect(ctx, c, v2(c.x + chipWidth, c.y + 24), Theme.BorderLight, 6);
    textCentered(ctx, Fonts.Regular13, c.x + chipWidth / 2, c.y + 12, Theme.TextSoft, chipText);
  }
}

// A small stat: an icon or mini card and a number
function stat(ctx, x, y, drawIcon, value, highlight = false) {
  drawIcon(x, y);
  drawText(ctx, highlight ? Fonts.Bold13 : Fonts.Regular13, x + 15, y + 1, highlight ? Theme.Highlight : Theme.TextSoft, String(value));
}

function drawSeatStrip(ctx, view, display, rows) {
  const gap = 6, n = view.seats.length;
  const w = (rows.colW - (n - 1) * gap) / n, h = rows.seatsHeight;
  view.seats.forEach((seat, i) => {
    const min = v2(rows.colX + i * (w + gap), rows.seatsTop), max = v2(min.x + w, min.y + h);
    const color = playerColor(i);
    block(min, v2(w, h));
    if (seat.acting) glow(ctx, min, max, color, 10, 1.2);
    drawPanel(ctx, min, max, seat.acting ? color : Theme.Border, 10, seat.acting ? Theme.PanelRaised : null, seat.acting ? 2 : 1);
    // The color tab on top, cut from the panel's own shape
    ctx.save();
    ctx.beginPath();
    ctx.rect(min.x - 2, min.y - 2, w + 4, 6);
    ctx.clip();
    roundRectFilled(ctx, min, max, color, 10);
    ctx.restore();
    circleFilled(ctx, min.x + 14, min.y + 20, 9, color);
    textCentered(ctx, Fonts.Bold13, min.x + 14, min.y + 20, textOnPlayer(i), String(i + 1));
    drawText(ctx, Fonts.Bold13, min.x + 27, min.y + 11, Theme.Text, fit(ctx, Fonts.Bold13, seat.name, w - 27 - 26));
    textRight(ctx, Fonts.Bold20, max.x - 7, min.y + 6, Theme.Text, String(seat.victoryPoints));
    // Cards, development cards, knights, road length
    const y = min.y + 42;
    const colW = (w - 10) / 2;
    stat(ctx, min.x + 6, y - 9, (x, yy) => cardBack(ctx, v2(x + 1, yy), v2(10, 14)), seat.hand.count);
    Anchors.seats[i] = v2(min.x + 6 + 1 + 5, y - 9 + 7);
    stat(ctx, min.x + 6 + colW, y - 9, (x, yy) => card(ctx, Palette.DevelopmentPurple, Palette.DevelopmentDarkPurple, Sprite.Development, v2(x + 1, yy), v2(10, 14), true, 1), seat.development.count);
    stat(ctx, min.x + 6, y + 9, (x, yy) => icon(ctx, Sprite.Knight, v2(x - 1, yy - 1), v2(x + 13, yy + 13), seat.largestArmy ? Theme.Highlight : Theme.TextSoft), seat.knights, seat.largestArmy);
    stat(ctx, min.x + 6 + colW, y + 9, (x, yy) => icon(ctx, Sprite.Road, v2(x - 1, yy - 1), v2(x + 13, yy + 13), seat.longestRoad ? Theme.Highlight : Theme.TextSoft), seat.roadLength, seat.longestRoad);
    // A player who left: the stats dimmed, the time until the bot or that it plays (the room's view, roomlogic.js)
    const presence = view.presence?.[i];
    if (presence) {
      roundRectFilled(ctx, v2(min.x + 2, y - 12), v2(max.x - 2, max.y - 2), withAlpha(Theme.Panel, 0.85), 8);
      textCentered(ctx, Fonts.Bold13, min.x + w / 2, (y - 12 + max.y - 2) / 2, rgba(255, 196, 120), presenceShort(presence));
    }
  });
}

function drawHandStrip(ctx, view, display, rows) {
  const min = v2(rows.colX, rows.handTop), size = v2(rows.colW, rows.handHeight);
  block(min, size);
  const hand = view.hand;
  const color = hand ? playerColor(hand.seat) : Theme.Border;
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), color, 12, null, hand ? 2 : 1);
  if (!hand) {
    textCentered(ctx, Fonts.Regular15, min.x + size.x / 2, min.y + size.y / 2, Theme.TextMuted, view.end ? "Game over" : "Watching");
    return;
  }
  Anchors.hand = v2(min.x + 40, min.y + 51);
  const total = ResourceTypes.reduce((s, t) => s + hand.cards[t], 0);
  drawText(ctx, Fonts.Bold13, min.x + 10, min.y + 6, Theme.Text, "Your hand");
  drawText(ctx, Fonts.Regular13, min.x + 10 + textSize(ctx, Fonts.Bold13, "Your hand").x, min.y + 6, Theme.TextMuted, ` (${total})`);
  if (view.roll.who) {
    const text = `${view.roll.who} rolled `, number = String(view.roll.total);
    const nw = textSize(ctx, Fonts.Bold13, number).x;
    textRight(ctx, Fonts.Regular13, min.x + size.x - 10 - nw, min.y + 6, rgba(223, 231, 255), text);
    drawText(ctx, Fonts.Bold13, min.x + size.x - 10 - nw, min.y + 6, Theme.Highlight, number);
  }
  // The stacks, closer together the more there are
  const cardSize = v2(36, 54);
  const stacks = [...ResourceTypes.filter((t) => hand.cards[t] > 0).map((t) => ({ type: t, count: hand.cards[t], dev: false })),
    ...DevelopmentTypes.map((t) => hand.development.find((d) => d.type === t)).filter(Boolean).map((d) => ({ type: d.type, count: d.count, fresh: d.new, dev: true }))];
  const extra = stacks.reduce((s, st) => s + st.count - 1, 0);
  const room = size.x - 20 - stacks.length * (cardSize.x + 6);
  const shift = extra === 0 ? 8 : Math.max(2, Math.min(8, room / extra));
  let x = min.x + 10;
  const top = min.y + 24;
  for (const st of stacks) {
    for (let i = 0; i < st.count; i++) {
      const at = v2(x + i * shift, top);
      if (st.dev) developmentCard(ctx, st.type, at, cardSize, i === st.count - 1, 1, i >= st.count - st.fresh);
      else resourceCard(ctx, st.type, at, cardSize, i === st.count - 1);
    }
    // The stack's front card, where its cards fly to and from
    (st.dev ? Anchors.devStacks : Anchors.stacks)[st.type] = v2(x + (st.count - 1) * shift + cardSize.x / 2, top + cardSize.y / 2);
    x += cardSize.x + (st.count - 1) * shift + 6;
  }
  if (stacks.length === 0) drawText(ctx, Fonts.Regular13, min.x + 10, top + 18, Theme.TextFaint, "No cards");
}

function drawBuildRow(ctx, view, display, rows) {
  const actions = view.actions;
  const buttons = [
    { label: "Road", sprite: Sprite.Road, cost: ["Lumber", "Brick"], mode: "road" },
    { label: "Settlement", sprite: Sprite.Settlement, cost: ["Lumber", "Brick", "Wool", "Grain"], mode: "settlement" },
    { label: "City", sprite: Sprite.City, cost: ["Grain", "Grain", "Ore", "Ore", "Ore"], mode: "city" },
    { label: "Dev card", sprite: Sprite.Development, cost: ["Wool", "Grain", "Ore"], mode: null },
  ];
  const gap = 6;
  const w = (rows.colW - 3 * gap) / 4, h = rows.buildHeight;
  buttons.forEach((button, i) => {
    const state = { ...actions.build[i], active: button.mode != null && UIState.buildMode === button.mode };
    const min = v2(rows.colX + i * (w + gap), rows.buildTop);
    const onClick = button.mode ? () => toggleBuildMode(view, button.mode) : () => sendMove({ kind: "buy" });
    const hovered = hitArea(min, v2(w, h), state.available || state.active ? onClick : null);
    const alpha = state.available || state.active ? 1 : 0.42;
    const fill = state.active ? Theme.PanelActive : hovered && state.available ? rgba(32, 52, 112) : Theme.PanelRaised;
    drawPanel(ctx, min, v2(min.x + w, min.y + h), state.active ? playerColor(actions.player) : alpha < 1 ? Theme.Border : Theme.BorderLight, 10,
      alpha < 1 ? lerp(fill, rgba(15, 33, 86), 0.6) : fill, state.active ? 2.5 : 1);
    iconCentered(ctx, button.sprite, min.x + w / 2, min.y + 17, 24, withAlpha(i === 3 ? rgba(200, 160, 230) : playerColor(actions.player), alpha));
    textCentered(ctx, Fonts.Bold13, min.x + w / 2, min.y + 39, withAlpha(Theme.Text, alpha), button.label);
    costRow(ctx, button.cost, min.x + w / 2, min.y + 56, 9, alpha);
  });
}

function drawTurnRows(ctx, view, display, rows) {
  const actions = view.actions;
  const half = (rows.colW - 8) / 2;
  const canTrade = (view.legal?.trades.length ?? 0) > 0 || !!view.legal?.offer;
  drawButton(ctx, v2(rows.colX, rows.tradeTop), v2(half, rows.tradeHeight), "Trade", canTrade, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => openTrade(view));
  drawButton(ctx, v2(rows.colX + half + 8, rows.tradeTop), v2(half, rows.tradeHeight), "Play dev card", actions.canPlayDevelopment, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.dialog = "development"; });

  // Rolling or ending the turn, the dice beside it
  const die = 44, diceWidth = 2 * die + 6;
  const endWidth = rows.colW - diceWidth - 10;
  drawButton(ctx, v2(rows.colX, rows.endTop), v2(endWidth, rows.endHeight), actions.mustRoll ? "Roll dice" : "End turn", actions.canEnd || actions.mustRoll, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null,
    () => { clearInput(); sendMove({ kind: actions.mustRoll ? "roll" : "end" }); });
  const [first, second] = view.roll.dice;
  const alpha = view.roll.diceActive ? 1 : 85 / 255;
  [first, second].forEach((value, i) => {
    const x = rows.colX + rows.colW - diceWidth + i * (die + 6), y = rows.endTop + (rows.endHeight - die) / 2;
    const rect = spriteRect(Sprite.DiceOne + value - 1);
    ctx.save();
    ctx.globalAlpha = alpha;
    ctx.imageSmoothingEnabled = true;
    ctx.imageSmoothingQuality = "high";
    ctx.drawImage(tinted(Sprite.DiceOne + value - 1, rgba(255, 255, 255)), 0, 0, rect.w, rect.h, x, y, die, die);
    ctx.restore();
  });
}

// The log with the bank on top, as a sheet over the board
function drawLogSheet(ctx, view, display, rows) {
  const min = v2(rows.sheet.x, rows.sheet.y), size = v2(rows.sheet.w, rows.sheet.h);
  block(min, size);
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), Theme.BorderLight, 14, rgba(15, 33, 86, 250), 1.5);
  if (UIState.tabs) drawLogTabs(ctx, v2(min.x + 16, min.y + 12), min.y + 42);
  else drawText(ctx, Fonts.Bold17, min.x + 16, min.y + 12, Theme.Text, "Game log");
  drawButton(ctx, v2(min.x + size.x - 16 - 80, min.y + 8), v2(80, 30), "Close", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold13, null, () => { UIState.logOpen = false; });
  // The chat tab: the sheet's body below the tabs is the chat's (chat.js lays it over), no bank and no log
  if (UIState.tabs?.active === "chat") {
    UIState.chatRect = { x: min.x + 16, y: min.y + 50, w: size.x - 32, h: size.y - 62, scale: UI.scale };
    return;
  }

  // The bank in a row
  let x = min.x + 16;
  const y = min.y + 50;
  drawText(ctx, Fonts.SemiBold15, x, y, Theme.TextMuted, "Bank");
  x += textSize(ctx, Fonts.SemiBold15, "Bank").x + 12;
  const slot = (min.x + size.x - 16 - x) / 6;
  const bankCard = v2(12, 16);
  const cell = (count, draw) => {
    draw(v2(x, y), count === 0 ? 0.35 : 1);
    center = v2(x + bankCard.x / 2, y + bankCard.y / 2);
    const color = count === 0 ? Theme.TextFaint : count <= 3 ? rgba(255, 110, 110) : Theme.Text;
    drawText(ctx, Fonts.Bold13, x + 16, y + 1, color, String(count));
    x += slot;
  };
  // Open, each slot's card is where cards of its kind fly
  let center = null;
  for (const type of ResourceTypes) {
    cell(view.bank.resources[type], (at, alpha) => resourceCard(ctx, type, at, bankCard, true, alpha));
    Anchors.bank[type] = center;
  }
  cell(view.bank.development, (at, alpha) => card(ctx, Palette.DevelopmentPurple, Palette.DevelopmentDarkPurple, Sprite.Development, at, bankCard, true, alpha));
  Anchors.bankDev = center;

  // The lines, oldest on top, each wrapped at the sheet's width (a word longer than that is cut at the edge): the newest
  // at the bottom, until a finger drags the sheet back (scroll.js)
  const top = min.y + 80, bottom = min.y + size.y - 12, lineHeight = 18;
  const left = min.x + 16, width = size.x - 32;
  const lines = [];
  for (const entry of view.log.lines) {
    if (entry.separator) continue;
    const segments = entry.segments ?? [[entry.wrapped, entry.color]];
    lines.push(...wrapSegments(ctx, Fonts.Regular13, segments, width));
  }
  const offset = Scrolls.area("sheet", v2(left, top), v2(width, bottom - top), lines.length * lineHeight, lines.length, UI.scale);
  ctx.save();
  ctx.beginPath();
  ctx.rect(left, top, width, bottom - top);
  ctx.clip();
  lines.forEach((row, i) => {
    const y = top + i * lineHeight - offset;
    if (y + lineHeight < top || y > bottom) return;
    for (const { text, color: [r, g, b, a], x } of row) drawText(ctx, Fonts.Regular13, left + x, y, rgba(r, g, b, a), text);
  });
  ctx.restore();
}

// A line of colored pieces broken into rows no wider than a width, at the spaces: each row a list of pieces with their x
export function wrapSegments(ctx, font, segments, width) {
  const rows = [[]];
  let x = 0;
  for (const [text, color] of segments) {
    // Words with the spaces after them, so a row's end keeps no gap and the next row starts with a word
    for (const word of text.match(/\S*\s*/g).filter((w) => w.length > 0)) {
      const wordWidth = textSize(ctx, font, word.trimEnd()).x;
      if (x > 0 && x + wordWidth > width) {
        rows.push([]);
        x = 0;
      }
      const shown = x === 0 ? word.trimStart() : word;
      if (shown.length === 0) continue;
      rows[rows.length - 1].push({ text: shown, color, x });
      x += textSize(ctx, font, shown).x;
    }
  }
  return rows;
}
