using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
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
        }

        public const int MaxParallel = 6;

        static HttpClient _client;

        readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        Task<Answer> _task;

        static HttpClient client
        {
            get
            {
                if (_client == null)
                    _client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                return _client;
            }
        }

        public bool isDone => _task == null || _task.IsCompleted;

        public long code => _task != null && _task.Status == TaskStatus.RanToCompletion ? _task.Result.code : 0;

        public string text => _task != null && _task.Status == TaskStatus.RanToCompletion ? _task.Result.text : null;

        public static SyncRequest Get(string url, string key, int timeoutMs) =>
            Start(() => new HttpRequestMessage(HttpMethod.Get, url), key, timeoutMs);

        public static SyncRequest Post(string url, string key, string json, int timeoutMs) =>
            Start(() => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, new UTF8Encoding(false), "application/json")
            }, key, timeoutMs);

        public static SyncRequest Put(string url, string path, string contentType, int timeoutMs)
        {
            Widen(url);
            return Start(() =>
            {
                var content = new StreamContent(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                return new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
            }, null, timeoutMs);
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

        static SyncRequest Start(Func<HttpRequestMessage> make, string key, int timeoutMs)
        {
            var request = new SyncRequest();
            try
            {
                var http = client;
                var cancel = request._cancel;
                cancel.CancelAfter(timeoutMs);
                request._task = Task.Run(async () =>
                {
                    try
                    {
                        using (var message = make())
                        {
                            message.Headers.ExpectContinue = false;
                            if (!string.IsNullOrEmpty(key))
                                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                            using (var response = await http.SendAsync(message, cancel.Token).ConfigureAwait(false))
                            {
                                string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                                return new Answer { code = (long)response.StatusCode, text = text };
                            }
                        }
                    }
                    catch (Exception)
                    {
                        return default;
                    }
                });
            }
            catch (Exception)
            {
                request._task = null;
            }
            return request;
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
