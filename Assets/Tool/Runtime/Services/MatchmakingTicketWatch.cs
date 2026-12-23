#if UNITY_5_3_OR_NEWER
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JamesFrowen.SimpleWeb;
using Newtonsoft.Json;
using UnityEngine;

namespace PurrNet.Services
{
    /// <summary>
    /// Says when a matchmaking ticket is worth reading, so a search need not ask every few seconds. In your loop: read
    /// the ticket (and its match), then await <see cref="WaitForChangeAsync"/>. While it is connected that ends as soon
    /// as the ticket changed, and the player's place in the queue is kept; while it is not, it ends after your poll
    /// interval, so the loop works the same without it. Made by <see cref="MatchmakingService.WatchTicket"/>; dispose it
    /// when the search ends. Main thread only.
    /// </summary>
    public sealed class MatchmakingTicketWatch : IDisposable
    {
        /// <summary>The longest wait while connected and nothing was said: a socket can die without a word.</summary>
        internal const float SilentSeconds = 30f;

        readonly Uri _uri;
        readonly WsAuthMessage _signIn;
        SimpleWebClient _client;
        RetryTimer _retry;
        bool _over;
        bool _disposed;

        bool _changed;
        TaskCompletionSource<bool> _waiting;
        CancellationTokenRegistration _cancel;
        float _waited;
        float _pollSeconds;

        /// <summary>The server says when the ticket changes. False: waits last your poll interval.</summary>
        public bool isConnected { get; private set; }

        internal bool willReconnect => _retry.isActive;

        internal MatchmakingTicketWatch(Uri uri, WsAuthMessage signIn)
        {
            _uri = uri;
            _signIn = signIn;
        }

        /// <summary>
        /// Ends when the ticket may have changed since the last wait: at the server's word, or after
        /// <paramref name="pollInterval"/> while not connected. One wait at a time.
        /// </summary>
        public Task WaitForChangeAsync(TimeSpan pollInterval, CancellationToken cancellationToken = default)
        {
            if (_disposed) return Task.FromCanceled(new CancellationToken(true));
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            if (_waiting != null) throw new InvalidOperationException("This ticket is already being waited for");
            if (_changed)
            {
                _changed = false;
                return Task.CompletedTask;
            }
            _waited = 0f;
            _pollSeconds = (float)pollInterval.TotalSeconds;
            var waiting = _waiting = new TaskCompletionSource<bool>();
            _cancel = cancellationToken.Register(() => End(false));
            return waiting.Task;
        }

        void End(bool changed)
        {
            var waiting = _waiting;
            if (waiting == null) return;
            _waiting = null;
            _cancel.Dispose();
            if (changed) waiting.TrySetResult(true);
            else waiting.TrySetCanceled();
        }

        void Changed()
        {
            if (_waiting == null) _changed = true;
            else End(true);
        }

        internal void Connect()
        {
            _client = SimpleWebClient.Create(16384, 100, new TcpConfig(noDelay: true, sendTimeout: 30000, receiveTimeout: 30000));
            _client.onConnect += SignIn;
            _client.onData += OnData;
            _client.onDisconnect += Lost;
            _client.Connect(_uri);
        }

        void SignIn() => Send(_signIn);

        void Send(object message) => _client?.Send(new ArraySegment<byte>(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(message))));

        void OnData(ArraySegment<byte> data)
        {
            if (data.Array != null) Receive(Encoding.UTF8.GetString(data.Array, data.Offset, data.Count));
        }

        internal void Receive(string json)
        {
            switch (WsMessageParser.GetMessageType(json))
            {
                case "authenticated":
                    isConnected = true;
                    _retry.Reset();
                    Changed();
                    break;
                case "changed":
                    Changed();
                    break;
                case "over":
                    _over = true;
                    break;
                case "ping":
                    Send(new WsPingMessage { type = "pong" });
                    break;
            }
        }

        internal void Lost()
        {
            if (isConnected)
            {
                isConnected = false;
                Changed();
            }
            if (!_over && !_disposed) _retry.Start();
        }

        internal void Tick(float seconds)
        {
            _client?.ProcessMessageQueue();
            if (_retry.Tick(seconds))
            {
                DropClient();
                Connect();
            }
            Advance(seconds);
        }

        internal void Advance(float seconds)
        {
            if (_waiting == null) return;
            _waited += seconds;
            if (_waited >= (isConnected ? SilentSeconds : _pollSeconds)) End(true);
        }

        void DropClient()
        {
            if (_client == null) return;
            _client.onConnect -= SignIn;
            _client.onData -= OnData;
            _client.onDisconnect -= Lost;
            _client = null;
        }

        /// <summary>Stops watching. The ticket itself is not touched: cancel it with <see cref="MatchmakingService.CancelTicketAsync"/>.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            isConnected = false;
            _retry.Reset();
            _client?.Disconnect();
            DropClient();
            End(false);
            // Null while the game quits: the services are gone, and with them the list this was on.
            var services = PurrServices.component;
            if (services) services.UnregisterWatch(this);
        }
    }
}
#endif
