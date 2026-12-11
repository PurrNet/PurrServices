using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace PurrNet.Services
{
    [Serializable]
    public struct AuthRequest
    {
        [JsonProperty("provider")]
        public string provider;

        [JsonProperty("credentials")]
        public Dictionary<string, string> credentials;
    }

    [Serializable]
    public struct AuthResponse
    {
        [JsonProperty("sessionToken")]
        public string sessionToken;

        [JsonProperty("playerId")]
        public string playerId;

        [JsonProperty("displayName")]
        public string displayName;

        [JsonProperty("provider")]
        public string provider;

        [JsonProperty("expiresAt")]
        public string expiresAt;
    }

    [Serializable]
    public struct SessionValidationResponse
    {
        [JsonProperty("playerId")]
        public string playerId;

        [JsonProperty("displayName")]
        public string displayName;

        [JsonProperty("provider")]
        public string provider;

        [JsonProperty("expiresAt")]
        public string expiresAt;
    }

    /// <summary>One way to sign in to an account.</summary>
    [Serializable]
    public sealed class PlayerLink
    {
        /// <summary>Provider-prefixed, e.g. <c>steam:76561198000000000</c>. Pass it to unlink.</summary>
        public string identityId;
        public string provider;
        /// <summary>The sign-in the account was created with. It is also the player id, and cannot be unlinked.</summary>
        public bool primary;
        /// <summary>ISO 8601, UTC; null for the primary sign-in.</summary>
        public string linkedAt;
    }

    /// <summary>The sign-in methods of an account, and what the call that returned them changed.</summary>
    [Serializable]
    public sealed class PlayerLinks
    {
        /// <summary>After linking: false when that sign-in was linked to this account already.</summary>
        public bool linked;
        /// <summary>After unlinking: false when there was no such link on this account.</summary>
        public bool unlinked;
        public PlayerLink[] links;
    }

    /// <summary>The values of <see cref="HttpResult{T}.errorCode"/> sign-in and linking answer with.</summary>
    public static class PlayerAuthErrors
    {
        /// <summary>That sign-in already has an account of its own, or is linked to another account (HTTP 409).</summary>
        public const string IdentityInUse = "identity_in_use";
        /// <summary>The sign-in the account was created with cannot be unlinked (HTTP 409).</summary>
        public const string PrimaryIdentity = "primary_identity";
        /// <summary>The account already has the maximum number of linked sign-in methods (HTTP 403).</summary>
        public const string TooManyLinks = "too_many_links";
    }

    public struct AuthResult
    {
        public bool success;
        public string playerId;
        public string displayName;
        /// <summary>What went wrong, for the developer: the service's own message, or what this client found.</summary>
        public string error;
        /// <summary>
        /// The machine-readable reason (<see cref="PlayerAuthErrors"/>, <see cref="ClientErrors"/>, or another of the service's
        /// codes such as <c>rate_limited</c>), or null when there is none.
        /// </summary>
        public string errorCode;
        /// <summary>The HTTP status of the refusal; 0 when no answer arrived or nothing was sent.</summary>
        public int statusCode;
        /// <summary>Seconds the service asked to wait before trying again; 0 when it did not say.</summary>
        public int retryAfterSeconds;

        internal static AuthResult Failed<T>(HttpResult<T> response) => new AuthResult
        {
            success = false,
            error = response.error,
            errorCode = response.errorCode,
            statusCode = response.statusCode,
            retryAfterSeconds = response.retryAfterSeconds
        };
    }
}
