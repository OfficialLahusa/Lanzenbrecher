// The dialogs over the board, ported from the client's GameScreen.HUD.cs and GameScreen.Trade.cs: discarding after a seven,
// the robber's victim, trading with the bank, playing a development card (year of plenty, monopoly), and an open trade offer
// with its answers. The human's offers to players and counteroffers aren't in the web client yet.

import { UIState, hitArea, block, sendMove, clearInput } from "./input.js";
import { drawButton } from "./hud.js";
import {
  Theme, Fonts, rgba, withAlpha, playerColor, playerTextColor, textOnPlayer, playerName, ResourceTypes, glow, drawPanel, roundRect,
  roundRectFilled, circleFilled, drawText, textSize, textCentered, resourceCard, developmentCard, pill,
} from "./theme.js";

const v2 = (x, y) => ({ x, y });
const GiveColor = rgba(255, 150, 140), GetColor = rgba(120, 220, 140);
const Names = { Lumber: "Lumber", Brick: "Brick", Wool: "Wool", Grain: "Grain", Ore: "Ore", Knight: "Knight", RoadBuilding: "Road Building", YearOfPlenty: "Year of Plenty", Monopoly: "Monopoly" };

export function drawDialogs(ctx, view, display) {
  // An open offer comes before anything else: nobody moves until it is answered and closed
  if (view.pendingTrade) {
    drawPendingTrade(ctx, view, display, view.pendingTrade);
    return;
  }
  // The dialog the rules ask for (OpenRequiredDialog)
  if (view.legal?.discard > 0 && UIState.dialog == null) {
    for (const key of Object.keys(UIState.discard)) UIState.discard[key] = 0;
    UIState.dialog = "discard";
  }
  switch (UIState.dialog) {
    case "discard": return drawDiscard(ctx, view, display);
    case "victim": return drawVictim(ctx, view, display);
    case "trade": return drawTrade(ctx, view, display);
    case "development": return drawDevelopment(ctx, view, display);
    case "plenty": return drawPlenty(ctx, view, display);
    case "monopoly": return drawMonopoly(ctx, view, display);
  }
}

// A dialog panel centered over the board; returns its top left corner
function beginDialog(ctx, display, size, title, subtitle, colorSeat) {
  const min = v2(display.x / 2 - size.x / 2, display.y / 2 - size.y / 2 - 20);
  block(min, size);
  const border = colorSeat != null ? playerColor(colorSeat) : Theme.BorderLight;
  glow(ctx, min, v2(min.x + size.x, min.y + size.y), border, 16, 0.8);
  drawPanel(ctx, min, v2(min.x + size.x, min.y + size.y), border, 16, rgba(15, 33, 86, 250), 2);
  drawText(ctx, Fonts.Bold22, min.x + 24, min.y + 18, Theme.Text, title);
  if (subtitle) drawText(ctx, Fonts.Regular15, min.x + 24, min.y + 50, Theme.TextMuted, subtitle);
  return min;
}

// A resource card that can be clicked
function cardButton(ctx, type, min, size, enabled, selected, action) {
  const hovered = hitArea(min, size, enabled ? action : null);
  const lift = hovered && enabled ? 4 : 0;
  const at = v2(min.x, min.y - lift);
  if (selected) glow(ctx, at, v2(at.x + size.x, at.y + size.y), Theme.White, 4, 1.5);
  resourceCard(ctx, type, at, size, true, enabled ? 1 : 0.3);
  if (selected) roundRect(ctx, v2(min.x - 2, min.y - 2 - lift), v2(min.x + size.x + 2, min.y + size.y + 2 - lift), Theme.White, 3, 3);
}

function drawDiscard(ctx, view, display) {
  const legal = view.legal, hand = view.hand;
  if (!legal || !(legal.discard > 0) || !hand) return (UIState.dialog = null);
  const required = legal.discard;
  const chosen = ResourceTypes.reduce((sum, t) => sum + UIState.discard[t], 0);
  const min = beginDialog(ctx, display, v2(560, 330), `Discard ${required} cards`, "A seven was rolled. Click cards to discard them, click a minus to take one back.", hand.seat);
  ResourceTypes.forEach((type, i) => {
    const pos = v2(min.x + 32 + i * 102, min.y + 92);
    const have = hand.cards[type], selected = UIState.discard[type];
    cardButton(ctx, type, pos, v2(80, 120), have - selected > 0 && chosen < required, false, () => UIState.discard[type]++);
    textCentered(ctx, Fonts.Regular15, pos.x + 40, pos.y + 136, Theme.TextMuted, `${have - selected} left`);
    if (selected > 0) {
      pill(ctx, v2(pos.x + 14, pos.y + 152), v2(pos.x + 66, pos.y + 176), playerColor(hand.seat), Fonts.Bold15, textOnPlayer(hand.seat), `-${selected}`);
      hitArea(v2(pos.x + 14, pos.y + 152), v2(52, 24), () => UIState.discard[type]--);
    }
  });
  const ready = chosen === required;
  drawButton(ctx, v2(min.x + 560 - 24 - 180, min.y + 330 - 24 - 48), v2(180, 48), ready ? "Discard" : `${chosen} / ${required}`, ready, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null,
    () => sendMove({ kind: "discard", cards: { ...UIState.discard } }));
  drawButton(ctx, v2(min.x + 24, min.y + 330 - 24 - 48), v2(120, 48), "Reset", chosen > 0, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null,
    () => { for (const key of Object.keys(UIState.discard)) UIState.discard[key] = 0; });
}

function drawVictim(ctx, view, display) {
  const legal = view.legal;
  const options = legal ? legal.placements.filter((p) => p.kind === "robber" && p.index === UIState.victimTile && p.victim != null) : [];
  if (options.length === 0) return (UIState.dialog = null);
  const width = 48 + options.length * 150;
  const min = beginDialog(ctx, display, v2(Math.max(width, 380), 220), "Rob whom?", "Steal a random card from one player on the tile.", view.actions.player);
  options.forEach((option, i) => {
    const victim = option.victim;
    const pos = v2(min.x + 24 + i * 150, min.y + 88);
    const hovered = hitArea(pos, v2(138, 100), () => { UIState.dialog = null; sendMove({ kind: "robber", index: option.index, victim }); });
    drawPanel(ctx, pos, v2(pos.x + 138, pos.y + 100), hovered ? playerColor(victim) : Theme.BorderLight, 12, Theme.PanelRaised, hovered ? 2.5 : 1);
    circleFilled(ctx, pos.x + 69, pos.y + 34, 18, playerColor(victim));
    textCentered(ctx, Fonts.Bold17, pos.x + 69, pos.y + 70, Theme.Text, playerName(victim));
    textCentered(ctx, Fonts.Regular13, pos.x + 69, pos.y + 88, Theme.TextMuted, `${view.seats[victim].hand.count} cards`);
  });
}

function drawTrade(ctx, view, display) {
  const trades = view.legal?.trades ?? [];
  if (trades.length === 0) return (UIState.dialog = null);
  const bestRatio = (give) => Math.min(...trades.filter((t) => t.give === give).map((t) => t.ratio));
  const best = (give, get) => trades.filter((t) => t.give === give && t.get === get).sort((a, b) => a.ratio - b.ratio)[0] ?? null;
  const min = beginDialog(ctx, display, v2(600, 430), "Trade with the bank", "Give a resource at your best rate (ports count), get any other one.", view.actions.player);
  drawText(ctx, Fonts.SemiBold15, min.x + 24, min.y + 84, Theme.TextSoft, "Give");
  ResourceTypes.forEach((type, i) => {
    const pos = v2(min.x + 28 + i * 110, min.y + 110);
    const ratio = bestRatio(type);
    const possible = Number.isFinite(ratio);
    cardButton(ctx, type, pos, v2(66, 99), possible, UIState.tradeGive === type, () => {
      UIState.tradeGive = type;
      if (UIState.tradeGet === type) UIState.tradeGet = null;
    });
    textCentered(ctx, Fonts.Bold15, pos.x + 33, pos.y + 116, possible ? Theme.TextSoft : Theme.TextFaint, possible ? `${ratio}:1` : "-");
  });
  drawText(ctx, Fonts.SemiBold15, min.x + 24, min.y + 248, Theme.TextSoft, "Get");
  ResourceTypes.forEach((type, i) => {
    const pos = v2(min.x + 28 + i * 110, min.y + 274);
    const possible = UIState.tradeGive == null ? trades.some((t) => t.get === type) : best(UIState.tradeGive, type) != null;
    cardButton(ctx, type, pos, v2(66, 99), possible && type !== UIState.tradeGive, UIState.tradeGet === type, () => { UIState.tradeGet = type; });
  });
  const trade = UIState.tradeGive && UIState.tradeGet ? best(UIState.tradeGive, UIState.tradeGet) : null;
  drawButton(ctx, v2(min.x + 600 - 24 - 180, min.y + 430 - 20 - 44), v2(180, 44), trade ? `Trade ${trade.ratio} for 1` : "Trade", trade != null, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null,
    () => { sendMove({ kind: "trade", give: trade.give, get: trade.get }); UIState.tradeGive = UIState.tradeGet = null; });
  drawButton(ctx, v2(min.x + 24, min.y + 430 - 20 - 44), v2(120, 44), "Cancel", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, clearInput);
}

// Words centered under a point, wrapped to a width
function wrapCentered(ctx, font, cx, top, width, color, text) {
  const lines = [];
  let current = "";
  for (const word of text.split(" ")) {
    const candidate = current.length === 0 ? word : `${current} ${word}`;
    if (textSize(ctx, font, candidate).x > width && current.length > 0) {
      lines.push(current);
      current = word;
    } else current = candidate;
  }
  if (current.length > 0) lines.push(current);
  lines.forEach((l, i) => {
    const size = textSize(ctx, font, l);
    drawText(ctx, font, cx - size.x / 2, top + i * (size.y + 1), color, l);
  });
}

// Which development cards the human may play now (CanPlayDevelopmentCard)
export function developmentPlayable(legal) {
  return { Knight: !!legal?.knight, RoadBuilding: !!legal?.roadBuilding, YearOfPlenty: (legal?.plenty.length ?? 0) > 0, Monopoly: (legal?.monopoly.length ?? 0) > 0 };
}

// Plays a development card, or opens the dialog for its choice (PlayDevelopmentCard): from this dialog and from the hand
export function playDevelopment(type) {
  if (type === "Knight") { UIState.dialog = null; sendMove({ kind: "knight" }); }
  else if (type === "RoadBuilding") { UIState.dialog = null; sendMove({ kind: "roadBuilding" }); }
  else UIState.dialog = type === "YearOfPlenty" ? "plenty" : "monopoly";
}

function drawDevelopment(ctx, view, display) {
  const legal = view.legal, hand = view.hand;
  const canPlay = developmentPlayable(legal);
  if (!legal || !Object.values(canPlay).some(Boolean)) return (UIState.dialog = null);
  const cards = [
    ["Knight", "Move the robber and steal a card"],
    ["RoadBuilding", "Place two free roads"],
    ["YearOfPlenty", "Take two cards from the bank"],
    ["Monopoly", "Take all cards of one resource"],
  ];
  const player = view.actions.player;
  const min = beginDialog(ctx, display, v2(600, 360), "Play a development card", "One per turn; cards bought this turn have to wait.", player);
  cards.forEach(([type, what], i) => {
    const pos = v2(min.x + 24 + i * 140, min.y + 86);
    const legalNow = !!canPlay[type];
    const play = () => playDevelopment(type);
    const hovered = hitArea(pos, v2(128, 206), legalNow ? play : null);
    const entry = hand?.development.find((d) => d.type === type);
    const owned = entry?.count ?? 0, fresh = entry?.new ?? 0;
    if (hovered && legalNow) glow(ctx, pos, v2(pos.x + 128, pos.y + 206), Theme.White, 10, 1);
    drawPanel(ctx, pos, v2(pos.x + 128, pos.y + 206), legalNow ? Theme.BorderLight : Theme.Border, 10, legalNow ? Theme.PanelRaised : Theme.Panel);
    developmentCard(ctx, type, v2(pos.x + 34, pos.y + 12), v2(60, 90), true, 1, !legalNow);
    if (owned > 1) pill(ctx, v2(pos.x + 86, pos.y + 6), v2(pos.x + 118, pos.y + 28), playerColor(player), Fonts.Bold13, Theme.Background, `x${owned}`);
    textCentered(ctx, Fonts.Bold15, pos.x + 64, pos.y + 118, legalNow ? Theme.Text : Theme.TextSoft, Names[type]);
    wrapCentered(ctx, Fonts.Regular13, pos.x + 64, pos.y + 140, 112, legalNow ? Theme.TextMuted : Theme.TextFaint, what);
    const status = legalNow ? null : owned === 0 ? "Not in hand" : owned <= fresh ? "Bought this turn" : legal.hasPlayedDevelopment ? "Already played one" : "Not playable now";
    if (status) textCentered(ctx, Fonts.Bold13, pos.x + 64, pos.y + 186, Theme.TextMuted, status);
  });
  drawButton(ctx, v2(min.x + 600 - 24 - 120, min.y + 360 - 20 - 34), v2(120, 34), "Cancel", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, clearInput);
}

// The legal pair for the cards picked, in either order, or the single card where the bank holds only one (SelectedPlenty)
function selectedPlenty(pairs) {
  const first = UIState.plentyFirst, second = UIState.plentySecond;
  return pairs.find(([a, b]) => (a === first && b === second) || (a === second && b === first) || (second == null && a === first && b == null)) ?? null;
}

function drawPlenty(ctx, view, display) {
  const pairs = view.legal?.plenty ?? [];
  if (pairs.length === 0) return (UIState.dialog = null);
  const player = view.actions.player;
  const min = beginDialog(ctx, display, v2(600, 300), "Year of plenty", "Pick two cards (the same one twice is fine).", player);
  ResourceTypes.forEach((type, i) => {
    const pos = v2(min.x + 28 + i * 110, min.y + 90);
    const picked = (UIState.plentyFirst === type ? 1 : 0) + (UIState.plentySecond === type ? 1 : 0);
    cardButton(ctx, type, pos, v2(66, 99), view.bank.resources[type] > 0, picked > 0, () => {
      if (UIState.plentyFirst == null) UIState.plentyFirst = type;
      else if (UIState.plentySecond == null) UIState.plentySecond = type;
      else { UIState.plentyFirst = type; UIState.plentySecond = null; }
    });
    if (picked > 0) pill(ctx, v2(pos.x + 13, pos.y + 108), v2(pos.x + 53, pos.y + 130), playerColor(player), Fonts.Bold15, textOnPlayer(player), `+${picked}`);
  });
  const match = selectedPlenty(pairs);
  drawButton(ctx, v2(min.x + 600 - 24 - 180, min.y + 300 - 20 - 44), v2(180, 44), "Take", match != null, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null,
    () => { sendMove({ kind: "plenty", first: match[0], second: match[1] }); clearInput(); });
  drawButton(ctx, v2(min.x + 24, min.y + 300 - 20 - 44), v2(120, 44), "Back", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.dialog = "development"; });
}

function drawMonopoly(ctx, view, display) {
  const types = view.legal?.monopoly ?? [];
  if (types.length === 0) return (UIState.dialog = null);
  const min = beginDialog(ctx, display, v2(600, 280), "Monopoly", "Every other player gives you all their cards of this resource.", view.actions.player);
  ResourceTypes.forEach((type, i) => {
    const pos = v2(min.x + 28 + i * 110, min.y + 90);
    cardButton(ctx, type, pos, v2(66, 99), types.includes(type), false, () => { UIState.dialog = null; sendMove({ kind: "monopoly", type }); });
  });
  drawButton(ctx, v2(min.x + 24, min.y + 280 - 20 - 44), v2(120, 44), "Back", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.dialog = "development"; });
}

// The cards of one side of a trade, a label above them
function drawTerms(ctx, pos, label, labelColor, cards) {
  drawText(ctx, Fonts.SemiBold15, pos.x, pos.y, labelColor, label);
  let x = 0;
  for (const type of ResourceTypes) {
    for (let i = 0; i < cards[type]; i++) {
      resourceCard(ctx, type, v2(pos.x + x, pos.y + 26), v2(40, 60));
      x += i + 1 < cards[type] ? 16 : 48;
    }
  }
}

function drawPendingTrade(ctx, view, display, offer) {
  const offerer = offer.offerer, next = offer.next;
  const answering = view.legal?.respond === true;
  const addressed = offer.responses.map((r, seat) => [r, seat]).filter(([r]) => r !== "NotAsked").map(([, seat]) => seat);
  const size = v2(600, 190 + addressed.length * 40 + (answering ? 70 : 20));
  const title = answering ? `${playerName(offerer)} offers you a trade` : `${playerName(offerer)} offers a trade`;
  const min = beginDialog(ctx, display, size, title, null, offerer);
  drawTerms(ctx, v2(min.x + 24, min.y + 60), answering ? "You get" : `${playerName(offerer)} gives`, answering ? GetColor : GiveColor, offer.give);
  drawTerms(ctx, v2(min.x + 310, min.y + 60), answering ? "You give" : `${playerName(offerer)} wants`, answering ? GiveColor : GetColor, offer.get);

  let y = 160;
  for (const seat of addressed) {
    drawText(ctx, Fonts.Bold15, min.x + 24, min.y + y, playerTextColor(seat), playerName(seat));
    const response = offer.responses[seat];
    const [text, color] = response === "Accepted" ? ["accepted", GetColor] : response === "Rejected" ? ["rejected", Theme.TextFaint]
      : response === "Countered" ? ["countered", Theme.TextSoft] : seat === next ? ["deciding...", Theme.TextSoft] : ["waiting", Theme.TextFaint];
    drawText(ctx, Fonts.Regular15, min.x + 134, min.y + y, color, text);
    y += 40;
  }
  if (answering) {
    const bottom = min.y + size.y - 20 - 44;
    drawButton(ctx, v2(min.x + size.x - 24 - 160, bottom), v2(160, 44), "Accept", view.legal.accept === true, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null, () => sendMove({ kind: "respond", accept: true }));
    drawButton(ctx, v2(min.x + 24, bottom), v2(120, 44), "Reject", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => sendMove({ kind: "respond", accept: false }));
  }
}

// The end of a game (DrawEndScreen): the winner, every seat's points by where they came from, a button to look at the board
export function drawEndScreen(ctx, view, display) {
  const end = view.end;
  if (!end || UIState.endDismissed) return;
  const winner = end.winner;
  const min = beginDialog(ctx, display, v2(620, 380), `${playerName(winner)} wins!`, `after ${end.rounds} rounds, played by ${end.playedBy}`, winner);
  const headers = ["", "VP", "Settl.", "Cities", "VP cards", "Road", "Army"];
  const columns = [24, 190, 250, 320, 390, 480, 545];
  headers.forEach((header, c) => drawText(ctx, Fonts.SemiBold15, min.x + columns[c], min.y + 88, Theme.TextMuted, header));
  end.rows.forEach((row, i) => {
    const pos = v2(min.x, min.y + 118 + i * 44);
    if (row.seat === winner) roundRectFilled(ctx, v2(pos.x + 14, pos.y - 6), v2(pos.x + 606, pos.y + 32), withAlpha(playerColor(row.seat), 0.18), 8);
    circleFilled(ctx, pos.x + columns[0] + 12, pos.y + 13, 10, playerColor(row.seat));
    drawText(ctx, Fonts.Bold17, pos.x + columns[0] + 32, pos.y + 2, Theme.Text, playerName(row.seat));
    const values = [String(row.total), String(row.settlements), String(row.cities), String(row.victoryPointCards), row.longestRoad ? "+2" : "", row.largestArmy ? "+2" : ""];
    values.forEach((value, c) => drawText(ctx, c === 0 ? Fonts.Bold17 : Fonts.Regular17, pos.x + columns[c + 1], pos.y + 2, c === 0 ? Theme.Text : Theme.TextSoft, value));
  });
  // A new game is the admin's, who starts it from the C# client or the server's console
  drawButton(ctx, v2(min.x + 620 - 24 - 200, min.y + 380 - 20 - 44), v2(200, 44), "Rematch (new map)", false, Theme.Accent, Theme.AccentBorder, Fonts.Bold15);
  drawButton(ctx, v2(min.x + 24, min.y + 380 - 20 - 44), v2(160, 44), "Look at the board", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.endDismissed = true; });
}
