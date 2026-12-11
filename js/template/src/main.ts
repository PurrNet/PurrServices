import { createHandler } from "@purrnet/functions";
import { serve, writeManifestIfAsked, writeStubsIfAsked } from "@purrnet/functions/node";
import { claimDailyReward } from "./dailyReward.ts";

/** Every function this endpoint serves: add new ones here. */
const functions = [claimDailyReward];

// The deploy asks for the list of functions first (node src/main.ts --purr-manifest functions.json): written, then exit.
// The game's typed C# calls: npm run stubs -- <your Unity project>/Assets/PurrFunctions/PurrFunctionStubs.cs
if (!writeManifestIfAsked(process.argv, functions) && !writeStubsIfAsked(process.argv, functions)) {
  // The functions PurrNet Backend calls, at /purr, and GET /health for the host's checks. The signing secret comes from
  // PURR_FUNCTION_KEYS (fk_...=fks_...), set in this host's secrets; without one the app does not start.
  const handler = createHandler({ functions });
  const port = Number(process.env.PORT ?? 8080);
  await serve(handler, { port });
  console.log(`Functions listening on :${port} (${functions.map((f) => f.name).join(", ")})`);
}
