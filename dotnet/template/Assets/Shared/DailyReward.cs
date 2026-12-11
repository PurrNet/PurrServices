using System;

namespace MyGame.Shared
{
    // Shared by the game (Unity compiles this folder: PurrShared.asmdef) and the functions (Functions.csproj compiles
    // the same file). One copy of the rule, so the game can show what the server will grant. Keep it within what Unity
    // compiles: no UnityEngine, C# 9. Shared.Check/ builds it that way in CI.

    /// <summary>What claimDailyReward answers.</summary>
    public sealed class DailyRewardResult
    {
        public int gems;
        public int streak;
    }

    public static class DailyRewardRules
    {
        public const int MaxGems = 50;

        /// <summary>The gems for a streak of <paramref name="streak"/> days in a row (1 on the first day).</summary>
        public static int GemsFor(int streak) => Math.Min(5 + streak * 5, MaxGems);

        /// <summary>The streak after a claim on <paramref name="today"/>, the last one having been on <paramref name="lastDay"/>.</summary>
        public static int NextStreak(DateTime today, DateTime? lastDay, int streak) =>
            lastDay.HasValue && lastDay.Value.Date == today.Date.AddDays(-1) ? streak + 1 : 1;
    }
}
