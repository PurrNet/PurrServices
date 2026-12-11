using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;

namespace PurrNet.Services
{
    /// <summary>
    /// What to show the player while they sign in in their browser: the page that opened
    /// (<see cref="url"/>, in case it did not) and the code the player types into that page. Show the
    /// code big: the page never shows it, so a link sent by someone else cannot be finished without the
    /// game. Five wrong codes end the request and the player starts again from the game.
    /// </summary>
    [Serializable]
    public sealed class BrowserSignInPrompt
    {
        public string url;
        public string userCode;
        /// <summary>ISO 8601, UTC. After this the player has to start again (about 10 minutes).</summary>
        public string expiresAt;
    }

    /// <summary>
    /// Sign-in through a web page, for a project's own sign-in services (Google, Apple, your studio's
    /// accounts: any OpenID Connect provider set up on the project's Player sign-in page). The game never handles
    /// a token: it opens the page, shows a code, and waits. Works wherever a browser can be opened,
    /// on desktop, mobile, consoles with a browser, and the web. Used by
    /// <see cref="AuthService.SignInWithBrowserAsync"/> and <see cref="PlayerLinksService.LinkWithBrowserAsync"/>.
    /// </summary>
    internal static class BrowserSignIn
    {
        /// <summary>Steam's web login: works without the project's Steam App ID or key, and gives the same player as a Steam ticket.</summary>
        internal const string SteamProvider = SignInProviders.Steam;
        internal const string StartPath = "/api/lobby/auth/browser";
        internal const string PollPath = "/api/lobby/auth/browser/poll";

        [Serializable]
        struct StartRequest
        {
            public string provider;
            public string mode;
        }

        [Serializable]
        struct StartResponse
        {
            public string url;
            public string userCode;
            public string pollToken;
            public int pollIntervalSeconds;
            public string expiresAt;
        }

        [Serializable]
        struct PollRequest
        {
            public string pollToken;
        }

        [Serializable]
        internal struct PollResponse
        {
            [JsonProperty("status")] public string status;
            [JsonProperty("error")] public string error;
            [JsonProperty("sessionToken")] public string sessionToken;
            [JsonProperty("playerId")] public string playerId;
            [JsonProperty("displayName")] public string displayName;
            [JsonProperty("provider")] public string provider;
            [JsonProperty("expiresAt")] public string expiresAt;
            [JsonProperty("linked")] public bool linked;
            [JsonProperty("links")] public PlayerLink[] links;
        }

        /// <summary>
        /// Starts a sign-in ("signIn") or a link ("link"), opens the page, reports the prompt and polls
        /// until the player is done. The result is the final poll answer: "signed_in", "linked",
        /// "failed" (with error), "expired", or a failed request.
        /// </summary>
        internal static async Task<HttpResult<PollResponse>> RunAsync(
            ServiceHttp http,
            string providerName,
            string mode,
            Action<BrowserSignInPrompt> onPrompt,
            bool openBrowser,
            CancellationToken cancellationToken)
        {
            // "steam" is Steam's own web login (no setup on the project) and "patreon" Patreon's page (the
            // project's Patreon client); any other name is one of the project's own OpenID services
            // ("google" -> "oidc:google"; a service of its own really named "patreon" is "oidc:patreon").
            var provider = providerName == SteamProvider || providerName == SignInProviders.Patreon
                ? providerName
                : SignInProviders.OpenId(providerName);
            var started = await http.PostAsync<StartResponse>(StartPath,
                new StartRequest { provider = provider, mode = mode }, cancellationToken);
            if (!started.success)
                return Fail(started.error, started.statusCode, started.errorCode);

            var prompt = new BrowserSignInPrompt
            {
                url = started.data.url,
                userCode = started.data.userCode,
                expiresAt = started.data.expiresAt
            };
            onPrompt?.Invoke(prompt);
            if (openBrowser) Application.OpenURL(prompt.url);

            var interval = TimeSpan.FromSeconds(Math.Clamp(started.data.pollIntervalSeconds, 1, 10));
            var deadline = DateTime.UtcNow.AddMinutes(11);
            var poll = new PollRequest { pollToken = started.data.pollToken };
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(interval, cancellationToken);
                var answer = await http.PostAsync<PollResponse>(PollPath, poll, cancellationToken);
                if (!answer.success)
                {
                    // A busy server or a dropped connection: keep waiting; anything else ends it.
                    if (answer.statusCode == 0 || answer.statusCode == 429 || answer.statusCode >= 500) continue;
                    return Fail(answer.error, answer.statusCode, answer.errorCode);
                }
                if (answer.data.status == "pending") continue;
                if (answer.data.status == "failed")
                    return Fail(answer.data.error ?? "Sign-in failed", 400, "browser_sign_in_failed", answer.data);
                if (answer.data.status == "expired")
                    return Fail("The sign-in expired. Start again.", 410, "browser_sign_in_expired", answer.data);
                return answer;
            }
            return Fail("The sign-in expired. Start again.", 410, "browser_sign_in_expired");
        }

        static HttpResult<PollResponse> Fail(string error, int status, string code, PollResponse data = default) =>
            new HttpResult<PollResponse> { success = false, error = error, statusCode = status, errorCode = code, data = data };
    }

    public partial class AuthService
    {
        /// <summary>
        /// Signs the player in with one of the project's own sign-in services through their browser:
        /// opens the sign-in page, gives you a code to show (<paramref name="onPrompt"/>), and returns
        /// once the player has signed in there (or cancelled, or let it expire). The same
        /// <see cref="AuthResult"/> as every other sign-in. <paramref name="providerName"/> is the name
        /// on the project's Player sign-in page ("google"), "steam" for Steam's own login page (the same player
        /// as a Steam ticket, nothing to set up), or "patreon" (<see cref="SignInProviders.Patreon"/>) for
        /// Patreon with the project's Patreon client. Cancel <paramref name="cancellationToken"/> to stop waiting.
        /// </summary>
        public async Task<AuthResult> SignInWithBrowserAsync(
            string providerName,
            Action<BrowserSignInPrompt> onPrompt = null,
            CancellationToken cancellationToken = default,
            bool openBrowser = true)
        {
            var changes = _sessionChanges;
            var result = await BrowserSignIn.RunAsync(_http, providerName, "signIn", onPrompt, openBrowser, cancellationToken);
            if (!result.success || result.data.status != "signed_in")
                return result.success
                    ? new AuthResult { success = false, error = "The browser sign-in ended without signing in (cancelled or expired): start it again." }
                    : AuthResult.Failed(result);
            if (changes != _sessionChanges)
                return new AuthResult { success = false, error = SessionChangedError };

            ApplySession(result.data.sessionToken, result.data.playerId, result.data.displayName, result.data.expiresAt);
            return new AuthResult { success = true, playerId = _playerId, displayName = _displayName };
        }
    }

    public sealed partial class PlayerLinksService
    {
        /// <summary>
        /// Adds one of the project's own sign-in services (Google, ...) to the signed-in player's account
        /// through their browser, the same way as <see cref="AuthService.SignInWithBrowserAsync"/>.
        /// Afterwards the player can sign in with it anywhere and reach this same account.
        /// </summary>
        public async Task<HttpResult<PlayerLinks>> LinkWithBrowserAsync(
            string providerName,
            Action<BrowserSignInPrompt> onPrompt = null,
            CancellationToken cancellationToken = default,
            bool openBrowser = true)
        {
            var result = await BrowserSignIn.RunAsync(_http, providerName, "link", onPrompt, openBrowser, cancellationToken);
            if (!result.success || result.data.status != "linked")
            {
                return new HttpResult<PlayerLinks>
                {
                    success = false,
                    error = result.error ?? "Linking failed",
                    statusCode = result.statusCode,
                    errorCode = result.errorCode
                };
            }
            return new HttpResult<PlayerLinks>
            {
                success = true,
                statusCode = 200,
                data = new PlayerLinks { linked = result.data.linked, links = result.data.links ?? Array.Empty<PlayerLink>() }
            };
        }
    }
}
