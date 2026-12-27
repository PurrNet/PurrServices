using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// Reading saved values: what <see cref="IPlayerDataClient"/> reads of the signed-in player, and what
    /// <see cref="PlayersService.Data"/> reads of another player (their public values only).
    /// </summary>
    public interface IPlayerDataReader
    {
        /// <summary>Read one value. A key that was never written (or that this caller may not see) fails with <see cref="PlayerDataErrors.NotFound"/>.</summary>
        Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default);
        /// <summary>Every value this caller may see.</summary>
        Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Small saved values of the signed-in player (settings, progress, a loadout), kept by
    /// PurrNet Backend. Sign in first (<see cref="AuthService"/>): the same session is used.
    /// </summary>
    public interface IPlayerDataClient
    {
        /// <summary>Read one value. A key that was never written fails with <see cref="PlayerDataErrors.NotFound"/>.</summary>
        Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default);
        /// <summary>Write a value, replacing whatever is there.</summary>
        Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, CancellationToken cancellationToken = default);
        /// <summary>
        /// Write only if the stored version is <paramref name="ifVersion"/> (0 = only if the key does not exist yet).
        /// Otherwise fails with <see cref="PlayerDataErrors.VersionConflict"/>: another device wrote first.
        /// </summary>
        Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, int ifVersion, CancellationToken cancellationToken = default);
        /// <summary>
        /// Write a value with <paramref name="options"/>: a version to hold it to, a visibility
        /// (<see cref="PlayerVisibility.Public"/>: other players of the game may read it), or both.
        /// </summary>
        Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, PlayerDataWriteOptions options, CancellationToken cancellationToken = default);
        Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, CancellationToken cancellationToken = default);
        /// <summary>
        /// Delete only if the stored version is <paramref name="ifVersion"/> (1 or more). Otherwise fails with
        /// <see cref="PlayerDataErrors.VersionConflict"/>; <see cref="ServiceErrorDetail.version"/> is the stored
        /// version, 0 when there is nothing.
        /// </summary>
        Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, int ifVersion, CancellationToken cancellationToken = default);
        /// <summary>Every value of the player.</summary>
        Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default);
        /// <summary>
        /// Several changes as one: all of them happen or none does (a purchase: less gold and one more item).
        /// 1 to <see cref="PlayerDataLimits.MaxBatchOperations"/> operations, each key once, checked before
        /// anything is sent. Results come back in the same order. When one fails, nothing changed and
        /// <see cref="ServiceErrorDetail.index"/> and <see cref="ServiceErrorDetail.key"/> name it.
        /// Each operation counts as one request of the rate limit.
        /// </summary>
        Task<HttpResult<PlayerDataBatchResult>> BatchAsync(IReadOnlyList<PlayerDataOperation> operations, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The limits PurrNet Backend holds player data and files to by default (the same for every project today).
    /// Going over one fails with the error named on each, and <see cref="HttpResult{T}.errorDetail"/> carries
    /// the limit itself, so a game never has to find it by trial.
    /// </summary>
    public static class PlayerDataLimits
    {
        /// <summary>Operations in one <see cref="IPlayerDataClient.BatchAsync"/> (<see cref="PlayerDataErrors.TooManyOperations"/>; checked before sending).</summary>
        public const int MaxBatchOperations = 25;
        /// <summary>Keys one player may have (<see cref="PlayerDataErrors.KeyLimit"/>).</summary>
        public const int MaxKeysPerPlayer = 100;
        /// <summary>Size of one value as UTF-8 JSON (<see cref="PlayerDataErrors.ValueTooLarge"/>).</summary>
        public const int MaxValueBytes = 64 * 1024;
        /// <summary>Size of one request body (<see cref="PlayerDataErrors.BodyTooLarge"/>), which bounds a batch too.</summary>
        public const int MaxRequestBytes = 256 * 1024;
        /// <summary>Files one player may have (<see cref="PlayerDataErrors.FileLimit"/>).</summary>
        public const int MaxFilesPerPlayer = 20;
        /// <summary>Size of one file (<see cref="PlayerDataErrors.BodyTooLarge"/>).</summary>
        public const int MaxFileBytes = 5 * 1024 * 1024;
        /// <summary>All of one player's files together (<see cref="PlayerDataErrors.ByteLimit"/>).</summary>
        public const long MaxFileBytesPerPlayer = 50L * 1024 * 1024;
        /// <summary>Publisher (shared) values per account and scope (<see cref="PlayerDataErrors.KeyLimit"/>).</summary>
        public const int MaxPublisherKeys = 200;
        /// <summary>Requests one player may make per minute (<see cref="PlayerDataErrors.RateLimited"/>).</summary>
        public const int PlayerRequestsPerMinute = 120;
        /// <summary>Requests a project's servers may make per minute, per scope (<see cref="PlayerDataErrors.RateLimited"/>).</summary>
        public const int ServerRequestsPerMinute = 1200;
        /// <summary>How long a server ticket can be redeemed (<see cref="IPlayerAccountClient.GetServerTicketAsync"/>).</summary>
        public const int TicketLifetimeSeconds = 120;
        /// <summary>Unused server tickets one player may hold (<see cref="PlayerDataErrors.TicketLimit"/>).</summary>
        public const int MaxTicketsPerPlayer = 10;
        /// <summary>Stats one project may define per scope (<see cref="PlayerDataErrors.InvalidStats"/>; a server creating one by writing it, <see cref="PlayerDataErrors.StatLimit"/>).</summary>
        public const int MaxStats = 50;
        /// <summary>Stats changed by one <see cref="IPlayerStatsClient.UpdateAsync"/> (<see cref="PlayerDataErrors.TooManyUpdates"/>; checked before sending).</summary>
        public const int MaxStatUpdates = 25;
        /// <summary>The largest stat value, and the negative of the smallest: 2^53 - 1, what JSON carries exactly (<see cref="PlayerDataErrors.InvalidStatValue"/>, <see cref="PlayerDataErrors.StatOutOfRange"/>).</summary>
        public const long MaxStatValue = 9007199254740991L;
        /// <summary>Items one catalog may define per scope, and so stacks one holder may have (<see cref="PlayerDataErrors.InvalidItems"/>; checked before sending).</summary>
        public const int MaxItems = 200;
        /// <summary>Operations in one <see cref="IPlayerInventoryClient.UpdateAsync"/>, each item once (<see cref="PlayerDataErrors.TooManyOperations"/>; checked before sending).</summary>
        public const int MaxInventoryOperations = 25;
        /// <summary>
        /// The largest count, amount, price and <see cref="ItemDefinition.maxStack"/>: 2^53 - 1, what JSON carries exactly
        /// (<see cref="PlayerDataErrors.InvalidAmount"/>, <see cref="PlayerDataErrors.ItemOutOfRange"/>). The smallest amount is 1.
        /// </summary>
        public const long MaxItemCount = 9007199254740991L;
        /// <summary>Currencies one price may name (<see cref="PlayerDataErrors.InvalidPrice"/>; checked before sending).</summary>
        public const int MaxPriceCurrencies = 4;
        /// <summary>Characters of an item's <see cref="ItemDefinition.description"/> (<see cref="PlayerDataErrors.InvalidItems"/>; checked before sending).</summary>
        public const int MaxItemDescriptionLength = 200;
        /// <summary>The shortest <see cref="ItemDefinition.duration"/> of a timed item, in seconds: a minute.</summary>
        public const long MinItemDuration = 60;
        /// <summary>
        /// The longest <see cref="ItemDefinition.duration"/>, in seconds (ten years): also how far ahead a timed item may
        /// run (<see cref="PlayerDataErrors.DurationLimit"/>).
        /// </summary>
        public const long MaxItemDuration = 315360000;
        /// <summary>Items a bundle's <see cref="ItemDefinition.contents"/>, an item's <see cref="ItemDefinition.consumeGrants"/> or a pass tier's track may name.</summary>
        public const int MaxGrantEntries = 10;
        /// <summary>The highest <see cref="PurchaseLimit.count"/>.</summary>
        public const int MaxPurchaseLimit = 1000;
        /// <summary>
        /// An instance's data, and an instanced item's <see cref="ItemDefinition.data"/>, as JSON text in UTF-8
        /// (<see cref="PlayerDataErrors.InvalidInstanceData"/>; checked before sending).
        /// </summary>
        public const int MaxInstanceDataBytes = 4096;
        /// <summary>
        /// Instance ids one inventory change may name, and instances it may create (<see cref="PlayerDataErrors.TooManyInstances"/>;
        /// the ids named are checked before sending).
        /// </summary>
        public const int MaxInstancesPerRequest = 25;
        /// <summary>Instances of all items together one holder may have (<see cref="PlayerDataErrors.InstanceLimit"/>).</summary>
        public const int MaxInstancesPerHolder = 500;
        /// <summary>Entries in one page of inventory history (<see cref="PlayerDataErrors.InvalidLimit"/>; checked before sending).</summary>
        public const int MaxInventoryHistoryPage = 100;
        /// <summary>Entries in a page of inventory history when none is asked for.</summary>
        public const int DefaultInventoryHistoryPage = 50;
        /// <summary>Battle passes one catalog may define.</summary>
        public const int MaxPasses = 20;
        /// <summary>Tiers one battle pass may have, and tier numbers one claim may name (<see cref="PlayerDataErrors.InvalidTiers"/>; checked before sending).</summary>
        public const int MaxPassTiers = 100;
        /// <summary>Seasons one calendar may have (<see cref="PlayerDataErrors.InvalidSeasons"/>; checked before sending).</summary>
        public const int MaxSeasons = 50;
        /// <summary>The longest season, in days (<see cref="PlayerDataErrors.InvalidSeasons"/>; checked before sending).</summary>
        public const int MaxSeasonDays = 366;
        /// <summary>Days after a season's end its battle pass still takes claims.</summary>
        public const int SeasonClaimDays = 7;
        /// <summary>
        /// Lines one side of a trade offer may have, whatever the game sets (<see cref="PlayerDataErrors.TooManyLines"/>;
        /// checked before sending). The game's own <see cref="TradingSettings.maxLines"/> may be lower.
        /// </summary>
        public const int MaxTradeLines = 10;
        /// <summary>The shortest <c>expiresIn</c> of a trade offer, in seconds (<see cref="PlayerDataErrors.InvalidExpiresIn"/>; checked before sending).</summary>
        public const int MinOfferSeconds = 300;
        /// <summary>The longest <c>expiresIn</c> of a trade offer, in seconds, whatever the game sets; its own <see cref="TradingSettings.offerTtl"/> may be lower.</summary>
        public const int MaxOfferSeconds = 7 * 86400;
        /// <summary>Open offers a player sees received, newest first.</summary>
        public const int TradeOffersShown = 20;
        /// <summary>Entries in one leaderboard page (<see cref="PlayerDataErrors.InvalidLimit"/>; checked before sending).</summary>
        public const int MaxLeaderboardLimit = 100;
        /// <summary>Entries in a leaderboard page when none is asked for.</summary>
        public const int DefaultLeaderboardLimit = 10;
        /// <summary>How deep a leaderboard can be paged (<see cref="PlayerDataErrors.InvalidOffset"/>; checked before sending).</summary>
        public const int MaxLeaderboardOffset = 10000;
        /// <summary>
        /// The deepest rank "around me" counts to (one past <see cref="MaxLeaderboardOffset"/>, the first rank of the
        /// deepest page). A player further down gets their value and <see cref="LeaderboardAroundMe.beyond"/>, no rank.
        /// </summary>
        public const int MaxLeaderboardRank = MaxLeaderboardOffset + 1;
        /// <summary>Entries above and below the player on "around me" (<see cref="PlayerDataErrors.InvalidRadius"/>; checked before sending).</summary>
        public const int MaxLeaderboardRadius = 25;
        /// <summary>Entries above and below the player when none is asked for.</summary>
        public const int DefaultLeaderboardRadius = 5;
        /// <summary>Friends plus requests sent, per player (<see cref="PlayerDataErrors.FriendLimit"/>).</summary>
        public const int MaxFriendsPerPlayer = 200;
        /// <summary>
        /// Requests waiting for one player's answer. Past it a request waits on the sender's side (the sender is never
        /// told, so nothing of the other's side is revealed) until the sender asks again.
        /// </summary>
        public const int MaxFriendRequestsPerPlayer = 100;
        /// <summary>
        /// Players one player follows, a follow kept under a waiting request included
        /// (<see cref="PlayerDataErrors.FollowingLimit"/>). Followers are not limited.
        /// </summary>
        public const int MaxFollowingPerPlayer = 500;
        /// <summary>
        /// Players one player blocks, blocks of accounts deleted since included (<see cref="PlayerDataErrors.BlockedLimit"/>).
        /// </summary>
        public const int MaxBlockedPerPlayer = 500;
        /// <summary>Friend changes per minute, per player (<see cref="PlayerDataErrors.RateLimited"/>).</summary>
        public const int FriendWritesPerMinute = 30;
        /// <summary>Friend requests from the player to one other player per hour (<see cref="PlayerDataErrors.RateLimited"/>).</summary>
        public const int FriendRequestsToOnePlayerPerHour = 5;
        /// <summary>Followers in one page (<see cref="PlayerDataErrors.InvalidLimit"/>; checked before sending).</summary>
        public const int MaxFollowersPage = 100;
        /// <summary>Followers in a page when none is asked for.</summary>
        public const int DefaultFollowersPage = 50;
        /// <summary>Entity types one project may declare (<see cref="PlayerDataErrors.InvalidPolicy"/>).</summary>
        public const int MaxEntityTypes = 8;
        /// <summary>
        /// Entities one player may have, of all types together (<see cref="PlayerDataErrors.EntityTotalLimit"/>); no
        /// type's own <see cref="PlayerEntityType.maxPerPlayer"/> passes it. Each entity holds as much as the player
        /// themselves: <see cref="MaxKeysPerPlayer"/> keys, <see cref="MaxFilesPerPlayer"/> files and
        /// <see cref="MaxFileBytesPerPlayer"/> bytes, counted per entity.
        /// </summary>
        public const int MaxEntitiesPerPlayer = 16;
        /// <summary>Lookups by id one player may make per minute, on top of their requests (<see cref="PlayerDataErrors.RateLimited"/>).</summary>
        public const int LookupsPerMinute = 60;
        /// <summary>Friend code lookups one player may make per minute, on top of their requests (<see cref="PlayerDataErrors.RateLimited"/>).</summary>
        public const int FriendCodeLookupsPerMinute = 20;
        /// <summary>
        /// Name checks and finds by name one player may make per minute together, where names are unique, on top of their
        /// requests (<see cref="PlayerDataErrors.RateLimited"/>).
        /// </summary>
        public const int NameLookupsPerMinute = 30;
        /// <summary>Products one catalog may define (<see cref="PlayerDataErrors.InvalidItems"/>; checked before sending).</summary>
        public const int MaxProducts = 50;
        /// <summary>Characters of a product's <see cref="ProductDefinition.title"/> (checked before sending).</summary>
        public const int MaxProductTitleLength = 80;
        /// <summary>Currencies a product's <see cref="ProductDefinition.prices"/> may name (checked before sending).</summary>
        public const int MaxProductCurrencies = 40;
        /// <summary>The highest price of a product, in its currency's minor unit (checked before sending).</summary>
        public const long MaxProductPrice = 1000000000;
        /// <summary>Checkouts one player may have waiting at once (<see cref="PlayerDataErrors.TooManyPendingOrders"/>).</summary>
        public const int MaxPendingOrders = 10;
        /// <summary>Hours a checkout stays pending before it reads <see cref="PurchaseOrderState.Failed"/>.</summary>
        public const int PendingOrderHours = 24;
        /// <summary>Orders <see cref="IPurchaseOrdersClient.ListAsync"/> answers, newest first.</summary>
        public const int PurchaseOrdersShown = 50;
        /// <summary>Purchase writes (redeem, checkout, finish) one player may make per minute, on top of their requests (<see cref="PlayerDataErrors.RateLimited"/>).</summary>
        public const int PurchasesPerMinute = 10;
        /// <summary>Characters of an Apple signed transaction (<see cref="PlayerDataErrors.ReceiptTooLarge"/>; checked before sending).</summary>
        public const int MaxAppleTransactionLength = 16 * 1024;
        /// <summary>Characters of a Google Play product id (checked before sending).</summary>
        public const int MaxPlayProductIdLength = 139;
        /// <summary>Characters of a Google Play purchase token (checked before sending).</summary>
        public const int MaxPurchaseTokenLength = 1024;
        /// <summary>Hex characters of a Steam Web API ticket (<see cref="PlayerDataErrors.SteamTicketInvalid"/>; checked before sending).</summary>
        public const int MaxSteamTicketHexLength = 4096;
    }

    public sealed class PlayerDataService : IPlayerDataClient, IPlayerDataReader
    {
        internal const string BasePath = "/api/player/data";
        readonly ServiceHttp _http;
        readonly string _basePath;

        public PlayerDataService(ServiceHttp http) : this(http, BasePath) { }

        /// <summary>The same client over another route to the same data: a trusted server naming a player.</summary>
        internal PlayerDataService(ServiceHttp http, string basePath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _basePath = basePath;
        }

        public Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataEntry<T>>(KeyPath(key), cancellationToken);

        public Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, CancellationToken cancellationToken = default) =>
            _http.PutAsync<PlayerDataEntry<T>>(KeyPath(key), new Dictionary<string, object> { ["value"] = value }, cancellationToken);

        public Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, int ifVersion, CancellationToken cancellationToken = default)
        {
            if (ifVersion < 0) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A version is zero (the key must not exist) or greater");
            return _http.PutAsync<PlayerDataEntry<T>>(KeyPath(key),
                new Dictionary<string, object> { ["value"] = value, ["ifVersion"] = ifVersion }, cancellationToken);
        }

        public Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, PlayerDataWriteOptions options, CancellationToken cancellationToken = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.ifVersion < 0) throw new ArgumentOutOfRangeException(nameof(options), "A version is zero (the key must not exist) or greater");
            var body = new Dictionary<string, object> { ["value"] = value };
            if (options.ifVersion.HasValue) body["ifVersion"] = options.ifVersion.Value;
            if (options.visibility != null) body["visibility"] = PlayerVisibility.Require(options.visibility, nameof(options));
            return _http.PutAsync<PlayerDataEntry<T>>(KeyPath(key), body, cancellationToken);
        }

        public Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerDeleteResult>(KeyPath(key), cancellationToken: cancellationToken);

        public Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, int ifVersion, CancellationToken cancellationToken = default)
        {
            var path = KeyPath(key);
            if (ifVersion < 1) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A delete's version is 1 or greater: there is nothing to delete at 0");
            return _http.DeleteAsync<PlayerDeleteResult>(path + "?ifVersion=" + ifVersion.ToString(CultureInfo.InvariantCulture), cancellationToken: cancellationToken);
        }

        public Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataList>(_basePath, cancellationToken);

        public Task<HttpResult<PlayerDataBatchResult>> BatchAsync(IReadOnlyList<PlayerDataOperation> operations, CancellationToken cancellationToken = default)
        {
            RequireBatch(operations);
            return _http.PostAsync<PlayerDataBatchResult>(_basePath, new Dictionary<string, object> { ["operations"] = operations }, cancellationToken);
        }

        /// <summary>The checks every batch passes before it is sent (player data and project data alike).</summary>
        internal static void RequireBatch(IReadOnlyList<PlayerDataOperation> operations)
        {
            if (operations == null) throw new ArgumentNullException(nameof(operations));
            if (operations.Count < 1 || operations.Count > PlayerDataLimits.MaxBatchOperations)
                throw new ArgumentException($"A batch has 1 to {PlayerDataLimits.MaxBatchOperations} operations (max {PlayerDataLimits.MaxBatchOperations}); this one has {operations.Count}. Split it into several batches.", nameof(operations));
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < operations.Count; i++)
            {
                var operation = operations[i] ?? throw new ArgumentException($"Operation {i} is null", nameof(operations));
                if (!keys.Add(operation.key))
                    throw new ArgumentException($"Operation {i} changes '{operation.key}' again: each key once per batch", nameof(operations));
            }
        }

        string KeyPath(string key) => _basePath + "/" + PlayerDataName.Require(key, nameof(key));
    }

    /// <summary>
    /// The common shape of a save as one call: these keys get these values, those keys go. Works on any
    /// <see cref="IPlayerDataClient"/>, so on the player's own data, a character's
    /// (<c>entities.Entity(type, id).data</c>) and, from a game server, any player's or character's alike. Who may
    /// change a key is not a choice of call: the project's access policy decides it by the key's name
    /// (<c>server.*</c> read-only for players, <c>private.*</c> hidden).
    /// </summary>
    public static class PlayerDataClientExtensions
    {
        /// <summary>
        /// Writes every value of <paramref name="set"/> and deletes every key of <paramref name="remove"/>, all as one
        /// change: everything happens or nothing does (<see cref="IPlayerDataClient.BatchAsync"/>). With
        /// <paramref name="visibility"/> (<see cref="PlayerVisibility"/>) each written value gets it; null keeps what
        /// each one has. Together at most <see cref="PlayerDataLimits.MaxBatchOperations"/> keys, each once; a key in
        /// both, or nothing at all to do, throws an <see cref="ArgumentException"/> before anything is sent.
        /// </summary>
        public static Task<HttpResult<PlayerDataBatchResult>> UpdateAsync<T>(this IPlayerDataClient data,
            IEnumerable<KeyValuePair<string, T>> set, IEnumerable<string> remove = null, string visibility = null,
            CancellationToken cancellationToken = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            var operations = new List<PlayerDataOperation>();
            var options = visibility == null ? null : new PlayerDataWriteOptions { visibility = visibility };
            if (set != null)
            {
                foreach (var entry in set)
                    operations.Add(options == null ? PlayerDataOperation.Set(entry.Key, entry.Value) : PlayerDataOperation.Set(entry.Key, entry.Value, options));
            }
            if (remove != null)
            {
                foreach (var key in remove) operations.Add(PlayerDataOperation.Delete(key));
            }
            if (operations.Count == 0) throw new ArgumentException("Nothing to set or remove", nameof(set));
            return data.BatchAsync(operations, cancellationToken);
        }

        /// <summary>Deletes every key of <paramref name="remove"/> as one change, like <see cref="UpdateAsync{T}"/> with nothing to set.</summary>
        public static Task<HttpResult<PlayerDataBatchResult>> RemoveAsync(this IPlayerDataClient data, IEnumerable<string> remove,
            CancellationToken cancellationToken = default) =>
            data.UpdateAsync<object>(null, remove, null, cancellationToken);
    }

    /// <summary>The names a data key or a file may have: the rule the service enforces, checked before anything is sent.</summary>
    public static class PlayerDataName
    {
        public const int MaxLength = 64;

        /// <summary>1-64 characters: letters, digits, '.', '_' and '-', starting with a letter or digit.</summary>
        public static bool IsValid(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxLength)
                return false;
            if (!IsLetterOrDigit(name[0]))
                return false;
            for (int i = 1; i < name.Length; i++)
            {
                var c = name[i];
                if (!IsLetterOrDigit(c) && c != '.' && c != '_' && c != '-')
                    return false;
            }
            return true;
        }

        /// <summary>The name, or an <see cref="ArgumentException"/> naming <paramref name="parameter"/> when it is not a valid one.</summary>
        public static string Require(string name, string parameter)
        {
            if (!IsValid(name))
                throw new ArgumentException("Use 1-64 characters (letters, digits, '.', '_', '-'), starting with a letter or digit", parameter);
            // Every allowed character is safe in a URL path as it is: nothing to escape, nothing to inject.
            return name;
        }

        /// <summary>
        /// A player id as sign-in returns it: <c>&lt;provider&gt;:&lt;id&gt;</c>, e.g. <c>steam:76561198000000000</c>.
        /// </summary>
        public static bool IsValidPlayerId(string playerId)
        {
            if (string.IsNullOrEmpty(playerId))
                return false;
            var colon = playerId.IndexOf(':');
            if (colon < 1 || colon > 32 || colon != playerId.LastIndexOf(':'))
                return false;
            for (int i = 0; i < colon; i++)
            {
                var c = playerId[i];
                var lowerOrDigit = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                if (!lowerOrDigit && !(c == '-' && i > 0))
                    return false;
            }
            // The id part follows the same rule as a key, only longer.
            var id = playerId.Substring(colon + 1);
            if (id.Length == 0 || id.Length > 128 || !IsLetterOrDigit(id[0]))
                return false;
            for (int i = 1; i < id.Length; i++)
            {
                var c = id[i];
                if (!IsLetterOrDigit(c) && c != '.' && c != '_' && c != '-')
                    return false;
            }
            return true;
        }

        /// <summary>
        /// An id the service makes from 16 random bytes: <paramref name="prefix"/> (<c>ent_</c>, <c>ins_</c>, <c>trd_</c>)
        /// and 22 characters of base64url. Safe in a URL path as it is.
        /// </summary>
        public static bool IsRandomId(string id, string prefix)
        {
            if (id == null || id.Length != prefix.Length + 22 || !id.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            for (int i = prefix.Length; i < id.Length; i++)
            {
                var c = id[i];
                if (!IsLetterOrDigit(c) && c != '-' && c != '_')
                    return false;
            }
            return true;
        }

        // ASCII only: char.IsLetterOrDigit accepts letters the service does not.
        static bool IsLetterOrDigit(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
    }
}
