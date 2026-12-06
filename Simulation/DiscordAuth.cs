using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Simulation
{
    /// <summary>
    /// A Discord user as the server knows them: the ID, and the display name (or the user name without one)
    /// </summary>
    public sealed record DiscordUser(string Id, string Name);

    /// <summary>
    /// Signing in through Discord for the activity, on the server's side: the code the page got from Discord (the Embedded
    /// App SDK's authorize) traded for the user's token with the app's secret, the user read with that token, and the
    /// activity instance checked with the bot's token, so the server trusts nothing the page says about who and where its
    /// user is. Values that can't be Discord's are never sent, and every call gives up after a timeout. The tokens are
    /// neither logged nor kept.
    /// </summary>
    public sealed partial class DiscordAuth(DiscordConfig config, HttpClient http, TimeSpan? timeout = null)
    {
        private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

        [GeneratedRegex("^[A-Za-z0-9_-]{1,100}$")]
        private static partial Regex CodeOrInstance();

        [GeneratedRegex("^[A-Za-z0-9._~+/=-]{1,200}$")]
        private static partial Regex AccessToken();

        [GeneratedRegex("^[0-9]{1,20}$")]
        private static partial Regex Snowflake();

        /// <summary>
        /// The user's access token for the code, or null if Discord refuses it (or doesn't answer)
        /// </summary>
        public async Task<string?> ExchangeCodeAsync(string code, CancellationToken cancellation)
        {
            if (!CodeOrInstance().IsMatch(code)) return null;
            using HttpRequestMessage request = new(HttpMethod.Post, $"{config.ApiBase}/oauth2/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = config.ClientId,
                    ["client_secret"] = config.ClientSecret,
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                }),
            };
            JsonObject? answer = await SendAsync(request, cancellation);
            return answer?["access_token"] is JsonValue token && token.TryGetValue(out string? text) && AccessToken().IsMatch(text) ? text : null;
        }

        /// <summary>
        /// The user the token belongs to, or null
        /// </summary>
        public async Task<DiscordUser?> GetUserAsync(string accessToken, CancellationToken cancellation)
        {
            if (!AccessToken().IsMatch(accessToken)) return null;
            using HttpRequestMessage request = new(HttpMethod.Get, $"{config.ApiBase}/users/@me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            JsonObject? answer = await SendAsync(request, cancellation);
            string? id = Text(answer?["id"]);
            string? name = Text(answer?["global_name"]) is { Length: > 0 } global ? global : Text(answer?["username"]);
            return id != null && Snowflake().IsMatch(id) && !string.IsNullOrEmpty(name) ? new DiscordUser(id, name) : null;
        }

        /// <summary>
        /// Whether Discord lists the user in the app's activity instance
        /// </summary>
        public async Task<bool> IsInInstanceAsync(string instanceId, string userId, CancellationToken cancellation)
        {
            if (!CodeOrInstance().IsMatch(instanceId) || !Snowflake().IsMatch(userId)) return false;
            using HttpRequestMessage request = new(HttpMethod.Get, $"{config.ApiBase}/applications/{config.ClientId}/activity-instances/{instanceId}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bot", config.BotToken);
            JsonObject? answer = await SendAsync(request, cancellation);
            return answer?["instance_id"] is JsonValue instance && instance.TryGetValue(out string? id) && id == instanceId
                && answer["users"] is JsonArray users && users.Any(u => Text(u) == userId);
        }

        private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

        // The answer of a request that succeeded, or null for anything else: an error status, no JSON object, no answer in time
        private async Task<JsonObject?> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(_timeout);
            try
            {
                using HttpResponseMessage response = await http.SendAsync(request, timeout.Token);
                if (!response.IsSuccessStatusCode) return null;
                return JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token)) as JsonObject;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }
}
