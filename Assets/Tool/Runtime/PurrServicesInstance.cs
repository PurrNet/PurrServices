namespace PurrNet.Services
{
    /// <summary>
    /// What <see cref="PurrServices.instance"/> gives: the same services as the static members of
    /// <see cref="PurrServices"/>, so <c>PurrServices.instance.auth</c> and <c>PurrServices.auth</c> are one object.
    /// Converts to the <see cref="PurrServices"/> component (a MonoBehaviour) where one is needed.
    /// </summary>
    public sealed class PurrServicesInstance
    {
        internal static readonly PurrServicesInstance shared = new();

        PurrServicesInstance() { }

        /// <summary>The <see cref="PurrServices"/> component on its hidden, DontDestroyOnLoad object.</summary>
        public PurrServices component => PurrServices.component;

        public static implicit operator PurrServices(PurrServicesInstance services) =>
            services == null ? null : PurrServices.component;

        /// <summary>True while the component is alive, as <c>if (PurrServices.instance)</c> read before.</summary>
        public static implicit operator bool(PurrServicesInstance services) =>
            services != null && PurrServices.component;

        /// <inheritdoc cref="PurrServices.auth"/>
        public AuthService auth => PurrServices.auth;
        /// <inheritdoc cref="PurrServices.backendAuth"/>
        public AuthService backendAuth => PurrServices.backendAuth;
        /// <inheritdoc cref="PurrServices.isBackendStandalone"/>
        public bool isBackendStandalone => PurrServices.isBackendStandalone;
        /// <inheritdoc cref="PurrServices.lobbies"/>
        public LobbyService lobbies => PurrServices.lobbies;
        /// <inheritdoc cref="PurrServices.matchmaking"/>
        public MatchmakingService matchmaking => PurrServices.matchmaking;
        /// <inheritdoc cref="PurrServices.data"/>
        public PlayerDataService data => PurrServices.data;
        /// <inheritdoc cref="PurrServices.files"/>
        public PlayerFilesService files => PurrServices.files;
        /// <inheritdoc cref="PurrServices.account"/>
        public PlayerAccountService account => PurrServices.account;
        /// <inheritdoc cref="PurrServices.links"/>
        public PlayerLinksService links => PurrServices.links;
        /// <inheritdoc cref="PurrServices.publisher"/>
        public PublisherDataService publisher => PurrServices.publisher;
        /// <inheritdoc cref="PurrServices.projectData"/>
        public ProjectDataService projectData => PurrServices.projectData;
        /// <inheritdoc cref="PurrServices.stats"/>
        public PlayerStatsService stats => PurrServices.stats;
        /// <inheritdoc cref="PurrServices.friends"/>
        public PlayerFriendsService friends => PurrServices.friends;
        /// <inheritdoc cref="PurrServices.players"/>
        public PlayersService players => PurrServices.players;
        /// <inheritdoc cref="PurrServices.entities"/>
        public PlayerEntitiesService entities => PurrServices.entities;
        /// <inheritdoc cref="PurrServices.inventory"/>
        public PlayerInventoryService inventory => PurrServices.inventory;
        /// <inheritdoc cref="PurrServices.seasons"/>
        public PlayerSeasonsService seasons => PurrServices.seasons;
        /// <inheritdoc cref="PurrServices.trades"/>
        public PlayerTradesService trades => PurrServices.trades;
        /// <inheritdoc cref="PurrServices.purchases"/>
        public PlayerPurchasesService purchases => PurrServices.purchases;
        /// <inheritdoc cref="PurrServices.functions"/>
        public FunctionsService functions => PurrServices.functions;
        /// <inheritdoc cref="PurrServices.dataSharing"/>
        public DataSharingService dataSharing => PurrServices.dataSharing;
        public bool isAuthenticated => PurrServices.isAuthenticated;
        public string sessionToken => PurrServices.sessionToken;
        public string playerId => PurrServices.playerId;
        public string playerName => PurrServices.playerName;
        public string serverUrl => PurrServices.serverUrl;
        public string backendUrl => PurrServices.backendUrl;
        public string environmentScope => PurrServices.environmentScope;
        public string lobbyCompatibility => PurrServices.lobbyCompatibility;
        public bool isConfigured => PurrServices.isConfigured;

        public string activePlayerToken
        {
            get => PurrServices.activePlayerToken;
            set => PurrServices.activePlayerToken = value;
        }
    }
}
