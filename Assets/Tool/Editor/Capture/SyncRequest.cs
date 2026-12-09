using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services.Editor.Capture
{
    internal sealed class SyncRequest
    {
        struct Answer
        {
            public long code;
            public string text;
            public string error;
        }

        sealed class FileBody : HttpContent
        {
            readonly string _path;
            readonly long _length;
            readonly SyncRequest _owner;

            public FileBody(string path, string contentType, SyncRequest owner)
            {
                _path = path;
                _length = new FileInfo(path).Length;
                _owner = owner;
                Headers.ContentType = new MediaTypeHeaderValue(contentType);
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                var buffer = new byte[ChunkBytes];
                using (var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, true))
                {
                    int read;
                    while ((read = await file.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    {
                        await stream.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                        _owner.Moved(read);
                    }
                }
                _owner._bodySent = true;
                _owner.Moved(1);
            }

            protected override bool TryComputeLength(out long length)
            {
                length = _length;
                return true;
            }
        }

        public const int MaxParallel = 6;
        const int ChunkBytes = 8 * 1024;
        const int LetGoMs = 2000;
        const int ErrorLength = 160;

        static readonly Regex Address = new Regex(@"https?://\S+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        static HttpClient _client;
        static long _moved;

        readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        Task<Answer> _task;
        long _sent;
        volatile bool _stalled;
        volatile bool _bodySent;

        static HttpClient client
        {
            get
            {
                if (_client == null)
                    _client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                return _client;
            }
        }

        public static long moved => Interlocked.Read(ref _moved);

        public bool isDone => _task == null || _task.IsCompleted;

        public long code => _task != null && _task.Status == TaskStatus.RanToCompletion ? _task.Result.code : 0;

        public string text => _task != null && _task.Status == TaskStatus.RanToCompletion ? _task.Result.text : null;

        public string error => _task != null && _task.Status == TaskStatus.RanToCompletion ? _task.Result.error : null;

        public bool stalled => _stalled;

        public long sent => Interlocked.Read(ref _sent);

        public static SyncRequest Get(string url, string key, int quietMs) =>
            Start(request => new HttpRequestMessage(HttpMethod.Get, url), key, quietMs, quietMs);

        public static SyncRequest Post(string url, string key, string json, int quietMs) =>
            Start(request => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, new UTF8Encoding(false), "application/json")
            }, key, quietMs, quietMs);

        public static SyncRequest Put(string url, string path, string contentType, int quietMs, int answerMs)
        {
            Widen(url);
            return Start(request => new HttpRequestMessage(HttpMethod.Put, url)
            {
                Content = new FileBody(path, contentType, request)
            }, null, quietMs, answerMs);
        }

        static void Widen(string url)
        {
            try
            {
                var point = ServicePointManager.FindServicePoint(new Uri(url));
                if (point.ConnectionLimit < MaxParallel)
                    point.ConnectionLimit = MaxParallel;
            }
            catch (Exception)
            {
            }
        }

        string Quiet(int quietMs, int answerMs) =>
            _bodySent ? "no answer for " + answerMs / 1000 + " s after the file was sent" : "nothing moved for " + quietMs / 1000 + " s";

        void Moved(long bytes)
        {
            Interlocked.Add(ref _sent, bytes);
            Interlocked.Add(ref _moved, bytes);
        }

        static SyncRequest Start(Func<SyncRequest, HttpRequestMessage> make, string key, int quietMs, int answerMs)
        {
            var request = new SyncRequest();
            try
            {
                var http = client;
                var cancel = request._cancel;
                int every = Math.Max(20, Math.Min(250, quietMs / 4));
                request._task = Task.Run(async () =>
                {
                    try
                    {
                        using (var message = make(request))
                        {
                            message.Headers.ExpectContinue = false;
                            if (!string.IsNullOrEmpty(key))
                                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                            var send = Send(http, message, request, cancel.Token);
                            long seen = request.sent;
                            var quiet = Stopwatch.StartNew();
                            while (await Task.WhenAny(send, Task.Delay(every)).ConfigureAwait(false) != send)
                            {
                                if (cancel.IsCancellationRequested)
                                    break;
                                long now = request.sent;
                                if (now != seen)
                                {
                                    seen = now;
                                    quiet.Restart();
                                }
                                else if (quiet.ElapsedMilliseconds >= (request._bodySent ? answerMs : quietMs))
                                {
                                    request._stalled = true;
                                    cancel.Cancel();
                                    break;
                                }
                            }
                            if (!send.IsCompleted && await Task.WhenAny(send, Task.Delay(LetGoMs)).ConfigureAwait(false) != send)
                            {
                                var left = send.ContinueWith(ended => ended.Exception, TaskContinuationOptions.OnlyOnFaulted);
                                return new Answer { error = request._stalled ? request.Quiet(quietMs, answerMs) : "stopped" };
                            }
                            var answer = await send.ConfigureAwait(false);
                            Interlocked.Increment(ref _moved);
                            return answer;
                        }
                    }
                    catch (Exception e)
                    {
                        Interlocked.Increment(ref _moved);
                        return new Answer { error = request._stalled ? request.Quiet(quietMs, answerMs) : Describe(e) };
                    }
                });
            }
            catch (Exception)
            {
                request._task = null;
            }
            return request;
        }

        static async Task<Answer> Send(HttpClient http, HttpRequestMessage message, SyncRequest request, CancellationToken token)
        {
            using (var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            {
                request.Moved(1);
                using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var kept = new MemoryStream())
                {
                    var buffer = new byte[ChunkBytes];
                    int read;
                    while ((read = await body.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                    {
                        kept.Write(buffer, 0, read);
                        request.Moved(read);
                    }
                    var bytes = kept.GetBuffer();
                    int length = (int)kept.Length;
                    int from = length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                    return new Answer { code = (long)response.StatusCode, text = Encoding.UTF8.GetString(bytes, from, length - from) };
                }
            }
        }

        static string Describe(Exception error)
        {
            var inner = error;
            while (inner.InnerException != null)
                inner = inner.InnerException;
            string text = inner.GetType().Name + ": " + Address.Replace(inner.Message ?? "", "<address>");
            text = text.Replace('\r', ' ').Replace('\n', ' ');
            return text.Length > ErrorLength ? text.Substring(0, ErrorLength) : text;
        }

        public void Abort()
        {
            try
            {
                _cancel.Cancel();
            }
            catch (Exception)
            {
            }
        }
    }
}
