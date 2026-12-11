using System;
using System.Collections.Generic;
using System.Globalization;

namespace PurrNet.Services
{
    /// <summary>
    /// What Game Center's identity verification returned, for <see cref="SignIn.GameCenter"/>. Fill it from
    /// <c>GKLocalPlayer.local.fetchItems(forIdentityVerificationSignature:)</c> (Apple's Unity GameKit plugin:
    /// <c>GKLocalPlayer.Local.FetchItems()</c>) right before signing in.
    /// </summary>
    /// <remarks>
    /// Limits the server enforces: the signature must be at most <see cref="MaxAgeMinutes"/> minutes old, the bundle ID
    /// must be one of the project's Game Center bundle IDs (Player sign-in page, up to 5), and the player is identified by
    /// <c>teamPlayerID</c>. Apple Arcade's <c>gamePlayerID</c> signatures are not accepted.
    /// </remarks>
    [Serializable]
    public struct GameCenterIdentity
    {
        /// <summary>How old a signature the server still accepts, in minutes. Fetch a new one for every sign-in.</summary>
        public const int MaxAgeMinutes = 5;

        /// <summary>The <c>publicKeyURL</c> fetchItems returned (an https URL on Apple's Game Center host).</summary>
        public string PublicKeyUrl;
        /// <summary>The <c>signature</c> fetchItems returned.</summary>
        public byte[] Signature;
        /// <summary>The <c>salt</c> fetchItems returned.</summary>
        public byte[] Salt;
        /// <summary>The <c>timestamp</c> fetchItems returned, milliseconds since 1970.</summary>
        public ulong Timestamp;
        /// <summary><c>GKLocalPlayer.local.teamPlayerID</c>.</summary>
        public string TeamPlayerId;
        /// <summary>The game's bundle identifier (<c>Application.identifier</c>).</summary>
        public string BundleId;

        /// <summary>Null when every field is present, otherwise what is missing.</summary>
        public string Problem()
        {
            if (string.IsNullOrEmpty(PublicKeyUrl)) return "Game Center publicKeyUrl is empty";
            if (Signature == null || Signature.Length == 0) return "Game Center signature is empty";
            if (Salt == null || Salt.Length == 0) return "Game Center salt is empty";
            if (Timestamp == 0) return "Game Center timestamp is missing";
            if (string.IsNullOrEmpty(TeamPlayerId)) return "teamPlayerID is empty";
            if (string.IsNullOrEmpty(BundleId)) return "Bundle ID is empty";
            return null;
        }

        internal Dictionary<string, string> ToCredentials() => new Dictionary<string, string>
        {
            { "publicKeyUrl", PublicKeyUrl },
            { "signature", Convert.ToBase64String(Signature) },
            { "salt", Convert.ToBase64String(Salt) },
            { "timestamp", Timestamp.ToString(CultureInfo.InvariantCulture) },
            { "teamPlayerId", TeamPlayerId },
            { "bundleId", BundleId },
        };
    }
}
