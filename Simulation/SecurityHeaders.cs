using Microsoft.AspNetCore.Http;

namespace Simulation
{
    /// <summary>
    /// The headers that tell a browser what the server's answers may do: where a page may load scripts, styles, fonts,
    /// pictures and sounds from and connect to (Content-Security-Policy), who may show it in a frame (frame-ancestors), that
    /// a file is what its type says (nosniff), what a link to elsewhere tells that site (Referrer-Policy), and over HTTPS that
    /// the browser comes back over HTTPS only (Strict-Transport-Security). Every answer gets the strict ones first: nothing
    /// to run, framed by nobody. The game's page and the admins' page then get their own (WebPage).
    /// </summary>
    internal static class SecurityHeaders
    {
        /// <summary>
        /// The game's page: scripts, fonts, pictures and sounds from this server only, styles also inline (the page makes
        /// style elements of its own), connections to this server (its WebSockets too), no plugins, no base URL or form
        /// target elsewhere. Framed by itself and by Discord, whose activity shows the page in a frame of discord.com (its
        /// web and desktop apps, also ptb and canary) under the app's discordsays.com address
        /// </summary>
        public const string Page = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self'; font-src 'self'; "
            + "media-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; "
            + "frame-ancestors 'self' https://discord.com https://*.discord.com https://*.discordsays.com";

        /// <summary>
        /// The admins' page: the same, framed by nobody
        /// </summary>
        public const string Admin = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self'; font-src 'self'; "
            + "media-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

        /// <summary>
        /// Everything else (the API's answers, the scripts and pictures themselves): opened on its own, nothing in it runs
        /// or loads, and nobody frames it
        /// </summary>
        public const string Other = "default-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        /// <summary>
        /// A year, without the subdomains or the preload list: only this host, and only once it was reached over HTTPS
        /// </summary>
        public const string StrictTransport = "max-age=31536000";

        /// <summary>
        /// The headers of every answer, set before it is made
        /// </summary>
        public static void Apply(HttpContext context)
        {
            IHeaderDictionary headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.ContentSecurityPolicy = Other;
            headers["Referrer-Policy"] = "no-referrer";
            // Over HTTP (a server on the LAN) a browser ignores it anyway, behind cloudflared the forwarded scheme says HTTPS
            if (context.Request.IsHttps) headers.StrictTransportSecurity = StrictTransport;
        }

        /// <summary>
        /// The game's page or the admins' instead: the admins' page sends no address along on its links and can't be
        /// framed even by old browsers, the game's page sends only its origin to other sites (never a room's code in its
        /// path)
        /// </summary>
        public static void ForPage(HttpContext context, bool admin)
        {
            IHeaderDictionary headers = context.Response.Headers;
            headers.ContentSecurityPolicy = admin ? Admin : Page;
            headers["Referrer-Policy"] = admin ? "no-referrer" : "strict-origin-when-cross-origin";
            if (admin) headers.XFrameOptions = "DENY";
        }
    }
}
