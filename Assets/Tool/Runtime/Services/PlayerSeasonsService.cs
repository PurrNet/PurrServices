using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>The project's season calendar, as a signed-in player reads it.</summary>
    public interface ISeasonsClient
    {
        /// <summary>
        /// The season running, the next one and the last one that ended (each null when there is none), with the
        /// service's time, enough to draw a countdown. The calendar is set with the admin key
        /// (<c>BackendAdminClient.SetSeasonCalendarAsync</c>).
        /// </summary>
        Task<HttpResult<SeasonsNow>> GetSeasonsAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// A holder's battle passes (Fortnite style): the player's own (<c>PurrServices.seasons</c>), an entity's
    /// (<see cref="PlayerEntityHandle.passes"/>) or, for the game's server, any player's
    /// (<see cref="PlayerServerClient.Passes"/>). Defined in the item catalog (<see cref="ItemCatalog.passes"/>) for a
    /// season of the calendar; the progress is a stat only the game's server writes.
    /// </summary>
    public interface IBattlePassClient
    {
        /// <summary>
        /// The battle passes of the holder's level whose season started and whose claims are still open
        /// (<see cref="PlayerDataLimits.SeasonClaimDays"/> days past its end): progress, whether the pass is held, and
        /// each tier's rewards, whether it is unlocked and which tracks were claimed. One request.
        /// </summary>
        Task<HttpResult<BattlePassList>> GetPassesAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Claim the tiers of <paramref name="season"/> named in <paramref name="tiers"/> (1 to
        /// <see cref="PlayerDataLimits.MaxPassTiers"/> distinct tier numbers), or, null, every unlocked tier with something
        /// left. Free rewards are claimed once; premium ones once by a holder of the pass, so premium rewards claimed
        /// without it are not lost: buying the pass later lets them be claimed. Everything is granted in one step with the
        /// record of the claim. Refused whole: <see cref="PlayerDataErrors.TierLocked"/>,
        /// <see cref="PlayerDataErrors.TierClaimed"/>, <see cref="PlayerDataErrors.PassRequired"/>,
        /// <see cref="PlayerDataErrors.SeasonClosed"/>, <see cref="PlayerDataErrors.UnknownSeason"/>,
        /// <see cref="PlayerDataErrors.SeasonMisconfigured"/>, <see cref="PlayerDataErrors.ClaimTooLarge"/>.
        /// </summary>
        Task<HttpResult<BattlePassClaim>> ClaimAsync(string season, IReadOnlyList<int> tiers = null, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The project's seasons and the signed-in player's battle passes (<c>PurrServices.seasons</c>). An
    /// entity's passes are <see cref="PlayerEntityHandle.passes"/>; a server's view of any player's is
    /// <see cref="PlayerServerClient.Passes"/>.
    /// </summary>
    public sealed class PlayerSeasonsService : ISeasonsClient, IBattlePassClient
    {
        internal const string SeasonsPath = "/api/seasons";
        internal const string PassesPath = "/api/player/passes";
        readonly ServiceHttp _http;
        readonly string _passesPath;

        public PlayerSeasonsService(ServiceHttp http) : this(http, PassesPath) { }

        /// <summary>The same client over another holder's passes: an entity's, or a trusted server naming a player.</summary>
        internal PlayerSeasonsService(ServiceHttp http, string passesPath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _passesPath = passesPath;
        }

        public Task<HttpResult<SeasonsNow>> GetSeasonsAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<SeasonsNow>(SeasonsPath, cancellationToken);

        public Task<HttpResult<BattlePassList>> GetPassesAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<BattlePassList>(_passesPath, cancellationToken);

        public Task<HttpResult<BattlePassClaim>> ClaimAsync(string season, IReadOnlyList<int> tiers = null, CancellationToken cancellationToken = default)
        {
            PlayerDataName.Require(season, nameof(season));
            var body = new Dictionary<string, object>();
            if (tiers != null)
            {
                if (tiers.Count < 1 || tiers.Count > PlayerDataLimits.MaxPassTiers)
                    throw new ArgumentException($"A claim names 1 to {PlayerDataLimits.MaxPassTiers} tiers (max {PlayerDataLimits.MaxPassTiers}), or null for every unlocked one; this one names {tiers.Count}", nameof(tiers));
                var seen = new HashSet<int>();
                foreach (var tier in tiers)
                {
                    if (tier < 1 || tier > PlayerDataLimits.MaxPassTiers)
                        throw new ArgumentException($"A tier is a number from 1 to {PlayerDataLimits.MaxPassTiers} (1 is the first); it was {tier}", nameof(tiers));
                    if (!seen.Add(tier)) throw new ArgumentException($"Tier {tier} is named twice: each once", nameof(tiers));
                }
                body["tiers"] = new List<int>(tiers);
            }
            // A season name is safe in a path as it is (the naming rule).
            return _http.PostAsync<BattlePassClaim>(_passesPath + "/" + season + "/claim", body, cancellationToken);
        }
    }
}
