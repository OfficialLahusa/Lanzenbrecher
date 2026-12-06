// Trading with players, the rules the page checks before it sends a move (the server checks them again), as the C# client's
// GameScreen.Trade.cs and Common's trade actions have them: an offer of the player on turn to some of the others, a
// counteroffer of the player who answers, and the offerer's pick once everyone answered. Cards are counts by resource.

import { ResourceTypes, rgba } from "./theme.js";

export const GiveColor = rgba(255, 150, 140), GetColor = rgba(120, 220, 140);

export const emptyCards = () => Object.fromEntries(ResourceTypes.map((t) => [t, 0]));
const total = (cards) => ResourceTypes.reduce((s, t) => s + (cards[t] ?? 0), 0);
const copy = (cards) => Object.fromEntries(ResourceTypes.map((t) => [t, cards?.[t] ?? 0]));
const inHand = (cards, hand) => ResourceTypes.every((t) => (cards[t] ?? 0) <= (hand?.[t] ?? 0));

// A card on each side and no resource on both (TradeOffer.AreValidTerms)
export function validTerms(give, get) {
  return total(give) > 0 && total(get) > 0 && ResourceTypes.every((t) => !(give[t] > 0 && get[t] > 0));
}

// An offer the view allows (its offer: offers left and to whom), with cards the hand holds, to at least one of the others
// (OfferTradeAction.IsValidFor)
export function offerValid(give, get, to, hand, offer) {
  return !!offer && offer.left > 0 && to.length > 0 && to.every((s) => offer.to.includes(s)) && validTerms(give, get) && inHand(give, hand);
}

// A counteroffer from the answering side: what it gives from its hand and what it wants (CounterTradeAction.IsValidFor)
export function counterValid(give, get, hand) {
  return validTerms(give, get) && inHand(give, hand);
}

export const offerMove = (give, get, to) => ({ kind: "offer", give: copy(give), get: copy(get), to: [...to].sort((a, b) => a - b) });
export const counterMove = (give, get) => ({ kind: "counter", give: copy(give), get: copy(get) });

// A counteroffer starts as the offer seen from the answering side: it gives what the offerer wants and gets what it gives
export const counterFrom = (offer) => ({ give: copy(offer.get), get: copy(offer.give) });

// The terms the offerer could trade on with a seat, in the offerer's terms (TradeOffer.TermsWith): the offer for one who
// accepted, its counteroffer for one who countered, none otherwise
export function termsWith(offer, seat) {
  const response = offer.responses[seat];
  if (response === "Accepted") return { give: offer.give, get: offer.get };
  const counter = response === "Countered" ? offer.counters?.find((c) => c.player === seat) : null;
  return counter ? { give: counter.give, get: counter.get } : null;
}

export const hasPartner = (offer) => offer.responses.some((_, seat) => termsWith(offer, seat) != null);

// A counteroffer in one row (DrawCounterTerms): from the offerer's side when it looks, otherwise from the countering seat's,
// each part a label, its cards and the label's color
export function counterParts(offererLooks, counter) {
  return offererLooks
    ? [["You give", counter.give, GiveColor], ["You get", counter.get, GetColor]]
    : [["gives", counter.get, GiveColor], ["gets", counter.give, GetColor]];
}
