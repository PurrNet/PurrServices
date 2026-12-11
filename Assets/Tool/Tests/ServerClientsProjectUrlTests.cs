using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// A game server needs only the secret key: <c>ForProject</c> takes the address from the project's settings (the
    /// same <see cref="PurrServicesSettings.serverUrl"/> and <see cref="PurrServicesSettings.backendUrl"/> the game's
    /// <c>PurrServices</c> uses), so a project pointed at its own backend reaches it without naming it twice. The
    /// constructors that take an address stay for a server that talks to another backend.
    /// </summary>
    public class ServerClientsProjectUrlTests
    {
        const string Secret = "sk_test";

        sealed class RecordingTransport : IServiceTransport
        {
            public readonly List<ServiceRequest> sent = new List<ServiceRequest>();
            readonly string _answer;

            public RecordingTransport(string answer = "{}") => _answer = answer;

            public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
            {
                sent.Add(request);
                return Task.FromResult(new ServiceResponse(200, true, Encoding.UTF8.GetBytes(_answer), null));
            }
        }

        static string Header(ServiceRequest request, string name)
        {
            foreach (var header in request.headers)
                if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                    return header.Value;
            return null;
        }

        [Test]
        public async Task PlayerServerClient_for_the_project_goes_to_the_projects_backend_with_the_key_and_scope()
        {
            var transport = new RecordingTransport("{\"key\":\"coins\",\"value\":1,\"version\":1}");
            var client = PlayerServerClient.ForProject(Secret, "staging", transport);

            await client.Data("steam:1").GetAsync<int>("coins");

            Assert.AreEqual(1, transport.sent.Count);
            StringAssert.StartsWith(PurrServicesSettings.backendUrl.TrimEnd('/') + "/api/server/players/", transport.sent[0].url);
            StringAssert.Contains(Secret, Header(transport.sent[0], "Authorization"));
            Assert.AreEqual("staging", Header(transport.sent[0], "X-Purr-Scope"));
        }

        [Test]
        public async Task PlayerServerClient_for_the_project_acts_in_production_unless_told()
        {
            var transport = new RecordingTransport("{\"key\":\"coins\",\"value\":1,\"version\":1}");

            await PlayerServerClient.ForProject(Secret, transport: transport).Data("steam:1").GetAsync<int>("coins");

            Assert.AreEqual(ServiceDefaults.Scope, Header(transport.sent[0], "X-Purr-Scope"));
        }

        [Test]
        public async Task ServerSignInClient_for_the_project_goes_to_the_projects_server()
        {
            var transport = new RecordingTransport("{\"sessionToken\":\"pes_x\",\"playerId\":\"server:abc\"}");
            var client = ServerSignInClient.ForProject(Secret, "staging", transport);

            await client.SignInPlayerAsync("account-1");

            Assert.AreEqual(1, transport.sent.Count);
            Assert.AreEqual(PurrServicesSettings.serverUrl.TrimEnd('/') + "/api/lobby/auth/server", transport.sent[0].url);
            StringAssert.Contains(Secret, Header(transport.sent[0], "Authorization"));
            Assert.AreEqual("staging", Header(transport.sent[0], "X-Purr-Scope"));
        }

        [Test]
        public async Task MatchmakingServerClient_for_the_project_goes_to_the_projects_server()
        {
            var transport = new RecordingTransport();
            var client = MatchmakingServerClient.ForProject(Secret, "staging", transport: transport);

            await client.ClaimAsync("worker-1");

            Assert.AreEqual(1, transport.sent.Count);
            Assert.AreEqual(PurrServicesSettings.serverUrl.TrimEnd('/') + "/api/matchmaking/server/claims", transport.sent[0].url);
            StringAssert.Contains(Secret, Header(transport.sent[0], "Authorization"));
            Assert.AreEqual("staging", Header(transport.sent[0], "X-Purr-Scope"));
        }

        [Test]
        public void For_the_project_still_refuses_anything_but_a_secret_key()
        {
            Assert.Throws<ArgumentException>(() => PlayerServerClient.ForProject("pk_pub_test"));
            Assert.Throws<ArgumentException>(() => ServerSignInClient.ForProject("pk_pub_test"));
            Assert.Throws<ArgumentException>(() => MatchmakingServerClient.ForProject("pk_pub_test"));
        }
    }
}
