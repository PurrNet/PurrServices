using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// A player's stats on PurrNet Backend: numbers such as a best score or kills this week, ranked into
    /// leaderboards. Which stats exist, how a write changes each one and when it starts over is the project's
    /// configuration (set with the admin key, <c>BackendAdminClient.SetStatDefinitionsAsync</c>). A game server
    /// also creates a stat just by writing it (see <see cref="UpdateAsync"/>); a player's client never does.
    /// </summary>
    public interface IPlayerStatsClient
    {
        /// <summary>
        /// Every stat the project defines, in the order defined, with the player's value in its current period
        /// (<see cref="PlayerStat.value"/> is null while they have none) and its definition: aggregation, order, reset,
        /// who writes it, its bounds and when it next starts over (<see cref="PlayerStat.nextResetAt"/>). One request.
        /// </summary>
        Task<HttpResult<PlayerStatList>> GetAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Change several stats as one: each with the stat's own aggregation (set, max, min, sum), all or none.
        /// 1 to <see cref="PlayerDataLimits.MaxStatUpdates"/> updates, each stat once, checked before anything is
        /// sent. The answer holds the values after the change, in the same order. A player's own client may write
        /// only stats defined for players (otherwise <see cref="PlayerDataErrors.ServerOnly"/>); a server writes any.
        /// A write that would leave a stat's <see cref="StatDefinition.min"/> or <see cref="StatDefinition.max"/>
        /// (a sum by its new total, the others by the value sent) is <see cref="PlayerDataErrors.StatOutOfBounds"/>.
        /// <para>
        /// A server's write (<c>PlayerServerClient.Stats</c>) to a stat that is not defined yet creates it in the same
        /// step, with the defaults: aggregation "set", order "desc", reset "never", written by the server only. Change
        /// it later with the admin key (<c>BackendAdminClient.SetStatDefinitionsAsync</c>). Past
        /// <see cref="PlayerDataLimits.MaxStats"/> stats it is <see cref="PlayerDataErrors.StatLimit"/> and nothing
        /// changes. A player's write to a stat that is not defined is <see cref="PlayerDataErrors.UnknownStat"/>: a
        /// client never creates one.
        /// </para>
        /// <para>
        /// A stat is kept per player or per entity of one type (<see cref="PlayerStat.entity"/>). Write a player stat
        /// here and an entity stat through that entity (<see cref="PlayerEntityHandle.stats"/>); the other way round is
        /// <see cref="PlayerDataErrors.StatWrongEntity"/>. A stat a server creates by writing it is kept per whatever
        /// it was written through.
        /// </para>
        /// Each update counts as one request of the rate limit.
        /// </summary>
        Task<HttpResult<PlayerStatList>> UpdateAsync(IReadOnlyList<StatUpdate> updates, CancellationToken cancellationToken = default);
    }

    /// <summary>Leaderboards: one stat ranked across the players of the project and scope.</summary>
    public interface ILeaderboardClient
    {
        /// <summary>
        /// A page of the leaderboard of <paramref name="name"/>: <paramref name="limit"/> entries (1 to
        /// <see cref="PlayerDataLimits.MaxLeaderboardLimit"/>) from <paramref name="offset"/> (0 to
        /// <see cref="PlayerDataLimits.MaxLeaderboardOffset"/>). <paramref name="previous"/> reads the period
        /// that just ended (a stat that never resets has none). Pass <see cref="LeaderboardPage.next"/> as the
        /// next offset. A stat kept per entity (<see cref="LeaderboardPage.entity"/>) ranks entities: each
        /// <see cref="LeaderboardEntry"/> then names the entity and its player.
        /// </summary>
        Task<HttpResult<LeaderboardPage>> GetLeaderboardAsync(string name, int limit = PlayerDataLimits.DefaultLeaderboardLimit, int offset = 0,
            bool previous = false, CancellationToken cancellationToken = default);
    }

    public sealed class PlayerStatsService : IPlayerStatsClient, ILeaderboardClient
    {
        internal const string BasePath = "/api/player/stats";
        internal const string LeaderboardsPath = "/api/leaderboards";
        internal const string ServerLeaderboardsPath = "/api/server/leaderboards";
        readonly ServiceHttp _http;
        readonly string _statsPath;
        readonly string _leaderboardsPath;

        public PlayerStatsService(ServiceHttp http) : this(http, BasePath, LeaderboardsPath) { }

        /// <summary>The same client over other routes to the same stats: a trusted server naming a player.</summary>
        internal PlayerStatsService(ServiceHttp http, string statsPath, string leaderboardsPath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _statsPath = statsPath;
            _leaderboardsPath = leaderboardsPath;
        }

        public Task<HttpResult<PlayerStatList>> GetAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerStatList>(_statsPath, cancellationToken);

        public Task<HttpResult<PlayerStatList>> UpdateAsync(IReadOnlyList<StatUpdate> updates, CancellationToken cancellationToken = default)
        {
            if (updates == null) throw new ArgumentNullException(nameof(updates));
            if (updates.Count < 1 || updates.Count > PlayerDataLimits.MaxStatUpdates)
                throw new ArgumentException($"An update has 1 to {PlayerDataLimits.MaxStatUpdates} stats (max {PlayerDataLimits.MaxStatUpdates}); this one has {updates.Count}. Split it into several.", nameof(updates));
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < updates.Count; i++)
            {
                var update = updates[i] ?? throw new ArgumentException($"Update {i} is null", nameof(updates));
                if (!names.Add(update.name))
                    throw new ArgumentException($"Update {i} changes '{update.name}' again: each stat once per update", nameof(updates));
            }
            return _http.PostAsync<PlayerStatList>(_statsPath, new Dictionary<string, object> { ["updates"] = updates }, cancellationToken);
        }

        public Task<HttpResult<LeaderboardPage>> GetLeaderboardAsync(string name, int limit = PlayerDataLimits.DefaultLeaderboardLimit, int offset = 0,
            bool previous = false, CancellationToken cancellationToken = default)
        {
            var path = LeaderboardPath(name);
            if (limit < 1 || limit > PlayerDataLimits.MaxLeaderboardLimit)
                throw new ArgumentException($"A leaderboard page has 1 to {PlayerDataLimits.MaxLeaderboardLimit} entries (max {PlayerDataLimits.MaxLeaderboardLimit}); asked for {limit}", nameof(limit));
            if (offset < 0 || offset > PlayerDataLimits.MaxLeaderboardOffset)
                throw new ArgumentException($"A leaderboard is read from offset 0 to {PlayerDataLimits.MaxLeaderboardOffset} (max {PlayerDataLimits.MaxLeaderboardOffset}); asked for {offset}", nameof(offset));
            var query = "?limit=" + limit.ToString(CultureInfo.InvariantCulture) + "&offset=" + offset.ToString(CultureInfo.InvariantCulture);
            if (previous) query += "&period=previous";
            return _http.GetAsync<LeaderboardPage>(path + query, cancellationToken);
        }

        /// <summary>
        /// The signed-in player's own place on the leaderboard of <paramref name="name"/>, with
        /// <paramref name="radius"/> entries above and below (0 to <see cref="PlayerDataLimits.MaxLeaderboardRadius"/>).
        /// <see cref="LeaderboardAroundMe.rank"/> is null while the player has no value, and when they rank deeper than
        /// <see cref="PlayerDataLimits.MaxLeaderboardRank"/>: then <see cref="LeaderboardAroundMe.beyond"/> is set.
        /// Player stats only: a board of entities is <see cref="PlayerDataErrors.EntityLeaderboard"/>.
        /// </summary>
        public Task<HttpResult<LeaderboardAroundMe>> GetLeaderboardAroundMeAsync(string name, int radius = PlayerDataLimits.DefaultLeaderboardRadius,
            bool previous = false, CancellationToken cancellationToken = default)
        {
            var path = LeaderboardPath(name) + "/me";
            if (radius < 0 || radius > PlayerDataLimits.MaxLeaderboardRadius)
                throw new ArgumentException($"Around me shows 0 to {PlayerDataLimits.MaxLeaderboardRadius} entries above and below (max {PlayerDataLimits.MaxLeaderboardRadius}); asked for {radius}", nameof(radius));
            var query = "?radius=" + radius.ToString(CultureInfo.InvariantCulture);
            if (previous) query += "&period=previous";
            return _http.GetAsync<LeaderboardAroundMe>(path + query, cancellationToken);
        }

        /// <summary>
        /// The leaderboard of <paramref name="name"/> among the signed-in player, their friends and the players they
        /// follow (not pending requests), ranked like the full board. One page, <see cref="LeaderboardPage.next"/> null.
        /// Player stats only: a board of entities is <see cref="PlayerDataErrors.EntityLeaderboard"/>.
        /// </summary>
        public Task<HttpResult<LeaderboardPage>> GetLeaderboardOfFriendsAsync(string name, bool previous = false, CancellationToken cancellationToken = default)
        {
            var path = LeaderboardPath(name) + "/friends";
            return _http.GetAsync<LeaderboardPage>(previous ? path + "?period=previous" : path, cancellationToken);
        }

        string LeaderboardPath(string name) => _leaderboardsPath + "/" + PlayerDataName.Require(name, nameof(name));
    }
}
