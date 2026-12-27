using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// A player's entities on PurrNet Backend: characters, pets, save slots. Each has values, files and stats of its
    /// own (<see cref="Entity(string, string)"/>), held to the same access policy and limits as the player's own. Which
    /// types exist, how many a player may have, and what the player's own client may do with them is the project's
    /// access policy (<see cref="PlayerEntityType"/>); a type it does not declare, or closes to players' clients, is
    /// <see cref="PlayerDataErrors.UnknownEntityType"/>.
    ///
    /// <para>
    /// <b>Server-authoritative by default.</b> Left unconfigured, a project has one type,
    /// <see cref="PlayerEntityTypes.Characters"/>, that a player's client lists and reads but only the game's server
    /// creates, renames and deletes (<c>PlayerServerClient.Entities(playerId)</c>, the same interface). From a
    /// player's client those three calls are <see cref="PlayerDataErrors.ServerOnly"/> unless the type is declared
    /// with <see cref="PlayerAccess.Write"/>.
    /// </para>
    ///
    /// An entity is always looked up under its own player: another player's, or one of another type than the one
    /// named, is <see cref="PlayerDataErrors.NotFound"/>, like an id nothing has.
    /// </summary>
    public interface IPlayerEntitiesClient
    {
        /// <summary>
        /// The entity types there are, and what the player's own client may do with each
        /// (<see cref="PlayerEntityType.player"/>: only <see cref="PlayerAccess.Write"/> creates, renames and deletes),
        /// so a game shows "New character" only where its client may create one. From a player's client, the types not
        /// closed to it; from a server, every declared type. The same for every player: no counts.
        /// </summary>
        Task<HttpResult<PlayerEntityTypeList>> ListTypesAsync(CancellationToken cancellationToken = default);

        /// <summary>The player's entities of <paramref name="type"/>, oldest first.</summary>
        Task<HttpResult<PlayerEntityList>> ListAsync(string type, CancellationToken cancellationToken = default);

        /// <summary>
        /// Create an entity of <paramref name="type"/> named <paramref name="name"/> (1-64 characters of plain text).
        /// A player's client only where the type is <see cref="PlayerAccess.Write"/> (otherwise
        /// <see cref="PlayerDataErrors.ServerOnly"/>; <see cref="PlayerEntityTypes.Characters"/> by default is not).
        /// Past the type's <see cref="PlayerEntityType.maxPerPlayer"/> it is <see cref="PlayerDataErrors.EntityLimit"/>,
        /// past <see cref="PlayerDataLimits.MaxEntitiesPerPlayer"/> of all types <see cref="PlayerDataErrors.EntityTotalLimit"/>;
        /// <see cref="PlayerDataErrors.InvalidEntityName"/> when nothing of the name is left once cleaned.
        /// </summary>
        Task<HttpResult<PlayerEntity>> CreateAsync(string type, string name, CancellationToken cancellationToken = default);

        /// <summary>One entity. <see cref="PlayerDataErrors.NotFound"/> when the player has none with this id and type.</summary>
        Task<HttpResult<PlayerEntity>> GetAsync(string type, string entityId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Rename an entity. A player's client only where the type is <see cref="PlayerAccess.Write"/> (otherwise
        /// <see cref="PlayerDataErrors.ServerOnly"/>). Where the type keeps names unique, a name another entity holds is
        /// <see cref="PlayerDataErrors.NameTaken"/>; where renames cost an item, the player pays it in the same step, or
        /// <see cref="PlayerDataErrors.RenameItemRequired"/>. A server's rename is free (see the overload with <c>charge</c>).
        /// </summary>
        Task<HttpResult<PlayerEntity>> RenameAsync(string type, string entityId, string name, CancellationToken cancellationToken = default);

        /// <summary>
        /// Rename an entity from the game's server, charging the player the type's rename cost when
        /// <paramref name="charge"/> is true (<see cref="PlayerDataErrors.RenameItemRequired"/> when they lack it).
        /// From a player's client a player always pays: <paramref name="charge"/> true is refused there.
        /// </summary>
        Task<HttpResult<PlayerEntity>> RenameAsync(string type, string entityId, string name, bool charge, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete an entity and everything it holds: values, files, stats (it leaves its leaderboards). A player's
        /// client only where the type is <see cref="PlayerAccess.Write"/> (otherwise <see cref="PlayerDataErrors.ServerOnly"/>),
        /// and never while the entity holds something the policy keeps past account deletion
        /// (<see cref="PlayerDataErrors.EntityRetained"/>): a server deletes it, everything included.
        /// </summary>
        Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string type, string entityId, CancellationToken cancellationToken = default);

        /// <summary>
        /// What one entity holds: its values, files and stats, through the same interfaces as the player's own. Sends
        /// nothing; each call checks the entity is there (<see cref="PlayerDataErrors.NotFound"/> otherwise).
        /// </summary>
        PlayerEntityHandle Entity(string type, string entityId);

        /// <summary>What <paramref name="entity"/> holds: <see cref="Entity(string, string)"/> with its type and id.</summary>
        PlayerEntityHandle Entity(PlayerEntity entity);
    }

    /// <summary>
    /// What one entity holds, through the same interfaces (and so the same result and model types) as the player's
    /// own: code written for <c>PurrServices.data</c> works on a character's values. Held to the access
    /// policy exactly like the player's own: a <c>server.*</c> key on a character is read-only for the player, a
    /// <c>private.*</c> one invisible. The limits are per entity.
    /// </summary>
    public sealed class PlayerEntityHandle
    {
        /// <summary>The entity type.</summary>
        public string type { get; }
        /// <summary>The entity id.</summary>
        public string id { get; }
        /// <summary>The entity's saved values.</summary>
        public IPlayerDataClient data { get; }
        /// <summary>The entity's saved files.</summary>
        public IPlayerFilesClient files { get; }
        /// <summary>
        /// The stats kept per entity of this type (<see cref="StatDefinition.entity"/>), as <c>PurrServices.stats</c>
        /// lists a player's: every one, with this entity's value. A stat of another level is
        /// <see cref="PlayerDataErrors.StatWrongEntity"/>. Their leaderboards are read like any other, by name.
        /// </summary>
        public IPlayerStatsClient stats { get; }
        /// <summary>
        /// The stacks of the items kept per entity of this type (<see cref="ItemDefinition.entity"/>), as
        /// <c>PurrServices.inventory</c> holds a player's. An item of another level is
        /// <see cref="PlayerDataErrors.ItemWrongEntity"/>. A purchase pays from this entity's own currencies. A server
        /// grants to it through <see cref="PlayerServerClient.EntityInventory"/>.
        /// </summary>
        public IPlayerInventoryClient inventory { get; }
        /// <summary>
        /// The battle passes kept per entity of this type (a pass whose pass item is kept per the type), as
        /// <c>PurrServices.seasons</c> holds a player's: progress, tiers and claims.
        /// </summary>
        public IBattlePassClient passes { get; }

        internal PlayerEntityHandle(ServiceHttp http, string type, string id, string path, string leaderboardsPath)
        {
            this.type = type;
            this.id = id;
            data = new PlayerDataService(http, path + "/data");
            files = new PlayerFilesService(http, path + "/files");
            stats = new PlayerStatsService(http, path + "/stats", leaderboardsPath);
            inventory = new PlayerInventoryService(http, path + "/inventory");
            passes = new PlayerSeasonsService(http, path + "/passes");
        }
    }

    /// <summary>
    /// Another player's entity, as the signed-in player reads it: only the values and files made
    /// <see cref="PlayerVisibility.Public"/>, and only of a type declared public (<see cref="PlayerEntityType.isPublic"/>).
    /// Anything else is <see cref="PlayerDataErrors.NotFound"/>, like an entity that does not exist. Read-only.
    /// </summary>
    public sealed class PlayerEntityReader
    {
        public string playerId { get; }
        public string type { get; }
        public string id { get; }
        public IPlayerDataReader data { get; }
        public IPlayerFilesReader files { get; }

        internal PlayerEntityReader(ServiceHttp http, string playerId, string type, string id, string path)
        {
            this.playerId = playerId;
            this.type = type;
            this.id = id;
            data = new PlayerDataService(http, path + "/data");
            files = new PlayerFilesService(http, path + "/files");
        }
    }

    public sealed class PlayerEntitiesService : IPlayerEntitiesClient
    {
        internal const string BasePath = "/api/player/entities";
        internal const string LookupPath = "/api/entities";
        internal const string ServerLookupPath = "/api/server/entities";
        readonly ServiceHttp _http;
        readonly string _basePath;
        readonly string _leaderboardsPath;
        readonly string _lookupPath;

        public PlayerEntitiesService(ServiceHttp http) : this(http, BasePath, PlayerStatsService.LeaderboardsPath, LookupPath) { }

        /// <summary>The same client over other routes to the same entities: a trusted server naming a player.</summary>
        internal PlayerEntitiesService(ServiceHttp http, string basePath, string leaderboardsPath, string lookupPath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _basePath = basePath;
            _leaderboardsPath = leaderboardsPath;
            _lookupPath = lookupPath;
        }

        public Task<HttpResult<PlayerEntityTypeList>> ListTypesAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerEntityTypeList>(_basePath, cancellationToken);

        public Task<HttpResult<PlayerEntityList>> ListAsync(string type, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerEntityList>(TypePath(_basePath, type), cancellationToken);

        public Task<HttpResult<PlayerEntity>> CreateAsync(string type, string name, CancellationToken cancellationToken = default)
        {
            var path = TypePath(_basePath, type);
            var body = new Dictionary<string, object> { ["name"] = PlayerEntityTypes.RequireName(name, nameof(name)) };
            return _http.PostAsync<PlayerEntity>(path, body, cancellationToken);
        }

        public Task<HttpResult<PlayerEntity>> GetAsync(string type, string entityId, CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerEntity>(EntityPath(_basePath, type, entityId), cancellationToken);

        public Task<HttpResult<PlayerEntity>> RenameAsync(string type, string entityId, string name, CancellationToken cancellationToken = default) =>
            RenameAsync(type, entityId, name, false, cancellationToken);

        public Task<HttpResult<PlayerEntity>> RenameAsync(string type, string entityId, string name, bool charge, CancellationToken cancellationToken = default)
        {
            var path = EntityPath(_basePath, type, entityId);
            var body = new Dictionary<string, object> { ["name"] = PlayerEntityTypes.RequireName(name, nameof(name)) };
            // Sent only when asked: a player's client never sends it, and the service refuses fields a route does not take.
            if (charge) body["charge"] = true;
            return _http.PatchAsync<PlayerEntity>(path, body, cancellationToken);
        }

        public Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string type, string entityId, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerDeleteResult>(EntityPath(_basePath, type, entityId), cancellationToken: cancellationToken);

        public PlayerEntityHandle Entity(string type, string entityId) =>
            new PlayerEntityHandle(_http, type, entityId, EntityPath(_basePath, type, entityId), _leaderboardsPath);

        public PlayerEntityHandle Entity(PlayerEntity entity)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            return Entity(entity.type, entity.id);
        }

        /// <summary>
        /// What an id names: a player id (<c>steam:765...</c>) or an entity id (<c>ent_...</c>), anything else refused
        /// before sending. A player id is answered from its form alone (<see cref="IdKind.Player"/>), never saying
        /// whether it has an account. An entity is <see cref="IdKind.Entity"/> with its type, player and name: the
        /// signed-in player's own, or another player's of a public type; everything else is
        /// <see cref="PlayerDataErrors.NotFound"/>, like an id nothing has. At most
        /// <see cref="PlayerDataLimits.LookupsPerMinute"/> a minute. A server (<c>PlayerServerClient.LookupAsync</c>)
        /// sees any entity of its project and scope.
        /// </summary>
        public Task<HttpResult<IdLookup>> LookupAsync(string id, CancellationToken cancellationToken = default)
        {
            if (_lookupPath == null) throw new InvalidOperationException("This client has no lookup route");
            if (!PlayerEntityTypes.IsValidId(id) && !PlayerDataName.IsValidPlayerId(id))
                throw new ArgumentException("An id is a player id (<provider>:<id>, e.g. steam:76561198000000000) or an entity id (ent_...)", nameof(id));
            // A player id's ':' is the only character of either form that needs escaping.
            return _http.GetAsync<IdLookup>(_lookupPath + "/" + Uri.EscapeDataString(id), cancellationToken);
        }

        static string TypePath(string basePath, string type) => basePath + "/" + PlayerEntityTypes.RequireType(type, nameof(type));

        /// <summary>The path of one entity under <paramref name="basePath"/> (a player's, a server's or a visitor's).</summary>
        internal static string EntityPath(string basePath, string type, string entityId) =>
            TypePath(basePath, type) + "/" + PlayerEntityTypes.RequireId(entityId, nameof(entityId));
    }
}
