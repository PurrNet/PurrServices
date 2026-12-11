using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// Project data: one game's shared state, kept by PurrNet Backend and read by every player of that game
    /// (PlayFab's "title data"). Event schedules, a daily rotation, balance numbers, feature flags, a
    /// "message of the day". Unlike publisher data (<see cref="IPublisherDataClient"/>) it belongs to this
    /// project only, not to every game of the account.
    ///
    /// A player's client only reads. The values are written by the game's server
    /// (<see cref="PlayerServerClient.ProjectData"/>, secret key) or with the project's admin key from your
    /// own tooling (<c>BackendAdminClient</c>), so a player cannot change what other players are told. A name
    /// starting with <c>private.</c> is for your servers only: to a player's client it does not exist.
    ///
    /// The entries are the same types player data uses (<see cref="PlayerDataEntry{T}"/>,
    /// <see cref="PlayerDataList"/>).
    /// </summary>
    public interface IProjectDataClient
    {
        /// <summary>Read one value. A name that is not there fails with <see cref="PlayerDataErrors.NotFound"/>.</summary>
        Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default);
        /// <summary>Every value this caller may see.</summary>
        Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The project's data as a game server sees it (<c>private.</c> names included), and the only client of it
    /// that writes. Reached with <see cref="PlayerServerClient.ProjectData"/>.
    /// </summary>
    public interface IServerProjectDataClient : IProjectDataClient
    {
        /// <summary>Write a value, replacing whatever is there.</summary>
        Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, CancellationToken cancellationToken = default);
        /// <summary>
        /// Write only if the stored version is <paramref name="ifVersion"/> (0 = only if the key does not exist yet).
        /// Otherwise fails with <see cref="PlayerDataErrors.VersionConflict"/>.
        /// </summary>
        Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, int ifVersion, CancellationToken cancellationToken = default);
        Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, CancellationToken cancellationToken = default);
        /// <summary>
        /// Delete only if the stored version is <paramref name="ifVersion"/> (1 or more). Otherwise fails with
        /// <see cref="PlayerDataErrors.VersionConflict"/>.
        /// </summary>
        Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, int ifVersion, CancellationToken cancellationToken = default);
        /// <summary>
        /// Several changes as one: all of them happen or none does. The same operations and result as
        /// <see cref="IPlayerDataClient.BatchAsync"/> (1 to <see cref="PlayerDataLimits.MaxBatchOperations"/>, each key
        /// once, checked before anything is sent); a visibility is not taken here. When one fails, nothing changed and
        /// <see cref="ServiceErrorDetail.index"/> and <see cref="ServiceErrorDetail.key"/> name it.
        /// </summary>
        Task<HttpResult<PlayerDataBatchResult>> BatchAsync(IReadOnlyList<PlayerDataOperation> operations, CancellationToken cancellationToken = default);
    }

    /// <summary>The project's shared values, read by the signed-in player (<c>PurrServices.projectData</c>).</summary>
    public sealed class ProjectDataService : IProjectDataClient
    {
        internal const string BasePath = "/api/project/data";
        /// <summary>The same values as a game server sees them, <c>private.</c> names included.</summary>
        internal const string ServerPath = "/api/server/project/data";

        readonly ServiceHttp _http;
        readonly string _basePath;
        // Every client reads these when it starts and they change rarely: a read sends the ETag of the answer it
        // already has, and an unchanged value comes back as 304 with no body.
        readonly ServiceHttp.ConditionalCache _cache = new ServiceHttp.ConditionalCache();

        /// <summary>For the signed-in player: sign in first (<see cref="AuthService"/>), the same session is used.</summary>
        public ProjectDataService(ServiceHttp http) : this(http, BasePath) { }

        internal ProjectDataService(ServiceHttp http, string basePath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _basePath = basePath;
        }

        public Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            _http.GetConditionalAsync<PlayerDataEntry<T>>(_basePath + "/" + PlayerDataName.Require(key, nameof(key)), _cache, cancellationToken);

        public Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default) =>
            _http.GetConditionalAsync<PlayerDataList>(_basePath, _cache, cancellationToken);
    }

    /// <summary>The project's data as a trusted game server uses it: reads everything, writes with the secret key.</summary>
    public sealed class ServerProjectDataService : IServerProjectDataClient
    {
        readonly ServiceHttp _http;
        readonly ProjectDataService _reader;

        internal ServerProjectDataService(ServiceHttp http)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _reader = new ProjectDataService(http, ProjectDataService.ServerPath);
        }

        public Task<HttpResult<PlayerDataEntry<T>>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            _reader.GetAsync<T>(key, cancellationToken);

        public Task<HttpResult<PlayerDataList>> ListAsync(CancellationToken cancellationToken = default) =>
            _reader.ListAsync(cancellationToken);

        public Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, CancellationToken cancellationToken = default) =>
            _http.PutAsync<PlayerDataEntry<T>>(KeyPath(key), new Dictionary<string, object> { ["value"] = value }, cancellationToken);

        public Task<HttpResult<PlayerDataEntry<T>>> SetAsync<T>(string key, T value, int ifVersion, CancellationToken cancellationToken = default)
        {
            var path = KeyPath(key);
            if (ifVersion < 0) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A version is zero (the key must not exist) or greater");
            return _http.PutAsync<PlayerDataEntry<T>>(path,
                new Dictionary<string, object> { ["value"] = value, ["ifVersion"] = ifVersion }, cancellationToken);
        }

        public Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerDeleteResult>(KeyPath(key), cancellationToken: cancellationToken);

        public Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string key, int ifVersion, CancellationToken cancellationToken = default)
        {
            var path = KeyPath(key);
            if (ifVersion < 1) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A delete's version is 1 or greater: there is nothing to delete at 0");
            return _http.DeleteAsync<PlayerDeleteResult>(path + "?ifVersion=" + ifVersion.ToString(CultureInfo.InvariantCulture), cancellationToken: cancellationToken);
        }

        public Task<HttpResult<PlayerDataBatchResult>> BatchAsync(IReadOnlyList<PlayerDataOperation> operations, CancellationToken cancellationToken = default)
        {
            PlayerDataService.RequireBatch(operations);
            return _http.PostAsync<PlayerDataBatchResult>(ProjectDataService.ServerPath, new Dictionary<string, object> { ["operations"] = operations }, cancellationToken);
        }

        static string KeyPath(string key) => ProjectDataService.ServerPath + "/" + PlayerDataName.Require(key, nameof(key));
    }

    /// <summary>The common shape of a change to the project's data as one call: these keys get these values, those keys go.</summary>
    public static class ProjectDataClientExtensions
    {
        /// <summary>
        /// Writes every value of <paramref name="set"/> and deletes every key of <paramref name="remove"/>, all as one
        /// change: everything happens or nothing does (<see cref="IServerProjectDataClient.BatchAsync"/>). Together at
        /// most <see cref="PlayerDataLimits.MaxBatchOperations"/> keys, each once; a key in both, or nothing at all to
        /// do, throws an <see cref="ArgumentException"/> before anything is sent.
        /// </summary>
        public static Task<HttpResult<PlayerDataBatchResult>> UpdateAsync<T>(this IServerProjectDataClient data,
            IEnumerable<KeyValuePair<string, T>> set, IEnumerable<string> remove = null, CancellationToken cancellationToken = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            var operations = new List<PlayerDataOperation>();
            if (set != null)
            {
                foreach (var entry in set) operations.Add(PlayerDataOperation.Set(entry.Key, entry.Value));
            }
            if (remove != null)
            {
                foreach (var key in remove) operations.Add(PlayerDataOperation.Delete(key));
            }
            if (operations.Count == 0) throw new ArgumentException("Nothing to set or remove", nameof(set));
            return data.BatchAsync(operations, cancellationToken);
        }

        /// <summary>Deletes every key of <paramref name="remove"/> as one change, like <see cref="UpdateAsync{T}"/> with nothing to set.</summary>
        public static Task<HttpResult<PlayerDataBatchResult>> RemoveAsync(this IServerProjectDataClient data, IEnumerable<string> remove,
            CancellationToken cancellationToken = default) =>
            data.UpdateAsync<object>(null, remove, cancellationToken);
    }
}
