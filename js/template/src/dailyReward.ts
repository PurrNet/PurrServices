import { defineFunction, FunctionError, type BackendResult, type FunctionContext } from "@purrnet/functions";

const LAST_DAY_KEY = "private.dailyReward.lastDay";
const STREAK_KEY = "private.dailyReward.streak";
const GEMS_KEY = "private.gems";

/** The rules on their own, so a test can check them without a backend. */
export const dailyRewardRules = {
  /** 5 gems for the first day, 5 more for each day of the streak, 50 at most. */
  gemsFor: (streak: number) => Math.min(5 + streak * 5, 50),
  /** The streak goes on when the last claim was yesterday, and starts again otherwise. */
  nextStreak: (today: string, lastDay: string | null, streak: number) => (lastDay !== null && lastDay === dayBefore(today) ? streak + 1 : 0),
};

function dayBefore(day: string): string {
  const date = new Date(`${day}T00:00:00Z`);
  date.setUTCDate(date.getUTCDate() - 1);
  return date.toISOString().slice(0, 10);
}

async function required<T>(write: Promise<BackendResult<T>>): Promise<T> {
  const result = await write;
  // The game sees only this code; the details are for this host's logs.
  if (!result.ok) throw new FunctionError("save_failed", `${result.status} ${result.code} ${result.error}`);
  return result.data;
}

/**
 * Once a day, gems for the player's streak. The player is whoever the backend signed in (ctx.playerId); the game
 * cannot claim for anyone else. "private." values are written only by servers and functions, never by the game.
 */
export const claimDailyReward = defineFunction(
  "claimDailyReward",
  async (ctx: FunctionContext) => {
    const today = new Date().toISOString().slice(0, 10);
    const last = await ctx.data.get<string>(LAST_DAY_KEY);
    const lastDay = last.ok ? last.data.value : null;
    if (lastDay === today) throw new FunctionError("already_claimed");

    const streakRead = await ctx.data.get<number>(STREAK_KEY);
    const streak = dailyRewardRules.nextStreak(today, lastDay, streakRead.ok ? streakRead.data.value : 0);
    const gems = dailyRewardRules.gemsFor(streak);

    // Kept in a value here so the template works with no item catalog. With one, grant instead:
    //   await ctx.inventory.apply([{ op: "grant", item: "gems", amount: gems }]);
    const held = await ctx.data.get<number>(GEMS_KEY);
    await required(ctx.data.set(GEMS_KEY, (held.ok ? held.data.value : 0) + gems));
    await required(ctx.data.set(STREAK_KEY, streak));
    await required(ctx.data.set(LAST_DAY_KEY, today));
    return { gems, streak };
  },
  {
    timeoutMs: 5000,
    callsPerPlayerPerMinute: 10,
    // For the game's stubs (npm run stubs): the C# type the Unity project reads the result as. { gems, streak }.
    csharp: { result: "MyGame.Shared.DailyRewardResult" },
  }
);
