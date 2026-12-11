using System;
using System.Collections.Generic;

namespace PurrNet.Services
{
    /// <summary>The provider names the server knows sign-in methods by. Player ids start with them.</summary>
    public static class SignInProviders
    {
        public const string Device = "system-uuid";
        public const string Password = "username-password";
        public const string Email = "email-password";
        public const string Steam = "steam";
        public const string GameCenter = "game-center";
        public const string GooglePlayGames = "google-play-games";
        public const string MetaQuest = "meta-quest";
        public const string Facebook = "facebook";
        public const string Discord = "discord";
        /// <summary>
        /// Patreon. Usually through the browser: <c>auth.SignInWithBrowserAsync(SignInProviders.Patreon)</c> or
        /// <c>links.LinkWithBrowserAsync(SignInProviders.Patreon)</c>; <see cref="SignIn.Patreon"/> when the game runs Patreon's page itself.
        /// </summary>
        public const string Patreon = "patreon";
        /// <summary>A project's own OpenID Connect services are <c>oidc:&lt;name&gt;</c>; see <see cref="OpenId"/>.</summary>
        public const string OpenIdPrefix = "oidc:";

        /// <summary>
        /// The provider of one of the project's OpenID Connect services, by the name it has on the Player sign-in page
        /// (<see cref="OpenIdProviders"/> has the names the dashboard suggests): <c>"google"</c> becomes <c>"oidc:google"</c>.
        /// </summary>
        public static string OpenId(string providerName)
        {
            if (string.IsNullOrWhiteSpace(providerName)) throw new ArgumentException("A provider name is required", nameof(providerName));
            return providerName.StartsWith(OpenIdPrefix, StringComparison.Ordinal) ? providerName : OpenIdPrefix + providerName;
        }
    }

    /// <summary>What a mailed code is for (<see cref="AuthService.RequestEmailCodeAsync"/>).</summary>
    public enum EmailCodePurpose
    {
        /// <summary>Creating an account (or linking the address) with <see cref="SignIn.NewEmail"/>.</summary>
        Register,
        /// <summary>Setting a new password with <see cref="AuthService.ResetPasswordAsync"/>.</summary>
        Reset,
    }

    /// <summary>
    /// The answer to a code request: the same whether or not a code was mailed, so it never says whether the address
    /// has an account. <c>expiresInSeconds</c> is how long a mailed code works.
    /// </summary>
    [Serializable]
    public class EmailCodeResponse
    {
        public bool accepted;
        public int expiresInSeconds;
    }

    /// <summary>A new password was set; every session of the account was signed out. Sign in with the new one.</summary>
    [Serializable]
    public class EmailResetResponse
    {
        public bool reset;
    }

    /// <summary>
    /// One way of proving who the player is: a provider and what it needs. Make one with the method for the provider
    /// (<see cref="Steam"/>, <see cref="GameCenter"/>, <see cref="OpenId"/>, ...) and pass it to
    /// <see cref="AuthService.SignInAsync"/> to sign in, or to <see cref="PlayerLinksService.LinkAsync(SignIn, System.Threading.CancellationToken)"/>
    /// to add it to the signed-in player's account. Each provider is defined here once, for both.
    /// </summary>
    /// <remarks>
    /// Missing fields are caught here: <see cref="Problem"/> says what is missing, and nothing is sent. Everything else
    /// (is the token real, is it for this game) only the server can answer. Browser sign-in, where the game holds no token
    /// at all, is <see cref="AuthService.SignInWithBrowserAsync"/>.
    /// </remarks>
    public readonly struct SignIn
    {
        readonly Dictionary<string, string> _credentials;
        readonly string _problem;

        /// <summary>The provider name, e.g. <c>steam</c> or <c>oidc:google</c>.</summary>
        public string Provider { get; }

        /// <summary>
        /// Null when this can be sent; otherwise what is missing, and nothing is sent. A <c>SignIn</c> not made with one
        /// of the methods below (<c>default</c>) has no provider and is never sent.
        /// </summary>
        public string Problem => _problem ?? (string.IsNullOrWhiteSpace(Provider) ? "A sign-in method is required" : null);

        SignIn(string provider, Dictionary<string, string> credentials, string problem)
        {
            Provider = provider;
            _credentials = credentials;
            _problem = problem;
        }

        /// <summary>The fields sent to the server, as a copy.</summary>
        internal Dictionary<string, string> Credentials => new Dictionary<string, string>(_credentials ?? new Dictionary<string, string>());

        static SignIn Make(string provider, string displayName, string problem, params (string key, string value)[] fields)
        {
            var credentials = new Dictionary<string, string>();
            foreach (var (key, value) in fields)
                credentials[key] = value;
            if (!string.IsNullOrEmpty(displayName))
                credentials["displayName"] = displayName;
            return new SignIn(provider, credentials, problem);
        }

        static string Missing(string value, string what) => string.IsNullOrEmpty(value) ? what + " is empty" : null;

        /// <summary>
        /// This device: the same <paramref name="deviceId"/> is the same player (e.g. <c>SystemInfo.deviceUniqueIdentifier</c>).
        /// Lost with the device: link another method (<see cref="NewPassword"/>, ...) so the player can come back.
        /// </summary>
        public static SignIn Device(string deviceId, string displayName = null) =>
            Make(SignInProviders.Device, displayName, Missing(deviceId, "Device id"), ("deviceId", deviceId));

        /// <summary>An existing username and password.</summary>
        public static SignIn Password(string username, string password) =>
            Make(SignInProviders.Password, null, Missing(username, "Username") ?? Missing(password, "Password"),
                ("username", username), ("password", password), ("mode", "login"));

        /// <summary>A new username and password: creates them (to sign in), or gives them to the signed-in account (to link).</summary>
        public static SignIn NewPassword(string username, string password, string displayName = null) =>
            Make(SignInProviders.Password, displayName, Missing(username, "Username") ?? Missing(password, "Password"),
                ("username", username), ("password", password), ("mode", "register"));

        /// <summary>An existing email address and password.</summary>
        public static SignIn Email(string email, string password) =>
            Make(SignInProviders.Email, null, Missing(email, "Email") ?? Missing(password, "Password"),
                ("email", email), ("password", password), ("mode", "login"));

        /// <summary>
        /// A new email address and password, proven with the code mailed by
        /// <see cref="AuthService.RequestEmailCodeAsync"/> (<see cref="EmailCodePurpose.Register"/>): creates them (to sign
        /// in), or gives them to the signed-in account (to link). A wrong or expired code, and an address that already has
        /// an account, are the same refusal (<c>email_code_invalid</c>): the mail tells the owner which it was.
        /// </summary>
        public static SignIn NewEmail(string email, string password, string code, string displayName = null) =>
            Make(SignInProviders.Email, displayName, Missing(email, "Email") ?? Missing(password, "Password") ?? Missing(code, "Code from the mail"),
                ("email", email), ("password", password), ("code", code), ("mode", "register"));

        /// <summary>
        /// A Steam Web API ticket (hex) for <see cref="AuthService.SteamTicketIdentity"/>. Steam names the player
        /// (<c>steam:&lt;steamid64&gt;</c>) and the persona name wins over <paramref name="displayName"/>. Needs the App ID and
        /// publisher Web API key on the Player sign-in page. With Steamworks.NET, <c>PurrSteamAuth.LoginAsync()</c> gets the ticket for you.
        /// </summary>
        public static SignIn Steam(string ticketHex, string displayName = null) =>
            Make(SignInProviders.Steam, displayName, Missing(ticketHex, "Steam ticket"), ("ticket", ticketHex));

        /// <summary>
        /// An ID token from one of the project's OpenID Connect services (Google, Apple, Microsoft, Epic, your own...), by
        /// the name it has on the Player sign-in page; <see cref="OpenIdProviders"/> has the names the dashboard suggests.
        /// </summary>
        public static SignIn OpenId(string providerName, string idToken, string displayName = null) =>
            Make(SignInProviders.OpenId(providerName), displayName, Missing(idToken, "ID token"), ("idToken", idToken));

        /// <summary>
        /// What Game Center's identity verification returned (see <see cref="GameCenterIdentity"/>), at most
        /// <see cref="GameCenterIdentity.MaxAgeMinutes"/> minutes old. Apple gives the server no name: pass the alias.
        /// </summary>
        public static SignIn GameCenter(GameCenterIdentity identity, string displayName = null)
        {
            var problem = identity.Problem();
            if (problem != null) return new SignIn(SignInProviders.GameCenter, null, problem);
            var credentials = identity.ToCredentials();
            if (!string.IsNullOrEmpty(displayName))
                credentials["displayName"] = displayName;
            return new SignIn(SignInProviders.GameCenter, credentials, null);
        }

        /// <summary>
        /// The single-use code from <c>PlayGamesPlatform.Instance.RequestServerSideAccess</c>, requested with the project's
        /// <b>web</b> client ID. Fetch a new one for every sign-in. The Play Games name wins over <paramref name="displayName"/>.
        /// </summary>
        public static SignIn GooglePlayGames(string serverAuthCode, string displayName = null) =>
            Make(SignInProviders.GooglePlayGames, displayName, Missing(serverAuthCode, "Play Games server auth code"), ("serverAuthCode", serverAuthCode));

        /// <summary>
        /// The Quest user id (<c>Users.GetLoggedInUser()</c>) and a nonce (<c>Users.GetUserProof()</c>), fetched right before.
        /// User id 0 means the app lacks the User ID feature from Meta's Data Use Checkup, and is refused here.
        /// Meta gives the server no name: pass the alias.
        /// </summary>
        public static SignIn MetaQuest(string userId, string nonce, string displayName = null) =>
            Make(SignInProviders.MetaQuest, displayName,
                userId == "0" ? "Quest user id is 0: the app needs the User ID feature from Data Use Checkup" : Missing(userId, "Quest user id") ?? Missing(nonce, "Quest nonce"),
                ("userId", userId), ("nonce", nonce));

        /// <summary>
        /// A Facebook Login user access token (<c>AccessToken.CurrentAccessToken.TokenString</c>). On iOS, Limited Login is
        /// <c>OpenId(OpenIdProviders.Facebook, ...)</c> instead: another provider, so another player unless linked.
        /// </summary>
        public static SignIn Facebook(string accessToken, string displayName = null) =>
            Make(SignInProviders.Facebook, displayName, Missing(accessToken, "Facebook access token"), ("accessToken", accessToken));

        /// <summary>A Discord OAuth2 access token with the <c>identify</c> scope, issued to the project's Discord application.</summary>
        public static SignIn Discord(string accessToken, string displayName = null) =>
            Make(SignInProviders.Discord, displayName, Missing(accessToken, "Discord access token"), ("accessToken", accessToken));

        /// <summary>
        /// An authorization code from Patreon's page (scope <c>identity</c>) and the redirect URI it was sent to, which must be
        /// registered on the project's Patreon client. The server redeems the code with the client secret, so a token is never
        /// sent. Most games use the browser instead, with nothing to host: <c>auth.SignInWithBrowserAsync(SignInProviders.Patreon)</c>.
        /// </summary>
        public static SignIn Patreon(string code, string redirectUri, string displayName = null) =>
            Make(SignInProviders.Patreon, displayName, Missing(code, "Patreon authorization code") ?? Missing(redirectUri, "Patreon redirect URI"),
                ("code", code), ("redirectUri", redirectUri));

        /// <summary>Any provider by name, with its fields as the server documents them. Prefer the methods above.</summary>
        public static SignIn Custom(string provider, Dictionary<string, string> credentials) =>
            new SignIn(provider, credentials != null ? new Dictionary<string, string>(credentials) : new Dictionary<string, string>(),
                string.IsNullOrWhiteSpace(provider) ? "A provider is required" : null);
    }
}
