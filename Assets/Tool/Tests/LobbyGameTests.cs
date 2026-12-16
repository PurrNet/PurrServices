using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NUnit.Framework;

namespace PurrNet.Services.Tests
{
    public class LobbyGameTests
    {
        const string Running = "{\"id\":\"g1\",\"gameHost\":\"relay\",\"state\":\"running\",\"join\":{\"kind\":\"relay\",\"address\":\"game-g1\",\"port\":0},\"hostPlayerId\":\"p1\",\"reason\":null,\"createdAt\":5}";
        const string Stopped = "{\"id\":\"g1\",\"gameHost\":\"relay\",\"state\":\"stopped\",\"join\":null,\"hostPlayerId\":\"p1\",\"reason\":\"host_left\",\"createdAt\":5}";

        sealed class RecordingHttp : ServiceHttp
        {
            public string request;
            public string response;
            public string error;
            public RecordingHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => "session", () => null) { }
            public override Task<HttpResult<T>> SendAsync<T>(string method, string path, object body, CancellationToken cancellationToken = default)
            {
                request = $"{method} {path}";
                return Task.FromResult(error != null
                    ? new HttpResult<T> { statusCode = 403, error = error }
                    : new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(response) });
            }
        }

        static LobbyService Service(ServiceHttp http) => (LobbyService)Activator.CreateInstance(
            typeof(LobbyService), BindingFlags.Instance | BindingFlags.NonPublic, null,
            new object[] { http, (Func<string>)(() => "k"), (Func<string>)(() => "s"), (Func<string>)(() => "c"), (Func<string>)(() => "t"), (Func<string>)(() => "http://localhost") }, null);

        // A connection that never opens a socket, fed what the server would send.
        static LobbyConnection Offline() => (LobbyConnection)FormatterServices.GetUninitializedObject(typeof(LobbyConnection));

        static void Receive(LobbyConnection connection, string json) =>
            typeof(LobbyConnection).GetMethod("HandleData", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(connection, new object[] { new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)) });

        [Test]
        public async Task StartingAnswersHowToJoin()
        {
            var http = new RecordingHttp { response = "{\"game\":" + Running + ",\"started\":true}" };
            var result = await Service(http).StartGameAsync("abc");
            Assert.AreEqual("POST /api/lobby/abc/game", http.request);
            Assert.IsTrue(result.success);
            Assert.IsTrue(result.started);
            Assert.IsTrue(result.game.isRunning);
            Assert.AreEqual("game-g1", result.game.join.address);
            Assert.AreEqual("p1", result.game.hostPlayerId);
        }

        [Test]
        public async Task StoppingSaysWhenItWasNotRunning()
        {
            var http = new RecordingHttp { response = "{\"result\":\"stopped\",\"game\":" + Stopped + "}" };
            var first = await Service(http).StopGameAsync("abc");
            Assert.AreEqual("DELETE /api/lobby/abc/game", http.request);
            Assert.IsTrue(first.success);
            Assert.IsFalse(first.alreadyStopped);

            http.response = "{\"result\":\"already_stopped\",\"game\":" + Stopped + "}";
            var second = await Service(http).StopGameAsync("abc");
            Assert.IsTrue(second.success);
            Assert.IsTrue(second.alreadyStopped);
            Assert.IsFalse(second.game.isRunning);
        }

        [Test]
        public async Task ARefusalCarriesItsReason()
        {
            var http = new RecordingHttp { error = "Only the host can start the game" };
            var result = await Service(http).StartGameAsync("abc");
            Assert.IsFalse(result.success);
            Assert.AreEqual("Only the host can start the game", result.error);
            Assert.IsNull(result.game);
        }

        [Test]
        public void AGameIsPushedToMembersAndKeptInTheSnapshot()
        {
            var connection = Offline();
            var seen = new List<LobbyGame>();
            var snapshots = 0;
            connection.onGameChanged += seen.Add;
            connection.onSnapshot += _ => snapshots++;

            Receive(connection, "{\"type\":\"game_changed\",\"game\":" + Running + ",\"revision\":7}");
            Assert.AreEqual(1, seen.Count);
            Assert.AreEqual("game-g1", connection.currentSnapshot.game.join.address);
            Assert.AreEqual(7, connection.currentSnapshot.lobby.revision);

            Receive(connection, "{\"type\":\"game_changed\",\"game\":" + Stopped + ",\"revision\":8}");
            Assert.AreEqual(2, seen.Count);
            Assert.AreEqual(2, snapshots);
            Assert.IsFalse(connection.currentSnapshot.game.isRunning);
            Assert.AreEqual("host_left", connection.currentSnapshot.game.reason);
        }

        [Test]
        public void ALateJoinerFindsTheGameAndALobbyWithoutOneHasNone()
        {
            Assert.AreEqual("game-g1", JsonConvert.DeserializeObject<LobbySnapshot>("{\"game\":" + Running + "}").game.join.address);
            Assert.IsNull(JsonConvert.DeserializeObject<LobbySnapshot>("{\"game\":null}").game);
            Assert.IsNull(JsonConvert.DeserializeObject<LobbySnapshot>("{}").game);
        }
    }
}
