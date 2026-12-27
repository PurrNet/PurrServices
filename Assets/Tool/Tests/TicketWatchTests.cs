using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace PurrNet.Services.Tests
{
    public class TicketWatchTests
    {
        static readonly TimeSpan Poll = TimeSpan.FromSeconds(3);

        // A watch that opened no socket, fed what the server would send.
        static MatchmakingTicketWatch Offline() => new MatchmakingTicketWatch(new Uri("ws://localhost/none"), default);

        static MatchmakingTicketWatch Connected()
        {
            var watch = Offline();
            watch.Receive("{\"type\":\"authenticated\"}");
            Assert.IsTrue(watch.WaitForChangeAsync(Poll).IsCompleted, "the ticket is read once after connecting: it may have changed before");
            return watch;
        }

        [Test]
        public void ConnectedItWaitsForTheServersWordAndNotForThePollInterval()
        {
            var watch = Connected();
            var wait = watch.WaitForChangeAsync(Poll);
            watch.Advance(10f);
            Assert.IsFalse(wait.IsCompleted, "nothing changed");
            watch.Receive("{\"type\":\"changed\"}");
            Assert.IsTrue(wait.IsCompleted);
            Assert.IsFalse(watch.WaitForChangeAsync(Poll).IsCompleted, "one change is one read");
        }

        [Test]
        public void AChangeWhileTheTicketIsBeingReadIsNotLost()
        {
            var watch = Connected();
            watch.Receive("{\"type\":\"changed\"}");
            Assert.IsTrue(watch.WaitForChangeAsync(Poll).IsCompleted);
        }

        [Test]
        public void WithoutTheSocketItIsThePollInterval()
        {
            var watch = Offline();
            var wait = watch.WaitForChangeAsync(Poll);
            watch.Advance(2f);
            Assert.IsFalse(wait.IsCompleted);
            watch.Advance(1.1f);
            Assert.IsTrue(wait.IsCompleted);
        }

        [Test]
        public void ALostSocketIsReadOnceAndThenPolledAgain()
        {
            var watch = Connected();
            var wait = watch.WaitForChangeAsync(Poll);
            watch.Lost();
            Assert.IsTrue(wait.IsCompleted, "what changed while it closed is not known");
            wait = watch.WaitForChangeAsync(Poll);
            watch.Advance(3.1f);
            Assert.IsTrue(wait.IsCompleted);
        }

        [Test]
        public void AConnectedSocketThatStaysSilentIsNotTrustedForever()
        {
            var watch = Connected();
            var wait = watch.WaitForChangeAsync(Poll);
            watch.Advance(MatchmakingTicketWatch.SilentSeconds + 1f);
            Assert.IsTrue(wait.IsCompleted);
        }

        [Test]
        public void ItComesBackAfterALossButNotToATicketThatIsOver()
        {
            var watch = Connected();
            watch.Lost();
            Assert.IsTrue(watch.willReconnect);

            var over = Connected();
            over.Receive("{\"type\":\"over\"}");
            over.Lost();
            Assert.IsFalse(over.willReconnect);

            var refused = Offline();
            refused.Receive("{\"type\":\"error\",\"message\":\"The matchmaking service is not active for this project\"}");
            refused.Lost();
            Assert.IsTrue(refused.willReconnect, "within its budget: the server may only be restarting");
        }

        [Test]
        public void CancellingOrDisposingEndsTheWait()
        {
            using var stop = new CancellationTokenSource();
            var cancelled = Connected().WaitForChangeAsync(Poll, stop.Token);
            stop.Cancel();
            Assert.IsTrue(cancelled.IsCanceled);

            var watch = Connected();
            var wait = watch.WaitForChangeAsync(Poll);
            watch.Dispose();
            Assert.IsTrue(wait.IsCanceled);
            Assert.IsTrue(watch.WaitForChangeAsync(Poll).IsCanceled);
        }

        [Test]
        public void ItSignsInAsTheSearchThatWasCaptured()
        {
            var session = "first";
            var http = new ServiceHttp(() => "https://example.test/", () => "pk_pub_test", () => "test", () => "build", () => session, () => "lobby-seat");
            var captured = http.CaptureContext();
            session = "someone-else";
            Assert.AreEqual("wss://example.test/ws/matchmaking/tickets/a%2Fb", captured.SocketUri("/ws/matchmaking/tickets/" + MatchmakingService.Segment("a/b")).AbsoluteUri);
            var auth = JObject.FromObject(captured.SocketSignIn());
            Assert.AreEqual("auth", (string)auth["type"]);
            Assert.AreEqual("first", (string)auth["sessionToken"]);
            Assert.AreEqual("pk_pub_test", (string)auth["apiKey"]);
            Assert.AreEqual("test", (string)auth["scope"]);
            Assert.AreEqual("build", (string)auth["lobbyCompatibility"]);
            Assert.IsNull((string)auth["playerToken"], "a lobby seat is not this socket's business");
        }
    }
}
