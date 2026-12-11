using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// The signed-in player's trades with other players (<c>PurrServices.trades</c>): one offers some of their
    /// items (<c>give</c>) for some of the other's (<c>want</c>, or nothing: a gift), the other accepts or declines.
    /// How trading works is the studio's choice, in the catalog's <see cref="ItemCatalog.trading"/>: who may trade
    /// (<see cref="TradingSettings.with"/>), whether the game's server approves each trade, holds, limits. Only items
    /// marked <see cref="ItemDefinition.tradable"/> are traded. Nothing is held in escrow: the sender keeps using what
    /// they offer, and everything is checked again when the receiver accepts.
    /// </summary>
    public interface IPlayerTradesClient
    {
        /// <summary>
        /// Offer <paramref name="to"/> (a player id of the same project and scope) <paramref name="give"/> (1 to
        /// <see cref="PlayerDataLimits.MaxTradeLines"/> lines) for <paramref name="want"/> (0 to
        /// <see cref="PlayerDataLimits.MaxTradeLines"/>; null or empty: a gift). Each item once over both sides, each
        /// instance once, a version only on a wanted instance; checked before sending. <paramref name="expiresInSeconds"/>:
        /// <see cref="PlayerDataLimits.MinOfferSeconds"/> to the game's <see cref="TradingSettings.offerTtl"/>; null: that.
        /// The sender must hold what they give (<see cref="PlayerDataErrors.TradeUnavailable"/>); whether the receiver
        /// holds what is wanted is checked when they accept. Refusals: <see cref="PlayerDataErrors.TradingDisabled"/>,
        /// <see cref="PlayerDataErrors.TradeRefused"/> (never says why), <see cref="PlayerDataErrors.NotTradable"/>,
        /// <see cref="PlayerDataErrors.OpenOfferLimit"/>, <see cref="PlayerDataErrors.PairOfferLimit"/>,
        /// <see cref="PlayerDataErrors.DailyLimit"/>.
        /// </summary>
        Task<HttpResult<TradeResult>> OfferAsync(string to, IReadOnlyList<TradeLine> give, IReadOnlyList<TradeLine> want = null,
            int? expiresInSeconds = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// The player's offers: open (or waiting for approval) received and sent, newest first, and the newest settled or
        /// expired ones. A receiver sees the newest <see cref="PlayerDataLimits.TradeOffersShown"/> open offers.
        /// </summary>
        Task<HttpResult<TradeList>> GetAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Accept an offer received: both sides move in one step (<see cref="TradeState.Done"/>), or, when the game's
        /// server approves trades, it waits (<see cref="TradeState.PendingApproval"/>). Everything is checked again:
        /// anything no longer so is <see cref="PlayerDataErrors.TradeUnavailable"/> (never which, nor on which side), and
        /// the offer stays open. One not open is <see cref="PlayerDataErrors.TradeClosed"/>; one not the player's,
        /// <see cref="PlayerDataErrors.NotFound"/>.
        /// </summary>
        Task<HttpResult<TradeResult>> AcceptAsync(string tradeId, CancellationToken cancellationToken = default);

        /// <summary>
        /// The sender takes back an offer (<see cref="TradeState.Cancelled"/>) while it is open or waiting. The same route
        /// as <see cref="DeclineAsync"/>: the service decides by who asks.
        /// </summary>
        Task<HttpResult<TradeResult>> CancelAsync(string tradeId, CancellationToken cancellationToken = default);

        /// <summary>The receiver turns an offer down (<see cref="TradeState.Declined"/>) while it is open or waiting.</summary>
        Task<HttpResult<TradeResult>> DeclineAsync(string tradeId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The game's server on any trade offer of its project and scope (<see cref="PlayerServerClient.Trades"/>): read
    /// one, and approve or reject one waiting for approval (<see cref="TradingSettings.approval"/> "server"). A server
    /// never makes or accepts offers: it moves items with grants and consumes.
    /// </summary>
    public interface IServerTradesClient
    {
        /// <summary>Any offer of the project and scope, to decide on it; <see cref="PlayerDataErrors.NotFound"/> otherwise.</summary>
        Task<HttpResult<TradeResult>> GetAsync(string tradeId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Do a trade waiting for approval (<see cref="TradeState.Done"/>), everything checked again, as an accept is:
        /// <see cref="PlayerDataErrors.TradeUnavailable"/>, <see cref="PlayerDataErrors.DailyLimit"/> (naming the
        /// <see cref="ServiceErrorDetail.side"/>), <see cref="PlayerDataErrors.TradeClosed"/>.
        /// </summary>
        Task<HttpResult<TradeResult>> ApproveAsync(string tradeId, CancellationToken cancellationToken = default);

        /// <summary>Decline a trade waiting for approval (<see cref="TradeState.Declined"/>); nothing moves.</summary>
        Task<HttpResult<TradeResult>> RejectAsync(string tradeId, CancellationToken cancellationToken = default);
    }

    /// <summary>The signed-in player's trade offers (<c>PurrServices.trades</c>).</summary>
    public sealed class PlayerTradesService : IPlayerTradesClient
    {
        internal const string BasePath = "/api/player/trades";
        readonly ServiceHttp _http;

        public PlayerTradesService(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        public Task<HttpResult<TradeResult>> OfferAsync(string to, IReadOnlyList<TradeLine> give, IReadOnlyList<TradeLine> want = null,
            int? expiresInSeconds = null, CancellationToken cancellationToken = default)
        {
            if (!PlayerDataName.IsValidPlayerId(to))
                throw new ArgumentException("to is a player id: <provider>:<id>, e.g. steam:76561198000000000", nameof(to));
            if (give == null) throw new ArgumentNullException(nameof(give));
            var items = new HashSet<string>(StringComparer.Ordinal);
            var instances = new HashSet<string>(StringComparer.Ordinal);
            var body = new Dictionary<string, object>
            {
                ["to"] = to,
                ["give"] = Lines(give, "give", 1, items, instances),
            };
            if (want != null && want.Count > 0) body["want"] = Lines(want, "want", 0, items, instances);
            if (expiresInSeconds != null)
            {
                if (expiresInSeconds < PlayerDataLimits.MinOfferSeconds || expiresInSeconds > PlayerDataLimits.MaxOfferSeconds)
                    throw new ArgumentException($"expiresInSeconds is {PlayerDataLimits.MinOfferSeconds} to the game's offerTtl (at most {PlayerDataLimits.MaxOfferSeconds}); it was {expiresInSeconds}", nameof(expiresInSeconds));
                body["expiresIn"] = expiresInSeconds.Value;
            }
            return _http.PostAsync<TradeResult>(BasePath, body, cancellationToken);
        }

        /// <summary>One side of an offer, checked: what the service takes, and nothing else of a line read from an answer.</summary>
        static List<TradeLine> Lines(IReadOnlyList<TradeLine> lines, string side, int min, HashSet<string> items, HashSet<string> instances)
        {
            if (lines.Count < min || lines.Count > PlayerDataLimits.MaxTradeLines)
                throw new ArgumentException($"{side} has {min} to {PlayerDataLimits.MaxTradeLines} lines (max {PlayerDataLimits.MaxTradeLines}); this one has {lines.Count}", side);
            var sent = new List<TradeLine>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i] ?? throw new ArgumentException($"{side} {i} is null", side);
                if (line.instance != null)
                {
                    if (!InventoryInstance.IsWellFormedId(line.instance))
                        throw new ArgumentException($"{side} {i}: an instance id is ins_ and 22 letters, digits, '_' or '-'", side);
                    if (line.version != null && side == "give")
                        throw new ArgumentException($"{side} {i}: a given instance is offered as it is held now; only a wanted one names a version", side);
                    if (!instances.Add(line.instance)) throw new ArgumentException($"{side} {i}: instance '{line.instance}' is named twice in one offer", side);
                    sent.Add(TradeLine.Instance(line.instance, line.version));
                    continue;
                }
                if (line.amount == null) throw new ArgumentException($"{side} {i}: a line is TradeLine.Items(item, amount) or TradeLine.Instance(id)", side);
                var copy = TradeLine.Items(line.item, line.amount.Value);
                if (!items.Add(copy.item)) throw new ArgumentException($"{side} {i}: '{copy.item}' is named twice in one offer (each item once over both sides)", side);
                sent.Add(copy);
            }
            return sent;
        }

        public Task<HttpResult<TradeList>> GetAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<TradeList>(BasePath, cancellationToken);

        public Task<HttpResult<TradeResult>> AcceptAsync(string tradeId, CancellationToken cancellationToken = default) =>
            _http.PostAsync<TradeResult>(TradePath(BasePath, tradeId) + "/accept", new Dictionary<string, object>(), cancellationToken);

        public Task<HttpResult<TradeResult>> CancelAsync(string tradeId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<TradeResult>(TradePath(BasePath, tradeId), cancellationToken: cancellationToken);

        public Task<HttpResult<TradeResult>> DeclineAsync(string tradeId, CancellationToken cancellationToken = default) =>
            CancelAsync(tradeId, cancellationToken);

        internal static string TradePath(string basePath, string tradeId)
        {
            if (!TradeOffer.IsWellFormedId(tradeId))
                throw new ArgumentException("A trade id is trd_ and 22 letters, digits, '_' or '-'", nameof(tradeId));
            // Every character of a well-formed id is safe in a path as it is.
            return basePath + "/" + tradeId;
        }
    }

    /// <summary>The game's server on trade offers (<see cref="PlayerServerClient.Trades"/>).</summary>
    sealed class ServerTradesClient : IServerTradesClient
    {
        internal const string BasePath = "/api/server/trades";
        readonly ServiceHttp _http;

        internal ServerTradesClient(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        public Task<HttpResult<TradeResult>> GetAsync(string tradeId, CancellationToken cancellationToken = default) =>
            _http.GetAsync<TradeResult>(PlayerTradesService.TradePath(BasePath, tradeId), cancellationToken);

        public Task<HttpResult<TradeResult>> ApproveAsync(string tradeId, CancellationToken cancellationToken = default) =>
            _http.PostAsync<TradeResult>(PlayerTradesService.TradePath(BasePath, tradeId) + "/approve", new Dictionary<string, object>(), cancellationToken);

        public Task<HttpResult<TradeResult>> RejectAsync(string tradeId, CancellationToken cancellationToken = default) =>
            _http.PostAsync<TradeResult>(PlayerTradesService.TradePath(BasePath, tradeId) + "/reject", new Dictionary<string, object>(), cancellationToken);
    }
}
