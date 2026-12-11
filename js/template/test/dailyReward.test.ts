import assert from "node:assert/strict";
import { test } from "node:test";
import { BackendClient, FunctionContext, FunctionError } from "@purrnet/functions";
import { claimDailyReward, dailyRewardRules } from "../src/dailyReward.ts";

// The function called directly, as the backend would call it for one player, against a fake backend that keeps the
// player's values in memory.

function fakeBackend() {
  const values = new Map<string, unknown>();
  const fetch = (async (url: string | URL, init?: RequestInit) => {
    const key = decodeURIComponent(String(url).split("/data/")[1] ?? "");
    if (init?.method === "PUT") {
      values.set(key, JSON.parse(String(init.body)).value);
      return Response.json({ key, value: values.get(key), version: 1 });
    }
    if (!values.has(key)) return Response.json({ error: "Not found", code: "not_found" }, { status: 404 });
    return Response.json({ key, value: values.get(key), version: 1 });
  }) as typeof globalThis.fetch;
  return { values, backend: new BackendClient({ backendUrl: "https://backend.test", credential: "fg_test", scope: "editor", fetch }) };
}

test("the first claim gives 5 gems, and a second one the same day is refused", async () => {
  const { values, backend } = fakeBackend();
  const ctx = FunctionContext.forTest("steam:1", { backend });
  assert.deepEqual(await claimDailyReward.run(ctx, undefined), { gems: 5, streak: 0 });
  assert.equal(values.get("private.gems"), 5);
  await assert.rejects(
    async () => claimDailyReward.run(ctx, undefined),
    (err: unknown) => err instanceof FunctionError && err.code === "already_claimed"
  );
});

test("a streak grows by a day at a time and starts again after a missed day", () => {
  assert.equal(dailyRewardRules.nextStreak("2026-11-23", "2026-11-22", 3), 4);
  assert.equal(dailyRewardRules.nextStreak("2026-11-23", "2026-11-21", 3), 0);
  assert.equal(dailyRewardRules.nextStreak("2026-03-01", "2026-02-28", 1), 2);
  assert.equal(dailyRewardRules.gemsFor(0), 5);
  assert.equal(dailyRewardRules.gemsFor(100), 50);
});
