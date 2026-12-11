using System;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// Publisher data: values that belong to your PurrNet account rather than to one game, kept by
    /// PurrNet Backend and read by every project of that account. News, a cross-promotion, a
    /// minimum version, a shared catalogue.
    ///
    /// A game reads; it never writes. The values are changed on the dashboard (the project's
    /// Backend page, "Shared data") or with the project's admin key from your own tooling, so
    /// neither a player nor a game server that is broken into can change what your other games are
    /// told. A name starting with <c>private.</c> is for your servers only: to a player's client it
    /// does not exist.
    ///
    /// The entries are the same types player data uses (<see cref="PlayerDataEntry{T}"/>,
    /// <see cref="PlayerDataList"/>).
    /// </summary>
    public interface IPublisherDataClient
    {
        /// <summary>Read one value. A name that is not there fails with <see cref="PlayerDataErrors.NotFound"/>.</summary>
        Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default);
        /// <summary>Every value this caller may see.</summary>
        Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default);
    }

    public sealed class PublisherDataService : IPublisherDataClient
    {
        internal const string BasePath = "/api/publisher/data";
        /// <summary>The same values as a game server sees them, <c>private.</c> names included.</summary>
        internal const string ServerPath = "/api/server/publisher/data";

        readonly ServiceHttp _http;
        readonly string _basePath;
        // Every game client reads these when it starts and they rarely change: a read sends the ETag of the answer
        // it already has, and an unchanged value comes back as 304 with no body.
        readonly ServiceHttp.ConditionalCache _cache = new ServiceHttp.ConditionalCache();

        /// <summary>For the signed-in player: sign in first (<see cref="AuthService"/>), the same session is used.</summary>
        public PublisherDataService(ServiceHttp http) : this(http, BasePath) { }

        internal PublisherDataService(ServiceHttp http, string basePath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _basePath = basePath;
        }

        public Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            _http.GetConditionalAsync<PlayerDataEntry<T>>(_basePath + "/" + PlayerDataName.Require(key, nameof(key)), _cache, cancellationToken);

        public Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default) =>
            _http.GetConditionalAsync<PlayerDataList>(_basePath, _cache, cancellationToken);
    }
}
