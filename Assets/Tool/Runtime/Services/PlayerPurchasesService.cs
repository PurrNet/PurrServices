using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>A player's purchases with real money, as their client or the game's server reads them.</summary>
    public interface IPurchaseOrdersClient
    {
        /// <summary>
        /// One order of the player; <see cref="PlayerDataErrors.OrderNotFound"/> otherwise. Reading a
        /// <see cref="PurchaseOrderState.Paid"/> order tries its grant again: the answer is <see cref="PurchaseOrderState.Granted"/>
        /// when it landed, or still paid with <see cref="PurchaseOrderResult.grantRefused"/> saying why not.
        /// </summary>
        Task<HttpResult<PurchaseOrderResult>> GetAsync(string orderId, CancellationToken cancellationToken = default);

        /// <summary>The player's newest <see cref="PlayerDataLimits.PurchaseOrdersShown"/> orders, newest first.</summary>
        Task<HttpResult<PurchaseOrderList>> ListAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The signed-in player's purchases with real money (<c>PurrServices.purchases</c>): what the game can sell on
    /// this platform, and buying it through a payment provider. The backend checks every payment with the store itself and
    /// grants what the product grants (<see cref="ProductDefinition.grants"/>) once, in the same step as it records the
    /// order. The game never grants: it only says what the store gave it.
    /// <para>
    /// Two ways to buy (<see cref="PaymentFlow"/>): a <b>receipt</b> store (Apple, Google Play) sells through its own SDK
    /// in the game (Unity IAP) and the game hands what it got to <see cref="RedeemAsync(PurchaseReceipt, CancellationToken)"/>;
    /// a <b>checkout</b> store (Steam, Stripe, Xsolla, the test store) is started here with <see cref="CheckoutAsync"/>, the
    /// player pays in the store's own UI, and the game finishes it (<see cref="FinishAsync"/>) or waits for the store's word
    /// (<see cref="PlayerPurchasesService.WaitForOrderAsync(string, TimeSpan, CancellationToken)"/>).
    /// </para>
    /// Every purchase write counts against <see cref="PlayerDataLimits.PurchasesPerMinute"/> on top of the player's requests.
    /// </summary>
    public interface IPlayerPurchasesClient : IPurchaseOrdersClient
    {
        /// <summary>
        /// What this game can sell right now on <paramref name="platform"/>: each provider the studio switched on in this
        /// scope that fits it (the test store never in <c>production</c>), with its products: prices for a checkout
        /// provider, the store's product id for a receipt provider. Build the store from it.
        /// <paramref name="platform"/>: one of <see cref="PaymentPlatform"/>; null is <see cref="PaymentPlatform.current"/>
        /// (Unity's own idea of the platform: the Editor, iOS, Android, WebGL or desktop). Unity cannot tell a Steam build
        /// from another desktop build, so a game sold on Steam passes <see cref="PaymentPlatform.Steam"/>.
        /// Without payments on the backend: <see cref="PlayerDataErrors.PaymentsUnavailable"/>.
        /// </summary>
        Task<HttpResult<PaymentOptions>> GetOptionsAsync(string platform = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// A receipt store's purchase: <paramref name="receipt"/> is what the store returned, as the provider takes it
        /// (prefer <see cref="RedeemAsync(PurchaseReceipt, CancellationToken)"/> and <see cref="PurchaseReceipt.Apple"/> or
        /// <see cref="PurchaseReceipt.GooglePlay"/>). The backend checks it with the store, maps the store's product id to a
        /// catalog product and grants it, once: the answer is a <see cref="PurchaseOrderState.Granted"/> order. The same
        /// receipt again from the same player answers the same order (nothing more granted); from another player,
        /// <see cref="PlayerDataErrors.ReceiptUsed"/>.
        /// <para>
        /// Finish (Unity IAP: confirm) the store's transaction only after this succeeded. If it fails, or the game closes
        /// first, leave the transaction unfinished: the store delivers it again on the next start, and redeeming it then
        /// grants it then. Refusals: <see cref="PlayerDataErrors.ReceiptInvalid"/>, <see cref="PlayerDataErrors.ReceiptNotOurs"/>,
        /// <see cref="PlayerDataErrors.ReceiptRevoked"/>, <see cref="PlayerDataErrors.SandboxPayment"/> (in <c>production</c>),
        /// <see cref="PlayerDataErrors.ReceiptFamilyShared"/>, <see cref="PlayerDataErrors.ReceiptOtherBuyer"/> (bought with
        /// another player's buyer token), <see cref="PlayerDataErrors.ReceiptBuyerMissing"/> (bought without one, which the
        /// studio requires), <see cref="PlayerDataErrors.UnknownProduct"/>, <see cref="PlayerDataErrors.ProductLimit"/>,
        /// <see cref="PlayerDataErrors.ProviderUnavailable"/>, <see cref="PlayerDataErrors.StoreUnavailable"/> (try again).
        /// <see cref="PurchaseReceipt.NextStep"/> sorts the answer: confirm, try again later, or refused for good (neither).
        /// </para>
        /// </summary>
        Task<HttpResult<PurchaseOrderResult>> RedeemAsync(string provider, object receipt, CancellationToken cancellationToken = default);

        /// <inheritdoc cref="RedeemAsync(string, object, CancellationToken)"/>
        Task<HttpResult<PurchaseOrderResult>> RedeemAsync(PurchaseReceipt receipt, CancellationToken cancellationToken = default);

        /// <summary>
        /// Starts buying <paramref name="productId"/> through a checkout store: a <see cref="PurchaseOrderState.Pending"/>
        /// order, and what to do next (<see cref="CheckoutResult.next"/>): <see cref="CheckoutNextType.Test"/> (ask, then
        /// finish with <see cref="PurchaseFields.TestFinish"/>), <see cref="CheckoutNextType.SteamOverlay"/> (the overlay
        /// opens; finish with <see cref="PurchaseFields.SteamFinish"/>) or <see cref="CheckoutNextType.OpenUrl"/> (open the
        /// page; wait with <see cref="PlayerPurchasesService.WaitForOrderAsync(string, TimeSpan, CancellationToken)"/>).
        /// <paramref name="fields"/>: the provider's own (<see cref="PurchaseFields.SteamCheckout"/>,
        /// <see cref="PurchaseFields.Currency"/>); null for none. At most <see cref="PlayerDataLimits.MaxPendingOrders"/>
        /// waiting (<see cref="PlayerDataErrors.TooManyPendingOrders"/>).
        /// </summary>
        Task<HttpResult<CheckoutResult>> CheckoutAsync(string provider, string productId, IReadOnlyDictionary<string, object> fields = null,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Finishes a checkout the player answered in the store's UI: the backend asks the store whether it was paid and
        /// grants it, once (<see cref="PurchaseOrderState.Granted"/>), or ends it (<see cref="PurchaseOrderState.Failed"/>).
        /// <paramref name="fields"/>: the provider's own (<see cref="PurchaseFields.TestFinish"/>,
        /// <see cref="PurchaseFields.SteamFinish"/>). Not paid yet: <see cref="PlayerDataErrors.PaymentPending"/> (finish
        /// again in a moment). A web checkout has nothing to finish (<see cref="PlayerDataErrors.NotFinishable"/>): wait for it.
        /// Paid but its grant refused: <see cref="PurchaseOrderState.Paid"/> with <see cref="PurchaseOrderResult.grantRefused"/>.
        /// </summary>
        Task<HttpResult<PurchaseOrderResult>> FinishAsync(string orderId, IReadOnlyDictionary<string, object> fields = null,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The game's server on one player's purchases (<see cref="PlayerServerClient.Purchases"/>): read them, record a refund
    /// made elsewhere, and try a paid order's grant again.
    /// </summary>
    public interface IServerPurchasesClient : IPurchaseOrdersClient
    {
        /// <summary>
        /// Records a refund made at the store or by the studio: the order becomes <see cref="PurchaseOrderState.Refunded"/>
        /// and what the player still holds of what it granted is taken back (never below 0); what was spent already is
        /// <see cref="PurchaseOrder.owed"/>. Once: refunding it again answers it as it is. A refund through the store's own
        /// notification (Apple, Stripe, Xsolla) needs no call.
        /// </summary>
        Task<HttpResult<PurchaseOrderResult>> RefundAsync(string orderId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Tries the grant of a <see cref="PurchaseOrderState.Paid"/> order again (after making room: raising a stack's cap,
        /// putting the product back in the catalog). A granted order answers as it is; any other is
        /// <see cref="PlayerDataErrors.OrderClosed"/>. Still refused: paid, with <see cref="PurchaseOrderResult.grantRefused"/>.
        /// </summary>
        Task<HttpResult<PurchaseOrderResult>> RetryGrantAsync(string orderId, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The signed-in player's purchases with real money (<c>PurrServices.purchases</c>). A server's view of any
    /// player's is <see cref="PlayerServerClient.Purchases"/>.
    /// <para>
    /// Where a game gets what each store needs (this package takes no dependency on Unity IAP or Steamworks.NET):
    /// </para>
    /// <list type="bullet">
    /// <item><b>Apple</b>: right before buying, <see cref="PrepareStoreAsync"/> (sets the player's buyer token as StoreKit's
    /// <c>appAccountToken</c>; with Unity IAP 5 pass <c>new UnityIapStoreBuyer(storeController)</c>); buy with Unity IAP 5;
    /// on the pending order, its StoreKit 2 signed transaction (the JWS, <c>order.Info.Apple.jwsRepresentation</c>) goes to
    /// <see cref="PurchaseReceipt.Apple"/>, then <c>RedeemAsync</c>, then <see cref="PurchaseReceipt.NextStep"/>: confirm
    /// the order with Unity IAP only on <see cref="ReceiptNextStep.Confirm"/>.</item>
    /// <item><b>Google Play</b>: right before buying, <see cref="PrepareStoreAsync"/> (sets the buyer token as Play's
    /// obfuscated account id); buy with Unity IAP 5; the product id and Play's purchase token
    /// (<c>order.Info.Google.PurchaseToken</c>) go to <see cref="PurchaseReceipt.GooglePlay"/>, then <c>RedeemAsync</c>,
    /// then confirm on <see cref="ReceiptNextStep.Confirm"/>. The backend consumes it on Google's side once granted.</item>
    /// <item><b>Steam</b>: <see cref="CheckoutAsync"/> with <see cref="PaymentProviderIds.Steam"/> (and, unless the player
    /// signed in with Steam, <see cref="PurchaseFields.SteamCheckout"/> with Steamworks'
    /// <c>SteamUser.GetAuthTicketForWebApi("purrnet")</c> ticket as hex); the overlay opens; Steamworks then raises
    /// <c>MicroTxnAuthorizationResponse_t</c>: <see cref="FinishAsync"/> with <see cref="PurchaseFields.SteamFinish"/>(<c>m_bAuthorized != 0</c>).</item>
    /// <item><b>Stripe, Xsolla</b>: <see cref="CheckoutAsync"/>, <c>Application.OpenURL(next.url)</c>, then
    /// <see cref="WaitForOrderAsync(string, TimeSpan, CancellationToken)"/>.</item>
    /// <item><b>The test store</b> (not in <c>production</c>): <see cref="CheckoutAsync"/>, ask the player, then
    /// <see cref="FinishAsync"/> with <see cref="PurchaseFields.TestFinish"/>.</item>
    /// </list>
    /// </summary>
    public sealed class PlayerPurchasesService : IPlayerPurchasesClient
    {
        internal const string BasePath = "/api/player/purchases";
        internal const string OptionsPath = "/api/payments/options";
        /// <summary>The first wait between two reads of an order in <see cref="WaitForOrderAsync(string, TimeSpan, CancellationToken)"/>.</summary>
        public static readonly TimeSpan DefaultFirstPoll = TimeSpan.FromSeconds(1);
        /// <summary>The longest wait between two reads: an order is read at least this often.</summary>
        public static readonly TimeSpan MaxPoll = TimeSpan.FromSeconds(5);
        readonly ServiceHttp _http;
        readonly object _gate = new object();
        // The last options read for the signed-in player (their buyer tokens), the platform the game asks with (set by its
        // first read: until then the game sells nothing and nothing is read on a sign-in), and a count of player changes,
        // so an answer that arrives after the player changed is never kept as the new player's.
        PaymentOptions _options;
        string _platform;
        string _playerId;
        int _playerChanges;

        const string PlayerChangedError = "The player signed in or out while this was running.";

        public PlayerPurchasesService(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        /// <summary>
        /// The last options read for the signed-in player (<see cref="GetOptionsAsync"/>), with their buyer tokens
        /// (<see cref="PaymentProviderOption.buyerToken"/>); null before the first read and right after the player changed.
        /// Once the game has read them, <c>PurrServices.purchases</c> reads them again by itself whenever another
        /// player signs in, so the tokens here are always the current player's.
        /// </summary>
        public PaymentOptions options
        {
            get { lock (_gate) return _options; }
        }

        /// <summary>The signed-in player's buyer token for <paramref name="provider"/> from <see cref="options"/>; null when none is known (not read yet, or a store without one).</summary>
        public string GetBuyerToken(string provider) => options?.Find(provider)?.buyerToken;

        public Task<HttpResult<PaymentOptions>> GetOptionsAsync(string platform = null, CancellationToken cancellationToken = default)
        {
            platform ??= PaymentPlatform.current;
            if (!PaymentPlatform.IsValid(platform))
                throw new ArgumentException("platform is one of steam, ios, android, web, desktop, editor (PaymentPlatform)", nameof(platform));
            return ReadOptionsAsync(platform, cancellationToken);
        }

        async Task<HttpResult<PaymentOptions>> ReadOptionsAsync(string platform, CancellationToken cancellationToken)
        {
            int changes;
            lock (_gate)
            {
                changes = _playerChanges;
                _platform = platform;
            }
            // Every valid platform is a plain lower-case word: nothing to escape.
            var read = await _http.GetAsync<PaymentOptions>(OptionsPath + "?platform=" + platform, cancellationToken);
            if (read.success && read.data != null)
            {
                lock (_gate)
                {
                    if (changes == _playerChanges) _options = read.data;
                }
            }
            return read;
        }

        /// <summary>
        /// Gets the store ready for the signed-in player to buy through <paramref name="provider"/>: hands
        /// <paramref name="store"/> the player's buyer token (<see cref="StoreBuyer.Apply"/>: Apple's
        /// <c>appAccountToken</c>, Google Play's obfuscated account id), so the backend can tell the receipt was bought for
        /// this player. Call it right before every receipt purchase (Unity IAP 5:
        /// <c>await purchases.PrepareStoreAsync(PaymentProviderIds.Apple, new UnityIapStoreBuyer(store))</c>, then
        /// <c>PurchaseProduct</c>). Uses <see cref="options"/> when they are the current player's, otherwise reads them
        /// (with the platform of the game's last read, or <see cref="PaymentPlatform.current"/>).
        /// <para>
        /// Answers the provider as offered here (<see cref="PaymentProviderOption.buyerToken"/>: what was set; null for a
        /// store without a token, where nothing was set). Fails like <see cref="GetOptionsAsync"/>; with
        /// <see cref="PlayerDataErrors.ProviderUnavailable"/> when the provider is not offered on this platform; and without
        /// a code when the player changed meanwhile (prepare again for the new player). On a failure nothing was set: do not
        /// start the purchase, or the backend may refuse its receipt (<see cref="PlayerDataErrors.ReceiptBuyerMissing"/>).
        /// </para>
        /// </summary>
        public Task<HttpResult<PaymentProviderOption>> PrepareStoreAsync(string provider, IStoreBuyerTarget store, CancellationToken cancellationToken = default)
        {
            RequireProvider(provider);
            if (store == null) throw new ArgumentNullException(nameof(store));
            return PrepareAsync(provider, store, cancellationToken);
        }

        async Task<HttpResult<PaymentProviderOption>> PrepareAsync(string provider, IStoreBuyerTarget store, CancellationToken cancellationToken)
        {
            PaymentOptions current;
            string platform;
            int changes;
            lock (_gate)
            {
                current = _options;
                platform = _platform ?? PaymentPlatform.current;
                changes = _playerChanges;
            }
            if (current == null)
            {
                var read = await ReadOptionsAsync(platform, cancellationToken);
                if (!read.success)
                    return new HttpResult<PaymentProviderOption>
                    {
                        success = false, statusCode = read.statusCode, error = read.error, errorCode = read.errorCode,
                        retryAfterSeconds = read.retryAfterSeconds, errorDetail = read.errorDetail
                    };
                current = read.data;
            }
            lock (_gate)
            {
                if (changes != _playerChanges)
                    return new HttpResult<PaymentProviderOption> { success = false, error = PlayerChangedError };
            }
            var option = current?.Find(provider);
            if (option == null)
                return new HttpResult<PaymentProviderOption>
                {
                    success = false, statusCode = 409, errorCode = PlayerDataErrors.ProviderUnavailable,
                    error = "This provider is not offered on " + (current?.platform ?? platform)
                };
            StoreBuyer.Apply(option, store);
            return new HttpResult<PaymentProviderOption> { success = true, statusCode = 200, data = option };
        }

        /// <summary>
        /// The signed-in player is now <paramref name="playerId"/> (null: signed out). Forgets the last player's options,
        /// and, once the game sells here (it read the options before), reads the new player's at once.
        /// </summary>
        internal void PlayerChanged(string playerId)
        {
            string platform;
            lock (_gate)
            {
                if (playerId == _playerId && (_options != null || playerId == null)) return;
                _playerId = playerId;
                _playerChanges++;
                _options = null;
                platform = string.IsNullOrEmpty(playerId) ? null : _platform;
            }
            if (platform != null) _ = RefreshAsync(platform);
        }

        async Task RefreshAsync(string platform)
        {
            try
            {
                await ReadOptionsAsync(platform, CancellationToken.None);
            }
            catch (Exception)
            {
                // Read again when the game asks (PrepareStoreAsync reads them when none are kept).
            }
        }

        public Task<HttpResult<PurchaseOrderResult>> RedeemAsync(PurchaseReceipt receipt, CancellationToken cancellationToken = default)
        {
            if (receipt == null) throw new ArgumentNullException(nameof(receipt));
            return RedeemAsync(receipt.provider, receipt.receipt, cancellationToken);
        }

        public Task<HttpResult<PurchaseOrderResult>> RedeemAsync(string provider, object receipt, CancellationToken cancellationToken = default)
        {
            RequireProvider(provider);
            if (receipt == null) throw new ArgumentNullException(nameof(receipt), "The receipt is what the store returned for the purchase");
            return _http.PostAsync<PurchaseOrderResult>(BasePath + "/redeem",
                new Dictionary<string, object> { ["provider"] = provider, ["receipt"] = receipt }, cancellationToken);
        }

        public Task<HttpResult<CheckoutResult>> CheckoutAsync(string provider, string productId, IReadOnlyDictionary<string, object> fields = null,
            CancellationToken cancellationToken = default)
        {
            RequireProvider(provider);
            PlayerDataName.Require(productId, nameof(productId));
            var body = Fields(fields, nameof(fields));
            if (body.ContainsKey("provider") || body.ContainsKey("product"))
                throw new ArgumentException("provider and product are this call's own parameters, not provider fields", nameof(fields));
            body["provider"] = provider;
            body["product"] = productId;
            return _http.PostAsync<CheckoutResult>(BasePath + "/checkout", body, cancellationToken);
        }

        public Task<HttpResult<PurchaseOrderResult>> FinishAsync(string orderId, IReadOnlyDictionary<string, object> fields = null,
            CancellationToken cancellationToken = default) =>
            _http.PostAsync<PurchaseOrderResult>(OrderPath(BasePath, orderId) + "/finish", Fields(fields, nameof(fields)), cancellationToken);

        public Task<HttpResult<PurchaseOrderResult>> GetAsync(string orderId, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PurchaseOrderResult>(OrderPath(BasePath, orderId), cancellationToken);

        public Task<HttpResult<PurchaseOrderList>> ListAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PurchaseOrderList>(BasePath, cancellationToken);

        /// <summary>
        /// Reads an order until it is no longer <see cref="PurchaseOrderState.Pending"/>, or <paramref name="timeout"/> has
        /// passed: for a web checkout (<see cref="CheckoutNextType.OpenUrl"/>), which the store's notification finishes
        /// while the player pays in the browser. Reads at once, then after 1 s, growing by half each time to at most
        /// <see cref="MaxPoll"/> (and never sooner than a <see cref="HttpResult{T}.retryAfterSeconds"/> asks).
        /// <para>
        /// Answers the last read: an order that left pending (granted, failed, or <see cref="PurchaseOrderState.Paid"/>: paid,
        /// its grant to be tried again by reading it later), or, at the timeout, the order still pending. A refusal that
        /// waiting does not change (<see cref="PlayerDataErrors.OrderNotFound"/>, a session gone) is answered at once; a
        /// failure of the network, the service or the rate limit is read through until the timeout. Cancelling
        /// <paramref name="cancellationToken"/> throws <see cref="OperationCanceledException"/> (the player closed the
        /// dialog: the order is not cancelled by it; it fails by itself after <see cref="PlayerDataLimits.PendingOrderHours"/>).
        /// </para>
        /// </summary>
        public Task<HttpResult<PurchaseOrderResult>> WaitForOrderAsync(string orderId, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            WaitForOrderAsync(this, orderId, timeout, DefaultFirstPoll, cancellationToken);

        /// <summary>
        /// <see cref="WaitForOrderAsync(string, TimeSpan, CancellationToken)"/> on any order client (a server's too), with
        /// the first wait between reads given: <paramref name="firstPoll"/>, growing by half each time to at most
        /// <see cref="MaxPoll"/> (or <paramref name="firstPoll"/>, when that is longer).
        /// </summary>
        public static Task<HttpResult<PurchaseOrderResult>> WaitForOrderAsync(IPurchaseOrdersClient orders, string orderId, TimeSpan timeout,
            TimeSpan firstPoll, CancellationToken cancellationToken = default)
        {
            // Checked here, not in the async part, so a wrong argument throws at the call like every other client call.
            if (orders == null) throw new ArgumentNullException(nameof(orders));
            if (!PurchaseOrder.IsWellFormedId(orderId))
                throw new ArgumentException("An order id is ord_ and 22 letters, digits, '_' or '-'", nameof(orderId));
            if (timeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), "A timeout is zero (read once) or more");
            if (firstPoll <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(firstPoll), "The first wait is more than zero");
            return PollAsync(orders, orderId, timeout, firstPoll, cancellationToken);
        }

        static async Task<HttpResult<PurchaseOrderResult>> PollAsync(IPurchaseOrdersClient orders, string orderId, TimeSpan timeout,
            TimeSpan firstPoll, CancellationToken cancellationToken)
        {
            var longest = firstPoll > MaxPoll ? firstPoll : MaxPoll;
            var clock = Stopwatch.StartNew();
            var waited = TimeSpan.Zero;
            var pause = firstPoll;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await orders.GetAsync(orderId, cancellationToken);
                if (read.success && read.data?.order != null && !read.data.order.isPending) return read;
                if (!read.success && !IsPassing(read.statusCode)) return read;
                var left = timeout - Max(clock.Elapsed, waited);
                if (left <= TimeSpan.Zero) return read;
                var wait = pause;
                if (!read.success && read.retryAfterSeconds > 0)
                {
                    var asked = TimeSpan.FromSeconds(read.retryAfterSeconds);
                    if (asked > wait) wait = asked;
                }
                if (wait > left) wait = left;
                await Task.Delay(wait, cancellationToken);
                waited += wait;
                pause = TimeSpan.FromTicks(Math.Min(longest.Ticks, pause.Ticks + pause.Ticks / 2));
            }
        }

        /// <summary>A failure that may pass by itself: the network (0), the rate limit (429), the service (5xx).</summary>
        static bool IsPassing(int statusCode) => statusCode == 0 || statusCode == 429 || statusCode >= 500;

        static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

        static void RequireProvider(string provider)
        {
            if (!PaymentProviderIds.IsWellFormed(provider))
                throw new ArgumentException("provider is a payment provider id (PaymentProviderIds): lower case, a-z 0-9 '-'", nameof(provider));
        }

        /// <summary>A provider's own fields, copied: each named by a plain identifier, at most 16.</summary>
        static Dictionary<string, object> Fields(IReadOnlyDictionary<string, object> fields, string parameter)
        {
            var body = new Dictionary<string, object>();
            if (fields == null) return body;
            if (fields.Count > 16) throw new ArgumentException("A provider takes a few fields of its own, at most 16", parameter);
            foreach (var pair in fields)
            {
                if (!IsFieldName(pair.Key)) throw new ArgumentException("A field name is a letter, then letters and digits, at most 64", parameter);
                body[pair.Key] = pair.Value;
            }
            return body;
        }

        static bool IsFieldName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64 || !((name[0] >= 'a' && name[0] <= 'z') || (name[0] >= 'A' && name[0] <= 'Z'))) return false;
            foreach (var c in name)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
            return true;
        }

        internal static string OrderPath(string basePath, string orderId)
        {
            if (!PurchaseOrder.IsWellFormedId(orderId))
                throw new ArgumentException("An order id is ord_ and 22 letters, digits, '_' or '-'", nameof(orderId));
            // Every character of a well-formed id is safe in a path as it is.
            return basePath + "/" + orderId;
        }
    }

    /// <summary>The game's server on one player's purchases (<see cref="PlayerServerClient.Purchases"/>).</summary>
    sealed class ServerPurchasesClient : IServerPurchasesClient
    {
        readonly ServiceHttp _http;
        readonly string _basePath;

        internal ServerPurchasesClient(ServiceHttp http, string basePath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _basePath = basePath;
        }

        public Task<HttpResult<PurchaseOrderResult>> GetAsync(string orderId, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PurchaseOrderResult>(PlayerPurchasesService.OrderPath(_basePath, orderId), cancellationToken);

        public Task<HttpResult<PurchaseOrderList>> ListAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PurchaseOrderList>(_basePath, cancellationToken);

        public Task<HttpResult<PurchaseOrderResult>> RefundAsync(string orderId, CancellationToken cancellationToken = default) =>
            _http.PostAsync<PurchaseOrderResult>(PlayerPurchasesService.OrderPath(_basePath, orderId) + "/refund", new Dictionary<string, object>(), cancellationToken);

        public Task<HttpResult<PurchaseOrderResult>> RetryGrantAsync(string orderId, CancellationToken cancellationToken = default) =>
            _http.PostAsync<PurchaseOrderResult>(PlayerPurchasesService.OrderPath(_basePath, orderId) + "/grant", new Dictionary<string, object>(), cancellationToken);
    }
}
