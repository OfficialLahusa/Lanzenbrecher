// The moves' sounds, as the C# client plays them (GameScreen.PlaySoundForAction): the dice for a roll, the placing for a
// piece or the robber, each at its share of the volume (the client's 50 and 40 of 100) and not started again while it
// still plays. Browsers play nothing before the person used the page, so a sound before the first click is skipped.

export const Volumes = { dice: 0.5, place: 0.4 };

// The page's sounds from a folder (sounds/, or Discord's proxy of it); Audio is the browser's, or a stand-in in tests
export function createSounds(base, AudioType = globalThis.Audio) {
  const sounds = {};
  for (const name of Object.keys(Volumes)) {
    if (!AudioType) continue;
    const audio = new AudioType(`${base}/${name}.wav`);
    audio.preload = "auto";
    sounds[name] = audio;
  }
  return {
    // The menu's settings: sounds on or off, and the volume from 0 to 1
    enabled: true,
    volume: 1,
    play(name) {
      const audio = sounds[name];
      if (!audio || !this.enabled) return false;
      if (!audio.paused && !audio.ended) return false;
      audio.volume = Math.max(0, Math.min(1, Volumes[name] * this.volume));
      audio.currentTime = 0;
      // Refused before the first click (or by a muted tab): nothing to do about it
      audio.play()?.catch?.(() => {});
      return true;
    },
  };
}
