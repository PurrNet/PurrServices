using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// Signs players in from a trusted game server or a studio's own backend, by an id of the studio's own accounts
    /// (like PlayFab's server custom id). The server then hands the session token to the game, which adopts it with
    /// <see cref="AuthService.UseSessionAsync"/>. Construct it only on a server, with the project's secret key supplied at
    /// runtime: never ship a secret key in a game client.
    /// </summary>
    /// <remarks>
    /// Requires "Your game server" to be switched on on the project's Player sign-in page. The player id is
    /// <c>server:&lt;hash of the id&gt;</c>: the same id is the same player every time, and this can never sign in a
    /// player of another sign-in method. Limits: <see cref="MaxCustomIdLength"/> characters from <see cref="CustomIdCharacters"/>.
    /// </remarks>
    public sealed class ServerSignInClient
    {
        const string SignInPath = "/api/lobby/auth/server";
        /// <summary>The longest id the server accepts.</summary>
        public const int MaxCustomIdLength = 128;
        /// <summary>The characters an id may use, besides letters and digits.</summary>
        public const string CustomIdCharacters = "letters, digits and _ . : @ + -";
        static readonly Regex CustomIdPattern = new Regex(@"^[A-Za-z0-9_.:@+-]{1,128}$", RegexOptions.CultureInvariant);

        readonly ServiceHttp _http;

        /// <summary>
        /// A client for the server at <paramref name="serverUrl"/>: a self-hosted one, or any other than the project's.
        /// For the project's own server, <see cref="ForProject"/> needs only the secret key.
        /// </summary>
        /// <param name="serverUrl">The PurrNet server URL (the same one <c>PurrServices</c> signs players in with).</param>
        /// <param name="secretApiKey">The project's secret key (<c>sk_...</c>).</param>
        /// <param name="scope">The environment scope the session is for.</param>
        public ServerSignInClient(string serverUrl, string secretApiKey, string scope = PurrServicesSettings.DefaultBuildScope)
            : this(serverUrl, secretApiKey, scope, null)
        {
        }

        /// <summary>
        /// The usual way on a game server: only the project's secret key. The address is the project's server, the same
        /// one the game's <c>PurrServices</c> signs players in with (<see cref="PurrServicesSettings.serverUrl"/>), so a
        /// project pointed at its own server reaches it.
        /// </summary>
        /// <param name="secretApiKey">The project's secret key (<c>sk_...</c>), supplied at runtime.</param>
        /// <param name="scope">The environment scope the session is for.</param>
        /// <param name="transport">How requests reach the network; null for the default (see <see cref="ServiceHttp"/>).</param>
        public static ServerSignInClient ForProject(string secretApiKey, string scope = PurrServicesSettings.DefaultBuildScope, IServiceTransport transport = null) =>
            new ServerSignInClient(ServiceDefaults.projectServerUrl, secretApiKey, scope, transport);

        ServerSignInClient(string serverUrl, string secretApiKey, string scope, IServiceTransport transport)
        {
            if (!ServiceHttp.IsSecureUrl(serverUrl))
                throw new ArgumentException("An HTTPS server URL is required (plain HTTP is accepted only for this machine)", nameof(serverUrl));
            if (string.IsNullOrWhiteSpace(secretApiKey) || !secretApiKey.Trim().StartsWith("sk_", StringComparison.Ordinal))
                throw new ArgumentException("A project secret key is required to sign players in from a server", nameof(secretApiKey));
            if (string.IsNullOrWhiteSpace(scope)) throw new ArgumentException("Scope is required", nameof(scope));

            var url = serverUrl.Trim().TrimEnd('/');
            var key = secretApiKey.Trim();
            var trimmedScope = scope.Trim();
            _http = new ServiceHttp(() => url, () => key, () => trimmedScope, () => PurrServicesSettings.DefaultLobbyCompatibility, () => null, () => null, transport)
            {
                requireSecureTransport = true
            };
        }

        /// <summary>Transport injection for tests and custom integrations.</summary>
        public ServerSignInClient(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        /// <summary>
        /// Signs in the player your server knows as <paramref name="customId"/> and returns their session (token, player id,
        /// expiry). Hand <c>sessionToken</c> to that player's game only. An id that breaks the limits is refused here,
        /// before anything is sent, with an error naming the limit.
        /// </summary>
        public Task<HttpResult<AuthResponse>> SignInPlayerAsync(string customId, string displayName = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(customId) || customId.Length > MaxCustomIdLength || !CustomIdPattern.IsMatch(customId))
            {
                return Task.FromResult(new HttpResult<AuthResponse>
                {
                    success = false,
                    error = $"customId must be 1-{MaxCustomIdLength} characters: {CustomIdCharacters}",
                    errorCode = "invalid_custom_id",
                });
            }
            var body = new Dictionary<string, string> { { "customId", customId } };
            if (!string.IsNullOrEmpty(displayName))
                body["displayName"] = displayName;
            return _http.PostAsync<AuthResponse>(SignInPath, body, cancellationToken);
        }
    }
}
