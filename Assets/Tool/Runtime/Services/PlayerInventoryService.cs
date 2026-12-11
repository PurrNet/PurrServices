using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// A holder's inventory on PurrNet Backend: the player's own, or one of their entities' (a character's). It holds
    /// stacks of the items of the project's catalog (<see cref="IItemCatalogClient.GetCatalogAsync"/>), currencies
    /// included, so a purchase (less gold, one more potion) is one atomic step. Which items exist, their prices, who may
    /// consume them and what they are kept per is the project's configuration (set with the admin key,
    /// <c>BackendAdminClient.SetItemCatalogAsync</c>).
    /// </summary>
    public interface IPlayerInventoryClient
    {
        /// <summary>
        /// Every stack the holder has, sorted by item: only the items kept at its level (per player, or per its entity
        /// type). An item held 0 times has no stack. One request.
        /// </summary>
        Task<HttpResult<InventoryList>> GetAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Change several stacks as one: 1 to <see cref="PlayerDataLimits.MaxInventoryOperations"/> operations, each item
        /// once, checked before anything is sent. They are applied in order against running counts, then the result is
        /// judged as a whole, all or none, serialized with every other change of the same player: two purchases at once
        /// never spend the same gold. The answer holds every stack the change touched, prices paid included, after it
        /// (a stack that reached 0 with <see cref="InventoryStack.count"/> 0).
        /// <para>
        /// A player's own client never grants (<see cref="PlayerDataErrors.ServerOnly"/>), consumes only items with
        /// <see cref="ItemConsumer.Player"/>, and buys only items with a price (<see cref="PlayerDataErrors.NotForSale"/>).
        /// Refusals: <see cref="PlayerDataErrors.InsufficientItems"/>, <see cref="PlayerDataErrors.StackLimit"/>,
        /// <see cref="PlayerDataErrors.PriceChanged"/>, <see cref="PlayerDataErrors.UnknownItem"/> (for a server too: a
        /// server never adds to the catalog) and <see cref="PlayerDataErrors.ItemWrongEntity"/>; each names the operation
        /// in <see cref="ServiceErrorDetail.index"/> and the item in <see cref="ServiceErrorDetail.item"/>.
        /// </para>
        /// Each operation counts as one request of the rate limit.
        /// </summary>
        Task<HttpResult<InventoryList>> UpdateAsync(IReadOnlyList<InventoryOperation> operations, CancellationToken cancellationToken = default);

        /// <summary>
        /// One page of the holder's inventory history, newest first: one entry per item each change moved (one per
        /// instance), who made it and why (<see cref="InventoryHistoryEntry"/>). <paramref name="limit"/>: 1 to
        /// <see cref="PlayerDataLimits.MaxInventoryHistoryPage"/>. <paramref name="before"/>: the
        /// <see cref="InventoryHistoryPage.next"/> of the page before, or null for the newest; a cursor of another holder
        /// is <see cref="PlayerDataErrors.InvalidCursor"/>. A holder keeps its newest 1000 entries, 365 days at most.
        /// </summary>
        Task<HttpResult<InventoryHistoryPage>> GetHistoryAsync(int limit = PlayerDataLimits.DefaultInventoryHistoryPage, string before = null,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// A holder's inventory as the game's server reaches it (<see cref="PlayerServerClient.Inventory"/>): the same calls,
    /// and <see cref="InventoryClientExtensions.GrantAsync"/>. A server grants, and consumes any item.
    /// </summary>
    public interface IServerInventoryClient : IPlayerInventoryClient { }

    /// <summary>The project's item catalog, as a signed-in player reads it.</summary>
    public interface IItemCatalogClient
    {
        /// <summary>
        /// Every item of the project's catalog, prices included (a shop needs them; nothing in it is secret), every field
        /// filled in. Items kept per an entity type closed to players' clients are not in it. Empty when the project
        /// defines no items.
        /// </summary>
        Task<HttpResult<ItemCatalog>> GetCatalogAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>The single operations a game sends most, on any inventory.</summary>
    public static class InventoryClientExtensions
    {
        /// <summary>
        /// Buy <paramref name="amount"/> of <paramref name="item"/>, paying its price times the amount in the same step.
        /// <paramref name="expectedPrice"/>: the price for one the game showed; the catalog's differing is
        /// <see cref="PlayerDataErrors.PriceChanged"/> and nothing changes. Null: the catalog's price when it lands.
        /// </summary>
        public static Task<HttpResult<InventoryList>> PurchaseAsync(this IPlayerInventoryClient inventory, string item, long amount = 1,
            IReadOnlyDictionary<string, long> expectedPrice = null, CancellationToken cancellationToken = default) =>
            Send(inventory, InventoryOperation.Purchase(item, amount, expectedPrice), cancellationToken);

        /// <summary>
        /// Buy <paramref name="amount"/> of <paramref name="item"/> at the price the catalog it came from shows: the
        /// shop's buy button. A price changed since is <see cref="PlayerDataErrors.PriceChanged"/>, with the new one in
        /// <see cref="ServiceErrorDetail.price"/>, and nothing is bought. An item with no price is refused before sending.
        /// </summary>
        public static Task<HttpResult<InventoryList>> PurchaseAsync(this IPlayerInventoryClient inventory, ItemDefinition item, long amount = 1,
            CancellationToken cancellationToken = default)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            if (!item.isForSale) throw new ArgumentException($"'{item.name}' has no price: it is only ever granted", nameof(item));
            return Send(inventory, InventoryOperation.Purchase(item.name, amount, item.price), cancellationToken);
        }

        /// <summary>
        /// Take <paramref name="amount"/> of <paramref name="item"/> away. A player's client only for an item with
        /// <see cref="ItemConsumer.Player"/>; fewer held is <see cref="PlayerDataErrors.InsufficientItems"/>.
        /// </summary>
        public static Task<HttpResult<InventoryList>> ConsumeAsync(this IPlayerInventoryClient inventory, string item, long amount = 1,
            CancellationToken cancellationToken = default) =>
            Send(inventory, InventoryOperation.Consume(item, amount), cancellationToken);

        /// <summary>
        /// Give <paramref name="amount"/> of <paramref name="item"/>: a reward, starting gold, a real-money purchase the
        /// server verified. Past the item's <see cref="ItemDefinition.maxStack"/> is <see cref="PlayerDataErrors.StackLimit"/>.
        /// </summary>
        public static Task<HttpResult<InventoryList>> GrantAsync(this IServerInventoryClient inventory, string item, long amount = 1,
            CancellationToken cancellationToken = default) =>
            Send(inventory, InventoryOperation.Grant(item, amount), cancellationToken);

        /// <summary>
        /// Give <paramref name="amount"/> instances of an instanced <paramref name="item"/>, each starting with
        /// <paramref name="data"/> instead of the catalog's (a drop with rolled stats). See <see cref="InventoryOperation.Grant(string, long, object)"/>.
        /// </summary>
        public static Task<HttpResult<InventoryList>> GrantAsync(this IServerInventoryClient inventory, string item, long amount, object data,
            CancellationToken cancellationToken = default) =>
            Send(inventory, InventoryOperation.Grant(item, amount, data), cancellationToken);

        /// <summary>Take these instances of an instanced <paramref name="item"/> away. See <see cref="InventoryOperation.ConsumeInstances"/>.</summary>
        public static Task<HttpResult<InventoryList>> ConsumeInstancesAsync(this IPlayerInventoryClient inventory, string item, IReadOnlyList<string> instanceIds,
            CancellationToken cancellationToken = default) =>
            Send(inventory, InventoryOperation.ConsumeInstances(item, instanceIds), cancellationToken);

        /// <summary>End a timed item now (a refund). See <see cref="InventoryOperation.Revoke"/>.</summary>
        public static Task<HttpResult<InventoryList>> RevokeAsync(this IServerInventoryClient inventory, string item,
            CancellationToken cancellationToken = default) =>
            Send(inventory, InventoryOperation.Revoke(item), cancellationToken);

        /// <summary>
        /// Change one instance's data or <see cref="InventoryInstance.bound"/>, optionally only at
        /// <paramref name="ifVersion"/>. See <see cref="InventoryOperation.Update"/>.
        /// </summary>
        public static Task<HttpResult<InventoryList>> UpdateInstanceAsync(this IServerInventoryClient inventory, string instanceId, object data = null,
            bool? bound = null, int? ifVersion = null, CancellationToken cancellationToken = default) =>
            Send(inventory, InventoryOperation.Update(instanceId, data, bound, ifVersion), cancellationToken);

        static Task<HttpResult<InventoryList>> Send(IPlayerInventoryClient inventory, InventoryOperation operation, CancellationToken cancellationToken)
        {
            if (inventory == null) throw new ArgumentNullException(nameof(inventory));
            return inventory.UpdateAsync(new[] { operation }, cancellationToken);
        }
    }

    /// <summary>
    /// The signed-in player's inventory and the project's catalog (<c>PurrServices.inventory</c>). An entity's
    /// is <see cref="PlayerEntityHandle.inventory"/>; a server's view of any player's is <see cref="PlayerServerClient.Inventory"/>.
    /// </summary>
    public sealed class PlayerInventoryService : IPlayerInventoryClient, IItemCatalogClient
    {
        internal const string BasePath = "/api/player/inventory";
        internal const string CatalogPath = "/api/catalog";
        readonly ServiceHttp _http;
        readonly string _inventoryPath;

        public PlayerInventoryService(ServiceHttp http) : this(http, BasePath) { }

        /// <summary>The same client over another holder's route: an entity's, or a trusted server naming a player.</summary>
        internal PlayerInventoryService(ServiceHttp http, string inventoryPath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _inventoryPath = inventoryPath;
        }

        public Task<HttpResult<ItemCatalog>> GetCatalogAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<ItemCatalog>(CatalogPath, cancellationToken);

        public Task<HttpResult<InventoryList>> GetAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<InventoryList>(_inventoryPath, cancellationToken);

        public Task<HttpResult<InventoryList>> UpdateAsync(IReadOnlyList<InventoryOperation> operations, CancellationToken cancellationToken = default)
        {
            if (operations == null) throw new ArgumentNullException(nameof(operations));
            if (operations.Count < 1 || operations.Count > PlayerDataLimits.MaxInventoryOperations)
                throw new ArgumentException($"A change has 1 to {PlayerDataLimits.MaxInventoryOperations} operations (max {PlayerDataLimits.MaxInventoryOperations}); this one has {operations.Count}. Split it into several.", nameof(operations));
            var items = new HashSet<string>(StringComparer.Ordinal);
            var instances = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < operations.Count; i++)
            {
                var operation = operations[i] ?? throw new ArgumentException($"Operation {i} is null", nameof(operations));
                // An update names an instance, not an item: items are counted once among the others.
                if (operation.item != null && !items.Add(operation.item))
                    throw new ArgumentException($"Operation {i} changes '{operation.item}' again: each item once per change", nameof(operations));
                var named = operation.instance != null ? new[] { operation.instance } : (IEnumerable<string>)operation.instances ?? Array.Empty<string>();
                foreach (var id in named)
                {
                    if (!instances.Add(id))
                        throw new ArgumentException($"Operation {i} names instance '{id}' again: each instance once per change", nameof(operations));
                    if (instances.Count > PlayerDataLimits.MaxInstancesPerRequest)
                        throw new ArgumentException($"A change names at most {PlayerDataLimits.MaxInstancesPerRequest} instances (max {PlayerDataLimits.MaxInstancesPerRequest}). Split it into several.", nameof(operations));
                }
            }
            return _http.PostAsync<InventoryList>(_inventoryPath, new Dictionary<string, object> { ["operations"] = operations }, cancellationToken);
        }

        public Task<HttpResult<InventoryHistoryPage>> GetHistoryAsync(int limit = PlayerDataLimits.DefaultInventoryHistoryPage, string before = null,
            CancellationToken cancellationToken = default) =>
            _http.GetAsync<InventoryHistoryPage>(HistoryPath(_inventoryPath, limit, before), cancellationToken);

        internal static string HistoryPath(string inventoryPath, int limit, string before)
        {
            if (limit < 1 || limit > PlayerDataLimits.MaxInventoryHistoryPage)
                throw new ArgumentException($"A history page has 1 to {PlayerDataLimits.MaxInventoryHistoryPage} entries (max {PlayerDataLimits.MaxInventoryHistoryPage}); asked for {limit}", nameof(limit));
            var query = "?limit=" + limit.ToString(CultureInfo.InvariantCulture);
            if (before != null)
            {
                if (!IsCursor(before))
                    throw new ArgumentException("before is the next of the page before: 48 letters, digits, '_' or '-'", nameof(before));
                query += "&before=" + before;
            }
            return inventoryPath + "/history" + query;
        }

        /// <summary>An opaque history cursor: 48 characters of base64url (nothing to escape).</summary>
        static bool IsCursor(string cursor)
        {
            if (cursor.Length != 48) return false;
            foreach (var c in cursor)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')) return false;
            return true;
        }
    }

    /// <summary>The same inventory client, typed for a trusted server so that it can grant.</summary>
    sealed class ServerInventoryClient : IServerInventoryClient
    {
        readonly PlayerInventoryService _inventory;

        internal ServerInventoryClient(ServiceHttp http, string inventoryPath) => _inventory = new PlayerInventoryService(http, inventoryPath);

        public Task<HttpResult<InventoryList>> GetAsync(CancellationToken cancellationToken = default) => _inventory.GetAsync(cancellationToken);

        public Task<HttpResult<InventoryList>> UpdateAsync(IReadOnlyList<InventoryOperation> operations, CancellationToken cancellationToken = default) =>
            _inventory.UpdateAsync(operations, cancellationToken);

        public Task<HttpResult<InventoryHistoryPage>> GetHistoryAsync(int limit = PlayerDataLimits.DefaultInventoryHistoryPage, string before = null,
            CancellationToken cancellationToken = default) =>
            _inventory.GetHistoryAsync(limit, before, cancellationToken);
    }
}
