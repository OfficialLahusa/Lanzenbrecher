// The Discord activity's side of signing in: Discord's Embedded App SDK (vendored as vendor/discord-sdk.js, see
// Web/package.json) started with the app's ID, the user asked once for their name (the identify scope), and the code Discord
// gives traded for a token by the server, which keeps the app's secret. The server then checks the user and the activity
// instance itself when the page joins the room, so nothing here is trusted. Every step has a time limit: Discord's frame
// answers the SDK's handshake only once, so a page that was reloaded would otherwise wait for good.

import { within } from "./roomlogic.js";

// The connection to Discord's frame, once per page
export async function connectDiscord(clientId) {
  let module;
  try {
    module = await import("../vendor/discord-sdk.js");
  } catch {
    throw new Error("This build of the page has no Discord SDK.");
  }
  // The SDK passes the console on to Discord's own by default: not here
  const sdk = new module.DiscordSDK(clientId, { disableConsoleLogOverride: true });
  await within(sdk.ready(), 15000, "the handshake");
  return sdk;
}

// The user's sign-in over that connection: their token and the activity instance, and what a link that launched the
// activity carried (customId, a game's code, see discordLink). The authorization may ask the user once, so it gets longer
export async function signInWithDiscord(clientId, sdk) {
  const { code } = await within(
    sdk.commands.authorize({ client_id: clientId, response_type: "code", state: "", prompt: "none", scope: ["identify"] }),
    120000, "the authorization");
  const response = await within(fetch("/.proxy/api/discord/token", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ code }),
  }), 20000, "the sign-in at the game server");
  const data = await response.json().catch(() => ({}));
  if (!response.ok || !data.access_token) throw new Error(data.error ?? "Discord didn't accept the sign-in.");
  await within(sdk.commands.authenticate({ access_token: data.access_token }), 15000, "the authentication");
  return { accessToken: data.access_token, instanceId: sdk.instanceId, customId: sdk.customId ?? null };
}

// Discord's share dialog with a link to the game (custom_id = its code): whoever clicks it lands in this game, from any
// channel or direct message. Where Discord can't share links, its invite dialog to this channel's activity instead (only
// in a server's channel). Returns whether either opened
export async function shareGame(sdk, code) {
  if (!sdk) return false;
  try {
    await sdk.commands.shareLink({ message: `Join my game of Lanzenbrecher (code ${code})`, custom_id: code });
    return true;
  } catch {
    if (!sdk.guildId) return false;
    try {
      await sdk.commands.openInviteDialog();
      return true;
    } catch {
      return false;
    }
  }
}
