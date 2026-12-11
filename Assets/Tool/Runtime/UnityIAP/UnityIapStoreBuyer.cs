// Compiled only when Unity IAP 5 or later (com.unity.purchasing) is installed; see PurrServices.UnityIAP.asmdef.
using System;
using UnityEngine.Purchasing;

namespace PurrNet.Services
{
    /// <summary>
    /// Unity IAP 5's store as <see cref="PlayerPurchasesService.PrepareStoreAsync"/> hands it the player's buyer token:
    /// the App Store's <c>appAccountToken</c> (<c>Apple.SetAppAccountToken</c>) and Google Play's obfuscated account id
    /// (<c>Google.SetObfuscatedAccountId</c>). Both are kept by the store for the purchases that follow. On a store
    /// without them (the Editor's fake store) nothing is set.
    /// <code>
    /// var store = UnityIAPServices.StoreController();
    /// var ready = await PurrServices.purchases.PrepareStoreAsync(PaymentProviderIds.Apple, new UnityIapStoreBuyer(store));
    /// if (ready.success) store.PurchaseProduct(product);
    /// </code>
    /// </summary>
    public sealed class UnityIapStoreBuyer : IStoreBuyerTarget
    {
        readonly IStoreService _store;

        /// <summary>Unity IAP's default store (<c>UnityIAPServices.DefaultStore()</c>).</summary>
        public UnityIapStoreBuyer() : this(UnityIAPServices.DefaultStore()) { }

        /// <summary><paramref name="store"/>: the <c>StoreController</c> the game buys with, or any Unity IAP store service.</summary>
        public UnityIapStoreBuyer(IStoreService store) => _store = store ?? throw new ArgumentNullException(nameof(store));

        public void SetAppleAppAccountToken(Guid token) => _store.Apple?.SetAppAccountToken(token);

        public void SetGoogleObfuscatedAccountId(string token) => _store.Google?.SetObfuscatedAccountId(token);
    }
}
