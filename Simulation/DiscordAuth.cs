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
    /// user is. Values that can't be Discord's are never sent, and every call gives up after a timeout. Discord is asked
    /// only so often (a few calls at once, a cap per minute, nothing before its retry time after a 429): Discord bans an
    /// address from its API for an hour after many refused calls, which a script with made-up tokens could bring about.
    /// The tokens are neither logged nor kept.
    /// </summary>
    public sealed partial class DiscordAuth(DiscordConfig config, HttpClient http, TimeSpan? timeout = null, int callsPerMinute = 120)
    {
        private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);
        private readonly SemaphoreSlim _concurrent = new(4, 4);
        // When the calls of the last minute went out, and when Discord said to come back
        private readonly Queue<DateTime> _recent = new();
        private DateTime _retryAt = DateTime.MinValue;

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

        private static double? RetrySeconds(string text)
        {
            try
            {
                return JsonNode.Parse(text) is JsonObject limit && limit["retry_after"] is JsonValue retry && retry.TryGetValue(out double s) ? s : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        // Whether a call may go out now: not before Discord's retry time, and not more than the cap in the last minute
        private bool MayCall()
        {
            lock (_recent)
            {
                DateTime now = DateTime.UtcNow;
                if (now < _retryAt) return false;
                while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromMinutes(1)) _recent.Dequeue();
                if (_recent.Count >= callsPerMinute) return false;
                _recent.Enqueue(now);
                return true;
            }
        }

        // The answer of a request that succeeded, or null for anything else: an error status, no JSON object, no answer in
        // time, no call allowed now
        private async Task<JsonObject?> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            if (!MayCall()) return null;
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(_timeout);
            bool entered = false;
            try
            {
                entered = await _concurrent.WaitAsync(_timeout, timeout.Token);
                if (!entered) return null;
                using HttpResponseMessage response = await http.SendAsync(request, timeout.Token);
                string text = await response.Content.ReadAsStringAsync(timeout.Token);
                if ((int)response.StatusCode == 429)
                {
                    // Discord's retry time, from the answer or else its header (a second without either)
                    double seconds = RetrySeconds(text) ?? response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 1;
                    lock (_recent) _retryAt = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Clamp(seconds, 0.1, 3600));
                    return null;
                }
                if (!response.IsSuccessStatusCode) return null;
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            {
                return null;
            }
            finally
            {
                if (entered) _concurrent.Release();
            }
        }
    }
}
