using System;
using System.Threading.Tasks;
using PurrNet.Services;
using Xunit;

// Against a PurrNet Backend running on this machine (local identity, key sk_local), then
//   PURR_LIVE_BACKEND_URL=http://127.0.0.1:47613 PURR_LIVE_SECRET_KEY=sk_local dotnet test
// Skipped (passing) when those are not set. Each run uses a fresh scope, so it never touches production's data.

public class LiveBackendTests
{
    static readonly string Url = Environment.GetEnvironmentVariable("PURR_LIVE_BACKEND_URL");
    static readonly string Key = Environment.GetEnvironmentVariable("PURR_LIVE_SECRET_KEY");

    [Fact]
    public async Task A_dotnet_server_writes_and_reads_a_players_data_stats_and_inventory()
    {
        if (string.IsNullOrEmpty(Url) || string.IsNullOrEmpty(Key)) return;
        var scope = "live-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var client = new PlayerServerClient(Url, Key, scope);
        var player = "server:" + Guid.NewGuid().ToString("N").Substring(0, 12);

        var written = await client.Data(player).SetAsync("private.level", 7);
        Assert.True(written.success, $"{written.statusCode} {written.errorCode} {written.error}");
        var read = await client.Data(player).GetAsync<int>("private.level");
        Assert.True(read.success, read.error);
        Assert.Equal(7, read.data.value);

        var stat = await client.Stats(player).UpdateAsync(new[] { new StatUpdate("wins", 3) });
        Assert.True(stat.success, $"{stat.statusCode} {stat.errorCode} {stat.error}");

        var inventory = await client.Inventory(player).GetAsync();
        Assert.True(inventory.success, $"{inventory.statusCode} {inventory.errorCode} {inventory.error}");

        var other = new PlayerServerClient(Url, Key, scope + "x");
        var elsewhere = await other.Data(player).GetAsync<int>("private.level");
        Assert.False(elsewhere.success, "another scope holds nothing of it");
        Assert.Equal(PlayerDataErrors.NotFound, elsewhere.errorCode);
    }
}
