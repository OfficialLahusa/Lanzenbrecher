// Trading with players on the page (trade.js) as the rules and the C# client's GameScreen.Trade.cs have it: which offers and
// counteroffers may be sent, the moves the page sends, a counteroffer started from the offer, and whom the offerer may
// trade with.
import { test } from "node:test";
import assert from "node:assert/strict";
import { emptyCards, validTerms, offerValid, counterValid, offerMove, counterMove, counterFrom, termsWith, hasPartner, counterParts } from "../src/trade.js";

const cards = (some) => ({ ...emptyCards(), ...some });
const hand = cards({ Lumber: 2, Brick: 1 });

test("terms need a card on each side and no resource on both", () => {
  assert.ok(validTerms(cards({ Lumber: 1 }), cards({ Ore: 2 })));
  assert.ok(!validTerms(emptyCards(), cards({ Ore: 1 })));
  assert.ok(!validTerms(cards({ Lumber: 1 }), emptyCards()));
  assert.ok(!validTerms(cards({ Lumber: 1, Wool: 1 }), cards({ Wool: 1 })));
});

test("an offer gives only cards in hand, goes to someone, and needs offers left", () => {
  const offer = { left: 2, to: [0, 1, 2] };
  assert.ok(offerValid(cards({ Lumber: 2 }), cards({ Ore: 1 }), [0], hand, offer));
  assert.ok(!offerValid(cards({ Lumber: 3 }), cards({ Ore: 1 }), [0], hand, offer));
  assert.ok(!offerValid(cards({ Wool: 1 }), cards({ Ore: 1 }), [0], hand, offer));
  assert.ok(!offerValid(cards({ Lumber: 1 }), cards({ Ore: 1 }), [], hand, offer));
  assert.ok(!offerValid(cards({ Lumber: 1 }), cards({ Lumber: 1 }), [0], hand, offer));
  // No offer possible now (the view says so with no offer), or a seat that isn't one of the others
  assert.ok(!offerValid(cards({ Lumber: 1 }), cards({ Ore: 1 }), [0], hand, null));
  assert.ok(!offerValid(cards({ Lumber: 1 }), cards({ Ore: 1 }), [3], hand, offer));
  // The turn's offers used up
  assert.ok(!offerValid(cards({ Lumber: 1 }), cards({ Ore: 1 }), [0], hand, { left: 0, to: [0, 1, 2] }));
});

test("a counteroffer gives only cards in the answering hand", () => {
  assert.ok(counterValid(cards({ Ore: 1 }), cards({ Lumber: 2 }), cards({ Ore: 1 })));
  assert.ok(!counterValid(cards({ Ore: 2 }), cards({ Lumber: 2 }), cards({ Ore: 1 })));
  assert.ok(!counterValid(cards({ Ore: 1 }), emptyCards(), cards({ Ore: 1 })));
});

test("the moves name the cards by type and the seats addressed in order", () => {
  assert.deepEqual(offerMove(cards({ Lumber: 1 }), cards({ Ore: 2 }), [2, 0]),
    { kind: "offer", give: cards({ Lumber: 1 }), get: cards({ Ore: 2 }), to: [0, 2] });
  assert.deepEqual(counterMove(cards({ Ore: 1 }), cards({ Lumber: 2 })), { kind: "counter", give: cards({ Ore: 1 }), get: cards({ Lumber: 2 }) });
  // Copies: changing the dialog's counts afterwards doesn't change a move already sent
  const give = cards({ Lumber: 1 });
  const move = offerMove(give, cards({ Ore: 1 }), [1]);
  give.Lumber = 5;
  assert.equal(move.give.Lumber, 1);
});

const offer = {
  offerer: 0, give: cards({ Lumber: 1 }), get: cards({ Ore: 1 }),
  responses: ["NotAsked", "Accepted", "Countered", "Rejected"], next: null,
  counters: [{ player: 2, give: cards({ Lumber: 2 }), get: cards({ Ore: 1 }) }],
};

test("a counteroffer starts from the offer seen from the answering side", () => {
  const start = counterFrom(offer);
  assert.deepEqual(start, { give: cards({ Ore: 1 }), get: cards({ Lumber: 1 }) });
  start.give.Ore = 3;
  assert.equal(offer.get.Ore, 1);
});

test("the offerer may trade with whoever accepted, on a counteroffer's own terms, not with who rejected", () => {
  assert.deepEqual(termsWith(offer, 1), { give: offer.give, get: offer.get });
  assert.deepEqual(termsWith(offer, 2), { give: cards({ Lumber: 2 }), get: cards({ Ore: 1 }) });
  assert.equal(termsWith(offer, 3), null);
  assert.equal(termsWith(offer, 0), null);
  assert.ok(hasPartner(offer));
  // Each countering seat on its own terms
  const two = { ...offer, responses: ["NotAsked", "Countered", "Countered", "Rejected"],
    counters: [{ player: 1, give: cards({ Lumber: 1 }), get: cards({ Ore: 3 }) }, offer.counters[0]] };
  assert.deepEqual(termsWith(two, 1), { give: cards({ Lumber: 1 }), get: cards({ Ore: 3 }) });
  assert.deepEqual(termsWith(two, 2), { give: cards({ Lumber: 2 }), get: cards({ Ore: 1 }) });
  assert.ok(!hasPartner({ ...offer, responses: ["NotAsked", "Rejected", "Rejected", "Rejected"] }));
});

test("a counteroffer reads from the offerer's side for the offerer, from the countering seat's side for everyone else", () => {
  const counter = offer.counters[0];
  assert.deepEqual(counterParts(true, counter).map(([label, c]) => [label, c]), [["You give", counter.give], ["You get", counter.get]]);
  assert.deepEqual(counterParts(false, counter).map(([label, c]) => [label, c]), [["gives", counter.get], ["gets", counter.give]]);
});
