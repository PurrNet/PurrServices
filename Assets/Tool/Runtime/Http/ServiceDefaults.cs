namespace PurrNet.Services
{
    /// <summary>
    /// Defaults every client shares, Unity or not (<see cref="PurrServicesSettings"/> repeats them for the Inspector).
    /// </summary>
    public static class ServiceDefaults
    {
        /// <summary>The scope a release build and a trusted server use unless told otherwise.</summary>
        public const string Scope = "production";

        /// <summary>The lobby compatibility a client without its own setting sends.</summary>
        public const string LobbyCompatibility = "default";

        /// <summary>PurrNet's server: sign-in, lobbies and matchmaking.</summary>
        public const string ServerUrl = "https://purrnet.dev";

        /// <summary>PurrNet Backend: player data, files, stats and the rest. A separate host from the website.</summary>
        public const string BackendUrl = "https://backend.purrnet.dev";

        /// <summary>
        /// Where this project's server is: in Unity the project's setting (<see cref="PurrServicesSettings.serverUrl"/>,
        /// the same one <c>PurrServices</c> uses), in plain .NET <see cref="ServerUrl"/>.
        /// </summary>
        public static string projectServerUrl
        {
            get
            {
#if UNITY_5_3_OR_NEWER
                return PurrServicesSettings.serverUrl;
#else
                return ServerUrl;
#endif
            }
        }

        /// <summary>
        /// Where this project's backend is: in Unity the project's setting (<see cref="PurrServicesSettings.backendUrl"/>,
        /// the same one <c>PurrServices</c> uses), in plain .NET <see cref="BackendUrl"/>.
        /// </summary>
        public static string projectBackendUrl
        {
            get
            {
#if UNITY_5_3_OR_NEWER
                return PurrServicesSettings.backendUrl;
#else
                return BackendUrl;
#endif
            }
        }
    }
}
