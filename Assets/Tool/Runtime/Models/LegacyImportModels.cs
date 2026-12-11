using System;
using System.Collections.Generic;

namespace PurrNet.Services
{
    // Moving players from another service (PlayFab): one type for what a server reads of a staged account and
    // what applying it answers. Do not add a second type with the same shape for the other call.

    /// <summary>Where a legacy account is in its import (<see cref="LegacyImport.state"/>).</summary>
    public static class LegacyImportState
    {
        /// <summary>Waiting for the player who owns it to sign in; nobody has taken it.</summary>
        public const string Staged = "staged";
        /// <summary>A player took it and the copy is under way (or was interrupted: apply it again).</summary>
        public const string Applying = "applying";
        /// <summary>Done: the player holds everything it had.</summary>
        public const string Applied = "applied";
    }

    /// <summary>One thing wrong with a staged account, as <see cref="PlayerDataErrors.ImportInvalid"/> lists them.</summary>
    [Serializable]
    public sealed class LegacyImportProblem
    {
        /// <summary>Where in the staged account (a path such as <c>data.loadout</c>).</summary>
        public string at;
        /// <summary>A short lower-case code, e.g. <c>value_too_large</c>.</summary>
        public string code;
        /// <summary>What is wrong, for a person.</summary>
        public string message;
    }

    /// <summary>
    /// An account of the studio's old service (PlayFab) that was staged on PurrNet Backend, and what became of it. A
    /// server reads it with <see cref="PlayerServerClient.GetImportAsync"/> and gives it to the player who just signed in
    /// with <see cref="PlayerServerClient.ApplyImportAsync"/>: that answers with this same type, the apply-only fields
    /// set.
    /// </summary>
    [Serializable]
    public sealed class LegacyImport
    {
        /// <summary>The old service, as the account was staged under (<c>playfab</c>).</summary>
        public string source;
        /// <summary>The account's id in the old service.</summary>
        public string legacyId;
        /// <summary>One of <see cref="LegacyImportState"/>.</summary>
        public string state;
        /// <summary>When it was staged (ISO 8601, UTC). Null once nothing is left to say.</summary>
        public string stagedAt;
        /// <summary>The player who took it; null while <see cref="LegacyImportState.Staged"/>.</summary>
        public string playerId;
        /// <summary>The old entity ids and the new ones they became (<c>ent_...</c>); null while staged.</summary>
        public Dictionary<string, string> entities;
        /// <summary>When a player took it (ISO 8601, UTC).</summary>
        public string claimedAt;
        /// <summary>When the copy finished (ISO 8601, UTC).</summary>
        public string appliedAt;
        /// <summary>Applying only: true when it had been applied before and nothing changed this time.</summary>
        public bool alreadyApplied;
        /// <summary>
        /// Applying only: the names the player already had and that were kept instead of overwritten by the old
        /// account's.
        /// </summary>
        public List<string> kept;
    }

    /// <summary>The names a legacy import's source and id may have: the rule the service enforces, checked before anything is sent.</summary>
    public static class LegacyImportName
    {
        public const int MaxSourceLength = 32;
        public const int MaxLegacyIdLength = 128;

        /// <summary>1-32 characters: lower-case letters, digits and '-', starting with a letter or digit (<c>^[a-z0-9][a-z0-9-]{0,31}$</c>).</summary>
        public static bool IsValidSource(string source)
        {
            if (string.IsNullOrEmpty(source) || source.Length > MaxSourceLength)
                return false;
            for (int i = 0; i < source.Length; i++)
            {
                var c = source[i];
                var lowerOrDigit = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                if (!lowerOrDigit && !(c == '-' && i > 0))
                    return false;
            }
            return true;
        }

        /// <summary>1-128 characters: letters, digits, '.', '_' and '-', starting with a letter or digit (<c>^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$</c>).</summary>
        public static bool IsValidLegacyId(string legacyId)
        {
            if (string.IsNullOrEmpty(legacyId) || legacyId.Length > MaxLegacyIdLength)
                return false;
            for (int i = 0; i < legacyId.Length; i++)
            {
                var c = legacyId[i];
                var letterOrDigit = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
                if (!letterOrDigit && !(i > 0 && (c == '.' || c == '_' || c == '-')))
                    return false;
            }
            return true;
        }

        /// <summary>The path of one staged account on the server routes: <c>&lt;source&gt;/&lt;legacyId&gt;</c>, or an <see cref="ArgumentException"/>.</summary>
        internal static string Path(string source, string legacyId)
        {
            if (!IsValidSource(source))
                throw new ArgumentException("A source is 1-32 characters: lower-case letters, digits and '-', starting with a letter or digit, e.g. playfab", nameof(source));
            if (!IsValidLegacyId(legacyId))
                throw new ArgumentException("A legacy id is 1-128 characters: letters, digits, '.', '_' and '-', starting with a letter or digit", nameof(legacyId));
            // Every allowed character is safe in a URL path as it is.
            return source + "/" + legacyId;
        }
    }
}
