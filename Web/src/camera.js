// The board's camera, moved as the C# client moves its map view: the mouse wheel zooms in steps of 1.3 around the view's
// center (GameScreen.Window_MouseWheelScrolled), the right mouse button drags the board and W, A, S and D move it at 300
// pixels a second (HandleInput), and a window that changes its size fits the board again (FitBoard). On a phone one finger
// drags the board and two pinch it around the point between them. Until it moves, the camera shows the layout's fit.
// Zoom is board units per device pixel. The client's zoom steps count in its window's pixels, so the page counts them in
// CSS pixels (dpr device pixels each): with one device pixel per CSS pixel the steps are the client's.

import { roundEven } from "./theme.js";

export const ZoomStep = 1.3, MoveSpeed = 300;

// A double tap on the board centers it again (Home on a phone): the second tap within so many seconds of the first and so
// many CSS pixels from it
export const DoubleTapSeconds = 0.35, DoubleTapSlop = 24;

// Whether two taps (time in ms, place in device pixels, whether a spot to build on lay under it) make a double tap. A tap on
// a spot builds there, so it makes none
export function isDoubleTap(first, second, dpr = 1) {
  if (!first || first.onSpot || second.onSpot) return false;
  return second.t - first.t <= DoubleTapSeconds * 1000 && Math.hypot(second.x - first.x, second.y - first.y) <= DoubleTapSlop * dpr;
}

const baseOf = (zoom, dpr) => Math.log(zoom * dpr * ZoomStep) / Math.log(ZoomStep);
const zoomOf = (base, dpr) => Math.pow(ZoomStep, base) / ZoomStep / dpr;

export function createCamera() {
  // The camera once moved: the map view's center, its zoom and the zoom's step count (the client's _viewZoomBase)
  let state = null;
  // Takes over the layout's fit on the first move; none for a window with no width (a collapsed frame)
  const from = (fit, width, dpr) => {
    if (state) return state;
    if (!(width > 0) || !fit) return null;
    const zoom = fit.size[0] / width;
    return (state = { center: [...fit.center], zoom, base: baseOf(zoom, dpr) });
  };
  return {
    get moved() {
      return state !== null;
    },
    // Back to the fit (a window that changed its size, Home, a phone's double tap)
    reset() {
      state = null;
    },
    // The map view for a window: the layout's fit until the camera moved
    mapView(fit, width, height) {
      if (!state) return fit;
      return { center: [...state.center], size: [roundEven(width * state.zoom), roundEven(height * state.zoom)] };
    },
    // Wheel notches (up positive): each zooms in by a step, never closer than the client's limit
    zoom(notches, fit, width, dpr = 1) {
      const s = from(fit, width, dpr);
      if (!s || !Number.isFinite(notches)) return;
      s.base = Math.max(0.001, s.base - notches);
      s.zoom = zoomOf(s.base, dpr);
    },
    // A drag by device pixels: the board follows the pointer
    drag(dx, dy, fit, width, dpr = 1) {
      const s = from(fit, width, dpr);
      if (!s) return;
      s.center = [s.center[0] - dx * s.zoom, s.center[1] - dy * s.zoom];
    },
    // W, A, S, D held for some seconds: a direction (x and y of -1, 0 or 1) at 300 pixels a second
    move(direction, seconds, fit, width, dpr = 1) {
      const s = from(fit, width, dpr);
      if (!s) return;
      const step = seconds * MoveSpeed * s.zoom;
      s.center = [s.center[0] + direction.x * step, s.center[1] + direction.y * step];
    },
    // Two fingers: the board point under their middle before stays under it after, scaled by how far they spread
    pinch(scale, before, after, display, fit, dpr = 1) {
      const [width, height] = display;
      // Two fingers on one spot spread nothing
      if (!(scale > 0) || !Number.isFinite(scale)) return;
      const s = from(fit, width, dpr);
      if (!s) return;
      const point = [s.center[0] + (before.x - width / 2) * s.zoom, s.center[1] + (before.y - height / 2) * s.zoom];
      s.base = Math.max(0.001, s.base - Math.log(scale) / Math.log(ZoomStep));
      s.zoom = zoomOf(s.base, dpr);
      s.center = [point[0] - (after.x - width / 2) * s.zoom, point[1] - (after.y - height / 2) * s.zoom];
    },
  };
}

// The direction W, A, S and D point in while held (keys by their lower-case name)
export function moveDirection(held) {
  return { x: (held.has("d") ? 1 : 0) - (held.has("a") ? 1 : 0), y: (held.has("s") ? 1 : 0) - (held.has("w") ? 1 : 0) };
}
