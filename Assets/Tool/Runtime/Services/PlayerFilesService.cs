using System;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// Reading saved files: what <see cref="IPlayerFilesClient"/> reads of the signed-in player, and what
    /// <see cref="PlayersService.Files"/> reads of another player (their public files only).
    /// </summary>
    public interface IPlayerFilesReader
    {
        /// <summary>The file's bytes. A file that does not exist (or that this caller may not see) fails with <see cref="PlayerDataErrors.NotFound"/>.</summary>
        Task<HttpResult<byte[]>> DownloadAsync(string name, CancellationToken cancellationToken = default);
        /// <summary>The file's bytes, unless they are still the ones with <paramref name="knownEtag"/>: then <see cref="BytesDownload.unchanged"/> is set.</summary>
        Task<HttpResult<BytesDownload>> DownloadIfChangedAsync(string name, string knownEtag, CancellationToken cancellationToken = default);
        /// <summary>Name, size and hash of every file this caller may see, without the bytes.</summary>
        Task<HttpResult<PlayerFileList>> ListAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Saved files of the signed-in player (a save slot, a replay, a screenshot), kept by
    /// PurrNet Backend. Sign in first (<see cref="AuthService"/>): the same session is used.
    /// </summary>
    public interface IPlayerFilesClient
    {
        /// <summary>Store a file, replacing one of the same name. Its visibility stays what it was (<see cref="PlayerVisibility.Owner"/> for a new file).</summary>
        Task<HttpResult<PlayerFileInfo>> UploadAsync(string name, byte[] data, string contentType = PlayerFilesService.DefaultContentType, CancellationToken cancellationToken = default);
        /// <summary>
        /// Store a file with a visibility, one of <see cref="PlayerVisibility"/>: <see cref="PlayerVisibility.Public"/>
        /// lets other players of the game download it.
        /// </summary>
        Task<HttpResult<PlayerFileInfo>> UploadAsync(string name, byte[] data, string contentType, string visibility, CancellationToken cancellationToken = default);
        /// <summary>The file's bytes. A file that does not exist fails with <see cref="PlayerDataErrors.NotFound"/>.</summary>
        Task<HttpResult<byte[]>> DownloadAsync(string name, CancellationToken cancellationToken = default);
        /// <summary>
        /// The file's bytes, unless they are still the ones with <paramref name="knownEtag"/> (the
        /// <see cref="PlayerFileInfo.etag"/> of the copy you have): then nothing is downloaded and
        /// <see cref="BytesDownload.unchanged"/> is set.
        /// </summary>
        Task<HttpResult<BytesDownload>> DownloadIfChangedAsync(string name, string knownEtag, CancellationToken cancellationToken = default);
        Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string name, CancellationToken cancellationToken = default);
        /// <summary>Name, size and hash of every file of the player, without the bytes.</summary>
        Task<HttpResult<PlayerFileList>> ListAsync(CancellationToken cancellationToken = default);
    }

    public sealed class PlayerFilesService : IPlayerFilesClient, IPlayerFilesReader
    {
        public const string DefaultContentType = "application/octet-stream";
        internal const string BasePath = "/api/player/files";
        readonly ServiceHttp _http;
        readonly string _basePath;

        public PlayerFilesService(ServiceHttp http) : this(http, BasePath) { }

        /// <summary>The same client over another route to the same files: a trusted server naming a player.</summary>
        internal PlayerFilesService(ServiceHttp http, string basePath)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _basePath = basePath;
        }

        public Task<HttpResult<PlayerFileInfo>> UploadAsync(string name, byte[] data, string contentType = DefaultContentType, CancellationToken cancellationToken = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return _http.SendBytesAsync<PlayerFileInfo>("PUT", FilePath(name), data, contentType, cancellationToken);
        }

        public Task<HttpResult<PlayerFileInfo>> UploadAsync(string name, byte[] data, string contentType, string visibility, CancellationToken cancellationToken = default)
        {
            var path = FilePath(name);
            if (data == null) throw new ArgumentNullException(nameof(data));
            // Only "owner" or "public" reaches the URL: nothing to escape, nothing to inject.
            path += "?visibility=" + PlayerVisibility.Require(visibility, nameof(visibility));
            return _http.SendBytesAsync<PlayerFileInfo>("PUT", path, data, contentType, cancellationToken);
        }

        public Task<HttpResult<byte[]>> DownloadAsync(string name, CancellationToken cancellationToken = default) =>
            _http.GetBytesAsync(FilePath(name), cancellationToken);

        public Task<HttpResult<BytesDownload>> DownloadIfChangedAsync(string name, string knownEtag, CancellationToken cancellationToken = default)
        {
            var path = FilePath(name);
            // An etag is a SHA-256 in lower-case hex; anything else is not sent, so nothing reaches a header unchecked.
            if (!IsEtag(knownEtag))
                throw new ArgumentException("An etag is the 64 lower-case hex characters PlayerFileInfo.etag holds", nameof(knownEtag));
            return _http.GetBytesIfChangedAsync(path, knownEtag, cancellationToken);
        }

        static bool IsEtag(string etag)
        {
            if (etag == null || etag.Length != 64) return false;
            foreach (var c in etag)
            {
                if ((c < '0' || c > '9') && (c < 'a' || c > 'f'))
                    return false;
            }
            return true;
        }

        public Task<HttpResult<PlayerDeleteResult>> DeleteAsync(string name, CancellationToken cancellationToken = default) =>
            _http.DeleteAsync<PlayerDeleteResult>(FilePath(name), cancellationToken: cancellationToken);

        public Task<HttpResult<PlayerFileList>> ListAsync(CancellationToken cancellationToken = default) =>
            _http.GetAsync<PlayerFileList>(_basePath, cancellationToken);

        string FilePath(string name) => _basePath + "/" + PlayerDataName.Require(name, nameof(name));
    }
}
