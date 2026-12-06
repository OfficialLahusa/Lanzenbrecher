using Simulation;
using System.Net;
using System.Net.Http;
using System.Text;

namespace Tests
{
    /// <summary>
    /// The server's side of signing in through Discord (DiscordAuth) against a fake Discord: the code traded for a token with
    /// the app's secret, the user read with that token, and the activity instance checked with the bot's token, each request
    /// as Discord's documentation asks for it, and refused when Discord says no or the values can't be Discord's
    /// </summary>
    public class DiscordAuthTests
    {
        private static readonly DiscordConfig Config = new()
        {
            ClientId = "1234567890",
            ClientSecret = "app-secret",
            BotToken = "bot-token",
            ApiBase = "https://discord.test/api",
        };

        /// <summary>
        /// Answers each request from a table by method and path, and keeps the requests with their bodies
        /// </summary>
        internal sealed class FakeDiscord : HttpMessageHandler
        {
            public readonly List<(HttpRequestMessage request, string body)> Requests = [];
            public readonly Dictionary<string, (HttpStatusCode status, string body)> Answers = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
                lock (Requests) Requests.Add((request, body));
                string key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
                (HttpStatusCode status, string answer) = Answers.TryGetValue(key, out var found) ? found : (HttpStatusCode.NotFound, """{"message": "404: Not Found", "code": 0}""");
                return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            }
        }

        private static (DiscordAuth auth, FakeDiscord fake) NewAuth()
        {
            FakeDiscord fake = new();
            return (new DiscordAuth(Config, new HttpClient(fake)), fake);
        }

        [Fact]
        public async Task TheCodeIsTradedForATokenWithTheAppsSecret()
        {
            (DiscordAuth auth, FakeDiscord fake) = NewAuth();
            fake.Answers["POST /api/oauth2/token"] = (HttpStatusCode.OK, """{"access_token": "user-token", "token_type": "Bearer", "expires_in": 604800, "scope": "identify"}""");

            Assert.Equal("user-token", await auth.ExchangeCodeAsync("abcDEF123", CancellationToken.None));
            (HttpRequestMessage request, string body) = Assert.Single(fake.Requests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://discord.test/api/oauth2/token", request.RequestUri!.ToString());
            Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.MediaType);
            Dictionary<string, string> form = body.Split('&').Select(p => p.Split('=')).ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));
            Assert.Equal(new Dictionary<string, string>
            {
                ["client_id"] = "1234567890",
                ["client_secret"] = "app-secret",
                ["grant_type"] = "authorization_code",
                ["code"] = "abcDEF123",
            }, form);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest, """{"error": "invalid_grant"}""")]
        [InlineData(HttpStatusCode.OK, """{"token_type": "Bearer"}""")]
        [InlineData(HttpStatusCode.OK, """{"access_token": 7}""")]
        [InlineData(HttpStatusCode.OK, "not json")]
        [InlineData(HttpStatusCode.TooManyRequests, """{"retry_after": 2.5}""")]
        public async Task ACodeDiscordRefusesBringsNoToken(HttpStatusCode status, string answer)
        {
            (DiscordAuth auth, FakeDiscord fake) = NewAuth();
            fake.Answers["POST /api/oauth2/token"] = (status, answer);
            Assert.Null(await auth.ExchangeCodeAsync("abc", CancellationToken.None));
        }

        [Theory]
        [InlineData("")]
        [InlineData("abc&client_secret=x")]
        [InlineData("abc def")]
        public async Task ACodeThatCantBeDiscordsIsNotSent(string code)
        {
            (DiscordAuth auth, FakeDiscord fake) = NewAuth();
            Assert.Null(await auth.ExchangeCodeAsync(code, CancellationToken.None));
            Assert.Null(await auth.ExchangeCodeAsync(new string('a', 200), CancellationToken.None));
            Assert.Empty(fake.Requests);
        }

        [Fact]
        public async Task TheUserIsReadWithTheirTokenAndNamedByTheirDisplayName()
        {
            (DiscordAuth auth, FakeDiscord fake) = NewAuth();
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "80351110224678912", "username": "nelly", "global_name": "Nelly", "avatar": null}""");
            Assert.Equal(new DiscordUser("80351110224678912", "Nelly"), await auth.GetUserAsync("user-token", CancellationToken.None));
            HttpRequestMessage request = Assert.Single(fake.Requests).request;
            Assert.Equal("https://discord.test/api/users/@me", request.RequestUri!.ToString());
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("user-token", request.Headers.Authorization.Parameter);

            // Without a display name, the user name
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "80351110224678912", "username": "nelly", "global_name": null}""");
            Assert.Equal(new DiscordUser("80351110224678912", "nelly"), await auth.GetUserAsync("user-token", CancellationToken.None));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, """{"message": "401: Unauthorized", "code": 0}""")]
        [InlineData(HttpStatusCode.OK, """{"username": "nelly"}""")]
        [InlineData(HttpStatusCode.OK, """{"id": "12a", "username": "nelly"}""")]
        [InlineData(HttpStatusCode.OK, """{"id": "123"}""")]
        public async Task AUserDiscordDoesntConfirmIsNobody(HttpStatusCode status, string answer)
        {
            (DiscordAuth auth, FakeDiscord fake) = NewAuth();
            fake.Answers["GET /api/users/@me"] = (status, answer);
            Assert.Null(await auth.GetUserAsync("user-token", CancellationToken.None));
            // A token that can't be one isn't sent
            Assert.Null(await auth.GetUserAsync("user token\r\nX-Evil: 1", CancellationToken.None));
            Assert.Single(fake.Requests);
        }

        [Fact]
        public async Task TheInstanceIsCheckedWithTheBotsTokenAndListsItsUsers()
        {
            (DiscordAuth auth, FakeDiscord fake) = NewAuth();
            fake.Answers["GET /api/applications/1234567890/activity-instances/i-1172839-gc-912-445"] = (HttpStatusCode.OK, """
                {"application_id": "1234567890", "instance_id": "i-1172839-gc-912-445", "launch_id": "1",
                 "location": {"id": "gc-912-445", "kind": "gc", "channel_id": "445", "guild_id": "912"},
                 "users": ["80351110224678912", "41771983423143937"]}
                """);
            Assert.True(await auth.IsInInstanceAsync("i-1172839-gc-912-445", "41771983423143937", CancellationToken.None));
            Assert.False(await auth.IsInInstanceAsync("i-1172839-gc-912-445", "99999999999999999", CancellationToken.None));
            HttpRequestMessage request = fake.Requests[0].request;
            Assert.Equal("Bot", request.Headers.Authorization!.Scheme);
            Assert.Equal("bot-token", request.Headers.Authorization.Parameter);

            // An answer about another instance than the one asked for is no answer for it
            fake.Answers["GET /api/applications/1234567890/activity-instances/i-5"] = (HttpStatusCode.OK,
                """{"application_id": "1234567890", "instance_id": "i-6", "users": ["41771983423143937"]}""");
            Assert.False(await auth.IsInInstanceAsync("i-5", "41771983423143937", CancellationToken.None));
            // An instance Discord doesn't know, and IDs that could leave the path, are no instance
            Assert.False(await auth.IsInInstanceAsync("i-404", "41771983423143937", CancellationToken.None));
            int sent = fake.Requests.Count;
            Assert.False(await auth.IsInInstanceAsync("../../users/@me", "41771983423143937", CancellationToken.None));
            Assert.False(await auth.IsInInstanceAsync("i-1?x=1", "41771983423143937", CancellationToken.None));
            Assert.False(await auth.IsInInstanceAsync("", "41771983423143937", CancellationToken.None));
            Assert.Equal(sent, fake.Requests.Count);
        }

        [Fact]
        public async Task ADiscordThatDoesntAnswerInTimeSignsNobodyIn()
        {
            HangingHandler handler = new();
            DiscordAuth auth = new(Config, new HttpClient(handler), TimeSpan.FromMilliseconds(200));
            DateTime start = DateTime.UtcNow;
            Assert.Null(await auth.GetUserAsync("user-token", CancellationToken.None));
            Assert.Null(await auth.ExchangeCodeAsync("abc", CancellationToken.None));
            Assert.False(await auth.IsInInstanceAsync("i-1", "1", CancellationToken.None));
            Assert.True(DateTime.UtcNow - start < TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task AnErrorFromDiscordIsNeverReadAsAnAnswer()
        {
            // Error statuses whose bodies would pass as answers: still no token, no user, no instance
            (DiscordAuth auth, FakeDiscord fake) = NewAuth();
            fake.Answers["POST /api/oauth2/token"] = (HttpStatusCode.BadRequest, """{"access_token": "user-token"}""");
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.Unauthorized, """{"id": "1", "username": "a"}""");
            fake.Answers["GET /api/applications/1234567890/activity-instances/i-1"] = (HttpStatusCode.Forbidden,
                """{"application_id": "1234567890", "instance_id": "i-1", "users": ["1"]}""");
            Assert.Null(await auth.ExchangeCodeAsync("abc", CancellationToken.None));
            Assert.Null(await auth.GetUserAsync("user-token", CancellationToken.None));
            Assert.False(await auth.IsInInstanceAsync("i-1", "1", CancellationToken.None));
            Assert.Equal(3, fake.Requests.Count);
        }

        [Fact]
        public async Task DiscordIsAskedOnlySoOftenAndNotBeforeItsRetryTime()
        {
            // At most three calls a minute here: the fourth doesn't reach Discord (scripts with made-up tokens would otherwise
            // get the server's address banned from Discord's API)
            FakeDiscord fake = new();
            fake.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "1", "username": "a"}""");
            DiscordAuth auth = new(Config, new HttpClient(fake), callsPerMinute: 3);
            for (int i = 0; i < 3; i++) Assert.NotNull(await auth.GetUserAsync("user-token", CancellationToken.None));
            Assert.Null(await auth.GetUserAsync("user-token", CancellationToken.None));
            Assert.Equal(3, fake.Requests.Count);

            // Discord's 429: nothing more until its retry time has passed
            FakeDiscord busy = new();
            busy.Answers["GET /api/users/@me"] = (HttpStatusCode.TooManyRequests, """{"message": "You are being rate limited.", "retry_after": 0.4, "global": false}""");
            DiscordAuth limited = new(Config, new HttpClient(busy));
            Assert.Null(await limited.GetUserAsync("user-token", CancellationToken.None));
            busy.Answers["GET /api/users/@me"] = (HttpStatusCode.OK, """{"id": "1", "username": "a"}""");
            Assert.Null(await limited.GetUserAsync("user-token", CancellationToken.None));
            Assert.Single(busy.Requests);
            await Task.Delay(500);
            Assert.NotNull(await limited.GetUserAsync("user-token", CancellationToken.None));
            Assert.Equal(2, busy.Requests.Count);
        }

        private sealed class HangingHandler : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException();
            }
        }
    }
}
