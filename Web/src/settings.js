// The page's settings, kept in the browser as the client keeps its settings.json: sound effects, their volume, the flying
// cards and whether a room's code is hidden (ClientSettings: Sounds, Volume, Particles, HideCode). A missing, broken or partial entry falls back to the defaults.

export const SettingsKey = "lanzenbrecher.settings";
export const Defaults = Object.freeze({ sounds: true, volume: 1, flying: true, hideCode: false });

export function loadSettings(storage) {
  let stored = {};
  try {
    stored = JSON.parse(storage?.getItem(SettingsKey) ?? "{}") ?? {};
  } catch {
    stored = {};
  }
  const flag = (value, fallback) => (typeof value === "boolean" ? value : fallback);
  const volume = typeof stored.volume === "number" && Number.isFinite(stored.volume) ? Math.max(0, Math.min(1, stored.volume)) : Defaults.volume;
  return { sounds: flag(stored.sounds, Defaults.sounds), volume, flying: flag(stored.flying, Defaults.flying), hideCode: flag(stored.hideCode, Defaults.hideCode) };
}

// Kept at once; a browser that refuses to store them (private windows, full storage) keeps them for this page only
export function saveSettings(storage, settings) {
  try {
    storage?.setItem(SettingsKey, JSON.stringify({ sounds: settings.sounds, volume: settings.volume, flying: settings.flying, hideCode: settings.hideCode }));
    return true;
  } catch {
    return false;
  }
}
