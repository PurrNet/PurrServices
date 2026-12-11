using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#if UNITY_5_3_OR_NEWER
using UnityEngine;
#endif

namespace PurrNet.Services
{
    /// <summary>
    /// Where a game runs, as it tells the backend when it asks what it can sell (<see cref="IPlayerPurchasesClient.GetOptionsAsync"/>).
    /// It only chooses what to show: a receipt is checked with its store whatever the game says.
    /// </summary>
    public static class PaymentPlatform
    {
        /// <summary>
        /// A build sold on Steam. Unity cannot tell a Steam build from any other desktop build, so a Steam game passes this
        /// itself (for example when <c>SteamAPI.Init()</c> succeeded).
        /// </summary>
        public const string Steam = "steam";
        public const string Ios = "ios";
        public const string Android = "android";
        /// <summary>A WebGL build.</summary>
        public const string Web = "web";
        /// <summary>A Windows, macOS or Linux build that is not sold on Steam (or does not say so).</summary>
        public const string Desktop = "desktop";
        /// <summary>The Unity Editor.</summary>
        public const string Editor = "editor";

        public static bool IsValid(string platform) =>
            platform == Steam || platform == Ios || platform == Android || platform == Web || platform == Desktop || platform == Editor;

#if !UNITY_5_3_OR_NEWER
        /// <summary>Outside Unity (the plain .NET build) there is no platform to detect: <see cref="Desktop"/>.</summary>
        public static string current => Desktop;
#else
        /// <summary>
        /// The platform as Unity knows it: <see cref="Editor"/> in the Editor, <see cref="Ios"/>, <see cref="Android"/>,
        /// <see cref="Web"/> (WebGL), else <see cref="Desktop"/>. Never <see cref="Steam"/>: Unity cannot detect a Steam
        /// build, so a Steam game passes <see cref="Steam"/> itself.
        /// </summary>
        public static string current => Of(Application.platform);

        /// <summary>What <see cref="current"/> answers for <paramref name="platform"/>.</summary>
        public static string Of(RuntimePlatform platform)
        {
            switch (platform)
            {
                case RuntimePlatform.WindowsEditor:
                case RuntimePlatform.OSXEditor:
                case RuntimePlatform.LinuxEditor:
                    return Editor;
                case RuntimePlatform.IPhonePlayer:
                    return Ios;
                case RuntimePlatform.Android:
                    return Android;
                case RuntimePlatform.WebGLPlayer:
                    return Web;
                default:
                    return Desktop;
            }
        }
#endif
    }

    /// <summary>The payment providers PurrNet Backend has: the keys of <see cref="ProductDefinition.stores"/>.</summary>
    public static class PaymentProviderIds
    {
        /// <summary>
        /// The test store: no store account, every payment a sandbox one, never offered in the <c>production</c> scope.
        /// Checkout, then <see cref="PurchaseFields.TestFinish"/>.
        /// </summary>
        public const string Test = "test";
        /// <summary>Steam's in-game purchases (checkout; the Steam overlay).</summary>
        public const string Steam = "steam";
        /// <summary>The App Store (receipt: StoreKit 2's signed transaction).</summary>
        public const string Apple = "apple";
        /// <summary>Google Play (receipt: the product id and purchase token).</summary>
        public const string GooglePlay = "google-play";
        /// <summary>Stripe Checkout (checkout; a web page).</summary>
        public const string Stripe = "stripe";
        /// <summary>Xsolla Pay Station (checkout; a web page).</summary>
        public const string Xsolla = "xsolla";

        /// <summary>A provider id's shape: lower case, <c>[a-z][a-z0-9-]*</c>, at most 32 characters. Safe in a request as it is.</summary>
        public static bool IsWellFormed(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 32 || id[0] < 'a' || id[0] > 'z') return false;
            foreach (var c in id)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return false;
            return true;
        }
    }

    /// <summary>How a provider sells (<see cref="PaymentProviderOption.flow"/>).</summary>
    public static class PaymentFlow
    {
        /// <summary>
        /// The game buys with the store's own SDK (Unity IAP on Apple and Google) and sends what the store returned to
        /// <see cref="IPlayerPurchasesClient.RedeemAsync"/>; the backend checks it with the store and grants.
        /// </summary>
        public const string Receipt = "receipt";
        /// <summary>
        /// The backend starts the order (<see cref="IPlayerPurchasesClient.CheckoutAsync"/>), the player pays in the store's
        /// own UI (the Steam overlay, a web page), then the game (<see cref="IPlayerPurchasesClient.FinishAsync"/>) or the
        /// store (its notification) says it was paid; the backend checks that with the store and grants.
        /// </summary>
        public const string Checkout = "checkout";
    }

    /// <summary>Where an order is (<see cref="PurchaseOrder.state"/>).</summary>
    public static class PurchaseOrderState
    {
        /// <summary>A checkout started, not paid yet. One still pending 24 hours after it was made reads <see cref="Failed"/>.</summary>
        public const string Pending = "pending";
        /// <summary>
        /// Paid at the store, not granted yet: the grant was refused (a stack at its cap, the product's limit, a product no
        /// longer in the catalog). The payment is kept; the grant is tried again each time the order is read
        /// (<see cref="IPurchaseOrdersClient.GetAsync"/>) or finished, or by the game's server
        /// (<see cref="IServerPurchasesClient.RetryGrantAsync"/>). Show it as "paid, being delivered".
        /// </summary>
        public const string Paid = "paid";
        /// <summary>Paid and granted: <see cref="PurchaseOrder.granted"/> says what.</summary>
        public const string Granted = "granted";
        /// <summary>Not paid: cancelled, refused by the store, or pending too long. Nothing was granted.</summary>
        public const string Failed = "failed";
        /// <summary>The money went back. What the player still held of the grant was taken back; the rest is <see cref="PurchaseOrder.owed"/>.</summary>
        public const string Refunded = "refunded";

        public static bool IsValid(string state) => state == Pending || state == Paid || state == Granted || state == Failed || state == Refunded;
    }

    /// <summary>What the game does after a checkout started (<see cref="CheckoutNext.type"/>).</summary>
    public static class CheckoutNextType
    {
        /// <summary>The test store: ask the player (a dialog), then <see cref="IPlayerPurchasesClient.FinishAsync"/> with <see cref="PurchaseFields.TestFinish"/>.</summary>
        public const string Test = "test";
        /// <summary>
        /// The Steam overlay opens by itself. When Steamworks raises <c>MicroTxnAuthorizationResponse_t</c>, call
        /// <see cref="IPlayerPurchasesClient.FinishAsync"/> with <see cref="PurchaseFields.SteamFinish"/>(<c>m_bAuthorized != 0</c>).
        /// </summary>
        public const string SteamOverlay = "steam_overlay";
        /// <summary>
        /// Open <see cref="CheckoutNext.url"/> in the browser (<c>Application.OpenURL</c>); the store tells the backend when
        /// it is paid. Wait for it with <see cref="PlayerPurchasesService.WaitForOrderAsync"/>.
        /// </summary>
        public const string OpenUrl = "open_url";
    }

    /// <summary>
    /// A product of the catalog: what real money buys (<c>grants</c>), sold through payment providers. The same type in the
    /// catalog the admin key sets (<see cref="ItemCatalog.products"/>, with <see cref="stores"/>) and in what a game is
    /// offered (<see cref="PaymentProviderOption.products"/>, with <see cref="prices"/> for a checkout provider or
    /// <see cref="storeProductId"/> for a receipt provider, and no <see cref="stores"/>).
    /// </summary>
    [Serializable]
    public sealed class ProductDefinition
    {
        /// <summary>The naming rule of items (<see cref="PlayerDataName"/>).</summary>
        public string id;
        /// <summary>1 to <see cref="PlayerDataLimits.MaxProductTitleLength"/> characters, one line: shown by stores and in the order list.</summary>
        public string title;
        /// <summary>At most <see cref="PlayerDataLimits.MaxItemDescriptionLength"/> characters; null for none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string description;
        /// <summary>
        /// What one purchase grants the buyer: <c>{ item: amount }</c>, 1 to <see cref="PlayerDataLimits.MaxGrantEntries"/>
        /// plain items or currencies of the catalog kept per player (no bundle, timed, instanced or pass item).
        /// </summary>
        public Dictionary<string, long> grants = new Dictionary<string, long>();
        /// <summary>
        /// The product's own prices, in the minor unit of each currency (cents), by ISO 4217 code: <c>{ "USD": 499 }</c>.
        /// What the checkout providers that take a price from us charge (Steam, Stripe, Xsolla, the test store). Null in
        /// what a receipt provider offers: Apple and Google set their prices in their own consoles.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, long> prices;
        /// <summary>Purchases one player may make of it, ever, 1 to <see cref="PlayerDataLimits.MaxPurchaseLimit"/>; null: no limit.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? limit;
        /// <summary>
        /// Admin only: each provider it is sold through, with that provider's entry (<c>{}</c> sells it at
        /// <see cref="prices"/>; Apple's and Google's name their <c>productId</c>). Null in what a game is offered.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, JObject> stores;
        /// <summary>
        /// Offered by a receipt provider: the store's product id, what the game buys with Unity IAP. Null otherwise.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string storeProductId;

        /// <summary>
        /// The price to show for one: in <paramref name="preferredCurrency"/> when the product has one, else in USD, else in
        /// its first currency (by code). Null when it has no price of its own (a receipt store sets it).
        /// </summary>
        public PurchaseAmount PriceIn(string preferredCurrency = "USD")
        {
            if (prices == null || prices.Count == 0) return null;
            if (preferredCurrency != null && prices.TryGetValue(preferredCurrency, out var preferred))
                return new PurchaseAmount { amount = preferred, currency = preferredCurrency };
            if (prices.TryGetValue("USD", out var usd)) return new PurchaseAmount { amount = usd, currency = "USD" };
            string first = null;
            foreach (var code in prices.Keys)
                if (first == null || string.CompareOrdinal(code, first) < 0) first = code;
            return new PurchaseAmount { amount = prices[first], currency = first };
        }
    }

    /// <summary>An amount of real money in its currency's minor unit (cents): <c>{ "amount": 499, "currency": "USD" }</c>.</summary>
    [Serializable]
    public sealed class PurchaseAmount
    {
        /// <summary>In the currency's minor unit: 499 is 4.99 USD, 500 is 500 JPY.</summary>
        public long amount;
        /// <summary>ISO 4217, upper case.</summary>
        public string currency;

        /// <summary>The amount in the currency's major unit: 4.99 for 499 USD cents.</summary>
        [JsonIgnore] public decimal major => MoneyText.ToMajor(amount, currency);

        /// <summary>"4.99 USD", "500 JPY": the amount with the currency's own number of decimals, invariant culture.</summary>
        public override string ToString() => MoneyText.Format(amount, currency);
    }

    /// <summary>Real-money amounts as text: minor units read with each currency's own number of decimals (ISO 4217).</summary>
    public static class MoneyText
    {
        // ISO 4217 currencies without a minor unit, and those with three decimals; every other has two.
        static readonly HashSet<string> NoDecimals = new HashSet<string>(StringComparer.Ordinal)
            { "BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "PYG", "RWF", "UGX", "UYI", "VND", "VUV", "XAF", "XOF", "XPF" };
        static readonly HashSet<string> ThreeDecimals = new HashSet<string>(StringComparer.Ordinal)
            { "BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND" };

        /// <summary>How many decimals <paramref name="currency"/>'s minor unit has: 0, 2 or 3.</summary>
        public static int DecimalsOf(string currency) =>
            currency != null && NoDecimals.Contains(currency) ? 0 : currency != null && ThreeDecimals.Contains(currency) ? 3 : 2;

        /// <summary><paramref name="minorUnits"/> in the major unit: 4.99 for 499 USD.</summary>
        public static decimal ToMajor(long minorUnits, string currency)
        {
            decimal value = minorUnits;
            for (int i = DecimalsOf(currency); i > 0; i--) value /= 10m;
            return value;
        }

        /// <summary>"4.99 USD": invariant culture, the currency's own decimals. A game localizes it as it likes.</summary>
        public static string Format(long minorUnits, string currency)
        {
            var digits = DecimalsOf(currency);
            return ToMajor(minorUnits, currency).ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) + " " + currency;
        }

        /// <summary>
        /// A value that may be a fraction of a minor unit (what one gem is worth), with at least the currency's decimals and
        /// up to two more: "0.0099 USD". Rounded half away from zero.
        /// </summary>
        public static string FormatMajor(decimal major, string currency)
        {
            var digits = DecimalsOf(currency);
            var rounded = Math.Round(major, digits + 2, MidpointRounding.AwayFromZero);
            var text = rounded.ToString("F" + (digits + 2).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            // Trailing zeros past the currency's own decimals say nothing.
            int keep = text.Length;
            int dot = text.IndexOf('.');
            if (dot >= 0)
            {
                int minimum = dot + digits + (digits > 0 ? 1 : 0);
                while (keep > minimum && text[keep - 1] == '0') keep--;
                if (keep == dot + 1) keep = dot;
            }
            return text.Substring(0, keep) + " " + currency;
        }
    }

    /// <summary>
    /// What a currency bought with real money (<see cref="ItemDefinition.paid"/>) is worth in real money, worked out from
    /// the products offered for it: so a shop can show "100 gems (0.99 USD)" next to an item's price, as the EU consumer
    /// authorities' "Key principles on in-game virtual currencies" (CPC Network, 2025) ask. The rate is the highest per
    /// unit among the products that grant only that currency, in that money: what the cheapest way in costs, so the value
    /// shown never understates the real cost. Nothing about it is enforced by the backend.
    /// </summary>
    public sealed class PaidCurrencyValue
    {
        /// <summary>The game currency (an item name).</summary>
        public string currency { get; }
        /// <summary>The real money (ISO 4217).</summary>
        public string money { get; }
        /// <summary>What one unit of <see cref="currency"/> is worth, in <see cref="money"/>'s major unit (0.0099 USD).</summary>
        public decimal perUnit { get; }
        /// <summary>The product the rate comes from.</summary>
        public string product { get; }

        PaidCurrencyValue(string currency, string money, decimal perUnit, string product)
        {
            this.currency = currency;
            this.money = money;
            this.perUnit = perUnit;
            this.product = product;
        }

        /// <summary>What <paramref name="amount"/> of the currency is worth, in the money's major unit.</summary>
        public decimal ValueOf(long amount) => perUnit * amount;

        /// <summary>"0.99 USD" for 100 gems at 0.0099 USD each (two more decimals than the money's when it is less than a cent).</summary>
        public string Format(long amount) => MoneyText.FormatMajor(ValueOf(amount), money);

        /// <summary>
        /// The rate of <paramref name="currency"/> in <paramref name="money"/> from the checkout products of
        /// <paramref name="options"/> that grant only it and have a price in that money; null when none does (a receipt
        /// store's prices are its own, not known here).
        /// </summary>
        public static PaidCurrencyValue Of(PaymentOptions options, string currency, string money = "USD")
        {
            if (options?.providers == null || currency == null || money == null) return null;
            PaidCurrencyValue best = null;
            foreach (var provider in options.providers)
            {
                if (provider?.products == null) continue;
                foreach (var product in provider.products)
                {
                    if (product?.grants == null || product.grants.Count != 1 || !product.grants.TryGetValue(currency, out var units) || units < 1) continue;
                    if (product.prices == null || !product.prices.TryGetValue(money, out var price)) continue;
                    var rate = MoneyText.ToMajor(price, money) / units;
                    if (best == null || rate > best.perUnit) best = new PaidCurrencyValue(currency, money, rate, product.id);
                }
            }
            return best;
        }
    }

    /// <summary>One payment provider offered on this platform now, with what it sells.</summary>
    [Serializable]
    public sealed class PaymentProviderOption
    {
        /// <summary>One of <see cref="PaymentProviderIds"/>.</summary>
        public string id;
        /// <summary>For people: "Test store", "Steam", "Google Play".</summary>
        public string title;
        /// <summary>One of <see cref="PaymentFlow"/>.</summary>
        public string flow;
        public ProductDefinition[] products = Array.Empty<ProductDefinition>();
        /// <summary>
        /// The signed-in player's buyer token for this store, or null for a store without one (every checkout store). The
        /// game hands it to the store when the player buys (<see cref="StoreBuyer.Apply"/>): Apple keeps it as the
        /// transaction's <c>appAccountToken</c> (a lower-case UUID, <see cref="appleAppAccountToken"/>), Google Play as its
        /// obfuscated account id (43 URL-safe characters). The backend then refuses the receipt for any other player
        /// (<see cref="PlayerDataErrors.ReceiptOtherBuyer"/>), and, when the studio requires it, a receipt bought without
        /// it (<see cref="PlayerDataErrors.ReceiptBuyerMissing"/>). It is one player's: read the options again after the
        /// player changes (<c>PurrServices.purchases</c> does that itself).
        /// </summary>
        public string buyerToken;

        [JsonIgnore] public bool isReceipt => flow == PaymentFlow.Receipt;
        [JsonIgnore] public bool isCheckout => flow == PaymentFlow.Checkout;
        /// <summary>True when this store takes the player's <see cref="buyerToken"/> at purchase.</summary>
        [JsonIgnore] public bool hasBuyerToken => !string.IsNullOrEmpty(buyerToken);

        /// <summary>
        /// <see cref="buyerToken"/> as StoreKit's <c>appAccountToken</c> (a UUID), for the App Store; null for another
        /// store, or a token that is not a UUID.
        /// </summary>
        [JsonIgnore]
        public Guid? appleAppAccountToken =>
            id == PaymentProviderIds.Apple && StoreBuyer.IsAppleToken(buyerToken) ? Guid.ParseExact(buyerToken, "D") : (Guid?)null;

        /// <summary>The product of this id, or null.</summary>
        public ProductDefinition Find(string productId)
        {
            if (products == null) return null;
            foreach (var product in products)
                if (product != null && product.id == productId) return product;
            return null;
        }
    }

    /// <summary>
    /// What a game can sell right now (<see cref="IPlayerPurchasesClient.GetOptionsAsync"/>): every provider the studio
    /// switched on in this scope that fits the platform, each with its products. Build the store from this: no per-game list.
    /// </summary>
    [Serializable]
    public sealed class PaymentOptions
    {
        /// <summary>The platform asked about (one of <see cref="PaymentPlatform"/>).</summary>
        public string platform;
        public PaymentProviderOption[] providers = Array.Empty<PaymentProviderOption>();

        /// <summary>The provider of this id when it is offered here, or null.</summary>
        public PaymentProviderOption Find(string providerId)
        {
            if (providers == null) return null;
            foreach (var provider in providers)
                if (provider != null && provider.id == providerId) return provider;
            return null;
        }
    }

    /// <summary>An item and an amount of an order (<see cref="PurchaseOrder.granted"/>, <see cref="PurchaseOrder.owed"/>).</summary>
    [Serializable]
    public sealed class PurchaseOrderLine
    {
        public string item;
        public long amount;
    }

    /// <summary>
    /// One purchase with real money: one store transaction, granted once. The player's data (in their export, deleted with
    /// their account). The same type for the player's client and the game's server.
    /// </summary>
    [Serializable]
    public sealed class PurchaseOrder
    {
        /// <summary><c>ord_</c> and 22 characters.</summary>
        public string id;
        /// <summary>One of <see cref="PaymentProviderIds"/>.</summary>
        public string provider;
        /// <summary>The catalog product's id, as it was when ordered.</summary>
        public string product;
        public int quantity;
        /// <summary>One of <see cref="PurchaseOrderState"/>, as it reads now.</summary>
        public string state;
        /// <summary>The store's transaction id; null while pending and for a failed checkout.</summary>
        public string transactionId;
        /// <summary>The store's own reference (a Steam order id, a Stripe session id), when it gave one.</summary>
        public string storeRef;
        /// <summary>A sandbox (test) payment: never granted in the <c>production</c> scope.</summary>
        public bool sandbox;
        /// <summary>What was paid, as the store reported it; null while pending or when the store does not say.</summary>
        public PurchaseAmount paid;
        /// <summary>What the order granted; empty until granted.</summary>
        public PurchaseOrderLine[] granted = Array.Empty<PurchaseOrderLine>();
        /// <summary>What a refund could not take back (already spent).</summary>
        public PurchaseOrderLine[] owed = Array.Empty<PurchaseOrderLine>();
        /// <summary>ISO 8601, UTC.</summary>
        public string createdAt;
        /// <summary>ISO 8601, UTC.</summary>
        public string updatedAt;

        /// <summary>Waiting for the payment (<see cref="PurchaseOrderState.Pending"/>).</summary>
        [JsonIgnore] public bool isPending => state == PurchaseOrderState.Pending;
        /// <summary>Paid, not granted yet (<see cref="PurchaseOrderState.Paid"/>): reading it again tries the grant again.</summary>
        [JsonIgnore] public bool isAwaitingGrant => state == PurchaseOrderState.Paid;
        [JsonIgnore] public bool isGranted => state == PurchaseOrderState.Granted;
        [JsonIgnore] public bool isFailed => state == PurchaseOrderState.Failed;
        [JsonIgnore] public bool isRefunded => state == PurchaseOrderState.Refunded;

        /// <summary>When it was made, as UTC; null when the field cannot be read.</summary>
        [JsonIgnore]
        public DateTime? createdAtUtc =>
            DateTime.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTime?)null;

        /// <summary>Whether <paramref name="id"/> has the shape of an order id.</summary>
        public static bool IsWellFormedId(string id) => PlayerDataName.IsRandomId(id, "ord_");
    }

    /// <summary>Why a paid order's grant was refused this time (<see cref="PurchaseOrderResult.grantRefused"/>).</summary>
    [Serializable]
    public sealed class PurchaseGrantRefusal
    {
        /// <summary>A <see cref="PlayerDataErrors"/> code: <see cref="PlayerDataErrors.StackLimit"/>, <see cref="PlayerDataErrors.ProductLimit"/>, <see cref="PlayerDataErrors.ProductUnavailable"/>, ...</summary>
        public string code;
        /// <summary>For people.</summary>
        public string error;
    }

    /// <summary>One order, as an order route answers it.</summary>
    [Serializable]
    public sealed class PurchaseOrderResult
    {
        public PurchaseOrder order;
        /// <summary>
        /// Set when the order is <see cref="PurchaseOrderState.Paid"/> and its grant was refused just now: why. The payment
        /// is kept; reading the order again later tries again. Null otherwise.
        /// </summary>
        public PurchaseGrantRefusal grantRefused;
    }

    /// <summary>What the game does next after a checkout started.</summary>
    [Serializable]
    public sealed class CheckoutNext
    {
        /// <summary>One of <see cref="CheckoutNextType"/>.</summary>
        public string type;
        /// <summary>For <see cref="CheckoutNextType.OpenUrl"/>: the store's payment page (https). Null otherwise.</summary>
        public string url;

        [JsonIgnore] public bool isTest => type == CheckoutNextType.Test;
        [JsonIgnore] public bool isSteamOverlay => type == CheckoutNextType.SteamOverlay;
        /// <summary>A page to open, and its address is an https URL (checked: open only such a one).</summary>
        [JsonIgnore]
        public bool isOpenUrl => type == CheckoutNextType.OpenUrl && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>A checkout started: its <see cref="PurchaseOrderState.Pending"/> order, and what to do next.</summary>
    [Serializable]
    public sealed class CheckoutResult
    {
        public PurchaseOrder order;
        public CheckoutNext next;
    }

    /// <summary>A player's orders, newest first (at most <see cref="PlayerDataLimits.PurchaseOrdersShown"/>).</summary>
    [Serializable]
    public sealed class PurchaseOrderList
    {
        public PurchaseOrder[] orders = Array.Empty<PurchaseOrder>();

        /// <summary>The order of this id, or null.</summary>
        public PurchaseOrder Find(string orderId)
        {
            if (orders == null) return null;
            foreach (var order in orders)
                if (order != null && order.id == orderId) return order;
            return null;
        }
    }

    /// <summary>
    /// What a receipt store returned for a purchase, ready for <see cref="IPlayerPurchasesClient.RedeemAsync(PurchaseReceipt, System.Threading.CancellationToken)"/>.
    /// Make one with <see cref="Apple"/> or <see cref="GooglePlay"/>. Redeem it before the game finishes the transaction
    /// with the store (Unity IAP's <c>ConfirmPurchase</c> / pending order), and finish it only once
    /// <c>RedeemAsync</c> succeeded (<see cref="NextStep"/> is <see cref="ReceiptNextStep.Confirm"/>; the same player
    /// redeeming it again gets their order back, a success): a store transaction left unfinished is delivered again on
    /// the next start, so nothing paid is ever lost. A refusal for good (<see cref="IsRefusedForGood"/>, such as
    /// <see cref="PlayerDataErrors.ReceiptOtherBuyer"/>) is neither redeemed again nor finished. Before buying, hand the
    /// store the player's buyer token: <see cref="PlayerPurchasesService.PrepareStoreAsync"/>.
    /// </summary>
    public sealed class PurchaseReceipt
    {
        /// <summary>One of <see cref="PaymentProviderIds"/>.</summary>
        public string provider { get; }
        /// <summary>The receipt's fields, as the provider takes them.</summary>
        public IReadOnlyDictionary<string, object> receipt { get; }

        PurchaseReceipt(string provider, Dictionary<string, object> receipt)
        {
            this.provider = provider;
            this.receipt = receipt;
        }

        /// <summary>
        /// The App Store: StoreKit 2's signed transaction (a JWS, <c>xxx.yyy.zzz</c>), as Unity IAP 5 gives it for the
        /// order (<c>Order.Info.Apple.jwsRepresentation</c>, on the order of <c>OnPurchasePending</c>). The backend checks
        /// Apple signed it, for this game's bundle id.
        /// </summary>
        public static PurchaseReceipt Apple(string signedTransaction)
        {
            if (string.IsNullOrEmpty(signedTransaction) || signedTransaction.Length > PlayerDataLimits.MaxAppleTransactionLength)
                throw new ArgumentException($"signedTransaction is StoreKit's JWS for the transaction, 1 to {PlayerDataLimits.MaxAppleTransactionLength} characters", nameof(signedTransaction));
            int dots = 0;
            foreach (var c in signedTransaction)
            {
                if (c == '.') dots++;
                else if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '='))
                    throw new ArgumentException("signedTransaction is a JWS: three base64url parts joined by '.'", nameof(signedTransaction));
            }
            if (dots != 2) throw new ArgumentException("signedTransaction is a JWS: three base64url parts joined by '.'", nameof(signedTransaction));
            return new PurchaseReceipt(PaymentProviderIds.Apple, new Dictionary<string, object> { ["signedTransaction"] = signedTransaction });
        }

        /// <summary>
        /// Google Play: the product id bought and Play's purchase token, as Unity IAP 5 gives them for the order (the
        /// cart's product id, and <c>Order.Info.Google.PurchaseToken</c>). The backend asks Google about the token under the
        /// game's package name, grants, and then consumes the purchase.
        /// </summary>
        public static PurchaseReceipt GooglePlay(string productId, string purchaseToken)
        {
            if (!IsPlayProductId(productId))
                throw new ArgumentException($"productId is a Play product id: a lower-case letter or digit, then a-z, 0-9, '_' and '.', at most {PlayerDataLimits.MaxPlayProductIdLength} characters", nameof(productId));
            if (!IsPurchaseToken(purchaseToken))
                throw new ArgumentException($"purchaseToken is Play's token: 1 to {PlayerDataLimits.MaxPurchaseTokenLength} letters, digits, '.', '_' and '-'", nameof(purchaseToken));
            return new PurchaseReceipt(PaymentProviderIds.GooglePlay, new Dictionary<string, object> { ["productId"] = productId, ["purchaseToken"] = purchaseToken });
        }

        static bool IsPlayProductId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > PlayerDataLimits.MaxPlayProductIdLength) return false;
            if (!((id[0] >= 'a' && id[0] <= 'z') || (id[0] >= '0' && id[0] <= '9'))) return false;
            foreach (var c in id)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.')) return false;
            return true;
        }

        /// <summary>
        /// True for a redeem refusal that redeeming the same receipt again never changes: the receipt is not a good one
        /// (<see cref="PlayerDataErrors.ReceiptInvalid"/>, <see cref="PlayerDataErrors.ReceiptNotOurs"/>,
        /// <see cref="PlayerDataErrors.ReceiptTooLarge"/>, <see cref="PlayerDataErrors.ReceiptTypeUnsupported"/>), the
        /// store took it back (<see cref="PlayerDataErrors.ReceiptRevoked"/>), it granted already elsewhere
        /// (<see cref="PlayerDataErrors.ReceiptUsed"/>), it is not this player's to redeem
        /// (<see cref="PlayerDataErrors.ReceiptFamilyShared"/>, <see cref="PlayerDataErrors.ReceiptOtherBuyer"/>,
        /// <see cref="PlayerDataErrors.ReceiptBuyerMissing"/>), or a sandbox payment in <c>production</c>
        /// (<see cref="PlayerDataErrors.SandboxPayment"/>). Do not redeem it again, and do not finish the store's transaction.
        /// </summary>
        public static bool IsRefusedForGood(string errorCode)
        {
            switch (errorCode)
            {
                case PlayerDataErrors.ReceiptInvalid:
                case PlayerDataErrors.ReceiptNotOurs:
                case PlayerDataErrors.ReceiptTooLarge:
                case PlayerDataErrors.ReceiptTypeUnsupported:
                case PlayerDataErrors.ReceiptRevoked:
                case PlayerDataErrors.ReceiptUsed:
                case PlayerDataErrors.ReceiptFamilyShared:
                case PlayerDataErrors.ReceiptOtherBuyer:
                case PlayerDataErrors.ReceiptBuyerMissing:
                case PlayerDataErrors.SandboxPayment:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// What to do with the store's transaction after a redeem answered <paramref name="redeemed"/>: confirm it once it
        /// succeeded, leave it alone for good when <see cref="IsRefusedForGood"/>, and otherwise leave it unfinished to
        /// redeem again later.
        /// </summary>
        public static ReceiptNextStep NextStep(HttpResult<PurchaseOrderResult> redeemed)
        {
            if (redeemed.success) return ReceiptNextStep.Confirm;
            return IsRefusedForGood(redeemed.errorCode) ? ReceiptNextStep.Refused : ReceiptNextStep.RetryLater;
        }

        static bool IsPurchaseToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > PlayerDataLimits.MaxPurchaseTokenLength) return false;
            foreach (var c in token)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-')) return false;
            return true;
        }
    }

    /// <summary>
    /// The store SDK the game buys with, as <see cref="StoreBuyer"/> hands it the player's buyer token. Unity IAP 5 has one
    /// ready made (<c>UnityIapStoreBuyer</c>, compiled when com.unity.purchasing 5 is installed); another SDK implements
    /// these two calls with its own.
    /// </summary>
    public interface IStoreBuyerTarget
    {
        /// <summary>The App Store: StoreKit's <c>appAccountToken</c> for the purchases that follow (Unity IAP 5: <c>Apple.SetAppAccountToken</c>).</summary>
        void SetAppleAppAccountToken(Guid token);

        /// <summary>Google Play: the obfuscated account id for the purchases that follow (Unity IAP 5: <c>Google.SetObfuscatedAccountId</c>).</summary>
        void SetGoogleObfuscatedAccountId(string token);
    }

    /// <summary>
    /// Hands a store the player's buyer token (<see cref="PaymentProviderOption.buyerToken"/>) before the player buys, so
    /// the backend can tell the receipt was bought for this player. Prefer
    /// <see cref="PlayerPurchasesService.PrepareStoreAsync"/>, which reads the current player's token first.
    /// </summary>
    public static class StoreBuyer
    {
        /// <summary>
        /// Gives <paramref name="store"/> the token of <paramref name="provider"/>: Apple's as its <c>appAccountToken</c>,
        /// Google Play's as its obfuscated account id. Answers the token handed over, or null when this store takes none
        /// (a checkout store, or a backend that sent no token) and nothing was set. A token that is not of its store's
        /// shape is never handed over (<see cref="ArgumentException"/>).
        /// </summary>
        public static string Apply(PaymentProviderOption provider, IStoreBuyerTarget store)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            if (store == null) throw new ArgumentNullException(nameof(store));
            if (!provider.hasBuyerToken) return null;
            switch (provider.id)
            {
                case PaymentProviderIds.Apple:
                    if (!IsAppleToken(provider.buyerToken))
                        throw new ArgumentException("Apple's buyer token is a lower-case UUID", nameof(provider));
                    store.SetAppleAppAccountToken(Guid.ParseExact(provider.buyerToken, "D"));
                    return provider.buyerToken;
                case PaymentProviderIds.GooglePlay:
                    if (!IsGoogleToken(provider.buyerToken))
                        throw new ArgumentException("Google Play's buyer token is 1 to 64 letters, digits, '-' or '_'", nameof(provider));
                    store.SetGoogleObfuscatedAccountId(provider.buyerToken);
                    return provider.buyerToken;
                default:
                    return null;
            }
        }

        /// <summary>A lower-case UUID, <c>xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx</c>: what the backend sends for Apple.</summary>
        public static bool IsAppleToken(string token)
        {
            if (token == null || token.Length != 36) return false;
            for (int i = 0; i < token.Length; i++)
            {
                var c = token[i];
                if (i == 8 || i == 13 || i == 18 || i == 23)
                {
                    if (c != '-') return false;
                }
                else if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        /// <summary>1 to 64 URL-safe characters: what Google Play keeps as an obfuscated account id.</summary>
        public static bool IsGoogleToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > 64) return false;
            foreach (var c in token)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')) return false;
            return true;
        }
    }

    /// <summary>What the game does with a store's transaction after <see cref="IPlayerPurchasesClient.RedeemAsync(PurchaseReceipt, System.Threading.CancellationToken)"/>.</summary>
    public enum ReceiptNextStep
    {
        /// <summary>Redeemed: finish (Unity IAP: confirm) the store's transaction now.</summary>
        Confirm,
        /// <summary>Not redeemed for a reason that may pass (network, the service, the store, the rate limit): leave the transaction unfinished and redeem it again later (the store delivers it again on the next start).</summary>
        RetryLater,
        /// <summary>Refused for good (<see cref="PurchaseReceipt.IsRefusedForGood"/>): do not redeem it again, and do not finish it either; it stays the store's, which refunds it or leaves it to its buyer.</summary>
        Refused,
    }

    /// <summary>
    /// A provider's own fields of a checkout (<see cref="IPlayerPurchasesClient.CheckoutAsync"/>) or of a finish
    /// (<see cref="IPlayerPurchasesClient.FinishAsync"/>), checked as the provider takes them.
    /// </summary>
    public static class PurchaseFields
    {
        /// <summary>
        /// Steam's checkout, for a player not signed in with Steam: a Steam Web API ticket proving their Steam id, from
        /// Steamworks' <c>SteamUser.GetAuthTicketForWebApi("purrnet")</c> (the identity PurrNet's Steam sign-in uses, so the
        /// sign-in ticket works too), as hex. A player signed in with Steam (<c>steam:</c> id) needs none: pass null.
        /// </summary>
        public static Dictionary<string, object> SteamCheckout(string steamTicketHex)
        {
            var fields = new Dictionary<string, object>();
            if (steamTicketHex == null) return fields;
            if (steamTicketHex.Length == 0 || steamTicketHex.Length > PlayerDataLimits.MaxSteamTicketHexLength || steamTicketHex.Length % 2 != 0 || !IsHex(steamTicketHex))
                throw new ArgumentException($"steamTicket is the Web API ticket as hex: an even number of 0-9 a-f, at most {PlayerDataLimits.MaxSteamTicketHexLength}", nameof(steamTicketHex));
            fields["steamTicket"] = steamTicketHex;
            return fields;
        }

        /// <summary>
        /// Steam's finish, once Steamworks raised <c>MicroTxnAuthorizationResponse_t</c> for the order: <paramref name="authorized"/>
        /// is its <c>m_bAuthorized != 0</c>. Only a hint for "the player closed the overlay": the backend asks Steam whether
        /// it was paid, and captures it.
        /// </summary>
        public static Dictionary<string, object> SteamFinish(bool authorized) => new Dictionary<string, object> { ["authorized"] = authorized };

        /// <summary>The test store's finish: <c>true</c> pays (sandbox), <c>false</c> cancels.</summary>
        public static Dictionary<string, object> TestFinish(bool approve) => new Dictionary<string, object> { ["approve"] = approve };

        /// <summary>
        /// Stripe's or Xsolla's checkout in a chosen currency (ISO 4217, upper case: "EUR"), when the product has a price
        /// in it; left out, the store picks from the product's prices.
        /// </summary>
        public static Dictionary<string, object> Currency(string currency)
        {
            if (!IsCurrencyCode(currency)) throw new ArgumentException("currency is an ISO 4217 code in upper case, like USD", nameof(currency));
            return new Dictionary<string, object> { ["currency"] = currency };
        }

        /// <summary>Three upper-case letters.</summary>
        public static bool IsCurrencyCode(string code)
        {
            if (code == null || code.Length != 3) return false;
            foreach (var c in code)
                if (c < 'A' || c > 'Z') return false;
            return true;
        }

        static bool IsHex(string text)
        {
            foreach (var c in text)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
            return true;
        }
    }
}
