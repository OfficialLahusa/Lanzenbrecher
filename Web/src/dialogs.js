// The dialogs over the board, ported from the client's GameScreen.HUD.cs and GameScreen.Trade.cs: discarding after a seven,
// the robber's victim, trading with the bank, playing a development card (year of plenty, monopoly), an offer to the other
// players, and an open offer with its answers, counteroffers and the offerer's pick.

import { UIState, hitArea, block, sendMove, clearInput, openOffer } from "./input.js";
import { GiveColor, GetColor, offerValid, counterValid, offerMove, counterMove, counterFrom, termsWith, hasPartner, counterParts } from "./trade.js";
import { drawButton } from "./hud.js";
import { endChoice } from "./roomlogic.js";
import {
  Theme, Fonts, UI, rgba, withAlpha, playerColor, playerTextColor, textOnPlayer, playerName, ResourceTypes, glow, drawPanel, roundRect,
  roundRectFilled, circleFilled, drawText, textSize, textCentered, textRight, resourceCard, developmentCard, pill,
} from "./theme.js";

const v2 = (x, y) => ({ x, y });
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
    case "offer": return drawOffer(ctx, view, display);
    case "development": return drawDevelopment(ctx, view, display);
    case "plenty": return drawPlenty(ctx, view, display);
    case "monopoly": return drawMonopoly(ctx, view, display);
  }
}

// On a phone (DialogFit.on, set by the frame with the window's size in device pixels) each dialog is drawn at its own
// scale, as large as it fits: sideways a low dialog fills the height. Elsewhere at the HUD's scale, as the client's
export const DialogFit = { on: false, width: 0, height: 0 };

// One dialog's scale on a phone: as large as its own size fits the window, 10 units beside it and room above and below for
// the 20 units it sits above the middle (sideways the height decides, upright the width)
export const fittedDialogScale = (width, height, size) => Math.min(width / (size.x + 20), height / (size.y + 56));

// A dialog panel centered over the board; returns its top left corner
function beginDialog(ctx, display, size, title, subtitle, colorSeat) {
  if (DialogFit.on) {
    UI.scale = fittedDialogScale(DialogFit.width, DialogFit.height, size);
    ctx.setTransform(UI.scale, 0, 0, UI.scale, 0, 0);
    display = v2(DialogFit.width / UI.scale, DialogFit.height / UI.scale);
  }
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

// The bank trade dialog's height: its buttons start 33 units below the cards to get (at 430 they covered their lower edge)
const TradeDialogHeight = 470;

function drawTrade(ctx, view, display) {
  const trades = view.legal?.trades ?? [];
  if (trades.length === 0) return (UIState.dialog = null);
  const bestRatio = (give) => Math.min(...trades.filter((t) => t.give === give).map((t) => t.ratio));
  const best = (give, get) => trades.filter((t) => t.give === give && t.get === get).sort((a, b) => a.ratio - b.ratio)[0] ?? null;
  const min = beginDialog(ctx, display, v2(600, TradeDialogHeight), "Trade with the bank", "Give a resource at your best rate (ports count), get any other one.", view.actions.player);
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
  drawButton(ctx, v2(min.x + 600 - 24 - 180, min.y + TradeDialogHeight - 20 - 44), v2(180, 44), trade ? `Trade ${trade.ratio} for 1` : "Trade", trade != null, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null,
    () => { sendMove({ kind: "trade", give: trade.give, get: trade.get }); UIState.tradeGive = UIState.tradeGet = null; });
  drawButton(ctx, v2(min.x + 24, min.y + TradeDialogHeight - 20 - 44), v2(120, 44), "Cancel", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, clearInput);
  if (view.legal?.offer)
    drawButton(ctx, v2(min.x + 600 / 2 - 90, min.y + TradeDialogHeight - 20 - 44), v2(180, 44), "Offer to players", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => openOffer(view));
}

// One row of cards to pick amounts from (DrawCardRow): a click adds a card, the minus under it takes one back. Types the
// other row uses are off, since like resources can't be traded
function drawCardRow(ctx, pos, counts, other, max, accent, accentText) {
  ResourceTypes.forEach((type, i) => {
    const card = v2(pos.x + i * 108, pos.y);
    const enabled = other[type] === 0 && counts[type] < max(type);
    cardButton(ctx, type, card, v2(64, 96), enabled, counts[type] > 0, () => counts[type]++);
    if (counts[type] > 0) {
      const at = v2(card.x + 6, card.y + 104);
      pill(ctx, at, v2(at.x + 52, at.y + 24), accent, Fonts.Bold15, accentText, `${counts[type]}  -`);
      hitArea(at, v2(52, 24), () => counts[type]--);
    }
  });
}

// The offer of the player on turn to some of the others (DrawOfferDialog)
function drawOffer(ctx, view, display) {
  const offer = view.legal?.offer, hand = view.hand;
  if (!offer || !hand || !UIState.offerGive) return (UIState.dialog = null);
  const player = hand.seat;
  const size = v2(600, 520);
  const min = beginDialog(ctx, display, size, "Offer a trade", "Both sides give at least one card, and no resource on both. The others answer in turn.", player);
  const give = UIState.offerGive, get = UIState.offerGet;
  drawText(ctx, Fonts.SemiBold15, min.x + 24, min.y + 84, Theme.TextSoft, "You give");
  drawCardRow(ctx, v2(min.x + 28, min.y + 110), give, get, (type) => hand.cards[type], playerColor(player), textOnPlayer(player));
  drawText(ctx, Fonts.SemiBold15, min.x + 24, min.y + 248, Theme.TextSoft, "You get");
  drawCardRow(ctx, v2(min.x + 28, min.y + 274), get, give, () => 9, Theme.PanelActive, Theme.Text);

  // Who it goes to
  drawText(ctx, Fonts.SemiBold15, min.x + 24, min.y + 412, Theme.TextSoft, "To");
  let x = 70;
  for (const seat of offer.to) {
    const on = UIState.offerTo.includes(seat);
    const chip = v2(min.x + x, min.y + 404);
    const chipSize = v2(textSize(ctx, Fonts.Bold15, playerName(seat)).x + 34, 32);
    pill(ctx, chip, v2(chip.x + chipSize.x, chip.y + chipSize.y), on ? playerColor(seat) : Theme.Panel, Fonts.Bold15, on ? textOnPlayer(seat) : Theme.TextMuted,
      playerName(seat), on ? null : Theme.Border);
    hitArea(chip, chipSize, () => {
      UIState.offerTo = on ? UIState.offerTo.filter((s) => s !== seat) : [...UIState.offerTo, seat];
    });
    x += chipSize.x + 10;
  }
  const left = offer.left;
  textRight(ctx, Fonts.Regular13, min.x + size.x - 24, min.y + 420, Theme.TextMuted, `${left} offer${left === 1 ? "" : "s"} left this turn`);

  const valid = offerValid(give, get, UIState.offerTo, hand.cards, offer);
  drawButton(ctx, v2(min.x + size.x - 24 - 180, min.y + size.y - 20 - 44), v2(180, 44), "Offer", valid, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null,
    () => sendMove(offerMove(give, get, UIState.offerTo)));
  if ((view.legal.trades?.length ?? 0) > 0)
    drawButton(ctx, v2(min.x + size.x / 2 - 80, min.y + size.y - 20 - 44), v2(160, 44), "Bank trade", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.dialog = "trade"; });
  drawButton(ctx, v2(min.x + 24, min.y + size.y - 20 - 44), v2(120, 44), "Cancel", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, clearInput);
}

// A counteroffer in one row (DrawCounterTerms): the cards that change hands each way, each side behind its colored label,
// up to 20 wide and narrower when many have to fit
function drawCounterTerms(ctx, pos, width, offererLooks, counter) {
  const parts = counterParts(offererLooks, counter);
  const labelGap = 6, partGap = 20, cardGap = 2;
  const labels = parts.reduce((s, [label]) => s + textSize(ctx, Fonts.Bold15, label).x + labelGap, 0) + partGap;
  const cards = parts.reduce((s, [, set]) => s + ResourceTypes.reduce((n, t) => n + set[t], 0), 0);
  const cardWidth = Math.max(12, Math.min(20, (width - labels - cardGap * cards) / Math.max(cards, 1)));
  const cardSize = v2(cardWidth, (cardWidth * 4) / 3);
  const cardTop = pos.y + textSize(ctx, Fonts.Bold15, parts[0][0]).y / 2 - cardSize.y / 2;
  let x = pos.x;
  for (const [label, set, color] of parts) {
    drawText(ctx, Fonts.Bold15, x, pos.y, color, label);
    x += textSize(ctx, Fonts.Bold15, label).x + labelGap;
    for (const type of ResourceTypes) {
      for (let i = 0; i < set[type]; i++) {
        resourceCard(ctx, type, v2(x, cardTop), cardSize);
        x += cardWidth + cardGap;
      }
    }
    x += partGap - cardGap;
  }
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

// The open offer for everyone to see; the addressed human answers here (accepts, rejects or counters), and the offerer
// picks a partner once all answered, or withdraws (DrawPendingTrade)
function drawPendingTrade(ctx, view, display, offer) {
  const offerer = offer.offerer, next = offer.next;
  const answering = view.legal?.respond === true;
  const picking = next == null && view.legal?.withdraw === true;
  if (!answering) UIState.counter = null;
  const countering = answering && UIState.counter != null;
  const addressed = offer.responses.map((r, seat) => [r, seat]).filter(([r]) => r !== "NotAsked").map(([, seat]) => seat);
  const size = v2(600, (countering ? 470 : 190) + addressed.length * 40 + (answering || picking ? 70 : 20));
  const title = answering ? `${playerName(offerer)} offers you a trade` : `${playerName(offerer)} offers a trade`;
  const min = beginDialog(ctx, display, size, title, null, offerer);
  // The terms from the side of whoever looks: the one answering gets what the offerer gives, the offerer sees its own side
  const own = view.hand?.seat === offerer;
  drawTerms(ctx, v2(min.x + 24, min.y + 60), answering ? "You get" : own ? "You give" : `${playerName(offerer)} gives`, answering ? GetColor : GiveColor, offer.give);
  drawTerms(ctx, v2(min.x + 310, min.y + 60), answering ? "You give" : own ? "You get" : `${playerName(offerer)} wants`, answering ? GiveColor : GetColor, offer.get);

  // The answers so far, a counteroffer as its cards, and for the offerer a Trade button by each it may trade with
  let y = 160;
  for (const seat of addressed) {
    const row = v2(min.x + 24, min.y + y);
    drawText(ctx, Fonts.Bold15, row.x, row.y, playerTextColor(seat), playerName(seat));
    const response = offer.responses[seat];
    const counter = response === "Countered" ? offer.counters?.find((c) => c.player === seat) : null;
    if (counter) {
      const right = picking ? size.x - 48 - 120 - 12 : size.x - 48;
      drawCounterTerms(ctx, v2(row.x + 110, row.y), right - 110, own, counter);
    } else {
      const human = view.seats[seat]?.who?.endsWith("human") || view.seats[seat]?.who === "Human";
      const [text, color] = response === "Accepted" ? ["accepted", GetColor] : response === "Rejected" ? ["rejected", Theme.TextFaint]
        : seat === next ? [human ? "deciding..." : "thinking...", Theme.TextSoft] : ["waiting", Theme.TextFaint];
      drawText(ctx, Fonts.Regular15, row.x + 110, row.y, color, text);
    }
    if (picking && termsWith(offer, seat))
      drawButton(ctx, v2(row.x + size.x - 48 - 120, row.y - 6), v2(120, 32), "Trade", view.legal.confirm?.includes(seat) === true, Theme.Accent, Theme.AccentBorder, Fonts.Bold15, null,
        () => sendMove({ kind: "confirm", partner: seat }));
    y += 40;
  }

  const bottom = min.y + size.y - 20 - 44;
  const hand = view.hand;
  if (countering && hand) {
    // The counteroffer from the answering side; the server takes it in the offerer's terms
    const c = UIState.counter;
    drawText(ctx, Fonts.SemiBold15, min.x + 24, min.y + y + 6, Theme.TextSoft, "You give");
    drawCardRow(ctx, v2(min.x + 28, min.y + y + 30), c.give, c.get, (type) => hand.cards[type], playerColor(hand.seat), textOnPlayer(hand.seat));
    drawText(ctx, Fonts.SemiBold15, min.x + 24, min.y + y + 166, Theme.TextSoft, "You get");
    drawCardRow(ctx, v2(min.x + 28, min.y + y + 190), c.get, c.give, () => 9, Theme.PanelActive, Theme.Text);
    drawButton(ctx, v2(min.x + size.x - 24 - 200, bottom), v2(200, 44), "Send counteroffer", counterValid(c.give, c.get, hand.cards), Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null,
      () => {
        UIState.counter = null;
        sendMove(counterMove(c.give, c.get));
      });
    drawButton(ctx, v2(min.x + 24, bottom), v2(120, 44), "Back", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.counter = null; });
  } else if (answering) {
    drawButton(ctx, v2(min.x + size.x - 24 - 160, bottom), v2(160, 44), "Accept", view.legal.accept === true, Theme.Accent, Theme.AccentBorder, Fonts.Bold17, null, () => sendMove({ kind: "respond", accept: true }));
    drawButton(ctx, v2(min.x + size.x / 2 - 80, bottom), v2(160, 44), "Counteroffer", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.counter = counterFrom(offer); });
    drawButton(ctx, v2(min.x + 24, bottom), v2(120, 44), "Reject", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => sendMove({ kind: "respond", accept: false }));
  } else if (picking) {
    drawButton(ctx, v2(min.x + 24, bottom), v2(160, 44), "Withdraw offer", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => sendMove({ kind: "withdraw" }));
    textRight(ctx, Fonts.Regular13, min.x + size.x - 24, bottom + 14, Theme.TextMuted, hasPartner(offer) ? "Pick whom to trade with" : "");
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
  // The way on: in a room the host's back to the lobby (the others wait for it), elsewhere a new game is the admin's
  const choice = view.roomEnd ?? endChoice(null);
  drawButton(ctx, v2(min.x + 620 - 24 - 200, min.y + 380 - 20 - 44), v2(200, 44), choice.label, choice.enabled, Theme.Accent, Theme.AccentBorder, Fonts.Bold15,
    null, () => view.roomEnd?.back?.());
  if (choice.note) wrapCentered(ctx, Fonts.Regular13, min.x + 620 / 2 + 2, min.y + 380 - 20 - 44 + 4, 190, Theme.TextMuted, choice.note);
  drawButton(ctx, v2(min.x + 24, min.y + 380 - 20 - 44), v2(160, 44), "Look at the board", true, Theme.PanelRaised, Theme.BorderLight, Fonts.Bold15, null, () => { UIState.endDismissed = true; });
  // The game to keep, as on the client's end screen: in a room the server sends the whole game once it has ended (a page
  // of a hosted match has no way to save, the button stays as the client draws it but off)
  drawButton(ctx, v2(min.x + 620 - 24 - 130, min.y + 22), v2(130, 34), "Save game", Boolean(view.roomEnd?.save), Theme.PanelRaised, Theme.BorderLight, Fonts.Bold13,
    null, () => view.roomEnd?.save?.());
}
