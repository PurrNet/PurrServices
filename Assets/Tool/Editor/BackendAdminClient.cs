using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// PurrNet Backend's Admin API: the project's configuration, changed with the project's admin
    /// key (<c>ak_...</c>). Today that is the access policy: what a player's own client may read
    /// and write.
    ///
    /// It lives in the editor assembly on purpose, so it cannot be compiled into a game or a game
    /// server: an admin key belongs to the studio's own tooling (an editor script, a deploy step,
    /// CI). Supply the key at the moment it is used, from the environment
    /// (<see cref="AdminKeyVariable"/>); never store it in a settings asset, EditorPrefs or a file
    /// of the project.
    ///
    /// Each key does one job. An admin key cannot read or change any player's data
    /// (<see cref="PlayerServerClient"/> and the secret key do that), and a secret key cannot
    /// change configuration: a game server that is broken into cannot rewrite the rules it runs under.
    /// </summary>
    public sealed class BackendAdminClient
    {
        /// <summary>The environment variable the admin key is conventionally supplied in.</summary>
        public const string AdminKeyVariable = "PURR_ADMIN_KEY";

        const string PolicyPath = "/api/admin/policy";
        const string StatsPath = "/api/admin/stats";
        const string ItemsPath = "/api/admin/items";
        const string SeasonsPath = "/api/admin/seasons";
        const string PublisherPath = "/api/admin/publisher/data";
        const string ProjectPath = "/api/admin/project/data";
        const string PaymentsPath = "/api/admin/payments";
        readonly ServiceHttp _http;

        public BackendAdminClient(string backendUrl, string adminApiKey, string scope = PurrServicesSettings.DefaultBuildScope)
        {
            if (!ServiceHttp.IsSecureUrl(backendUrl))
                throw new ArgumentException("An HTTPS backend URL is required (plain HTTP is accepted only for this machine)", nameof(backendUrl));
            if (string.IsNullOrWhiteSpace(adminApiKey) || !adminApiKey.Trim().StartsWith("ak_", StringComparison.Ordinal))
                throw new ArgumentException("A project admin key (ak_...) is required; a public or secret key cannot change configuration", nameof(adminApiKey));
            if (string.IsNullOrWhiteSpace(scope)) throw new ArgumentException("Scope is required", nameof(scope));

            var url = backendUrl.Trim().TrimEnd('/');
            var key = adminApiKey.Trim();
            var trimmedScope = scope.Trim();
            // No player session: an admin key touches no player.
            _http = new ServiceHttp(() => url, () => key, () => trimmedScope, () => PurrServicesSettings.DefaultLobbyCompatibility, () => null, () => null)
            {
                requireSecureTransport = true
            };
        }

        /// <summary>Transport injection for contract tests.</summary>
        public BackendAdminClient(ServiceHttp adminHttp) => _http = adminHttp ?? throw new ArgumentNullException(nameof(adminHttp));

        /// <summary>
        /// A client using the key in <see cref="AdminKeyVariable"/>, or null when it is not set.
        /// </summary>
        public static BackendAdminClient FromEnvironment(string scope = PurrServicesSettings.DefaultBuildScope)
        {
            var key = Environment.GetEnvironmentVariable(AdminKeyVariable);
            return string.IsNullOrWhiteSpace(key) ? null : new BackendAdminClient(PurrServicesSettings.backendUrl, key, scope);
        }

        /// <summary>The access policy in force for this project and scope.</summary>
        public Task<HttpResult<PlayerAccessPolicyState>> GetPolicyAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerAccessPolicyState>(PolicyPath, cancellationToken);

        /// <summary>
        /// Replace the access policy. An invalid one changes nothing and fails with
        /// <see cref="PlayerDataErrors.InvalidPolicy"/>; the error names the field and what is allowed there.
        /// </summary>
        public Task<HttpResult<PlayerAccessPolicyState>> SetPolicyAsync(PlayerAccessPolicy policy, CancellationToken cancellationToken = default)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            return _http.PutAsync<PlayerAccessPolicyState>(PolicyPath, policy, cancellationToken);
        }

        /// <summary>
        /// Every publisher value: the values shared by all projects of the account that owns this one
        /// (see <see cref="IPublisherDataClient"/>). What is written here reaches every one of those games.
        /// </summary>
        public Task<HttpResult<PlayerDataList>> ListPublisherDataAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataList>(PublisherPath, cancellationToken);

        public Task<HttpResult<PlayerDataEntry<T>>> GetPublisherDataAsync<T>(string key, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataEntry<T>>(PublisherKeyPath(key), cancellationToken);

        /// <summary>Write a publisher value, replacing whatever is there. A name starting with <c>private.</c> is hidden from players.</summary>
        public Task<HttpResult<PlayerDataEntry<T>>> SetPublisherDataAsync<T>(string key, T value, CancellationToken cancellationToken = default) =>
            _http.PutAsync<PlayerDataEntry<T>>(PublisherKeyPath(key), new Dictionary<string, object> { ["value"] = value }, cancellationToken);

        /// <summary>
        /// Write only if the stored version is <paramref name="ifVersion"/> (0 = only if it does not exist yet);
        /// otherwise fails with <see cref="PlayerDataErrors.VersionConflict"/>: somebody else changed it first.
        /// </summary>
        public Task<HttpResult<PlayerDataEntry<T>>> SetPublisherDataAsync<T>(string key, T value, int ifVersion, CancellationToken cancellationToken = default)
        {
            if (ifVersion < 0) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A version is zero (the key must not exist) or greater");
            return _http.PutAsync<PlayerDataEntry<T>>(PublisherKeyPath(key),
                new Dictionary<string, object> { ["value"] = value, ["ifVersion"] = ifVersion }, cancellationToken);
        }

        /// <summary>Remove a publisher value: every game of the account stops seeing it.</summary>
        public Task<HttpResult<PlayerDeleteResult>> DeletePublisherDataAsync(string key, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerDeleteResult>(PublisherKeyPath(key), cancellationToken: cancellationToken);

        static string PublisherKeyPath(string key) => PublisherPath + "/" + PlayerDataName.Require(key, nameof(key));

        /// <summary>
        /// Every project value: this game's shared data, <c>private.</c> names included (see
        /// <see cref="IProjectDataClient"/>). What a game's server writes with <c>PlayerServerClient.ProjectData</c>
        /// is the same data.
        /// </summary>
        public Task<HttpResult<PlayerDataList>> ListProjectDataAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataList>(ProjectPath, cancellationToken);

        public Task<HttpResult<PlayerDataEntry<T>>> GetProjectDataAsync<T>(string key, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataEntry<T>>(ProjectKeyPath(key), cancellationToken);

        /// <summary>Write a project value, replacing whatever is there. A name starting with <c>private.</c> is hidden from players.</summary>
        public Task<HttpResult<PlayerDataEntry<T>>> SetProjectDataAsync<T>(string key, T value, CancellationToken cancellationToken = default) =>
            _http.PutAsync<PlayerDataEntry<T>>(ProjectKeyPath(key), new Dictionary<string, object> { ["value"] = value }, cancellationToken);

        /// <summary>
        /// Write only if the stored version is <paramref name="ifVersion"/> (0 = only if it does not exist yet);
        /// otherwise fails with <see cref="PlayerDataErrors.VersionConflict"/>.
        /// </summary>
        public Task<HttpResult<PlayerDataEntry<T>>> SetProjectDataAsync<T>(string key, T value, int ifVersion, CancellationToken cancellationToken = default)
        {
            var path = ProjectKeyPath(key);
            if (ifVersion < 0) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A version is zero (the key must not exist) or greater");
            return _http.PutAsync<PlayerDataEntry<T>>(path,
                new Dictionary<string, object> { ["value"] = value, ["ifVersion"] = ifVersion }, cancellationToken);
        }

        /// <summary>Remove a project value: players stop seeing it.</summary>
        public Task<HttpResult<PlayerDeleteResult>> DeleteProjectDataAsync(string key, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerDeleteResult>(ProjectKeyPath(key), cancellationToken: cancellationToken);

        /// <summary>
        /// Remove only if the stored version is <paramref name="ifVersion"/> (1 or more); otherwise fails with
        /// <see cref="PlayerDataErrors.VersionConflict"/>.
        /// </summary>
        public Task<HttpResult<PlayerDeleteResult>> DeleteProjectDataAsync(string key, int ifVersion, CancellationToken cancellationToken = default)
        {
            var path = ProjectKeyPath(key);
            if (ifVersion < 1) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A delete's version is 1 or greater: there is nothing to delete at 0");
            return _http.DeleteAsync<PlayerDeleteResult>(path + "?ifVersion=" + ifVersion.ToString(CultureInfo.InvariantCulture), cancellationToken: cancellationToken);
        }

        static string ProjectKeyPath(string key) => ProjectPath + "/" + PlayerDataName.Require(key, nameof(key));

        /// <summary>Go back to the built-in default policy.</summary>
        public Task<HttpResult<PlayerAccessPolicyState>> ResetPolicyAsync(CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerAccessPolicyState>(PolicyPath, cancellationToken: cancellationToken);

        /// <summary>The project's stats for this scope: which exist, how a write changes each, when they start over, who writes them.</summary>
        public Task<HttpResult<StatDefinitionsState>> GetStatDefinitionsAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<StatDefinitionsState>(StatsPath, cancellationToken);

        /// <summary>
        /// Replace the stat definitions. A stat left out is removed and every value held for it is deleted; so are
        /// the values of a stat whose <see cref="StatDefinition.reset"/> changes. An invalid set changes nothing and
        /// fails with <see cref="PlayerDataErrors.InvalidStats"/>, naming the field and what is allowed there.
        /// </summary>
        public Task<HttpResult<StatDefinitionsState>> SetStatDefinitionsAsync(StatDefinitions definitions, CancellationToken cancellationToken = default)
        {
            if (definitions == null) throw new ArgumentNullException(nameof(definitions));
            var stats = definitions.stats ?? throw new ArgumentException("stats is required (it may be empty)", nameof(definitions));
            if (stats.Length > PlayerDataLimits.MaxStats)
                throw new ArgumentException($"A project defines at most {PlayerDataLimits.MaxStats} stats per scope (max {PlayerDataLimits.MaxStats}); these are {stats.Length}", nameof(definitions));
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < stats.Length; i++)
            {
                var stat = stats[i] ?? throw new ArgumentException($"Stat {i} is null", nameof(definitions));
                PlayerDataName.Require(stat.name, nameof(definitions));
                if (!names.Add(stat.name))
                    throw new ArgumentException($"Stat {i} defines '{stat.name}' again: each stat once", nameof(definitions));
                foreach (var (bound, label) in new[] { (stat.min, "min"), (stat.max, "max") })
                    if (bound < -PlayerDataLimits.MaxStatValue || bound > PlayerDataLimits.MaxStatValue)
                        throw new ArgumentException($"Stat {i} '{stat.name}': {label} is a whole number from -{PlayerDataLimits.MaxStatValue} to {PlayerDataLimits.MaxStatValue} (max {PlayerDataLimits.MaxStatValue}); it was {bound}", nameof(definitions));
                if (stat.min > stat.max)
                    throw new ArgumentException($"Stat {i} '{stat.name}': min ({stat.min}) is more than max ({stat.max})", nameof(definitions));
                if (stat.maxChange < 1 || stat.maxChange > PlayerDataLimits.MaxStatValue)
                    throw new ArgumentException($"Stat {i} '{stat.name}': maxChange is a whole number from 1 to {PlayerDataLimits.MaxStatValue}, or null for no limit; it was {stat.maxChange}", nameof(definitions));
                if (stat.entity != null && !PlayerEntityTypes.IsValidType(stat.entity))
                    throw new ArgumentException($"Stat {i} '{stat.name}': entity is an entity type name (e.g. \"characters\"), or null for a stat kept per player; it was \"{stat.entity}\"", nameof(definitions));
            }
            return _http.PutAsync<StatDefinitionsState>(StatsPath, definitions, cancellationToken);
        }

        /// <summary>Remove every stat definition, and with them every stat value of every player of this project and scope.</summary>
        public Task<HttpResult<StatDefinitionsState>> ResetStatDefinitionsAsync(CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<StatDefinitionsState>(StatsPath, cancellationToken: cancellationToken);

        /// <summary>The project's item catalog for this scope: items and currencies, prices, stack limits, who consumes each.</summary>
        public Task<HttpResult<ItemCatalogState>> GetItemCatalogAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<ItemCatalogState>(ItemsPath, cancellationToken);

        /// <summary>
        /// Replace the item catalog. An item left out, or whose <see cref="ItemDefinition.entity"/> changes, loses every
        /// stack held of it; any other change (a price, <see cref="ItemDefinition.maxStack"/>, who consumes it) keeps the
        /// stacks. See which first with <see cref="CheckItemCatalogAsync"/>. An invalid catalog changes nothing and fails
        /// with <see cref="PlayerDataErrors.InvalidItems"/>, naming the field and what is allowed there. Every player reads
        /// the catalog: put nothing secret in it.
        /// </summary>
        public Task<HttpResult<ItemCatalogState>> SetItemCatalogAsync(ItemCatalog catalog, CancellationToken cancellationToken = default)
        {
            RequireCatalog(catalog);
            return _http.PutAsync<ItemCatalogState>(ItemsPath, catalog, cancellationToken);
        }

        /// <summary>
        /// Judge a catalog as <see cref="SetItemCatalogAsync"/> would, against the stored one, and store nothing: whether
        /// it is valid (else <see cref="ItemCatalogCheck.problems"/>) and which items would lose their stacks.
        /// </summary>
        public Task<HttpResult<ItemCatalogCheck>> CheckItemCatalogAsync(ItemCatalog catalog, CancellationToken cancellationToken = default)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            return _http.PostAsync<ItemCatalogCheck>(ItemsPath + "/check", catalog, cancellationToken);
        }

        /// <summary>Remove every item, and with them every stack of every player and entity of this project and scope.</summary>
        public Task<HttpResult<ItemCatalogState>> ResetItemCatalogAsync(CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<ItemCatalogState>(ItemsPath, cancellationToken: cancellationToken);

        /// <summary>The checks of a catalog that need no other item; prices against the other items are the service's.</summary>
        static void RequireCatalog(ItemCatalog catalog)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            var items = catalog.items ?? throw new ArgumentException("items is required (it may be empty)", nameof(catalog));
            if (items.Length > PlayerDataLimits.MaxItems)
                throw new ArgumentException($"A catalog defines at most {PlayerDataLimits.MaxItems} items per scope (max {PlayerDataLimits.MaxItems}); this one has {items.Length}", nameof(catalog));
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i] ?? throw new ArgumentException($"Item {i} is null", nameof(catalog));
                PlayerDataName.Require(item.name, nameof(catalog));
                if (!names.Add(item.name))
                    throw new ArgumentException($"Item {i} defines '{item.name}' again: each item once", nameof(catalog));
                if (!ItemKind.IsValid(item.kind))
                    throw new ArgumentException($"Item {i} '{item.name}': kind is \"{ItemKind.Item}\" or \"{ItemKind.Currency}\"; it was \"{item.kind}\"", nameof(catalog));
                if (!ItemConsumer.IsValid(item.consume))
                    throw new ArgumentException($"Item {i} '{item.name}': consume is \"{ItemConsumer.Server}\" or \"{ItemConsumer.Player}\"; it was \"{item.consume}\"", nameof(catalog));
                if (item.maxStack < 1 || item.maxStack > PlayerDataLimits.MaxItemCount)
                    throw new ArgumentException($"Item {i} '{item.name}': maxStack is a whole number from 1 to {PlayerDataLimits.MaxItemCount}, or null for the default; it was {item.maxStack}", nameof(catalog));
                if (item.price != null)
                {
                    if (item.price.Count < 1 || item.price.Count > PlayerDataLimits.MaxPriceCurrencies)
                        throw new ArgumentException($"Item {i} '{item.name}': a price names 1 to {PlayerDataLimits.MaxPriceCurrencies} currencies (max {PlayerDataLimits.MaxPriceCurrencies}), or is null for an item only granted", nameof(catalog));
                    foreach (var pair in item.price)
                    {
                        PlayerDataName.Require(pair.Key, nameof(catalog));
                        if (pair.Value < 1 || pair.Value > PlayerDataLimits.MaxItemCount)
                            throw new ArgumentException($"Item {i} '{item.name}': the price in '{pair.Key}' is a whole number from 1 to {PlayerDataLimits.MaxItemCount}; it was {pair.Value}", nameof(catalog));
                    }
                }
                if (item.entity != null && !PlayerEntityTypes.IsValidType(item.entity))
                    throw new ArgumentException($"Item {i} '{item.name}': entity is an entity type name (e.g. \"characters\"), or null for an item kept per player; it was \"{item.entity}\"", nameof(catalog));
                if (item.description != null && item.description.Length > PlayerDataLimits.MaxItemDescriptionLength)
                    throw new ArgumentException($"Item {i} '{item.name}': a description has at most {PlayerDataLimits.MaxItemDescriptionLength} characters (max {PlayerDataLimits.MaxItemDescriptionLength})", nameof(catalog));
                if (item.duration != null && (item.duration < PlayerDataLimits.MinItemDuration || item.duration > PlayerDataLimits.MaxItemDuration))
                    throw new ArgumentException($"Item {i} '{item.name}': duration is {PlayerDataLimits.MinItemDuration} to {PlayerDataLimits.MaxItemDuration} seconds (max {PlayerDataLimits.MaxItemDuration}), or null for an item that is not timed; it was {item.duration}", nameof(catalog));
                RequireGrants(item.contents, $"Item {i} '{item.name}': contents");
                RequireGrants(item.consumeGrants, $"Item {i} '{item.name}': consumeGrants");
                if (item.purchaseLimit != null)
                {
                    if (item.purchaseLimit.count < 1 || item.purchaseLimit.count > PlayerDataLimits.MaxPurchaseLimit)
                        throw new ArgumentException($"Item {i} '{item.name}': purchaseLimit.count is 1 to {PlayerDataLimits.MaxPurchaseLimit} (max {PlayerDataLimits.MaxPurchaseLimit}); it was {item.purchaseLimit.count}", nameof(catalog));
                    if (!PurchasePeriod.IsValid(item.purchaseLimit.per))
                        throw new ArgumentException($"Item {i} '{item.name}': purchaseLimit.per is \"ever\", \"daily\", \"weekly\" or \"monthly\"; it was \"{item.purchaseLimit.per}\"", nameof(catalog));
                    if (!item.isForSale)
                        throw new ArgumentException($"Item {i} '{item.name}': only an item with a price is bought, so only it has a purchaseLimit", nameof(catalog));
                }
                if (item.data != null)
                {
                    if (!item.instanced) throw new ArgumentException($"Item {i} '{item.name}': only an instanced item has data", nameof(catalog));
                    var bytes = System.Text.Encoding.UTF8.GetByteCount(item.data.ToString(Newtonsoft.Json.Formatting.None));
                    if (bytes > PlayerDataLimits.MaxInstanceDataBytes)
                        throw new ArgumentException($"Item {i} '{item.name}': data is at most {PlayerDataLimits.MaxInstanceDataBytes} bytes as JSON (max {PlayerDataLimits.MaxInstanceDataBytes}); it is {bytes}", nameof(catalog));
                }
                if (item.paid && !item.isCurrency)
                    throw new ArgumentException($"Item {i} '{item.name}': only a currency is paid (bought with real money)", nameof(catalog));
            }
            RequireProducts(catalog.products);
            var passes = catalog.passes ?? Array.Empty<PassDefinition>();
            if (passes.Length > PlayerDataLimits.MaxPasses)
                throw new ArgumentException($"A catalog defines at most {PlayerDataLimits.MaxPasses} battle passes (max {PlayerDataLimits.MaxPasses}); this one has {passes.Length}", nameof(catalog));
            for (int p = 0; p < passes.Length; p++)
            {
                var pass = passes[p] ?? throw new ArgumentException($"Pass {p} is null", nameof(catalog));
                PlayerDataName.Require(pass.season, nameof(catalog));
                PlayerDataName.Require(pass.stat, nameof(catalog));
                PlayerDataName.Require(pass.pass, nameof(catalog));
                var tiers = pass.tiers ?? Array.Empty<PassTier>();
                if (tiers.Length < 1 || tiers.Length > PlayerDataLimits.MaxPassTiers)
                    throw new ArgumentException($"Pass {p} '{pass.season}': 1 to {PlayerDataLimits.MaxPassTiers} tiers (max {PlayerDataLimits.MaxPassTiers}); it has {tiers.Length}", nameof(catalog));
                for (int t = 0; t < tiers.Length; t++)
                {
                    var tier = tiers[t] ?? throw new ArgumentException($"Pass {p} tier {t + 1} is null", nameof(catalog));
                    if (tier.at < 0 || tier.at > PlayerDataLimits.MaxItemCount || (t > 0 && tier.at <= tiers[t - 1].at))
                        throw new ArgumentException($"Pass {p} '{pass.season}' tier {t + 1}: at is 0 to {PlayerDataLimits.MaxItemCount}, strictly increasing; it was {tier.at}", nameof(catalog));
                    if (tier.free == null && tier.premium == null)
                        throw new ArgumentException($"Pass {p} '{pass.season}' tier {t + 1}: free, premium or both", nameof(catalog));
                    RequireGrants(tier.free, $"Pass {p} '{pass.season}' tier {t + 1}: free");
                    RequireGrants(tier.premium, $"Pass {p} '{pass.season}' tier {t + 1}: premium");
                }
            }
            var trading = catalog.trading;
            if (trading != null)
            {
                if (trading.with != null && !TradeWith.IsValid(trading.with))
                    throw new ArgumentException($"trading.with is \"none\", \"friends\" or \"anyone\"; it was \"{trading.with}\"", nameof(catalog));
                if (trading.approval != null && trading.approval != "none" && trading.approval != "server")
                    throw new ArgumentException($"trading.approval is \"none\" or \"server\"; it was \"{trading.approval}\"", nameof(catalog));
                RequireRange(trading.approvalWindow, PlayerDataLimits.MinOfferSeconds, PlayerDataLimits.MaxOfferSeconds, "trading.approvalWindow");
                RequireRange(trading.hold, 0, 30 * 86400, "trading.hold");
                RequireRange(trading.maxOpenOffers, 1, 50, "trading.maxOpenOffers");
                RequireRange(trading.maxOffersPerPair, 1, 50, "trading.maxOffersPerPair");
                RequireRange(trading.maxLines, 1, PlayerDataLimits.MaxTradeLines, "trading.maxLines");
                RequireRange(trading.offerTtl, PlayerDataLimits.MinOfferSeconds, PlayerDataLimits.MaxOfferSeconds, "trading.offerTtl");
                if (trading.dailyLimit != null)
                    foreach (var pair in trading.dailyLimit)
                    {
                        PlayerDataName.Require(pair.Key, nameof(catalog));
                        RequireRange(pair.Value, 1, PlayerDataLimits.MaxItemCount, "trading.dailyLimit." + pair.Key);
                    }
            }
        }

        /// <summary>
        /// The checks of the products that need neither the items nor the providers: ids, titles, grants, prices, limits,
        /// at least one store each. What each provider's entry may hold is the service's (<c>/api/schema/items</c>).
        /// </summary>
        static void RequireProducts(ProductDefinition[] products)
        {
            if (products == null) return;
            if (products.Length > PlayerDataLimits.MaxProducts)
                throw new ArgumentException($"A catalog defines at most {PlayerDataLimits.MaxProducts} products (max {PlayerDataLimits.MaxProducts}); this one has {products.Length}", "catalog");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < products.Length; i++)
            {
                var product = products[i] ?? throw new ArgumentException($"Product {i} is null", "catalog");
                PlayerDataName.Require(product.id, "catalog");
                if (!ids.Add(product.id)) throw new ArgumentException($"Product {i} defines '{product.id}' again: each product once", "catalog");
                var what = $"Product {i} '{product.id}'";
                if (string.IsNullOrEmpty(product.title) || product.title.Length > PlayerDataLimits.MaxProductTitleLength || HasControl(product.title))
                    throw new ArgumentException($"{what}: title is one line of 1 to {PlayerDataLimits.MaxProductTitleLength} characters (max {PlayerDataLimits.MaxProductTitleLength})", "catalog");
                if (product.description != null && product.description.Length > PlayerDataLimits.MaxItemDescriptionLength)
                    throw new ArgumentException($"{what}: a description has at most {PlayerDataLimits.MaxItemDescriptionLength} characters (max {PlayerDataLimits.MaxItemDescriptionLength})", "catalog");
                if (product.grants == null) throw new ArgumentException($"{what}: grants is required: what one purchase gives", "catalog");
                RequireGrants(product.grants, $"{what}: grants");
                if (product.prices != null)
                {
                    if (product.prices.Count < 1 || product.prices.Count > PlayerDataLimits.MaxProductCurrencies)
                        throw new ArgumentException($"{what}: prices names 1 to {PlayerDataLimits.MaxProductCurrencies} currencies (max {PlayerDataLimits.MaxProductCurrencies}), or is null", "catalog");
                    foreach (var pair in product.prices)
                    {
                        if (!PurchaseFields.IsCurrencyCode(pair.Key))
                            throw new ArgumentException($"{what}: a price's currency is an ISO 4217 code in upper case (USD, EUR); it was \"{pair.Key}\"", "catalog");
                        if (pair.Value < 1 || pair.Value > PlayerDataLimits.MaxProductPrice)
                            throw new ArgumentException($"{what}: the price in {pair.Key} is in its minor unit (cents), 1 to {PlayerDataLimits.MaxProductPrice}; it was {pair.Value}", "catalog");
                    }
                }
                if (product.limit != null && (product.limit < 1 || product.limit > PlayerDataLimits.MaxPurchaseLimit))
                    throw new ArgumentException($"{what}: limit is 1 to {PlayerDataLimits.MaxPurchaseLimit} purchases per player (max {PlayerDataLimits.MaxPurchaseLimit}), or null; it was {product.limit}", "catalog");
                if (product.stores == null || product.stores.Count == 0)
                    throw new ArgumentException($"{what}: stores names at least one payment provider, each with its entry ({{}} sells it at its prices)", "catalog");
                foreach (var pair in product.stores)
                {
                    if (!PaymentProviderIds.IsWellFormed(pair.Key))
                        throw new ArgumentException($"{what}: \"{pair.Key}\" is not a payment provider id (PaymentProviderIds)", "catalog");
                    if (pair.Value == null) throw new ArgumentException($"{what}: the entry for {pair.Key} is an object ({{}} sells it at its prices)", "catalog");
                }
                if (product.storeProductId != null)
                    throw new ArgumentException($"{what}: storeProductId is what a game is offered; a product names each store's id in its stores entry", "catalog");
            }
        }

        static bool HasControl(string text)
        {
            foreach (var c in text)
                if (c < ' ' || c == '\u007f') return true;
            return false;
        }

        /// <summary>
        /// Every payment provider this backend has, and for each this project's settings in this scope: switched on or not,
        /// the settings that are not secret, which secrets are set (by name only) and the webhook URL to give the store.
        /// </summary>
        public Task<HttpResult<PaymentProvidersState>> GetPaymentProvidersAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PaymentProvidersState>(PaymentsPath, cancellationToken);

        /// <summary>One provider's settings for this project and scope, as <see cref="GetPaymentProvidersAsync"/>.</summary>
        public Task<HttpResult<PaymentProviderState>> GetPaymentProviderAsync(string provider, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PaymentProviderState>(PaymentProviderPath(provider), cancellationToken);

        /// <summary>
        /// Switch a provider on or off (<paramref name="enabled"/>; null keeps it) and change its settings: a value sets one,
        /// null removes it, and one left out stays (a secret is never sent back, so it is set once and kept). Switching on
        /// needs every required setting. A secret goes to the service only, sealed there; never keep it in the project.
        /// The test store takes no settings; it is never offered in <c>production</c>.
        /// </summary>
        public Task<HttpResult<PaymentProviderState>> SetPaymentProviderAsync(string provider, bool? enabled, IReadOnlyDictionary<string, string> settings = null,
            CancellationToken cancellationToken = default)
        {
            var path = PaymentProviderPath(provider);
            var body = new Dictionary<string, object>();
            if (enabled != null) body["enabled"] = enabled.Value;
            if (settings != null) body["settings"] = settings;
            return _http.PutAsync<PaymentProviderState>(path, body, cancellationToken);
        }

        /// <summary>Remove a provider's settings and secrets for this project and scope: it is no longer offered.</summary>
        public Task<HttpResult<PaymentProviderRemoval>> DeletePaymentProviderAsync(string provider, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PaymentProviderRemoval>(PaymentProviderPath(provider), cancellationToken: cancellationToken);

        /// <summary>The dashboard's "Test" button: the provider checks the settings against its store, changing nothing there.</summary>
        public Task<HttpResult<PaymentProviderTest>> TestPaymentProviderAsync(string provider, CancellationToken cancellationToken = default) =>
            _http.PostAsync<PaymentProviderTest>(PaymentProviderPath(provider) + "/test", new Dictionary<string, object>(), cancellationToken);

        static string PaymentProviderPath(string provider)
        {
            if (!PaymentProviderIds.IsWellFormed(provider))
                throw new ArgumentException("provider is a payment provider id (PaymentProviderIds): lower case, a-z 0-9 '-'", nameof(provider));
            return PaymentsPath + "/" + provider;
        }

        /// <summary>A bundle's contents, an item's consumeGrants or a tier's track: 1-10 items, each an amount from 1.</summary>
        static void RequireGrants(Dictionary<string, long> grants, string what)
        {
            if (grants == null) return;
            if (grants.Count < 1 || grants.Count > PlayerDataLimits.MaxGrantEntries)
                throw new ArgumentException($"{what} names 1 to {PlayerDataLimits.MaxGrantEntries} items (max {PlayerDataLimits.MaxGrantEntries}), or is null; it names {grants.Count}", "catalog");
            foreach (var pair in grants)
            {
                PlayerDataName.Require(pair.Key, "catalog");
                if (pair.Value < 1 || pair.Value > PlayerDataLimits.MaxItemCount)
                    throw new ArgumentException($"{what}: the amount of '{pair.Key}' is a whole number from 1 to {PlayerDataLimits.MaxItemCount}; it was {pair.Value}", "catalog");
            }
        }

        static void RequireRange(long? value, long min, long max, string what)
        {
            if (value != null && (value < min || value > max))
                throw new ArgumentException($"{what} is {min} to {max} (max {max}), or null for the default; it was {value}", "catalog");
        }

        /// <summary>
        /// Exactly what players read of the catalog in this scope (<see cref="IItemCatalogClient.GetCatalogAsync"/>), and
        /// each item it leaves out with why: unlisted, or kept per an entity type closed to players or not declared.
        /// </summary>
        public Task<HttpResult<ItemPlayerView>> GetItemPlayerViewAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<ItemPlayerView>(ItemsPath + "/player-view", cancellationToken);

        /// <summary>The project's season calendar for this scope.</summary>
        public Task<HttpResult<SeasonCalendarState>> GetSeasonCalendarAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<SeasonCalendarState>(SeasonsPath, cancellationToken);

        /// <summary>
        /// Replace the season calendar. A season that started is history: its name and start never change, a running one's
        /// end moves only to a moment still ahead (every pass of it held moves with it), an ended one never changes and is
        /// removed only once its claims closed; otherwise <see cref="PlayerDataErrors.SeasonStarted"/> and nothing changes.
        /// A new season starts ahead of now. See first with <see cref="CheckSeasonCalendarAsync"/>.
        /// <paramref name="confirm"/>: needed only when the stored calendar cannot be read
        /// (<see cref="PlayerDataErrors.SeasonsUnreadable"/>): then which of its seasons started is unknown, and it is
        /// replaced knowingly.
        /// </summary>
        public Task<HttpResult<SeasonCalendarState>> SetSeasonCalendarAsync(SeasonCalendar calendar, bool confirm = false, CancellationToken cancellationToken = default)
        {
            RequireCalendar(calendar);
            return _http.PutAsync<SeasonCalendarState>(SeasonsPath + (confirm ? "?confirm=true" : ""), calendar, cancellationToken);
        }

        /// <summary>
        /// Judge a calendar as <see cref="SetSeasonCalendarAsync"/> would, now, and store nothing: whether it is valid
        /// (else <see cref="SeasonCalendarCheck.problems"/>), which started seasons it changes and which ended ones it
        /// removes with their claims.
        /// </summary>
        public Task<HttpResult<SeasonCalendarCheck>> CheckSeasonCalendarAsync(SeasonCalendar calendar, CancellationToken cancellationToken = default)
        {
            if (calendar == null) throw new ArgumentNullException(nameof(calendar));
            return _http.PostAsync<SeasonCalendarCheck>(SeasonsPath + "/check", calendar, cancellationToken);
        }

        /// <summary>
        /// Remove every season: refused while a season that started has claims open (<see cref="PlayerDataErrors.SeasonStarted"/>).
        /// <paramref name="confirm"/> as for <see cref="SetSeasonCalendarAsync"/>.
        /// </summary>
        public Task<HttpResult<SeasonCalendarState>> ResetSeasonCalendarAsync(bool confirm = false, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<SeasonCalendarState>(SeasonsPath + (confirm ? "?confirm=true" : ""), cancellationToken: cancellationToken);

        /// <summary>The checks of a calendar that need no clock and no stored calendar; what started is the service's to judge.</summary>
        static void RequireCalendar(SeasonCalendar calendar)
        {
            if (calendar == null) throw new ArgumentNullException(nameof(calendar));
            var seasons = calendar.seasons ?? throw new ArgumentException("seasons is required (it may be empty)", nameof(calendar));
            if (seasons.Length > PlayerDataLimits.MaxSeasons)
                throw new ArgumentException($"A calendar has at most {PlayerDataLimits.MaxSeasons} seasons (max {PlayerDataLimits.MaxSeasons}); this one has {seasons.Length}", nameof(calendar));
            var names = new HashSet<string>(StringComparer.Ordinal);
            DateTime? previousEnd = null;
            for (int i = 0; i < seasons.Length; i++)
            {
                var season = seasons[i] ?? throw new ArgumentException($"Season {i} is null", nameof(calendar));
                PlayerDataName.Require(season.name, nameof(calendar));
                if (!names.Add(season.name)) throw new ArgumentException($"Season {i} names '{season.name}' again: each once", nameof(calendar));
                var start = UtcTime(season.startsAt, $"Season {i} '{season.name}': startsAt");
                var end = UtcTime(season.endsAt, $"Season {i} '{season.name}': endsAt");
                if (end <= start) throw new ArgumentException($"Season {i} '{season.name}': endsAt is after startsAt", nameof(calendar));
                if ((end - start).TotalDays > PlayerDataLimits.MaxSeasonDays)
                    throw new ArgumentException($"Season {i} '{season.name}': at most {PlayerDataLimits.MaxSeasonDays} days long (max {PlayerDataLimits.MaxSeasonDays})", nameof(calendar));
                if (previousEnd != null && start < previousEnd)
                    throw new ArgumentException($"Season {i} '{season.name}' starts before the one before it ends: seasons never overlap, and are kept in order of their start", nameof(calendar));
                if (season.description != null && season.description.Length > PlayerDataLimits.MaxItemDescriptionLength)
                    throw new ArgumentException($"Season {i} '{season.name}': a description has at most {PlayerDataLimits.MaxItemDescriptionLength} characters (max {PlayerDataLimits.MaxItemDescriptionLength})", nameof(calendar));
                previousEnd = end;
            }
        }

        /// <summary>An ISO 8601 time in UTC ending in Z (<see cref="SeasonCalendar.Time"/> writes one).</summary>
        static DateTime UtcTime(string value, string what)
        {
            if (value == null || !value.EndsWith("Z", StringComparison.Ordinal)
                || !DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
                throw new ArgumentException($"{what} is an ISO 8601 time in UTC ending in Z (SeasonCalendar.Time writes one); it was \"{value}\"", "calendar");
            return at;
        }

        /// <summary>Records in one page of a log, at most.</summary>
        public const int MaxLogPage = 200;

        /// <summary>
        /// That account deletions, data exports and support views happened in this project and scope, newest
        /// first: what a studio shows a platform or a regulator. A record holds no data and no player id. With
        /// <paramref name="playerId"/>, only that player's: the answer to "did you delete my account?".
        /// Pass <see cref="LogPage{T}.next"/> as <paramref name="before"/> for the next page.
        /// </summary>
        public Task<HttpResult<LogPage<PrivacyLogRecord>>> GetPrivacyLogAsync(string playerId = null, int limit = 50, string before = null, CancellationToken cancellationToken = default)
        {
            var query = LogQuery(limit, before);
            if (playerId != null)
            {
                if (!PlayerDataName.IsValidPlayerId(playerId))
                    throw new ArgumentException("A player id looks like <provider>:<id>, e.g. steam:76561198000000000", nameof(playerId));
                query += "&playerId=" + Uri.EscapeDataString(playerId);
            }
            return _http.GetAsync<LogPage<PrivacyLogRecord>>(PrivacyLogPath + query, cancellationToken);
        }

        /// <summary>
        /// Who changed the access policy or the shared (publisher) data, and when, newest first. Names of keys,
        /// never values. Pass <see cref="LogPage{T}.next"/> as <paramref name="before"/> for the next page.
        /// </summary>
        public Task<HttpResult<LogPage<ConfigLogRecord>>> GetConfigLogAsync(int limit = 50, string before = null, CancellationToken cancellationToken = default) =>
            _http.GetAsync<LogPage<ConfigLogRecord>>(ConfigLogPath + LogQuery(limit, before), cancellationToken);

        const string PrivacyLogPath = "/api/admin/privacy-log";
        const string ConfigLogPath = "/api/admin/config-log";

        static string LogQuery(int limit, string before)
        {
            if (limit < 1 || limit > MaxLogPage)
                throw new ArgumentOutOfRangeException(nameof(limit), $"A page has 1 to {MaxLogPage} records (max {MaxLogPage})");
            var query = "?limit=" + limit.ToString(CultureInfo.InvariantCulture);
            if (before == null) return query;
            // A cursor is the id of a record from an earlier page: digits only, so it is sent as it is.
            if (before.Length == 0 || before.Length > 18) throw new ArgumentException("Pass the next value of an earlier page", nameof(before));
            foreach (var c in before)
            {
                if (c < '0' || c > '9')
                    throw new ArgumentException("Pass the next value of an earlier page", nameof(before));
            }
            return query + "&before=" + before;
        }
    }

    /// <summary>One page of a log, newest first.</summary>
    [Serializable]
    public sealed class LogPage<T>
    {
        public T[] records;
        /// <summary>Pass it as <c>before</c> for the next page; null when this is the last.</summary>
        public string next;
    }

    /// <summary>That a deletion, an export or a support view happened. Never the data, never the player id.</summary>
    [Serializable]
    public sealed class PrivacyLogRecord
    {
        public string id;
        /// <summary>One of <see cref="PlayerPrivacyAction"/>.</summary>
        public string action;
        /// <summary>One of <see cref="PlayerPrivacyActor"/>.</summary>
        public string actor;
        /// <summary>ISO 8601, UTC.</summary>
        public string at;
        /// <summary>For a deletion: how many values and files the access policy kept, by reason (<see cref="PlayerRetain"/>). Null otherwise.</summary>
        public Dictionary<string, int> retained;
        /// <summary>For a deletion: when the account was gone (ISO 8601, UTC). Null until then, and for other records.</summary>
        public string finishedAt;
    }

    /// <summary>One change to the configuration: what area, what was done, who did it.</summary>
    [Serializable]
    public sealed class ConfigLogRecord
    {
        public string id;
        /// <summary><c>policy</c>, <c>stats</c>, <c>items</c>, <c>seasons</c> or <c>publisher_data</c>.</summary>
        public string area;
        /// <summary>
        /// <c>replaced</c> or <c>reset</c> (the policy, the stat definitions), <c>created</c> (a stat a game server
        /// created by writing it), <c>written</c> or <c>deleted</c> (shared data).
        /// </summary>
        public string action;
        /// <summary>The shared data name or the created stat; null for the policy and a change of all stat definitions.</summary>
        public string key;
        /// <summary>False when another project of the same account made a shared data change; it is not named.</summary>
        public bool fromThisProject;
        public ConfigLogActor actor;
        /// <summary>ISO 8601, UTC.</summary>
        public string at;
    }

    [Serializable]
    public sealed class ConfigLogActor
    {
        /// <summary><c>dashboard</c> (a person on the website), <c>admin_key</c>, or <c>server_key</c> (a game server created a stat by writing it).</summary>
        public string kind;
        /// <summary>The person's name, or the key's label and prefix. Never a key.</summary>
        public string label;
    }

    /// <summary>One payment provider and this project's settings for it in one scope. Secrets only by name.</summary>
    [Serializable]
    public sealed class PaymentProviderState
    {
        /// <summary>One of <see cref="PaymentProviderIds"/>.</summary>
        public string id;
        public string title;
        /// <summary>One of <see cref="PaymentFlow"/>.</summary>
        public string flow;
        /// <summary>Where it is offered (<see cref="PaymentPlatform"/>).</summary>
        public string[] platforms;
        /// <summary>Every payment it takes is a sandbox one (the test store): never offered in <c>production</c>.</summary>
        public bool sandboxOnly;
        /// <summary>Settings were saved for it in this scope.</summary>
        public bool configured;
        public bool enabled;
        /// <summary>The settings that are not secret.</summary>
        public Dictionary<string, string> settings;
        /// <summary>The names of the secrets that are set; their values are never answered.</summary>
        public string[] secretsSet;
        /// <summary>Where the store sends its notifications for this project; null until saved (or without a public URL).</summary>
        public string webhookUrl;
        /// <summary>ISO 8601, UTC; null when never saved.</summary>
        public string updatedAt;
    }

    /// <summary>Every payment provider, with this project's settings in this scope.</summary>
    [Serializable]
    public sealed class PaymentProvidersState
    {
        public PaymentProviderState[] providers;
        /// <summary>The backend's own public URL (webhooks, the return page), or null when it has none.</summary>
        public string publicUrl;
    }

    /// <summary>A provider's settings removed.</summary>
    [Serializable]
    public sealed class PaymentProviderRemoval
    {
        public bool deleted;
        public PaymentProviderState provider;
    }

    /// <summary>The provider's check of the settings against its store.</summary>
    [Serializable]
    public sealed class PaymentProviderTest
    {
        public bool ok;
        /// <summary>For people; never a secret.</summary>
        public string message;
    }
}
