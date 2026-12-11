using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// The sign-in methods of the signed-in player's account. Linking a second one (a username and
    /// password to a device account, Steam to a mobile account, your own identity service) lets the
    /// same player sign in on another device or platform, a web page included, and keep everything.
    ///
    /// The player id never changes: it stays the id of the sign-in the account was created with.
    /// A sign-in that already has an account of its own cannot be linked
    /// (<see cref="PlayerAuthErrors.IdentityInUse"/>): accounts are never merged.
    /// </summary>
    public interface IPlayerLinksClient
    {
        /// <summary>Every way into this account: the first sign-in, then the linked ones.</summary>
        Task<HttpResult<PlayerLinks>> GetAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Link another sign-in method, described the same way as for signing in: <c>SignIn.Steam(ticket)</c>,
        /// <c>SignIn.NewPassword(username, password)</c>, <c>SignIn.OpenId("google", idToken)</c>, ... It is proven to the
        /// provider as part of this call. A sign-in with a <see cref="SignIn.Problem"/> is refused here and nothing is sent.
        /// Browser linking, where the game holds no token, is <see cref="PlayerLinksService.LinkWithBrowserAsync"/>.
        /// </summary>
        Task<HttpResult<PlayerLinks>> LinkAsync(SignIn signIn, CancellationToken cancellationToken = default);

        /// <summary>Remove a linked sign-in method. The one the account was created with cannot be removed.</summary>
        Task<HttpResult<PlayerLinks>> UnlinkAsync(string identityId, CancellationToken cancellationToken = default);
    }

    public sealed partial class PlayerLinksService : IPlayerLinksClient
    {
        internal const string Path = "/api/lobby/auth/links";
        readonly ServiceHttp _http;

        public PlayerLinksService(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        public Task<HttpResult<PlayerLinks>> GetAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerLinks>(Path, cancellationToken);

        public Task<HttpResult<PlayerLinks>> LinkAsync(SignIn signIn, CancellationToken cancellationToken = default)
        {
            if (signIn.Problem != null)
                return Task.FromResult(new HttpResult<PlayerLinks> { success = false, error = signIn.Problem });
            return _http.PostAsync<PlayerLinks>(Path, new AuthRequest { provider = signIn.Provider, credentials = signIn.Credentials }, cancellationToken);
        }

        public Task<HttpResult<PlayerLinks>> UnlinkAsync(string identityId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(identityId)) throw new ArgumentException("An identity id is required", nameof(identityId));
            return _http.DeleteAsync<PlayerLinks>(Path, new Dictionary<string, string> { { "identityId", identityId } }, cancellationToken);
        }
    }
}
