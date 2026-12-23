using System.Collections.Generic;
using UnityEngine;

namespace PurrNet.Services
{
    [AddComponentMenu("")]
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(-100)]
    public class PurrServices : MonoBehaviour
    {
        string _serverUrl;
        string _backendUrl;
        string _apiKey;
        string _backendApiKey;
        string _backendScope;
        string _environmentScope;
        string _lobbyCompatibility;

        static PurrServices _instance;
        static bool _quitting;
        bool _initialized;

        /// <summary>
        /// The same services as the static members (<c>PurrServices.instance.auth</c> is <c>PurrServices.auth</c>).
        /// Both work; the static form is shorter. Converts to the <see cref="PurrServices"/> component itself where
        /// one is needed.
        /// <para>
        /// Once the game has started quitting, every service here and on the type is null (<c>PurrServices.auth</c>,
        /// <c>PurrServices.instance.auth</c>) and <c>if (PurrServices.instance)</c> is false: Unity is destroying the
        /// services then, and a new object made in the middle of the teardown would only leak. Code that may run while
        /// quitting (OnDestroy, OnApplicationQuit) checks for null. <c>instance</c> itself is never null.
        /// </para>
        /// <para>
        /// The same outside Play Mode (an editor script, OnValidate, an [ExecuteAlways] component): there are no
        /// services there, and nothing is made. Check <c>Application.isPlaying</c> first.
        /// </para>
        /// </summary>
        public static PurrServicesInstance instance
        {
            get
            {
                EnsureInstance();
                return PurrServicesInstance.shared;
            }
        }

        /// <summary>
        /// The component itself, made if there is none yet (as <see cref="instance"/> always did). Null while the
        /// game quits and outside Play Mode.
        /// </summary>
        internal static PurrServices component => EnsureInstance();

        // The live services object, made if there is none. While the game quits, and outside Play Mode (editor code,
        // OnValidate, an [ExecuteAlways] component): the object if it is still alive, else a real null (never a
        // destroyed object), so the members below can use ?. on it safely. Outside Play Mode Unity runs no Awake, so an
        // object made there would have no services and would sit hidden in the open scene.
        static PurrServices EnsureInstance()
        {
            if (_quitting || !Application.isPlaying)
                return _instance ? _instance : null;

            if (_instance)
                return _instance;

            _instance = FindAnyObjectByType<PurrServices>();
            if (_instance)
            {
                _instance.EnsureInitialized();
                return _instance;
            }

            // Not DontSave: that would keep Unity from destroying the object when Play Mode ends.
            var host = new GameObject("[PurrServices]") { hideFlags = HideFlags.HideInHierarchy };
            _instance = host.AddComponent<PurrServices>();
            return _instance;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            _instance = null;
            _quitting = false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Bootstrap()
        {
            Application.quitting -= OnApplicationQuitting;
            Application.quitting += OnApplicationQuitting;
            EnsureInstance();
        }

        static void OnApplicationQuitting()
        {
            _quitting = true;
        }

        ServiceHttp _http;
        ServiceHttp _backendHttp;
        AuthService _auth;
        AuthService _backendAuth;
        LobbyService _lobbies;
        MatchmakingService _matchmaking;
        PlayerDataService _data;
        PlayerFilesService _files;
        PlayerAccountService _account;
        PlayerLinksService _links;
        PublisherDataService _publisher;
        ProjectDataService _projectData;
        PlayerStatsService _stats;
        PlayerFriendsService _friends;
        PlayersService _players;
        PlayerEntitiesService _entities;
        PlayerInventoryService _inventory;
        PlayerSeasonsService _seasons;
        PlayerTradesService _trades;
        PlayerPurchasesService _purchases;
        // The sign-in whose player the purchases' buyer tokens belong to (backendAuth; it changes with the settings).
        AuthService _purchasesAuth;
        FunctionsService _functions;
        DataSharingService _dataSharing;

        readonly List<LobbyConnection> _connections = new();
        readonly List<MatchmakingTicketWatch> _watches = new();

        // Every member below makes the services object first if there is none yet, as PurrServices.instance does, so
        // any of them can be the first call (before the first scene too). PurrServices.instance.x is the same as these.

        /// <summary>The player's sign-in (lobbies, matchmaking, and PurrNet Backend unless it is standalone).</summary>
        public static AuthService auth => EnsureInstance()?._auth;
        /// <summary>
        /// The sign-in PurrNet Backend requests go with. Normally the same object as <see cref="auth"/> (one sign-in). With a
        /// standalone backend (<see cref="PurrServicesSettings.KeyBackendApiKey"/> set) it is a sign-in of its own: sign the
        /// player in here too, for example with the same device id.
        /// </summary>
        public static AuthService backendAuth => EnsureInstance()?._backendAuth;
        /// <summary>True when the backend signs players in itself (<see cref="backendAuth"/> is not <see cref="auth"/>).</summary>
        public static bool isBackendStandalone
        {
            get
            {
                var s = EnsureInstance();
                return s && s._backendAuth != null && s._backendAuth != s._auth;
            }
        }
        /// <summary>Lobbies: create, list, join, and their live connections.</summary>
        public static LobbyService lobbies => EnsureInstance()?._lobbies;
        /// <summary>Matchmaking tickets and matches.</summary>
        public static MatchmakingService matchmaking => EnsureInstance()?._matchmaking;
        /// <summary>The signed-in player's saved values, on PurrNet Backend.</summary>
        public static PlayerDataService data => EnsureInstance()?._data;
        /// <summary>The signed-in player's saved files, on PurrNet Backend.</summary>
        public static PlayerFilesService files => EnsureInstance()?._files;
        /// <summary>Deleting the signed-in player's account, and a copy of their data.</summary>
        public static PlayerAccountService account => EnsureInstance()?._account;
        /// <summary>The signed-in player's sign-in methods: add one, so they can sign in on another platform or the web.</summary>
        public static PlayerLinksService links => EnsureInstance()?._links;
        /// <summary>Values shared by every game of your PurrNet account (news, a minimum version). Read-only for a game.</summary>
        public static PublisherDataService publisher => EnsureInstance()?._publisher;
        /// <summary>This game's shared values (event schedules, balance numbers, flags). Read-only for a game; its server writes them.</summary>
        public static ProjectDataService projectData => EnsureInstance()?._projectData;
        /// <summary>The signed-in player's stats, and the project's leaderboards, on PurrNet Backend.</summary>
        public static PlayerStatsService stats => EnsureInstance()?._stats;
        /// <summary>The signed-in player's friends, follows and blocks, on PurrNet Backend.</summary>
        public static PlayerFriendsService friends => EnsureInstance()?._friends;
        /// <summary>Other players' public values and files (what they made <see cref="PlayerVisibility.Public"/>). Read-only.</summary>
        public static PlayersService players => EnsureInstance()?._players;
        /// <summary>
        /// The signed-in player's entities (characters, pets, save slots) and what each holds, on PurrNet Backend, and
        /// looking an id up. By default characters are read-only here: the game's server creates them.
        /// </summary>
        public static PlayerEntitiesService entities => EnsureInstance()?._entities;
        /// <summary>
        /// The signed-in player's inventory (items and currencies) and the project's item catalog with its prices, on
        /// PurrNet Backend. A player buys and consumes; only the game's server grants.
        /// </summary>
        public static PlayerInventoryService inventory => EnsureInstance()?._inventory;
        /// <summary>
        /// The project's season calendar and the signed-in player's battle passes (progress, tiers, claims), on PurrNet
        /// Backend. The progress is a stat only the game's server writes.
        /// </summary>
        public static PlayerSeasonsService seasons => EnsureInstance()?._seasons;
        /// <summary>
        /// The signed-in player's trade offers with other players, on PurrNet Backend: offer, list, accept, cancel and
        /// decline, by the rules the studio set in the item catalog.
        /// </summary>
        public static PlayerTradesService trades => EnsureInstance()?._trades;
        /// <summary>
        /// The signed-in player's purchases with real money, on PurrNet Backend: what this platform can sell, buying through
        /// a payment provider (a store receipt redeemed, or a checkout), and their orders. The backend checks every payment
        /// with the store and grants the product's items once; the game never grants.
        /// </summary>
        public static PlayerPurchasesService purchases => EnsureInstance()?._purchases;
        /// <summary>
        /// The studio's cloud code functions, called by the signed-in player on PurrNet Backend: the function runs on the
        /// studio's server, knows the caller from sign-in, and acts for them only.
        /// </summary>
        public static FunctionsService functions => EnsureInstance()?._functions;
        /// <summary>Whether this project shares anonymous data with PurrNet; ask before recording.</summary>
        public static DataSharingService dataSharing => EnsureInstance()?._dataSharing;
        public static bool isAuthenticated
        {
            get
            {
                var a = EnsureInstance()?._auth;
                return a != null && a.isAuthenticated;
            }
        }
        public static string sessionToken => EnsureInstance()?._auth?.sessionToken;
        public static string playerId => EnsureInstance()?._auth?.playerId;
        public static string playerName => EnsureInstance()?._auth?.displayName;
        public static string serverUrl => EnsureInstance()?._serverUrl;
        public static string backendUrl => EnsureInstance()?._backendUrl;
        public static string environmentScope => EnsureInstance()?._environmentScope;
        public static string lobbyCompatibility => EnsureInstance()?._lobbyCompatibility;
        public static bool isConfigured => !string.IsNullOrWhiteSpace(EnsureInstance()?._apiKey);

        string _activePlayerToken;

        public static string activePlayerToken
        {
            get => EnsureInstance()?._activePlayerToken;
            set
            {
                var s = EnsureInstance();
                if (s)
                    s._activePlayerToken = value;
            }
        }

        void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(this);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);

            _serverUrl = PurrServicesSettings.serverUrl;
            _backendUrl = PurrServicesSettings.backendUrl;
            _apiKey = PlayerKey(PurrServicesSettings.apiKey);
            _backendApiKey = PlayerKey(PurrServicesSettings.backendApiKey);
            _backendScope = PurrServicesSettings.backendScope;
            _environmentScope = PurrServicesSettings.environmentScope;
            _lobbyCompatibility = PurrServicesSettings.lobbyCompatibility;
            EnsureInitialized();
        }

        /// <summary>
        /// Re-reads the settings into a running instance (after <see cref="PurrServicesSettings.OverrideForThisRun"/>).
        /// The clients read them on every request, so the next one goes to the new place.
        /// </summary>
        internal static void ReloadSettingsIfRunning()
        {
            if (!_instance) return;
            _instance._serverUrl = PurrServicesSettings.serverUrl;
            _instance._backendUrl = PurrServicesSettings.backendUrl;
            _instance._apiKey = PlayerKey(PurrServicesSettings.apiKey);
            _instance._environmentScope = PurrServicesSettings.environmentScope;
            _instance._backendApiKey = PlayerKey(PurrServicesSettings.backendApiKey);
            _instance._backendScope = PurrServicesSettings.backendScope;
            _instance.UpdateBackendAuth();
        }

        /// <summary>
        /// The key every player request is sent with. A secret (sk_) or admin (ak_) key opens every player of the
        /// project or its configuration: it is never sent from here, whatever its shape, and the game is told why.
        /// The game's server takes its secret key through <see cref="PlayerServerClient"/>, never through this.
        /// </summary>
        static string PlayerKey(string key)
        {
            var trimmed = key?.Trim();
            if (trimmed != null && (trimmed.StartsWith("sk_", System.StringComparison.Ordinal) ||
                                    trimmed.StartsWith("ak_", System.StringComparison.Ordinal)))
            {
                Debug.LogError("[PurrServices] The configured API key is a secret (sk_) or admin (ak_) key. Game clients " +
                               "use the public key (pk_pub_...) only; nothing is sent with this one. Treat it as leaked.");
                return null;
            }
            return key;
        }

        void EnsureInitialized()
        {
            if (_initialized)
                return;

            _initialized = true;
            InitializeServices();
        }

        void InitializeServices()
        {
            PurrServicesSettings.LockSavedSession();

            _http = new ServiceHttp(
                () => _serverUrl,
                () => _apiKey,
                () => _environmentScope,
                () => _lobbyCompatibility,
                () => _auth?.sessionToken,
                () => _activePlayerToken
            );

            _auth = new AuthService(_http);
            _matchmaking = new MatchmakingService(_http);
            _links = new PlayerLinksService(_http);

            // The same project key, scope and player session as everything else: one sign-in.
            // No lobby player token: the backend has no use for it, so it is not sent there.
            // A standalone backend (its own public key in the settings) signs players in itself: its own key and session.
            var backendHttp = new ServiceHttp(
                () => _backendUrl ?? PurrServicesSettings.backendUrl,
                () => _backendApiKey ?? _apiKey,
                () => _backendApiKey != null ? _backendScope ?? _environmentScope : _environmentScope,
                () => _lobbyCompatibility,
                () => _backendApiKey != null ? _backendAuth?.sessionToken : _auth?.sessionToken,
                () => null
            )
            {
                requireSecureTransport = true
            };
            _backendHttp = backendHttp;
            UpdateBackendAuth();
            _data = new PlayerDataService(backendHttp);
            _files = new PlayerFilesService(backendHttp);
            _publisher = new PublisherDataService(backendHttp);
            _projectData = new ProjectDataService(backendHttp);
            _stats = new PlayerStatsService(backendHttp);
            _friends = new PlayerFriendsService(backendHttp);
            _players = new PlayersService(backendHttp);
            _entities = new PlayerEntitiesService(backendHttp);
            _inventory = new PlayerInventoryService(backendHttp);
            _seasons = new PlayerSeasonsService(backendHttp);
            _trades = new PlayerTradesService(backendHttp);
            _purchases = new PlayerPurchasesService(backendHttp);
            WatchPlayerForPurchases();
            _functions = new FunctionsService(backendHttp);
            _account = new PlayerAccountService(backendHttp)
            {
                signOutSession = session => _backendAuth?.LogoutIf(session),
                nameChanged = (session, name) => _backendAuth?.RenamedIf(session, name),
            };
            _dataSharing = new DataSharingService(_http);

            _lobbies = new LobbyService(
                _http,
                () => _apiKey,
                () => _environmentScope,
                () => _lobbyCompatibility,
                () => _auth?.sessionToken,
                () => _serverUrl
            );
        }

        void UpdateBackendAuth()
        {
            if (_backendHttp == null) return;
            var standalone = _backendApiKey != null;
            if (standalone && (_backendAuth == null || _backendAuth == _auth))
                _backendAuth = new AuthService(_backendHttp, "Backend");
            else if (!standalone)
                _backendAuth = _auth;
            WatchPlayerForPurchases();
        }

        /// <summary>
        /// Keeps the purchases' buyer tokens the signed-in player's: every sign-in and sign-out of <see cref="backendAuth"/>
        /// tells <see cref="purchases"/>, which then reads the new player's options.
        /// </summary>
        void WatchPlayerForPurchases()
        {
            if (_purchases == null) return;
            var current = _backendAuth;
            if (current != _purchasesAuth)
            {
                if (_purchasesAuth != null)
                {
                    _purchasesAuth.onLoggedIn -= PurchasesPlayerChanged;
                    _purchasesAuth.onLoggedOut -= PurchasesPlayerChanged;
                }
                _purchasesAuth = current;
                if (current != null)
                {
                    current.onLoggedIn += PurchasesPlayerChanged;
                    current.onLoggedOut += PurchasesPlayerChanged;
                }
            }
            PurchasesPlayerChanged();
        }

        void PurchasesPlayerChanged() => _purchases?.PlayerChanged(_purchasesAuth?.playerId);

        void Update()
        {
            for (int i = _connections.Count - 1; i >= 0; i--)
            {
                _connections[i].Tick();
            }

            // From the end, as above: a watch may be disposed by what it wakes.
            for (int i = _watches.Count - 1; i >= 0; i--)
            {
                if (i < _watches.Count) _watches[i].Tick(Time.unscaledDeltaTime);
            }
        }

        void OnDestroy()
        {
            if (_instance != this)
                return;

            for (int i = _connections.Count - 1; i >= 0; i--)
            {
                _connections[i].Dispose();
            }

            _connections.Clear();

            foreach (var watch in _watches.ToArray())
                watch.Dispose();
            _watches.Clear();

            if (_instance == this)
                _instance = null;
        }

        internal void DisconnectAllConnections()
        {
            for (int i = _connections.Count - 1; i >= 0; i--)
            {
                _connections[i].Disconnect();
            }
        }

        internal void RegisterConnection(LobbyConnection connection)
        {
            if (!_connections.Contains(connection))
                _connections.Add(connection);
        }

        internal void UnregisterConnection(LobbyConnection connection)
        {
            _connections.Remove(connection);
        }

        internal void RegisterWatch(MatchmakingTicketWatch watch) => _watches.Add(watch);
        internal void UnregisterWatch(MatchmakingTicketWatch watch) => _watches.Remove(watch);
    }
}
