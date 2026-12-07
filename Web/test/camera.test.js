// The board's camera (camera.js) against the C# client's map view: wheel steps of 1.3 counted in the window's pixels,
// dragging, W, A, S and D, the fit until it moves, and the phone's pinch.
import { test } from "node:test";
import assert from "node:assert/strict";
import { createCamera, moveDirection, ZoomStep, MoveSpeed } from "../src/camera.js";

const close = (a, b, eps = 1e-9) => assert.ok(Math.abs(a - b) < eps, `${a} != ${b}`);
// A board fitted 1.5 units a pixel into a 1600 x 900 window
const fit = { center: [500, 400], size: [2400, 1350] };

test("until it moves the camera shows the fit, and a reset goes back to it", () => {
  const camera = createCamera();
  assert.equal(camera.mapView(fit, 1600, 900), fit);
  assert.ok(!camera.moved);
  camera.drag(10, 0, fit, 1600);
  assert.ok(camera.moved);
  camera.reset();
  assert.equal(camera.mapView(fit, 1600, 900), fit);
});

test("a wheel notch zooms by 1.3 around the center, from the fit's zoom, as the client counts its steps", () => {
  const camera = createCamera();
  camera.zoom(1, fit, 1600);
  // The client: base = log(1.5 * 1.3) / log(1.3), one notch up takes 1 off, zoom = 1.3^base / 1.3
  const base = Math.log(1.5 * 1.3) / Math.log(1.3);
  const zoom = Math.pow(1.3, base - 1) / 1.3;
  close(zoom, 1.5 / ZoomStep);
  const view = camera.mapView(fit, 1600, 900);
  assert.deepEqual(view.center, [500, 400]);
  assert.deepEqual(view.size, [Math.round(1600 * zoom), Math.round(900 * zoom)]);
  // And back out: the fit's size again
  camera.zoom(-1, fit, 1600);
  assert.deepEqual(camera.mapView(fit, 1600, 900).size, [2400, 1350]);
  camera.zoom(-2, fit, 1600);
  assert.deepEqual(camera.mapView(fit, 1600, 900).size, [Math.round(2400 * 1.69), Math.round(1350 * 1.69)]);
});

test("zooming in stops at the client's limit, in CSS pixels on a screen with more device pixels", () => {
  const camera = createCamera();
  camera.zoom(50, fit, 1600);
  const limit = Math.pow(1.3, 0.001) / 1.3;
  close(camera.mapView(fit, 1600, 900).size[0], Math.round(1600 * limit));
  // Twice the device pixels: the same CSS size, so half the units a device pixel, and the first notch still zooms in
  const dense = { center: [500, 400], size: [2400, 1350] };
  const two = createCamera();
  two.zoom(1, dense, 3200, 2);
  close(two.mapView(dense, 3200, 1800).size[0], Math.round(3200 * (0.75 / 1.3)), 1);
  two.zoom(50, dense, 3200, 2);
  close(two.mapView(dense, 3200, 1800).size[0], Math.round(3200 * (limit / 2)), 1);
});

test("dragging moves the board with the pointer, W, A, S and D at 300 pixels a second at the current zoom", () => {
  const camera = createCamera();
  camera.drag(100, -40, fit, 1600);
  // The pointer moved right and up: the view's center went left and down by as many pixels at 1.5 units each
  assert.deepEqual(camera.mapView(fit, 1600, 900).center, [500 - 150, 400 + 60]);
  camera.move({ x: 1, y: 0 }, 0.5, fit, 1600);
  assert.deepEqual(camera.mapView(fit, 1600, 900).center, [350 + 0.5 * MoveSpeed * 1.5, 460]);
  assert.deepEqual(moveDirection(new Set(["w", "d"])), { x: 1, y: -1 });
  assert.deepEqual(moveDirection(new Set(["a", "d", "s"])), { x: 0, y: 1 });
  assert.deepEqual(moveDirection(new Set()), { x: 0, y: 0 });
});

test("a pinch keeps the board point between the fingers under them and zooms by their spread", () => {
  const camera = createCamera();
  const display = [1600, 900];
  const before = { x: 400, y: 300 }, after = { x: 420, y: 280 };
  // The board point under the fingers' middle before
  const point = [500 + (400 - 800) * 1.5, 400 + (300 - 450) * 1.5];
  camera.pinch(ZoomStep, before, after, display, fit);
  const view = camera.mapView(fit, 1600, 900);
  const zoom = 1.5 / ZoomStep;
  close(view.size[0], Math.round(1600 * zoom));
  // Under the fingers' middle after: the same point
  close(view.center[0] + (after.x - 800) * zoom, point[0], 1e-6);
  close(view.center[1] + (after.y - 450) * zoom, point[1], 1e-6);
});

test("a window with no width, or two fingers on one spot, leave the camera as it was", () => {
  const camera = createCamera();
  camera.zoom(1, fit, 0);
  camera.move({ x: 1, y: 0 }, 0.5, fit, 0);
  assert.ok(!camera.moved);
  camera.pinch(0, { x: 10, y: 10 }, { x: 10, y: 10 }, [1600, 900], fit);
  camera.pinch(Infinity, { x: 10, y: 10 }, { x: 10, y: 10 }, [1600, 900], fit);
  assert.ok(!camera.moved);
  camera.drag(10, 0, fit, 1600);
  camera.pinch(0, { x: 10, y: 10 }, { x: 10, y: 10 }, [1600, 900], fit);
  const view = camera.mapView(fit, 1600, 900);
  assert.ok(view.center.every(Number.isFinite) && view.size.every(Number.isFinite));
});

test("two taps close in time and place center the board, as long as neither lay on a spot to build on", async () => {
  const { isDoubleTap, DoubleTapSeconds, DoubleTapSlop } = await import("../src/camera.js");
  const tap = (t, x, y, onSpot = false) => ({ t, x, y, onSpot });
  // Within 0.35 s and 24 CSS pixels (in device pixels at a ratio of 3)
  assert.equal(isDoubleTap(tap(1000, 300, 300), tap(1300, 330, 330), 3), true);
  assert.equal(isDoubleTap(tap(1000, 300, 300), tap(1000 + DoubleTapSeconds * 1000 + 1, 300, 300), 3), false);
  assert.equal(isDoubleTap(tap(1000, 300, 300), tap(1100, 300 + DoubleTapSlop * 3 + 1, 300), 3), false);
  assert.equal(isDoubleTap(tap(1000, 300, 300), tap(1100, 300 + DoubleTapSlop * 3 - 1, 300), 3), true);
  // A tap on a spot builds there: no double tap with it, either way round
  assert.equal(isDoubleTap(tap(1000, 300, 300, true), tap(1100, 300, 300)), false);
  assert.equal(isDoubleTap(tap(1000, 300, 300), tap(1100, 300, 300, true)), false);
  // No first tap yet
  assert.equal(isDoubleTap(null, tap(1100, 300, 300)), false);
});
