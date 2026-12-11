using System.Globalization;
using MyGame.Shared;
using PurrNet.Functions;
using PurrNet.Services;

namespace MyGame.Functions;

public static class DailyRewardFunctions
{
    const string LastDayKey = "private.dailyReward.lastDay";
    const string StreakKey = "private.dailyReward.streak";
    const string GemsKey = "private.gems";

    /// <summary>
    /// Once a day, gems for the player's streak. The player is whoever the backend signed in (ctx.playerId); the game
    /// cannot claim for anyone else. "private." values are written only by servers and functions, never by the game.
    /// </summary>
    [PurrFunction("claimDailyReward", timeoutMs = 5000, callsPerPlayerPerMinute = 10)]
    public static async Task<DailyRewardResult> ClaimDailyReward(FunctionContext ctx)
    {
        var today = DateTime.UtcNow.Date;
        var last = await ctx.data.GetAsync<string>(LastDayKey, ctx.cancellationToken);
        DateTime? lastDay = last.success && DateTime.TryParse(last.data.value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
        if (lastDay == today) throw new FunctionError("already_claimed");

        var streakRead = await ctx.data.GetAsync<int>(StreakKey, ctx.cancellationToken);
        var streak = DailyRewardRules.NextStreak(today, lastDay, streakRead.success ? streakRead.data.value : 0);
        var gems = DailyRewardRules.GemsFor(streak);

        // Kept in a value here so the template works with no item catalog. With one, grant instead:
        //   await ctx.inventory.GrantAsync("gems", gems, ctx.cancellationToken);
        var held = await ctx.data.GetAsync<int>(GemsKey, ctx.cancellationToken);
        await Require(ctx.data.SetAsync(GemsKey, (held.success ? held.data.value : 0) + gems, ctx.cancellationToken));
        await Require(ctx.data.SetAsync(StreakKey, streak, ctx.cancellationToken));
        await Require(ctx.data.SetAsync(LastDayKey, today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ctx.cancellationToken));
        return new DailyRewardResult { gems = gems, streak = streak };
    }

    static async Task Require<T>(Task<HttpResult<T>> write)
    {
        var result = await write;
        // The game sees only this code; the details are for this host's logs.
        if (!result.success) throw new FunctionError("save_failed", $"{result.statusCode} {result.errorCode} {result.error}");
    }
}
