using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// Trusted access to any player's data and files on PurrNet Backend, for a dedicated server or
    /// a studio's own backend. Construct it only there, supplying the project's secret key at
    /// runtime (an environment variable, a launch argument): never store a secret key in a Unity
    /// settings asset or ship it in a game client. The backend refuses a secret key on the
    /// player routes for exactly that reason.
    ///
    /// A secret key acts on players' data and cannot change the project's configuration: the access
    /// policy is set with the admin key, from the studio's own tooling (<c>BackendAdminClient</c>,
    /// editor only).
    ///
    /// <see cref="Data"/> and <see cref="Files"/> hand back the same interfaces, and through them
    /// the same result and model types, as <c>PurrServices.data</c> and <c>.files</c>:
    /// code written for one works on the other. In Unity, calls must be made from Unity's main thread; in the plain .NET
    /// build (<c>PurrNet.Services.Server</c>), from any thread.
    /// </summary>
    public sealed class PlayerServerClient
    {
        const string BasePath = "/api/server/players";
        const string ImportsPath = "/api/server/imports";
        readonly ServiceHttp _http;

        /// <summary>
        /// A client for the backend at <paramref name="backendUrl"/>: a self-hosted backend, or any other than the
        /// project's. For the project's own backend, <see cref="ForProject"/> needs only the secret key.
        /// </summary>
        public PlayerServerClient(string backendUrl, string secretApiKey, string scope = ServiceDefaults.Scope)
            : this(backendUrl, secretApiKey, scope, null)
        {
        }

        /// <summary>As the other constructor that takes a URL, with the transport requests go through.</summary>
        /// <param name="transport">How requests reach the network; null for the default (see <see cref="ServiceHttp"/>).</param>
        public PlayerServerClient(string backendUrl, string secretApiKey, string scope, IServiceTransport transport)
        {
            if (string.IsNullOrWhiteSpace(secretApiKey) || !secretApiKey.Trim().StartsWith("sk_", StringComparison.Ordinal))
                throw new ArgumentException("A project secret key is required; a public key cannot act on other players", nameof(secretApiKey));
            _http = TrustedHttp(backendUrl, secretApiKey, scope, transport);
        }

        PlayerServerClient(ServiceHttp http, bool _) => _http = http;

        /// <summary>
        /// The usual way on a game server: only the project's secret key. The address is the project's backend, the
        /// same one the game's <c>PurrServices</c> uses (in Unity <see cref="PurrServicesSettings.backendUrl"/>, so a
        /// project pointed at its own backend reaches it; in plain .NET PurrNet's, <see cref="ServiceDefaults.BackendUrl"/>).
        /// For another backend, a self-hosted one from plain .NET, use the constructor that takes its URL.
        /// </summary>
        /// <param name="secretApiKey">The project's secret key (<c>sk_...</c>), supplied at runtime.</param>
        /// <param name="scope">The environment scope to act in.</param>
        /// <param name="transport">How requests reach the network; null for the default (see <see cref="ServiceHttp"/>).</param>
        public static PlayerServerClient ForProject(string secretApiKey, string scope = ServiceDefaults.Scope, IServiceTransport transport = null) =>
            new PlayerServerClient(ServiceDefaults.projectBackendUrl, secretApiKey, scope, transport);

        /// <summary>
        /// A cloud code function acting for the one player who called it, with the call grant (<c>fg_...</c>) the backend
        /// sent in that call, in that call's scope. It works only on that player (<see cref="Data"/>, <see cref="Stats"/>,
        /// <see cref="Inventory"/> and the rest with the caller's id), for the call's timeout and a few seconds; anything
        /// else is refused by the backend (<c>function_grant_other_player</c>, <c>function_grant_not_accepted</c>). For
        /// other players, a function keeps the project's secret key on its own host and uses <see cref="ForProject"/>
        /// (or the constructor with a URL, for a self-hosted backend).
        /// </summary>
        public static PlayerServerClient ForFunctionCall(string backendUrl, string grant, string scope, IServiceTransport transport = null)
        {
            if (string.IsNullOrWhiteSpace(grant) || !grant.Trim().StartsWith("fg_", StringComparison.Ordinal))
                throw new ArgumentException("A call grant (fg_...) is required: the one the backend sent with this call", nameof(grant));
            return new PlayerServerClient(TrustedHttp(backendUrl, grant, scope, transport), true);
        }

        static ServiceHttp TrustedHttp(string backendUrl, string credential, string scope, IServiceTransport transport)
        {
            if (!ServiceHttp.IsSecureUrl(backendUrl))
                throw new ArgumentException("An HTTPS backend URL is required (plain HTTP is accepted only for this machine)", nameof(backendUrl));
            if (string.IsNullOrWhiteSpace(scope)) throw new ArgumentException("Scope is required", nameof(scope));

            var url = backendUrl.Trim().TrimEnd('/');
            var key = credential.Trim();
            var trimmedScope = scope.Trim();
            // No player session and no lobby token: the key (or the grant) is the authority here.
            return new ServiceHttp(() => url, () => key, () => trimmedScope, () => ServiceDefaults.LobbyCompatibility, () => null, () => null, transport)
            {
                requireSecureTransport = true
            };
        }

        /// <summary>Transport injection for trusted server integrations and contract tests.</summary>
        public PlayerServerClient(ServiceHttp serverHttp) => _http = serverHttp ?? throw new ArgumentNullException(nameof(serverHttp));

        /// <summary>The saved values of one player of the project. <paramref name="playerId"/> is the id sign-in returns, e.g. <c>steam:76561198000000000</c>.</summary>
        public IPlayerDataClient Data(string playerId) => new PlayerDataService(_http, PlayerPath(playerId) + "/data");

        /// <summary>
        /// The values shared by every game of your PurrNet account, as a server sees them:
        /// <c>private.</c> names included. Read-only: they are changed on the dashboard or with the admin key.
        /// </summary>
        public IPublisherDataClient Publisher => new PublisherDataService(_http, PublisherDataService.ServerPath);

        /// <summary>
        /// This project's shared data (event schedules, balance numbers, flags), as a server sees it: <c>private.</c>
        /// names included, and the one client that writes it (<see cref="IServerProjectDataClient"/>: <c>SetAsync</c>,
        /// <c>DeleteAsync</c>, and several changes as one with <c>UpdateAsync</c>). Players read the same values with
        /// <c>PurrServices.projectData</c>, except the <c>private.</c> ones.
        /// </summary>
        public IServerProjectDataClient ProjectData => new ServerProjectDataService(_http);

        /// <summary>
        /// A legacy account (PlayFab) staged for this project, to see whether one is waiting for the player who just
        /// signed in and what became of it. <paramref name="source"/> is the old service as it was staged
        /// (<c>playfab</c>) and <paramref name="legacyId"/> the account's id there. Nothing staged fails with
        /// <see cref="PlayerDataErrors.ImportNotFound"/>.
        /// </summary>
        public Task<HttpResult<LegacyImport>> GetImportAsync(string source, string legacyId, CancellationToken cancellationToken = default) =>
            _http.GetAsync<LegacyImport>(ImportsPath + "/" + LegacyImportName.Path(source, legacyId), cancellationToken);

        /// <summary>
        /// Gives a staged legacy account to <paramref name="playerId"/>: its values, files, entities and the rest become
        /// the player's, once. Safe to call again (a retry, a second login): an applied account answers the same with
        /// <see cref="LegacyImport.alreadyApplied"/> set. Names the player already had are kept
        /// (<see cref="LegacyImport.kept"/>). Fails with <see cref="PlayerDataErrors.ImportNotFound"/>,
        /// <see cref="PlayerDataErrors.ImportClaimed"/> (another player took it),
        /// <see cref="PlayerDataErrors.PlayerAlreadyImported"/> (this player took another account of the source: see
        /// <see cref="ServiceErrorDetail.legacyId"/>) or <see cref="PlayerDataErrors.ImportInvalid"/>
        /// (<see cref="ServiceErrorDetail.problems"/>). A cloud function's call grant works here for the player it was
        /// issued for. The player need not have signed in yet.
        /// </summary>
        public Task<HttpResult<LegacyImport>> ApplyImportAsync(string playerId, string source, string legacyId, CancellationToken cancellationToken = default) =>
            _http.PostAsync<LegacyImport>(PlayerPath(playerId) + "/imports/" + LegacyImportName.Path(source, legacyId),
                new Dictionary<string, object>(), cancellationToken);

        /// <summary>
        /// The stats of one player of the project: the same interface as <c>PurrServices.stats</c>. A server
        /// writes any stat, those only a server may write included. Writing a stat that is not defined yet creates it
        /// with the defaults (aggregation "set", order "desc", reset "never", written by the server only), at most
        /// <see cref="PlayerDataLimits.MaxStats"/> per project and scope (<see cref="PlayerDataErrors.StatLimit"/>):
        /// nothing has to be configured first. Change a created stat later with the admin key.
        /// </summary>
        public IPlayerStatsClient Stats(string playerId) =>
            new PlayerStatsService(_http, PlayerPath(playerId) + "/stats", PlayerStatsService.ServerLeaderboardsPath);

        /// <summary>
        /// The inventory of one player of the project: the same calls as <c>PurrServices.inventory</c>, and
        /// <see cref="InventoryClientExtensions.GrantAsync"/>. A server grants, consumes any item and buys like the
        /// player. An item that is not in the catalog is <see cref="PlayerDataErrors.UnknownItem"/> for a server too: a
        /// secret key never adds to the catalog (unlike stats). The player need not have signed in yet.
        /// </summary>
        public IServerInventoryClient Inventory(string playerId) => new ServerInventoryClient(_http, PlayerPath(playerId) + "/inventory");

        /// <summary>
        /// The inventory of one entity of a player (a character's sword), for the items kept per its type: as
        /// <see cref="Inventory"/>, and the same route as <c>Entities(playerId).Entity(type, entityId).inventory</c>.
        /// </summary>
        public IServerInventoryClient EntityInventory(string playerId, string type, string entityId) =>
            new ServerInventoryClient(_http, PlayerEntitiesService.EntityPath(PlayerPath(playerId) + "/entities", type, entityId) + "/inventory");

        /// <summary>
        /// The battle passes of one player of the project: the same calls as <c>PurrServices.seasons</c>. A server
        /// claims for any player (a reward given at the end of a match). The progress is a stat the server writes
        /// (<see cref="Stats"/>). The player need not have signed in yet.
        /// </summary>
        public IBattlePassClient Passes(string playerId) => new PlayerSeasonsService(_http, PlayerPath(playerId) + "/passes");

        /// <summary>The battle passes kept per one entity of a player: as <see cref="Passes"/>.</summary>
        public IBattlePassClient EntityPasses(string playerId, string type, string entityId) =>
            new PlayerSeasonsService(_http, PlayerEntitiesService.EntityPath(PlayerPath(playerId) + "/entities", type, entityId) + "/passes");

        /// <summary>
        /// Trade offers of the project and scope: read one, and approve or reject one waiting for approval (a game whose
        /// catalog sets <see cref="TradingSettings.approval"/> to "server"). A server never makes or accepts offers.
        /// </summary>
        public IServerTradesClient Trades => new ServerTradesClient(_http);

        /// <summary>
        /// One player's purchases with real money: their orders (the same <see cref="PurchaseOrder"/> the player reads), a
        /// refund made at the store or by the studio recorded (<see cref="IServerPurchasesClient.RefundAsync"/>), and a paid
        /// order's grant tried again (<see cref="IServerPurchasesClient.RetryGrantAsync"/>).
        /// </summary>
        public IServerPurchasesClient Purchases(string playerId) => new ServerPurchasesClient(_http, PlayerPath(playerId) + "/purchases");

        /// <summary>
        /// The studio's cloud code functions deployed for servers (<c>callers</c> Servers or Any), called with the secret
        /// key, for a player the server names or for none. A call grant (a function's own client) is refused here.
        /// </summary>
        public IServerFunctionsClient Functions => new ServerFunctionsClient(_http);

        /// <summary>
        /// The server's own events (<c>custom.&lt;name&gt;</c>), with the secret key: a scope's rules call its functions
        /// about them (<c>Events.SendAsync("matchEnded", new { placement = 1 }, playerId)</c>). A call grant is refused
        /// here by the backend.
        /// </summary>
        public IServerEventsClient Events => new ServerEventsClient(_http);

        /// <summary>The project's leaderboards, as a server reads them: the same pages a player gets.</summary>
        public ILeaderboardClient Leaderboards => new PlayerStatsService(_http, null, PlayerStatsService.ServerLeaderboardsPath);

        /// <summary>
        /// The friends, follows and blocks of one player of the project: the same interface as
        /// <c>PurrServices.friends</c>, acting as that player. A server is held to the project's friends mode
        /// (two-way, one-way or both) but never to its player access, so it manages friends in a game that keeps them
        /// to its server.
        /// </summary>
        public IPlayerFriendsClient Friends(string playerId) =>
            new PlayerFriendsService(_http, PlayerPath(playerId), PlayerFriendsService.ServerCodesPath);

        /// <summary>The saved files of one player of the project.</summary>
        public IPlayerFilesClient Files(string playerId) => new PlayerFilesService(_http, PlayerPath(playerId) + "/files");

        /// <summary>
        /// The entities of one player of the project (characters, pets, save slots): the same interface as
        /// <c>PurrServices.entities</c>, and the one that manages them in a server-authoritative game. A server
        /// creates, renames and deletes whatever the type's player access (the default
        /// <see cref="PlayerEntityTypes.Characters"/> are managed only here), deletes an entity whatever it holds (no
        /// <see cref="PlayerDataErrors.EntityRetained"/>), and reads and writes every name of what an entity holds and
        /// any stat of its type, as with the player's own. It is still held to the types the policy declares
        /// (<see cref="PlayerDataErrors.UnknownEntityType"/>) and to the limits (<see cref="PlayerDataErrors.EntityLimit"/>,
        /// <see cref="PlayerDataErrors.EntityTotalLimit"/>). The player need not have signed in yet.
        /// </summary>
        public IPlayerEntitiesClient Entities(string playerId) =>
            new PlayerEntitiesService(_http, PlayerPath(playerId) + "/entities", PlayerStatsService.ServerLeaderboardsPath, null);

        /// <summary>
        /// What an id names, as <c>PurrServices.entities.LookupAsync</c>: a player id answered from its form
        /// alone, or any entity of the project and scope (its type, player and name), whoever owns it. Everything else
        /// is <see cref="PlayerDataErrors.NotFound"/>.
        /// </summary>
        public Task<HttpResult<IdLookup>> LookupAsync(string id, CancellationToken cancellationToken = default) =>
            new PlayerEntitiesService(_http, null, PlayerStatsService.ServerLeaderboardsPath, PlayerEntitiesService.ServerLookupPath).LookupAsync(id, cancellationToken);

        /// <summary>
        /// Erases a player: every value, every file and the account itself, whatever the access
        /// policy says about keeping things. This is what a studio does for an erasure request, or
        /// behind the web page where players can ask for deletion without the game.
        /// </summary>
        public Task<HttpResult<PlayerDeleteResult>> DeleteAllAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerDeleteResult>(PlayerPath(playerId), cancellationToken: cancellationToken);

        /// <summary>
        /// A copy of everything held for a player, hidden data included: what a studio hands over
        /// for a data access request.
        /// </summary>
        public Task<HttpResult<PlayerDataExport>> ExportAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerDataExport>(PlayerPath(playerId) + "/export", cancellationToken);

        /// <summary>
        /// Whether the player who connected is the one they say: <paramref name="playerId"/> and the ticket their
        /// client got from <see cref="IPlayerAccountClient.GetServerTicketAsync"/>. Succeeds once per ticket, with
        /// <see cref="ServerTicketCheck.valid"/> set; act for the player only then. Anything else (unknown,
        /// expired, already used, another player's) fails with <see cref="PlayerDataErrors.TicketRejected"/>,
        /// always the same, so nothing is learned from the refusal.
        /// </summary>
        public Task<HttpResult<ServerTicketCheck>> VerifyTicketAsync(string playerId, string ticket, CancellationToken cancellationToken = default)
        {
            if (!PlayerDataName.IsValidPlayerId(playerId))
                throw new ArgumentException("A player id looks like <provider>:<id>, e.g. steam:76561198000000000", nameof(playerId));
            if (!ServerTicket.IsWellFormed(ticket))
                throw new ArgumentException("A ticket is the pt_... string the player's client got from GetServerTicketAsync", nameof(ticket));
            return _http.PostAsync<ServerTicketCheck>("/api/server/tickets/verify",
                new Dictionary<string, object> { ["playerId"] = playerId, ["ticket"] = ticket }, cancellationToken);
        }

        /// <summary>
        /// Bans a player id until <paramref name="expiresAtUtc"/> (a UTC time in the future), or for good when null; a
        /// ban already there is replaced. The player is refused on every request but deleting their account and their
        /// export (<see cref="PlayerDataErrors.PlayerBanned"/>), and their tickets stop proving them. The ban outlives the
        /// account: deleting it and signing in again under the same id stays banned. It holds no reason: keep one in
        /// the player's <c>private.*</c> data if the game wants to show it.
        /// </summary>
        public Task<HttpResult<PlayerBan>> BanAsync(string playerId, DateTime? expiresAtUtc, CancellationToken cancellationToken = default)
        {
            var path = PlayerPath(playerId) + "/ban";
            if (expiresAtUtc.HasValue && expiresAtUtc.Value.Kind != DateTimeKind.Utc)
                throw new ArgumentException("Pass the end of the ban as a UTC time (DateTime.UtcNow.AddDays(7), DateTimeKind.Utc)", nameof(expiresAtUtc));
            object expiresAt = expiresAtUtc.HasValue ? expiresAtUtc.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) : null;
            return _http.PutAsync<PlayerBan>(path, new Dictionary<string, object> { ["expiresAt"] = expiresAt }, cancellationToken);
        }

        /// <summary>The player id's ban in force now: <c>banned</c> false when there is none (or it ended).</summary>
        public Task<HttpResult<PlayerBan>> GetBanAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerBan>(PlayerPath(playerId) + "/ban", cancellationToken);

        /// <summary>Lifts the player id's ban: <c>lifted</c> false when none was in force.</summary>
        public Task<HttpResult<PlayerBanLifted>> LiftBanAsync(string playerId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerBanLifted>(PlayerPath(playerId) + "/ban", cancellationToken: cancellationToken);

        /// <summary>
        /// Renames a player (a standalone backend's own sign-in only; with PurrNet sign-in the website owns names): the way
        /// a game whose access policy says <c>players.rename: "server"</c> renames anyone, after its own checks or a payment.
        /// Unique names hold as for the player (<see cref="PlayerDataErrors.NameTaken"/>). Free of the rename cooldown
        /// unless <paramref name="charge"/>, which counts it as the player's own rename (and can be
        /// <see cref="PlayerDataErrors.RenameCooldown"/>). A hosted function may rename the player who called it.
        /// </summary>
        public Task<HttpResult<NamedPlayer>> RenamePlayerAsync(string playerId, string displayName, bool charge = false, CancellationToken cancellationToken = default)
        {
            var path = PlayerPath(playerId);
            var body = new Dictionary<string, object> { ["displayName"] = NameQuery.Require(displayName, nameof(displayName)) };
            if (charge) body["charge"] = true;
            return _http.PatchAsync<NamedPlayer>(path, body, cancellationToken);
        }

        /// <summary>
        /// Who holds a name, for moderation: a display name, or with <paramref name="entityType"/> a name of that entity
        /// type. <see cref="NameHolding.holder"/> is null when nobody does (or names there may repeat).
        /// </summary>
        public Task<HttpResult<NameHolding>> GetNameHolderAsync(string name, string entityType = null, CancellationToken cancellationToken = default) =>
            _http.GetAsync<NameHolding>(NamesPath + NameQuery.Of(name, entityType, nameof(name)), cancellationToken);

        /// <summary>
        /// Frees a name kept for a player after a rename (<see cref="NameHolder.reservedUntil"/> set), so another may take
        /// it at once. A name someone goes by now is <see cref="PlayerDataErrors.NameInUse"/>: rename them instead; nobody
        /// holding it is <see cref="PlayerDataErrors.NotFound"/>.
        /// </summary>
        public Task<HttpResult<NameRelease>> ReleaseNameAsync(string name, string entityType = null, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<NameRelease>(NamesPath + NameQuery.Of(name, entityType, nameof(name)), cancellationToken: cancellationToken);

        const string NamesPath = "/api/server/names";

        static string PlayerPath(string playerId)
        {
            if (!PlayerDataName.IsValidPlayerId(playerId))
                throw new ArgumentException("A player id looks like <provider>:<id>, e.g. steam:76561198000000000", nameof(playerId));
            // The only character of a valid id that needs escaping is the ':'.
            return BasePath + "/" + Uri.EscapeDataString(playerId);
        }
    }
}
