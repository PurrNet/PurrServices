using System;

namespace PurrNet.Services
{
    /// <summary>
    /// Other players' public values and files, for the signed-in player: a profile card, another player's emblem,
    /// their chosen appearance. Only what the other player (or the game's server) wrote with
    /// <see cref="PlayerVisibility.Public"/>, and only names the project's access policy lets players read. Everything
    /// else (missing, owner-only, hidden) fails with <see cref="PlayerDataErrors.NotFound"/>, the same answer, so
    /// nothing is learned about what is not public. Read-only: nothing here writes another player's data.
    ///
    /// Only players of the same project and scope. Each read counts against the signed-in player's own rate limit
    /// (<see cref="PlayerDataLimits.PlayerRequestsPerMinute"/>). The entries are the same types as the player's own.
    /// </summary>
    public sealed class PlayersService
    {
        internal const string BasePath = "/api/players";
        readonly ServiceHttp _http;

        public PlayersService(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        /// <summary>The public values of <paramref name="playerId"/> (the id sign-in returns, e.g. <c>steam:76561198000000000</c>).</summary>
        public IPlayerDataReader Data(string playerId) => new PlayerDataService(_http, PlayerPath(playerId) + "/data");

        /// <summary>The public files of <paramref name="playerId"/>.</summary>
        public IPlayerFilesReader Files(string playerId) => new PlayerFilesService(_http, PlayerPath(playerId) + "/files");

        /// <summary>
        /// The public values and files of <paramref name="playerId"/>'s entity <paramref name="entityId"/> of
        /// <paramref name="type"/>: only of a type declared public (<see cref="PlayerEntityType.isPublic"/>), otherwise
        /// every read is <see cref="PlayerDataErrors.NotFound"/>, like an entity that does not exist. Sends nothing.
        /// </summary>
        public PlayerEntityReader Entity(string playerId, string type, string entityId) =>
            new PlayerEntityReader(_http, playerId, type, entityId, PlayerEntitiesService.EntityPath(PlayerPath(playerId) + "/entities", type, entityId));

        static string PlayerPath(string playerId)
        {
            if (!PlayerDataName.IsValidPlayerId(playerId))
                throw new ArgumentException("A player id looks like <provider>:<id>, e.g. steam:76561198000000000", nameof(playerId));
            // The only character of a valid id that needs escaping is the ':'.
            return BasePath + "/" + Uri.EscapeDataString(playerId);
        }
    }
}
