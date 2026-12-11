using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// The signed-in player's friends on PurrNet Backend: two-way friends (a request, then an answer), one-way
    /// follows, and blocks. Which of the first two a game has is the project's setting (the <c>friends</c> section
    /// of its access policy, <see cref="PlayerFriendsSettings"/>): a call of the other kind fails with
    /// <see cref="PlayerDataErrors.FriendsMode"/>. The setting can also leave changes to the game's server only
    /// (<see cref="PlayerDataErrors.ServerOnly"/>), which then uses the same interface through
    /// <c>PlayerServerClient.Friends(playerId)</c>.
    ///
    /// Other players are named by the id sign-in returns (<c>steam:76561198000000000</c>), always within the same
    /// project and scope. Nothing of the other player's side is ever revealed: whether the id has an account, its
    /// name (until the other makes themselves known: see <see cref="FriendEntry.displayName"/>), whether they blocked
    /// the player, or whether their requests are full. A request that cannot reach them yet answers like any other
    /// and waits on the player's side; asking again delivers it once it can.
    /// </summary>
    public interface IPlayerFriendsClient
    {
        /// <summary>
        /// Friends, and requests both ways (<see cref="FriendList.friends"/>; see <see cref="FriendState"/>). Cheap to
        /// poll for new requests: when nothing changed the service answers "not modified" and the last answer is
        /// returned without a body crossing the network.
        /// </summary>
        Task<HttpResult<FriendList>> GetFriendsAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Ask <paramref name="playerId"/> to be friends. When they already asked, both are friends at once
        /// (<see cref="FriendState.Friends"/>); otherwise the answer is <see cref="FriendState.Outgoing"/>.
        /// </summary>
        Task<HttpResult<FriendChange>> RequestAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>Accept <paramref name="playerId"/>'s request. <see cref="PlayerDataErrors.NotFound"/> when they did not ask.</summary>
        Task<HttpResult<FriendChange>> AcceptAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Unfriend, cancel a request, or decline one, on both sides. Never touches a block; a follow a waiting request
        /// took the place of comes back (<see cref="FriendEntry.followingSince"/>).
        /// </summary>
        Task<HttpResult<FriendRemoval>> RemoveAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>Whom the player follows (<see cref="FriendList.following"/>). Polled like <see cref="GetFriendsAsync"/>.</summary>
        Task<HttpResult<FriendList>> GetFollowingAsync(CancellationToken cancellationToken = default);

        /// <summary>Follow <paramref name="playerId"/>, one-way: nothing reaches them and they never answer.</summary>
        Task<HttpResult<FriendChange>> FollowAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>Stop following <paramref name="playerId"/>. Their follow of the player, if any, stays.</summary>
        Task<HttpResult<FriendRemoval>> UnfollowAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Who follows the player, <paramref name="limit"/> at a time (1 to <see cref="PlayerDataLimits.MaxFollowersPage"/>),
        /// ordered by player id. Pass <see cref="FollowerPage.next"/> as <paramref name="after"/> for the next page.
        /// </summary>
        Task<HttpResult<FollowerPage>> GetFollowersAsync(int limit = PlayerDataLimits.DefaultFollowersPage, string after = null,
            CancellationToken cancellationToken = default);

        /// <summary>Remove <paramref name="playerId"/> as a follower. They may follow again; block them to stop that.</summary>
        Task<HttpResult<FriendRemoval>> RemoveFollowerAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>Whom the player blocked (<see cref="FriendList.blocked"/>).</summary>
        Task<HttpResult<FriendList>> GetBlockedAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Block <paramref name="playerId"/>: ends every friendship, request and follow between the two. They are never
        /// told; their requests and follows still answer as usual but never reach the player.
        /// </summary>
        Task<HttpResult<FriendChange>> BlockAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>Lift the player's block of <paramref name="playerId"/>.</summary>
        Task<HttpResult<FriendRemoval>> UnblockAsync(string playerId, CancellationToken cancellationToken = default);

        /// <summary>
        /// The player's friend code (<c>7K3QM-X9PDA</c>), made the first time it is asked for. Show it so the player can
        /// hand it to whoever they want to be found by; another player finds them with <see cref="FindByCodeAsync"/>.
        /// </summary>
        Task<HttpResult<FriendCode>> GetCodeAsync(CancellationToken cancellationToken = default);

        /// <summary>A new friend code for the player; the old one finds nobody from now on.</summary>
        Task<HttpResult<FriendCode>> ResetCodeAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Who holds a friend code, as a player typed it (any case, with or without the dash; see
        /// <see cref="FriendCodes.TryRead"/>): their id and name, to pass to <see cref="RequestAsync"/> or
        /// <see cref="FollowAsync"/>. <see cref="PlayerDataErrors.NotFound"/> when nobody holds it. A player may look up
        /// <see cref="PlayerDataLimits.FriendCodeLookupsPerMinute"/> a minute. Throws an <see cref="ArgumentException"/>
        /// for text that cannot be a code, before anything is sent.
        /// </summary>
        Task<HttpResult<FriendCodeHolder>> FindByCodeAsync(string code, CancellationToken cancellationToken = default);
    }

    /// <summary>Friend codes as people type them.</summary>
    public static class FriendCodes
    {
        const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        public const int Length = 10;
        /// <summary>The longest text read as a code (a code with a dash and a few spaces).</summary>
        public const int MaxTypedLength = 16;

        /// <summary>
        /// Reads <paramref name="typed"/> the way the service does: any case, dashes and spaces ignored, O read as 0 and
        /// I or L as 1. <paramref name="code"/> is the code without its dash. False when it cannot be a code.
        /// </summary>
        public static bool TryRead(string typed, out string code)
        {
            code = null;
            if (typed == null || typed.Length > MaxTypedLength) return false;
            var chars = new System.Text.StringBuilder(Length);
            foreach (var raw in typed)
            {
                if (raw == '-' || char.IsWhiteSpace(raw)) continue;
                var c = char.ToUpperInvariant(raw);
                if (c == 'O') c = '0';
                else if (c == 'I' || c == 'L') c = '1';
                if (Alphabet.IndexOf(c) < 0 || chars.Length == Length) return false;
                chars.Append(c);
            }
            if (chars.Length != Length) return false;
            code = chars.ToString();
            return true;
        }
    }

    public sealed class PlayerFriendsService : IPlayerFriendsClient
    {
        internal const string BasePath = "/api/player";
        internal const string CodesPath = "/api/player/friend-codes";
        internal const string ServerCodesPath = "/api/server/friend-codes";
        readonly ServiceHttp _http;
        readonly string _basePath;
        readonly string _codesPath;
        readonly ServiceHttp.ConditionalCache _cache = new ServiceHttp.ConditionalCache();

        public PlayerFriendsService(ServiceHttp http) : this(http, BasePath, CodesPath) { }

        /// <summary>The same client over other routes to the same friends: a trusted server naming a player.</summary>
        internal PlayerFriendsService(ServiceHttp http, string basePath, string codesPath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _basePath = basePath;
            _codesPath = codesPath;
        }

        public Task<HttpResult<FriendCode>> GetCodeAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<FriendCode>(_basePath + "/friend-code", cancellationToken);

        public Task<HttpResult<FriendCode>> ResetCodeAsync(CancellationToken cancellationToken = default) =>
            _http.PostAsync<FriendCode>(_basePath + "/friend-code/reset", null, cancellationToken);

        public Task<HttpResult<FriendCodeHolder>> FindByCodeAsync(string code, CancellationToken cancellationToken = default)
        {
            if (!FriendCodes.TryRead(code, out var read))
                throw new ArgumentException("A friend code is 10 letters and digits, like 7K3QM-X9PDA", nameof(code));
            return _http.GetAsync<FriendCodeHolder>(_codesPath + "/" + read, cancellationToken);
        }

        public Task<HttpResult<FriendList>> GetFriendsAsync(CancellationToken cancellationToken = default) =>
            _http.GetConditionalAsync<FriendList>(_basePath + "/friends", _cache, cancellationToken);

        public Task<HttpResult<FriendChange>> RequestAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.PutAsync<FriendChange>(OtherPath("friends", playerId), null, cancellationToken);

        public Task<HttpResult<FriendChange>> AcceptAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.PostAsync<FriendChange>(OtherPath("friends", playerId) + "/accept", null, cancellationToken);

        public Task<HttpResult<FriendRemoval>> RemoveAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<FriendRemoval>(OtherPath("friends", playerId), cancellationToken: cancellationToken);

        public Task<HttpResult<FriendList>> GetFollowingAsync(CancellationToken cancellationToken = default) =>
            _http.GetConditionalAsync<FriendList>(_basePath + "/following", _cache, cancellationToken);

        public Task<HttpResult<FriendChange>> FollowAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.PutAsync<FriendChange>(OtherPath("following", playerId), null, cancellationToken);

        public Task<HttpResult<FriendRemoval>> UnfollowAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<FriendRemoval>(OtherPath("following", playerId), cancellationToken: cancellationToken);

        public Task<HttpResult<FollowerPage>> GetFollowersAsync(int limit = PlayerDataLimits.DefaultFollowersPage, string after = null,
            CancellationToken cancellationToken = default)
        {
            if (limit < 1 || limit > PlayerDataLimits.MaxFollowersPage)
                throw new ArgumentException($"A page has 1 to {PlayerDataLimits.MaxFollowersPage} followers (max {PlayerDataLimits.MaxFollowersPage}); asked for {limit}", nameof(limit));
            var query = "?limit=" + limit.ToString(CultureInfo.InvariantCulture);
            if (after != null)
            {
                if (!PlayerDataName.IsValidPlayerId(after))
                    throw new ArgumentException("after is the next of the previous page: a player id", nameof(after));
                query += "&after=" + Uri.EscapeDataString(after);
            }
            return _http.GetAsync<FollowerPage>(_basePath + "/followers" + query, cancellationToken);
        }

        public Task<HttpResult<FriendRemoval>> RemoveFollowerAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<FriendRemoval>(OtherPath("followers", playerId), cancellationToken: cancellationToken);

        public Task<HttpResult<FriendList>> GetBlockedAsync(CancellationToken cancellationToken = default) =>
            _http.GetConditionalAsync<FriendList>(_basePath + "/blocked", _cache, cancellationToken);

        public Task<HttpResult<FriendChange>> BlockAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.PutAsync<FriendChange>(OtherPath("blocked", playerId), null, cancellationToken);

        public Task<HttpResult<FriendRemoval>> UnblockAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<FriendRemoval>(OtherPath("blocked", playerId), cancellationToken: cancellationToken);

        string OtherPath(string list, string playerId)
        {
            if (!PlayerDataName.IsValidPlayerId(playerId))
                throw new ArgumentException("A player id looks like <provider>:<id>, e.g. steam:76561198000000000", nameof(playerId));
            // The only character of a valid id that needs escaping is the ':'.
            return _basePath + "/" + list + "/" + Uri.EscapeDataString(playerId);
        }
    }
}
