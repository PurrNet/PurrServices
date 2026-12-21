using System;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// What the app stores require a game with accounts to offer its players, and what a player may
    /// ask for under data protection law: deleting the account, and getting a copy of the data.
    /// </summary>
    public interface IPlayerAccountClient
    {
        /// <summary>
        /// Deletes the signed-in player's account and everything saved for them, for good. Put a
        /// button for this inside the game: Apple and Google Play both require that a player can
        /// start deleting their account from within the app, guest accounts included.
        /// On success the player is signed out. <see cref="PlayerDeleteResult.retained"/> says how
        /// many items were kept and why, which only happens when the project's access policy names
        /// a reason (a legal duty, security, fraud prevention).
        /// </summary>
        Task<HttpResult<PlayerDeleteResult>> DeleteAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// A copy of what is saved for the signed-in player, in one machine-readable document: for
        /// showing the player their data or handing it over on request. Files are listed with where
        /// to download them (<see cref="PlayerFilesService.DownloadAsync"/> by name).
        /// </summary>
        Task<HttpResult<PlayerDataExport>> ExportAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// A one-time ticket that proves this player to the game's server: send it, with
        /// <see cref="PurrServices.playerId"/>, over the game's own connection, and the server checks it with
        /// <see cref="PlayerServerClient.VerifyTicketAsync"/>. Never send the session itself to a server: it opens
        /// the whole account. A ticket works once, for <see cref="PlayerDataLimits.TicketLifetimeSeconds"/> seconds,
        /// so ask for it right before connecting. A player holds at most <see cref="PlayerDataLimits.MaxTicketsPerPlayer"/>
        /// unused ones (<see cref="PlayerDataErrors.TicketLimit"/>).
        /// </summary>
        Task<HttpResult<ServerTicket>> GetServerTicketAsync(CancellationToken cancellationToken = default);
    }

    public sealed class PlayerAccountService : IPlayerAccountClient
    {
        const string PlayerPath = "/api/player";
        readonly ServiceHttp _http;
        readonly Action _signOut;

        /// <param name="signOut">Called once the account is gone, to forget the session that no longer exists.</param>
        public PlayerAccountService(ServiceHttp http, Action signOut = null)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _signOut = signOut;
        }

        /// <summary>
        /// Set by <see cref="PurrServices"/>: signs out only the session the deletion was sent with, so a player who
        /// signed in to another account while it ran stays signed in.
        /// </summary>
        internal Action<string> signOutSession;

        /// <summary>
        /// Set by <see cref="PurrServices"/>: told the session a rename was sent with and the name the service kept, so
        /// the sign-in's <c>displayName</c> follows it.
        /// </summary>
        internal Action<string, string> nameChanged;

        public async Task<HttpResult<PlayerDeleteResult>> DeleteAsync(CancellationToken cancellationToken = default)
        {
            var session = _http.sessionToken;
            var result = await _http.DeleteAsync<PlayerDeleteResult>(PlayerPath, cancellationToken: cancellationToken);
            if (result.success)
            {
                if (signOutSession != null) signOutSession(session);
                else _signOut?.Invoke();
            }
            return result;
        }

        /// <summary>
        /// Changes the signed-in player's display name (1-64 characters; control characters are removed), the name
        /// leaderboards and friends show from the player's next stats or leaderboard request. Only a backend that signs
        /// players in itself (a standalone backend) owns the name: with PurrNet sign-in the service answers 501 and the
        /// name is the PurrNet account's. Where the project keeps names unique, a name another player holds is
        /// <see cref="PlayerDataErrors.NameTaken"/>. On success <c>PurrServices.backendAuth.displayName</c> is the name
        /// the service kept (the answer's <see cref="PlayerExportProfile.displayName"/>).
        /// </summary>
        public async Task<HttpResult<PlayerExportProfile>> SetDisplayNameAsync(string displayName, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 64)
                throw new ArgumentException("A display name is 1-64 characters", nameof(displayName));
            var session = _http.sessionToken;
            var result = await _http.PatchAsync<PlayerExportProfile>(PlayerPath, new System.Collections.Generic.Dictionary<string, string> { ["displayName"] = displayName }, cancellationToken);
            if (result.success && result.data != null) nameChanged?.Invoke(session, result.data.displayName);
            return result;
        }

        /// <summary>
        /// Whether <paramref name="name"/> is free for the signed-in player now: as their display name, or with
        /// <paramref name="entityType"/> as a name of one of their entities of that type (<paramref name="entityId"/>: the
        /// entity being renamed, whose own name counts as free). For a name field that says "taken" before the player
        /// submits; the rename itself can still be <see cref="PlayerDataErrors.NameTaken"/> if someone is quicker. Never says
        /// who holds a name. Counts against <see cref="PlayerDataLimits.NameLookupsPerMinute"/> (shared with
        /// <see cref="PlayersService.FindByNameAsync"/>) only where names are unique.
        /// </summary>
        public Task<HttpResult<NameCheck>> CheckNameAsync(string name, string entityType = null, string entityId = null, CancellationToken cancellationToken = default)
        {
            var query = NameQuery.Of(name, entityType, nameof(name));
            if (entityId != null)
            {
                if (entityType == null) throw new ArgumentException("An entity id names an entity of a type: pass entityType too", nameof(entityId));
                query += "&entityId=" + PlayerEntityTypes.RequireId(entityId, nameof(entityId));
            }
            return _http.GetAsync<NameCheck>(PlayerPath + "/name-check" + query, cancellationToken);
        }

        public Task<HttpResult<PlayerDataExport>> ExportAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataExport>(PlayerPath + "/export", cancellationToken);

        public Task<HttpResult<ServerTicket>> GetServerTicketAsync(CancellationToken cancellationToken = default) =>
            _http.PostAsync<ServerTicket>(PlayerPath + "/ticket", null, cancellationToken);
    }
}
