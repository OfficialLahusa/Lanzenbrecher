// Which layout a window gets (layout.js): the client's where it fits at a readable size, the phone's otherwise, which then
// keeps its rows and a board within the window's height too.
import { test } from "node:test";
import assert from "node:assert/strict";
import { chooseLayout, uiScaleFor, MinBoardHeight, MinBoardWidth, DesktopMinHeight, dialogScaleFor, DialogMinHeight } from "../src/layout.js";
import { mobileRows, wideRows, WideColumn } from "../src/mobile.js";

const close = (a, b, eps = 1e-9) => assert.ok(Math.abs(a - b) < eps, `${a} != ${b}`);

test("the client's sizes keep the client's layout and scale (the parity check's)", () => {
  assert.deepEqual(chooseLayout(1920, 1080), { layout: "desktop", uiScale: 1 });
  assert.deepEqual(chooseLayout(2560, 1369), { layout: "desktop", uiScale: 1.25 });
  assert.equal(uiScaleFor(1080), 1);
  // A laptop at 150 % and a small window keep it too, at the smallest scale where needed
  assert.deepEqual(chooseLayout(1920, 1080, 1.5), { layout: "desktop", uiScale: 1 });
  assert.deepEqual(chooseLayout(1366, 768), { layout: "desktop", uiScale: 0.75 });
});

test("a narrow window takes a smaller desktop scale before it takes the phone's layout", () => {
  // 1300 wide, tall: the height asks for 1.25, the columns and a board fit only at 1
  assert.deepEqual(chooseLayout(1300, 1400), { layout: "desktop", uiScale: 1 });
  // Wide but short: the client's smallest scale
  assert.deepEqual(chooseLayout(2560, 900), { layout: "desktop", uiScale: 0.75 });
});

test("a half-wide window on a dense screen and a phone get the phone's layout, its rows and board within the window", () => {
  for (const [w, h, dpr] of [[1272, 1303, 2], [1170, 2532, 3], [960, 1080, 2]]) {
    const { layout, uiScale } = chooseLayout(w, h, dpr);
    assert.equal(layout, "mobile", `${w}x${h}`);
    const rows = mobileRows({ x: w / uiScale, y: h / uiScale });
    assert.ok(rows.boardBottom - rows.boardTop >= MinBoardHeight - 1e-9, `${w}x${h}: board ${rows.boardBottom - rows.boardTop}`);
    assert.ok(w / uiScale >= 400 - 1e-9, `${w}x${h}: as wide as a phone at least`);
  }
  // A phone keeps the width's scale, as before
  assert.equal(chooseLayout(1170, 2532, 3).uiScale, 1170 / 400);
  // The half-wide window of the report: the height decides
  const half = chooseLayout(1272, 1303, 2);
  assert.ok(half.uiScale < 1272 / 400);
  assert.ok(DesktopMinHeight > 0);
});

test("a landscape window 500 CSS pixels high or more keeps the client's layout however short, and the phone's dialogs fit the window's height", () => {
  // A maximized browser on a laptop at 150 %, a short window
  for (const [w, h, dpr] of [[1920, 880, 1.5], [900, 500, 1], [1920, 750, 1.5]]) assert.equal(chooseLayout(w, h, dpr).layout, "desktop", `${w}x${h}`);
  assert.equal(chooseLayout(900, 500).uiScale, 0.75);
  // The tallest dialog fits: 640 units across a phone, fewer where the window is short
  assert.equal(dialogScaleFor(1170, 2532), 1170 / 640);
  const squat = dialogScaleFor(1272, 1303);
  assert.ok(1303 / squat >= DialogMinHeight - 1e-9 && 1272 / squat >= 640 - 1e-9);
});

test("positions round halves to the even neighbor as .NET does, everything else to the nearest", async () => {
  const { roundEven } = await import("../src/theme.js");
  assert.deepEqual([12.5, 13.5, 0.5, 1.5, -12.5, -13.5].map(roundEven), [12, 14, 0, 2, -12, -14]);
  assert.deepEqual([12.4, 12.6, -0.4, 3.75, 10 * 1.25].map(roundEven), [12, 13, -0, 4, 12]);
});

test("a phone held sideways and a low window take the wide layout: the board on the left, the phone's panels in a column on the right", () => {
  // Phones sideways (390, 340 and 360 CSS pixels high) and a desktop window 450 high
  for (const [w, h, dpr] of [[2532, 1170, 3], [2532, 1020, 3], [2340, 1080, 3], [1280, 450, 1]]) {
    const { layout, uiScale } = chooseLayout(w, h, dpr);
    assert.equal(layout, "wide", `${w}x${h}`);
    const display = { x: w / uiScale, y: h / uiScale };
    const r = wideRows(display);
    // The column at the right edge, as wide as the phone's content, its rows from the banner down to the end turn inside
    assert.ok(Math.abs(r.colX + r.colW - (display.x - 8)) < 1e-9, `${w}x${h}: column at the right`);
    assert.equal(r.colW, WideColumn);
    assert.ok(r.bannerTop >= 8 && r.seatsTop >= r.bannerTop + 38, `${w}x${h}: seats below the banner`);
    assert.ok(r.handTop >= r.seatsTop + r.seatsHeight + 6 - 1e-9, `${w}x${h}: the hand below the seats`);
    assert.ok(r.endTop + r.endHeight <= display.y - 8 + 1e-9, `${w}x${h}: the end of the turn inside`);
    // The board left of the column, as wide as the client's least and fairly high
    assert.ok(r.boardRight <= r.colX - 8 + 1e-9 && r.boardRight - r.boardLeft >= MinBoardWidth - 1e-9, `${w}x${h}: board ${r.boardRight - r.boardLeft} wide`);
    assert.ok(r.boardBottom - r.boardTop >= 300, `${w}x${h}: board ${r.boardBottom - r.boardTop} high`);
  }
  // On a phone a unit is about a CSS pixel, as upright (0.975 there): the text as readable
  const phone = chooseLayout(2532, 1170, 3);
  assert.ok(phone.uiScale / 3 >= 0.9, `phone: ${phone.uiScale / 3} CSS pixels a unit`);
});

test("the upright phone's rows are as before (the wide layout's column takes them over)", () => {
  const display = { x: 400, y: 844 };
  const r = mobileRows(display);
  assert.deepEqual([r.colX, r.colW, r.bannerTop, r.seatsTop, r.handTop, r.buildTop, r.tradeTop, r.endTop], [8, 384, 48, 92, 570, 662, 736, 784]);
  assert.deepEqual([r.boardLeft, r.boardRight, r.boardTop, r.boardBottom], [4, 396, 168, 564]);
});

test("on a phone each dialog fits its own size: as large as the window allows, inside it with its margins", async () => {
  const { fittedDialogScale } = await import("../src/dialogs.js");
  // Sideways the height decides: the bank trade (600 by 430) is drawn larger than at the shared scale of the tallest
  const sideways = fittedDialogScale(2532, 1170, { x: 600, y: 430 });
  assert.equal(sideways, 1170 / (430 + 56));
  assert.ok(sideways > dialogScaleFor(2532, 1170) * 1.4, `${sideways}`);
  assert.ok(sideways / 3 >= 0.8, `sideways ${sideways / 3} CSS pixels a unit`);
  // Upright the width decides, a little larger than before
  const upright = fittedDialogScale(1170, 2532, { x: 620, y: 380 });
  assert.equal(upright, 1170 / (620 + 20));
  assert.ok(upright >= dialogScaleFor(1170, 2532));
  // Inside the window: 10 units beside it, the dialog 20 units above the middle and some room below
  for (const [w, h, size] of [[2532, 1170, { x: 600, y: 430 }], [1170, 2532, { x: 620, y: 380 }], [1280, 450, { x: 600, y: 470 }]]) {
    const s = fittedDialogScale(w, h, size);
    const display = { x: w / s, y: h / s };
    const top = display.y / 2 - size.y / 2 - 20, left = display.x / 2 - size.x / 2;
    assert.ok(left >= 10 - 1e-9 && top >= 8 - 1e-9 && top + size.y <= display.y - 8 + 1e-9, `${w}x${h}: ${left}, ${top}`);
  }
});

test("the phone's layouts are known by name: a view without a layout (the C# client's export) is drawn as the client's", async () => {
  const { isPhoneLayout } = await import("../src/layout.js");
  assert.equal(isPhoneLayout("mobile"), true);
  assert.equal(isPhoneLayout("wide"), true);
  assert.equal(isPhoneLayout("desktop"), false);
  assert.equal(isPhoneLayout(undefined), false);
  assert.equal(isPhoneLayout(null), false);
});

test("the phone's layouts keep clear of a safe area's insets (Discord's on a phone): every row and the board inside them", () => {
  const insets = { top: 44, right: 30, bottom: 34, left: 47 };
  for (const [rowsOf, display] of [[mobileRows, { x: 400, y: 844 }], [wideRows, { x: 880, y: 420 }]]) {
    const plain = rowsOf(display), r = rowsOf(display, insets);
    // The top row and the banner under the top inset, the column and the end of the turn inside the others
    assert.equal(r.topY, plain.topY + insets.top);
    assert.equal(r.bannerTop, plain.bannerTop + insets.top);
    assert.equal(r.seatsTop, plain.seatsTop + insets.top);
    assert.equal(r.endTop, plain.endTop - insets.bottom);
    assert.ok(r.colX >= 8 + insets.left - 1e-9 && r.colX + r.colW <= display.x - 8 - insets.right + 1e-9, `${rowsOf.name}: column`);
    assert.ok(r.topLeft >= 8 + insets.left && r.logRight <= display.x - 8 - insets.right + 1e-9, `${rowsOf.name}: top row`);
    assert.ok(r.boardLeft >= insets.left && r.boardRight <= display.x - insets.right && r.boardTop >= insets.top && r.boardBottom <= display.y - insets.bottom, `${rowsOf.name}: board`);
    assert.ok(r.sheet.x >= 8 + insets.left - 1e-9 && r.sheet.y >= insets.top && r.sheet.x + r.sheet.w <= display.x - 8 - insets.right + 1e-9 && r.sheet.y + r.sheet.h <= display.y - 8 - insets.bottom + 1e-9, `${rowsOf.name}: sheet`);
  }
  // Without insets the rows are as before
  assert.deepEqual(mobileRows({ x: 400, y: 844 }, { top: 0, right: 0, bottom: 0, left: 0 }), mobileRows({ x: 400, y: 844 }));
});

test("the layout's scale leaves room for the insets", () => {
  // A phone sideways in Discord: the notch's 47 CSS pixels on the left, the home bar's 21 at the bottom
  const insets = { top: 0, right: 47 * 3, bottom: 21 * 3, left: 47 * 3 };
  const plain = chooseLayout(2532, 1170, 3), inset = chooseLayout(2532, 1170, 3, insets);
  assert.equal(inset.layout, "wide");
  assert.ok(inset.uiScale < plain.uiScale);
  const display = { x: 2532 / inset.uiScale, y: 1170 / inset.uiScale };
  const units = { top: 0, right: insets.right / inset.uiScale, bottom: insets.bottom / inset.uiScale, left: insets.left / inset.uiScale };
  const r = wideRows(display, units);
  assert.ok(r.handTop >= r.seatsTop + r.seatsHeight + 6 - 1e-9, "the column's rows fit between the insets");
  assert.ok(r.boardRight - r.boardLeft >= MinBoardWidth - 1e-9);
  // Upright with a status bar and a home bar
  const up = chooseLayout(1170, 2532, 3, { top: 47 * 3, right: 0, bottom: 34 * 3, left: 0 });
  assert.equal(up.layout, "mobile");
  const ur = mobileRows({ x: 1170 / up.uiScale, y: 2532 / up.uiScale }, { top: 141 / up.uiScale, right: 0, bottom: 102 / up.uiScale, left: 0 });
  assert.ok(ur.boardBottom - ur.boardTop >= MinBoardHeight - 1e-9);
});

test("the board fits its area in either phone layout: its middle on the area's middle, its edges inside", async () => {
  const { fitBoardIn } = await import("../src/mobile.js");
  // Boards of tiles drawn at side 100: one in a box about as high as wide, one twice as wide as high (there the width decides
  // the zoom)
  const flat = (Math.sqrt(3) / 2) * 100;
  const boardOf = (xs, ys) => {
    const tiles = [];
    for (const x of xs) for (const y of ys) tiles.push({ type: "Forest", center: [x, y] });
    return { board: { sideLength: 100, tiles }, box: { minX: xs[0] - flat, maxX: xs[xs.length - 1] + flat, minY: ys[0] - 100, maxY: ys[ys.length - 1] + 100 } };
  };
  const shapes = [boardOf([100, 450, 800], [100, 400, 700]), boardOf([100, 800, 1500], [100, 400])];
  const cases = [["mobile", 1170, 2532, 3, { top: 0, right: 0, bottom: 0, left: 0 }], ["wide", 2532, 1170, 3, { top: 0, right: 40, bottom: 20, left: 40 }]];
  for (const [layout, w, h, dpr, insets] of cases) for (const { board, box } of shapes) {
    const { uiScale } = chooseLayout(w, h, dpr);
    const view = fitBoardIn(board, w, h, uiScale, layout, insets);
    const r = (layout === "wide" ? wideRows : mobileRows)({ x: w / uiScale, y: h / uiScale }, insets);
    // Board coordinates to the window's device pixels
    const toScreen = (x, y) => [((x - (view.center[0] - view.size[0] / 2)) / view.size[0]) * w, ((y - (view.center[1] - view.size[1] / 2)) / view.size[1]) * h];
    const [mx, my] = toScreen((box.minX + box.maxX) / 2, (box.minY + box.maxY) / 2);
    close(mx, ((r.boardLeft + r.boardRight) / 2) * uiScale, 1e-6);
    close(my, ((r.boardTop + r.boardBottom) / 2) * uiScale, 1e-6);
    const [left, top] = toScreen(box.minX, box.minY), [right, bottom] = toScreen(box.maxX, box.maxY);
    assert.ok(left >= r.boardLeft * uiScale - 1e-6 && right <= r.boardRight * uiScale + 1e-6, `${layout}: across`);
    assert.ok(top >= r.boardTop * uiScale - 1e-6 && bottom <= r.boardBottom * uiScale + 1e-6, `${layout}: down`);
  }
});
