using System.Collections.Concurrent;
using System.Text;
using MyGame.Functions;
using MyGame.Shared;
using Newtonsoft.Json.Linq;
using PurrNet.Functions;
using PurrNet.Services;
using Xunit;

// Calling a function directly, as the player, against an in-memory backend: no network, no keys. The same client the
// function uses in production (PlayerServerClient), over a fake transport that keeps player data in a dictionary.

public class DailyRewardTests
{
    const string Player = "steam:76561198000000000";

    [Fact]
    public async Task The_first_claim_gives_the_first_days_gems_and_a_second_one_today_is_refused()
    {
        var backend = new InMemoryBackend();
        var ctx = FunctionContext.ForTest(Player, backend.Client());

        var first = await DailyRewardFunctions.ClaimDailyReward(ctx);

        Assert.Equal(1, first.streak);
        Assert.Equal(DailyRewardRules.GemsFor(1), first.gems);
        Assert.Equal(DailyRewardRules.GemsFor(1), (int)backend.Value(Player, "private.gems"));
        var again = await Assert.ThrowsAsync<FunctionError>(() => DailyRewardFunctions.ClaimDailyReward(FunctionContext.ForTest(Player, backend.Client())));
        Assert.Equal("already_claimed", again.code);
    }

    [Fact]
    public void Gems_grow_with_the_streak_up_to_the_cap()
    {
        Assert.Equal(10, DailyRewardRules.GemsFor(1));
        Assert.Equal(DailyRewardRules.MaxGems, DailyRewardRules.GemsFor(100));
        var today = new DateTime(2026, 12, 2);
        Assert.Equal(4, DailyRewardRules.NextStreak(today, today.AddDays(-1), 3));
        Assert.Equal(1, DailyRewardRules.NextStreak(today, today.AddDays(-2), 3));
    }

    /// <summary>Player data in memory, answering the server data routes as PurrNet Backend does.</summary>
    sealed class InMemoryBackend : IServiceTransport
    {
        readonly ConcurrentDictionary<string, (JToken value, int version)> _values = new();

        public PlayerServerClient Client() => new PlayerServerClient("http://127.0.0.1:1", "sk_test", "editor", this);

        public JToken Value(string player, string key) => _values[$"{player}/{key}"].value;

        public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(new Uri(request.url).AbsolutePath);
            const string prefix = "/api/server/players/";
            var rest = path.Substring(prefix.Length).Split("/data/");
            var id = $"{rest[0]}/{rest[1]}";
            if (request.method == "GET")
            {
                return Task.FromResult(_values.TryGetValue(id, out var held)
                    ? Answer(200, new JObject { ["key"] = rest[1], ["value"] = held.value, ["version"] = held.version })
                    : Answer(404, new JObject { ["error"] = "Not found", ["code"] = "not_found" }));
            }
            var value = JObject.Parse(Encoding.UTF8.GetString(request.body))["value"];
            var version = _values.AddOrUpdate(id, (value, 1), (_, old) => (value, old.version + 1)).version;
            return Task.FromResult(Answer(200, new JObject { ["key"] = rest[1], ["value"] = value, ["version"] = version }));
        }

        static ServiceResponse Answer(int status, JObject body) =>
            new(status, status < 400, Encoding.UTF8.GetBytes(body.ToString()), new Dictionary<string, string> { ["Content-Type"] = "application/json" });
    }
}
