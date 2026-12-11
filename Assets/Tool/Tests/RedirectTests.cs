using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// A redirect is never followed: every request carries the project key and often the player's session, and following
    /// one would send them to wherever the answer pointed. Neither PurrNet Backend nor the website's API routes redirect,
    /// so a redirect is a failure (as <c>HttpClientTransport</c> treats it outside Unity).
    /// </summary>
    public class RedirectTests
    {
        /// <summary>A one-answer HTTP server on this machine: counts requests, answers each with <paramref name="response"/>.</summary>
        sealed class TinyServer
        {
            readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            int _requests;
            public int requests => Volatile.Read(ref _requests);
            public string url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

            public TinyServer(System.Func<TinyServer, string> response)
            {
                _listener.Start();
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        TcpClient client;
                        try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                        catch { return; }
                        using (client)
                        {
                            var stream = client.GetStream();
                            var buffer = new byte[8192];
                            var read = new StringBuilder();
                            while (!read.ToString().Contains("\r\n\r\n"))
                            {
                                var n = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                                if (n == 0) break;
                                read.Append(Encoding.ASCII.GetString(buffer, 0, n));
                            }
                            Interlocked.Increment(ref _requests);
                            var bytes = Encoding.ASCII.GetBytes(response(this));
                            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                        }
                    }
                });
            }

            public void Stop() => _listener.Stop();
        }

        [Test]
        public async Task A_redirect_is_not_followed_and_is_not_a_success()
        {
            var elsewhere = new TinyServer(_ => "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
            var redirecting = new TinyServer(_ =>
                $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {elsewhere.url}/steal\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            try
            {
                var http = new ServiceHttp(() => redirecting.url, () => "sk_test_secret", () => "production", () => "default", () => "session", () => null);

                var result = await http.GetAsync<object>("/api/server/players/steam%3A1/data");

                Assert.AreEqual(1, redirecting.requests);
                Assert.AreEqual(0, elsewhere.requests, "the key and the session never went to the address the redirect named");
                Assert.IsFalse(result.success, "a redirect is not a success");
            }
            finally
            {
                redirecting.Stop();
                elsewhere.Stop();
            }
        }
    }
}
