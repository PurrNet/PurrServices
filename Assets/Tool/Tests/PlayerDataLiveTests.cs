using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using PurrNet.Services.Editor;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// The real thing: signs in at a running website and saves data and files at a running
    /// PurrNet Backend, through the same transport a game uses. Ignored unless these are set:
    ///   PURR_LIVE_WEBSITE_URL   e.g. http://127.0.0.1:47614
    ///   PURR_LIVE_BACKEND_URL   e.g. http://127.0.0.1:47613
    ///   PURR_LIVE_PUBLIC_KEY    a project public key the backend is enabled for
    /// and, for the trusted-server part, the same project's secret key:
    ///   PURR_LIVE_SECRET_KEY
    /// and, for the configuration part, its admin key:
    ///   PURR_LIVE_ADMIN_KEY
    /// </summary>
    public class PlayerDataLiveTests
    {
        [Serializable]
        sealed class Loadout
        {
            public string hat;
            public int[] slots;
        }

        /// <summary>
        /// The scope every live test of this run works in: a world of its own, never the project's production (or any
        /// scope a game uses). With an admin key the tests replace and reset the stats, the access policy, the item
        /// catalog and the season calendar, so they must never run where a game's configuration lives. A new one per
        /// run, so runs never see each other's leftovers either.
        /// </summary>
        static readonly string LiveScope = "live-" + Guid.NewGuid().ToString("N").Substring(0, 12);

        /// <summary>
        /// The admin client of a live test: only ever in a <c>live-</c> scope (<see cref="LiveScope"/>), so a run against
        /// a real project can never change its production configuration, whatever a test passes.
        /// </summary>
        static BackendAdminClient LiveAdmin(string backendUrl, string adminKey, string scope)
        {
            // Thrown, not an assertion: a test must not be able to catch it and carry on.
            if (scope == null || !scope.StartsWith("live-", StringComparison.Ordinal) || scope != LiveScope)
                throw new InvalidOperationException($"A live test changes configuration only in its own scope ({LiveScope}), never \"{scope}\"");
            return new BackendAdminClient(backendUrl, adminKey.Trim(), scope);
        }

        [Test]
        public void TheLiveTestsNeverWorkInProductionOrAnyScopeAGameUses()
        {
            StringAssert.StartsWith("live-", LiveScope);
            Assert.AreNotEqual(PurrServicesSettings.DefaultBuildScope, LiveScope);
            Assert.AreNotEqual("production", LiveScope);
            Assert.Throws<InvalidOperationException>(() => LiveAdmin("http://127.0.0.1:1", "ak_x", "production"));
            Assert.Throws<InvalidOperationException>(() => LiveAdmin("http://127.0.0.1:1", "ak_x", "live-another-run"));
        }

        static string Setting(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value))
                Assert.Ignore($"{name} is not set: no live services to test against");
            return value.Trim();
        }

        [Test]
        public async Task SignInAtTheWebsiteThenSaveDataAndFilesAtTheBackend()
        {
            var websiteUrl = Setting("PURR_LIVE_WEBSITE_URL");
            var backendUrl = Setting("PURR_LIVE_BACKEND_URL");
            var publicKey = Setting("PURR_LIVE_PUBLIC_KEY");
            var scope = LiveScope;
            string session = null;
            var statsDefined = false;

            var website = new ServiceHttp(() => websiteUrl, () => publicKey, () => scope, () => "default", () => session, () => null);
            var backend = new ServiceHttp(() => backendUrl, () => publicKey, () => scope, () => "default", () => session, () => null)
            {
                requireSecureTransport = true
            };
            var data = new PlayerDataService(backend);
            var files = new PlayerFilesService(backend);

            // Before sign-in the backend knows nobody.
            var anonymous = await data.ListAsync();
            Assert.IsFalse(anonymous.success);
            Assert.AreEqual(401, anonymous.statusCode);

            var deviceId = "unity-live-" + Guid.NewGuid().ToString("N");
            var signedIn = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
            {
                provider = "system-uuid",
                credentials = new Dictionary<string, string> { ["deviceId"] = deviceId, ["displayName"] = "Unity" }
            });
            Assert.IsTrue(signedIn.success, signedIn.error);
            session = signedIn.data.sessionToken;

            // Data: write, read back, versioned write that loses, list, delete.
            var saved = await data.SetAsync("loadout", new Loadout { hat = "wizard", slots = new[] { 1, 2 } });
            Assert.IsTrue(saved.success, saved.error);
            Assert.AreEqual(1, saved.data.version);

            var read = await data.GetAsync<Loadout>("loadout");
            Assert.IsTrue(read.success, read.error);
            Assert.AreEqual("wizard", read.data.value.hat);
            CollectionAssert.AreEqual(new[] { 1, 2 }, read.data.value.slots);

            var stale = await data.SetAsync("loadout", new Loadout { hat = "crown" }, ifVersion: 0);
            Assert.IsFalse(stale.success);
            Assert.AreEqual(409, stale.statusCode);
            Assert.AreEqual(PlayerDataErrors.VersionConflict, stale.errorCode);

            var fresh = await data.SetAsync("loadout", new Loadout { hat = "crown" }, ifVersion: read.data.version);
            Assert.IsTrue(fresh.success, fresh.error);
            Assert.AreEqual(2, fresh.data.version);

            var missing = await data.GetAsync<int>("never-written");
            Assert.IsFalse(missing.success);
            Assert.AreEqual(PlayerDataErrors.NotFound, missing.errorCode);

            var all = await data.ListAsync();
            Assert.IsTrue(all.success, all.error);
            Assert.AreEqual(1, all.data.entries.Length);
            Assert.AreEqual("crown", (string)all.data.entries[0].value["hat"]);

            // Several changes as one: all or none, and a failure names the operation.
            var batch = await data.BatchAsync(new[]
            {
                PlayerDataOperation.Set("gold", 90, ifVersion: 0),
                PlayerDataOperation.Set("items", new[] { "sword" }),
            });
            Assert.IsTrue(batch.success, batch.error);
            Assert.AreEqual(1, batch.data.results[0].version);
            var lost = await data.BatchAsync(new[]
            {
                PlayerDataOperation.Set("gold", 80, ifVersion: 1),
                PlayerDataOperation.Delete("items", ifVersion: 9),
            });
            Assert.AreEqual(PlayerDataErrors.VersionConflict, lost.errorCode);
            Assert.AreEqual(1, lost.errorDetail.index);
            Assert.AreEqual("items", lost.errorDetail.key);
            Assert.AreEqual(1, lost.errorDetail.version);
            Assert.AreEqual(90, (await data.GetAsync<int>("gold")).data.value, "nothing of a failed batch happens");

            // A guarded delete: refused at the wrong version, done at the right one.
            var staleDelete = await data.DeleteAsync("gold", ifVersion: 5);
            Assert.AreEqual(PlayerDataErrors.VersionConflict, staleDelete.errorCode);
            Assert.AreEqual(1, staleDelete.errorDetail.version);
            Assert.IsTrue((await data.DeleteAsync("gold", ifVersion: 1)).data.deleted);
            Assert.IsTrue((await data.BatchAsync(new[] { PlayerDataOperation.Delete("items") })).data.results[0].deleted);

            // Files: the exact bytes come back.
            var bytes = new byte[] { 0, 1, 2, 250, 255, 13, 10 };
            var uploaded = await files.UploadAsync("slot1.sav", bytes, "application/x-save");
            Assert.IsTrue(uploaded.success, uploaded.error);
            Assert.AreEqual(bytes.Length, uploaded.data.size);
            Assert.AreEqual("application/x-save", uploaded.data.contentType);

            var downloaded = await files.DownloadAsync("slot1.sav");
            Assert.IsTrue(downloaded.success, downloaded.error);
            CollectionAssert.AreEqual(bytes, downloaded.data);

            var noFile = await files.DownloadAsync("nope.sav");
            Assert.IsFalse(noFile.success);
            Assert.AreEqual(PlayerDataErrors.NotFound, noFile.errorCode);

            var listed = await files.ListAsync();
            Assert.AreEqual(1, listed.data.files.Length);
            Assert.AreEqual(uploaded.data.etag, listed.data.files[0].etag);

            // A copy already held is not downloaded again; a changed one is.
            var same = await files.DownloadIfChangedAsync("slot1.sav", uploaded.data.etag);
            Assert.IsTrue(same.success, same.error);
            Assert.IsTrue(same.data.unchanged);
            Assert.IsNull(same.data.data);
            var other = await files.DownloadIfChangedAsync("slot1.sav", new string('0', 64));
            Assert.IsTrue(other.success, other.error);
            Assert.IsFalse(other.data.unchanged);
            CollectionAssert.AreEqual(bytes, other.data.data);
            Assert.AreEqual(uploaded.data.etag, other.data.etag);

            // A trusted server sees and changes the same data, through the same interfaces and types.
            var secretKey = Environment.GetEnvironmentVariable("PURR_LIVE_SECRET_KEY");
            if (!string.IsNullOrWhiteSpace(secretKey))
            {
                var server = new PlayerServerClient(backendUrl, secretKey, scope);
                IPlayerDataClient asServer = server.Data(signedIn.data.playerId);

                var seen = await asServer.GetAsync<Loadout>("loadout");
                Assert.IsTrue(seen.success, seen.error);
                Assert.AreEqual("crown", seen.data.value.hat);
                Assert.AreEqual(fresh.data.version, seen.data.version);

                var granted = await asServer.SetAsync("coins", 500, ifVersion: 0);
                Assert.IsTrue(granted.success, granted.error);
                var coins = await data.GetAsync<int>("coins");
                Assert.AreEqual(500, coins.data.value);

                // The player proves who they are to the server with a one-time ticket, never their session.
                var ticket = await new PlayerAccountService(backend).GetServerTicketAsync();
                Assert.IsTrue(ticket.success, ticket.error);
                var proven = await server.VerifyTicketAsync(signedIn.data.playerId, ticket.data.ticket);
                Assert.IsTrue(proven.success, proven.error);
                Assert.IsTrue(proven.data.valid);
                Assert.AreEqual(signedIn.data.playerId, proven.data.playerId);
                var replayed = await server.VerifyTicketAsync(signedIn.data.playerId, ticket.data.ticket);
                Assert.AreEqual(PlayerDataErrors.TicketRejected, replayed.errorCode, "a ticket works once");

                var serverFile = await server.Files(signedIn.data.playerId).DownloadAsync("slot1.sav");
                CollectionAssert.AreEqual(bytes, serverFile.data);

                // Each key only opens its own kind of route.
                var publicOnServerRoute = await new PlayerServerClient(backend).Data(signedIn.data.playerId).ListAsync();
                Assert.AreEqual(PlayerDataErrors.SecretKeyRequired, publicOnServerRoute.errorCode);
                var secretHttp = new ServiceHttp(() => backendUrl, () => secretKey, () => scope, () => "default", () => session, () => null);
                var secretOnPlayerRoute = await new PlayerDataService(secretHttp).ListAsync();
                Assert.AreEqual(PlayerDataErrors.PublicKeyRequired, secretOnPlayerRoute.errorCode);

                Assert.IsTrue((await asServer.DeleteAsync("coins")).data.deleted);

                // Server authority, with nothing configured: the player reads what the server wrote
                // under "server.", cannot change it, and never sees "private.".
                Assert.IsTrue((await asServer.SetAsync("server.rank", "gold")).success);
                Assert.IsTrue((await asServer.SetAsync("private.flags", 3)).success);
                Assert.AreEqual("gold", (await data.GetAsync<string>("server.rank")).data.value);
                var cheat = await data.SetAsync("server.rank", "grandmaster");
                Assert.IsFalse(cheat.success);
                Assert.AreEqual(PlayerDataErrors.ServerOnly, cheat.errorCode);
                Assert.AreEqual(PlayerDataErrors.NotFound, (await data.GetAsync<int>("private.flags")).errorCode);
                Assert.AreEqual("gold", (await asServer.GetAsync<string>("server.rank")).data.value);

                // Configuration is the admin key's job. The game server's key cannot touch it...
                var secretAsAdmin = new BackendAdminClient(new ServiceHttp(() => backendUrl, () => secretKey, () => scope, () => "default", () => null, () => null));
                Assert.AreEqual(PlayerDataErrors.AdminKeyRequired, (await secretAsAdmin.GetPolicyAsync()).errorCode);
                Assert.AreEqual(PlayerDataErrors.AdminKeyRequired, (await secretAsAdmin.SetPolicyAsync(new PlayerAccessPolicy())).errorCode);

                var adminKey = Environment.GetEnvironmentVariable("PURR_LIVE_ADMIN_KEY");
                if (!string.IsNullOrWhiteSpace(adminKey))
                {
                    var admin = LiveAdmin(backendUrl, adminKey, scope);
                    var policyState = await admin.GetPolicyAsync();
                    Assert.IsTrue(policyState.success, policyState.error);
                    Assert.AreEqual(PlayerAccess.Write, policyState.data.policy.data.defaultAccess);

                    // ...and the admin key cannot touch a player: not as a server, not as a client.
                    var adminHttp = new ServiceHttp(() => backendUrl, () => adminKey, () => scope, () => "default", () => session, () => null);
                    Assert.AreEqual(PlayerDataErrors.SecretKeyRequired, (await new PlayerServerClient(adminHttp).Data(signedIn.data.playerId).ListAsync()).errorCode);
                    Assert.AreEqual(PlayerDataErrors.PublicKeyRequired, (await new PlayerDataService(adminHttp).ListAsync()).errorCode);

                    // Publisher data: the admin key writes what every game of the account reads.
                    var shared = "live-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                    var wrote = await admin.SetPublisherDataAsync(shared, new Loadout { hat = "shared" }, ifVersion: 0);
                    Assert.IsTrue(wrote.success, wrote.error);
                    var hiddenName = "private." + shared;
                    Assert.IsTrue((await admin.SetPublisherDataAsync(hiddenName, 7)).success);
                    try
                    {
                        var publisher = new PublisherDataService(backend);
                        Assert.AreEqual("shared", (await publisher.GetAsync<Loadout>(shared)).data.value.hat);
                        // The second read sends the ETag it has; the service answers 304 and the remembered value is returned.
                        var again = await publisher.GetAsync<Loadout>(shared);
                        Assert.IsTrue(again.success, again.error);
                        Assert.AreEqual("shared", again.data.value.hat);
                        Assert.AreEqual(PlayerDataErrors.NotFound, (await publisher.GetAsync<int>(hiddenName)).errorCode, "private. names do not exist for a player");
                        Assert.AreEqual(7, (await server.Publisher.GetAsync<int>(hiddenName)).data.value);
                        // The game server's key reads, and cannot write through the admin route.
                        Assert.AreEqual(PlayerDataErrors.AdminKeyRequired, (await secretAsAdmin.SetPublisherDataAsync(shared, 1)).errorCode);
                        Assert.AreEqual("shared", (await publisher.GetAsync<Loadout>(shared)).data.value.hat);
                    }
                    finally
                    {
                        await admin.DeletePublisherDataAsync(shared);
                        await admin.DeletePublisherDataAsync(hiddenName);
                    }

                    // A stricter policy, a bad one refused with the reason, then back to the default.
                    var strict = new PlayerAccessPolicy { data = new PlayerAccessSection { defaultAccess = PlayerAccess.Read } };
                    var applied = await admin.SetPolicyAsync(strict);
                    Assert.IsTrue(applied.success, applied.error);
                    Assert.IsFalse(applied.data.isDefault);
                    Assert.AreEqual(PlayerDataErrors.ServerOnly, (await data.SetAsync("loadout", new Loadout { hat = "none" })).errorCode);
                    var invalid = await admin.SetPolicyAsync(new PlayerAccessPolicy { data = new PlayerAccessSection { defaultAccess = "owner" } });
                    Assert.AreEqual(PlayerDataErrors.InvalidPolicy, invalid.errorCode);
                    StringAssert.Contains("/data/default", invalid.error);
                    Assert.IsTrue((await admin.ResetPolicyAsync()).data.isDefault);

                    // Who changed what: the policy changes just made, newest first, never the policy itself.
                    var history = await admin.GetConfigLogAsync(limit: 5);
                    Assert.IsTrue(history.success, history.error);
                    Assert.AreEqual("policy", history.data.records[0].area);
                    Assert.AreEqual("reset", history.data.records[0].action);
                    Assert.AreEqual("replaced", history.data.records[1].action);

                    // Stats: the admin key defines them, the server writes them, the player reads the leaderboard
                    // and may write only the stat defined for players.
                    var defined = await admin.SetStatDefinitionsAsync(new StatDefinitions
                    {
                        stats = new[]
                        {
                            new StatDefinition { name = "live.highscore", aggregation = StatAggregation.Max },
                            new StatDefinition { name = "live.level", aggregation = StatAggregation.Set, writes = StatWriter.Player },
                            new StatDefinition { name = "live.coins", aggregation = StatAggregation.Sum, min = 0, max = 100 },
                            new StatDefinition { name = "live.daily", aggregation = StatAggregation.Sum, reset = StatReset.Daily, description = "never written" },
                        }
                    });
                    Assert.IsTrue(defined.success, defined.error);
                    Assert.AreEqual(StatWriter.Server, defined.data.definitions.stats[0].writes, "a stat is the server's unless defined otherwise");
                    statsDefined = true;
                    Assert.AreEqual(PlayerDataErrors.AdminKeyRequired, (await secretAsAdmin.GetStatDefinitionsAsync()).errorCode);

                    IPlayerStatsClient serverStats = server.Stats(signedIn.data.playerId);
                    var scored = await serverStats.UpdateAsync(new[] { new StatUpdate("live.highscore", 1200) });
                    Assert.IsTrue(scored.success, scored.error);
                    Assert.AreEqual(1200, scored.data.stats[0].value);
                    Assert.AreEqual(1200, (await serverStats.UpdateAsync(new[] { new StatUpdate("live.highscore", 900) })).data.stats[0].value, "max keeps the best");

                    var stats = new PlayerStatsService(backend);
                    var board = await stats.GetLeaderboardAsync("live.highscore");
                    Assert.IsTrue(board.success, board.error);
                    Assert.AreEqual("all", board.data.period);
                    Assert.That(board.data.entries, Has.Some.Matches<LeaderboardEntry>(e => e.playerId == signedIn.data.playerId && e.value == 1200 && e.displayName == "Unity"));
                    var me = await stats.GetLeaderboardAroundMeAsync("live.highscore", radius: 1);
                    Assert.IsTrue(me.success, me.error);
                    Assert.AreEqual(1200, me.data.value);
                    Assert.IsNotNull(me.data.rank);
                    var serverBoard = await server.Leaderboards.GetLeaderboardAsync("live.highscore", limit: 100);
                    Assert.IsTrue(serverBoard.success, serverBoard.error);
                    Assert.That(serverBoard.data.entries, Has.Some.Matches<LeaderboardEntry>(e => e.playerId == signedIn.data.playerId));

                    var cheatStat = await stats.UpdateAsync(new[] { new StatUpdate("live.level", 9), new StatUpdate("live.highscore", 999999) });
                    Assert.AreEqual(PlayerDataErrors.ServerOnly, cheatStat.errorCode);
                    Assert.AreEqual(1, cheatStat.errorDetail.index);
                    Assert.AreEqual("live.highscore", cheatStat.errorDetail.name);
                    var ownStat = await stats.UpdateAsync(new[] { new StatUpdate("live.level", 3) });
                    Assert.IsTrue(ownStat.success, ownStat.error);
                    var mine = await stats.GetAsync();
                    Assert.That(mine.data.stats, Has.Some.Matches<PlayerStat>(s => s.name == "live.level" && s.value == 3), "nothing of the refused update was written");
                    Assert.That(mine.data.stats, Has.Some.Matches<PlayerStat>(s => s.name == "live.highscore" && s.value == 1200));
                    Assert.AreEqual(PlayerDataErrors.UnknownStat, (await stats.GetLeaderboardAsync("live.nothing")).errorCode);

                    // Bounds: a sum is held to the total it would store, and the refusal names the stat and its bounds.
                    Assert.IsTrue((await serverStats.UpdateAsync(new[] { new StatUpdate("live.coins", 90) })).success);
                    var overBound = await serverStats.UpdateAsync(new[] { new StatUpdate("live.highscore", 5000), new StatUpdate("live.coins", 20) });
                    Assert.AreEqual(400, overBound.statusCode);
                    Assert.AreEqual(PlayerDataErrors.StatOutOfBounds, overBound.errorCode);
                    Assert.AreEqual(1, overBound.errorDetail.index);
                    Assert.AreEqual("live.coins", overBound.errorDetail.name);
                    Assert.AreEqual(0L, overBound.errorDetail.min);
                    Assert.AreEqual(100L, overBound.errorDetail.max);

                    // The listing: every defined stat, the ones never written included, with when each starts over.
                    var statListing = await stats.GetAsync();
                    Assert.IsTrue(statListing.success, statListing.error);
                    CollectionAssert.AreEqual(new[] { "live.highscore", "live.level", "live.coins", "live.daily" }, statListing.data.stats.Select(s => s.name).ToArray());
                    var coinStat = statListing.data.stats[2];
                    Assert.AreEqual(90L, coinStat.value, "nothing of the refused update was written");
                    Assert.AreEqual(0L, coinStat.min);
                    Assert.AreEqual(100L, coinStat.max);
                    Assert.AreEqual(1200L, statListing.data.stats[0].value, "the refused update's highscore was not written either");
                    var daily = statListing.data.stats[3];
                    Assert.IsNull(daily.value, "a stat the player has no value in is listed with none");
                    Assert.IsNull(daily.updatedAt);
                    Assert.AreEqual(StatReset.Daily, daily.reset);
                    Assert.AreEqual("never written", daily.description);
                    var nextReset = DateTime.Parse(daily.nextResetAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                    Assert.AreEqual(DateTime.UtcNow.Date.AddDays(1), nextReset, "the next 00:00 UTC");
                    Assert.IsNull(statListing.data.stats[0].nextResetAt, "a stat that never resets has none");
                    Assert.AreEqual(PlayerDataErrors.PublicKeyRequired, (await new PlayerStatsService(secretHttp).GetAsync()).errorCode);
                    Assert.AreEqual(PlayerDataErrors.SecretKeyRequired, (await new PlayerServerClient(backend).Leaderboards.GetLeaderboardAsync("live.highscore")).errorCode);
                    Assert.AreEqual("stats", (await admin.GetConfigLogAsync(limit: 1)).data.records[0].area);
                }

                Assert.IsTrue((await asServer.DeleteAsync("server.rank")).data.deleted);
                Assert.IsTrue((await asServer.DeleteAsync("private.flags")).data.deleted);
            }

            // A second way in: this device account gets a username and password, and that sign-in is the same player.
            var links = new PlayerLinksService(website);
            var username = "live_" + Guid.NewGuid().ToString("N").Substring(0, 16);
            var linkedPassword = await links.LinkAsync(SignIn.NewPassword(username, "live-test-password"));
            Assert.IsTrue(linkedPassword.success, linkedPassword.error);
            Assert.AreEqual(2, linkedPassword.data.links.Length);
            var deviceSession = session;
            var byPassword = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
            {
                provider = "username-password",
                credentials = new Dictionary<string, string> { ["username"] = username, ["password"] = "live-test-password", ["mode"] = "login" }
            });
            Assert.IsTrue(byPassword.success, byPassword.error);
            Assert.AreEqual(signedIn.data.playerId, byPassword.data.playerId, "the linked sign-in is the same player");
            session = byPassword.data.sessionToken;
            Assert.AreEqual("crown", (await data.GetAsync<Loadout>("loadout")).data.value.hat);
            session = deviceSession;

            // A copy of the player's data, then the account itself: what the app stores ask a game to offer.
            var account = new PlayerAccountService(backend, () => session = null);
            var export = await account.ExportAsync();
            Assert.IsTrue(export.success, export.error);
            Assert.AreEqual(signedIn.data.playerId, export.data.player.playerId);
            Assert.AreEqual(1, export.data.data.Length);
            Assert.AreEqual("slot1.sav", export.data.files[0].name);
            Assert.IsNotNull(export.data.requests);
            var secondExport = await account.ExportAsync();
            Assert.IsTrue(secondExport.success, secondExport.error);
            Assert.That(secondExport.data.requests, Has.Some.Matches<PlayerPrivacyRequest>(r => r.action == PlayerPrivacyAction.DataExported && r.actor == PlayerPrivacyActor.Player),
                "an export lists the player's earlier export");
            if (statsDefined)
            {
                Assert.That(export.data.stats, Has.Some.Matches<PlayerStatValue>(s => s.name == "live.highscore" && s.value == 1200 && s.period == "all"));
                Assert.AreEqual("Unity", export.data.leaderboardName);
            }

            var deletedAccount = await account.DeleteAsync();
            Assert.IsTrue(deletedAccount.success, deletedAccount.error);
            Assert.IsTrue(deletedAccount.data.account, "the account itself must be gone, not only its data");
            Assert.AreEqual(0, deletedAccount.data.kept);
            Assert.IsNull(session, "signed out once the account is gone");

            // The old session opens nothing any more, at the backend or at the sign-in service.
            session = signedIn.data.sessionToken;
            Assert.AreEqual(401, (await data.ListAsync()).statusCode);
            // Nor does the password that was linked to it: there is no way back into a deleted account.
            session = null;
            var afterDeletion = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
            {
                provider = "username-password",
                credentials = new Dictionary<string, string> { ["username"] = username, ["password"] = "live-test-password", ["mode"] = "login" }
            });
            Assert.AreEqual(401, afterDeletion.statusCode);
            session = signedIn.data.sessionToken;
            Assert.AreEqual(401, (await website.GetAsync<SessionValidationResponse>("/api/lobby/auth")).statusCode);

            // The deletion is on record for this player, without their data or their id.
            var liveAdminKey = Environment.GetEnvironmentVariable("PURR_LIVE_ADMIN_KEY");
            if (!string.IsNullOrWhiteSpace(liveAdminKey))
            {
                var log = await LiveAdmin(backendUrl, liveAdminKey, scope).GetPrivacyLogAsync(signedIn.data.playerId);
                Assert.IsTrue(log.success, log.error);
                Assert.That(log.data.records, Has.Some.Matches<PrivacyLogRecord>(r => r.action == PlayerPrivacyAction.AccountDeleted && r.actor == PlayerPrivacyActor.Player));
                Assert.That(log.data.records, Has.None.Matches<PrivacyLogRecord>(r => r.action == PlayerPrivacyAction.DataExported),
                    "export records go with the account; the deletion record stays");

                if (statsDefined)
                {
                    // The deleted player's stats and leaderboard name went with the account.
                    var server = new PlayerServerClient(backendUrl, secretKey, scope);
                    var left = await server.ExportAsync(signedIn.data.playerId);
                    Assert.IsTrue(left.success, left.error);
                    Assert.IsEmpty(left.data.stats);
                    Assert.IsNull(left.data.leaderboardName);
                    var boardAfter = await server.Leaderboards.GetLeaderboardAsync("live.highscore", limit: 100);
                    Assert.That(boardAfter.data.entries, Has.None.Matches<LeaderboardEntry>(e => e.playerId == signedIn.data.playerId));

                    var reset = await LiveAdmin(backendUrl, liveAdminKey, scope).ResetStatDefinitionsAsync();
                    Assert.IsTrue(reset.success, reset.error);
                    Assert.IsTrue(reset.data.isDefault);
                }
            }
        }

        [Test]
        public async Task AnotherPlayerReadsOnlyWhatWasMadePublic()
        {
            var websiteUrl = Setting("PURR_LIVE_WEBSITE_URL");
            var backendUrl = Setting("PURR_LIVE_BACKEND_URL");
            var publicKey = Setting("PURR_LIVE_PUBLIC_KEY");
            var secretKey = Setting("PURR_LIVE_SECRET_KEY");
            var scope = LiveScope;
            string sessionA = null, sessionB = null;

            var website = new ServiceHttp(() => websiteUrl, () => publicKey, () => scope, () => "default", () => null, () => null);
            var asA = new ServiceHttp(() => backendUrl, () => publicKey, () => scope, () => "default", () => sessionA, () => null) { requireSecureTransport = true };
            var asB = new ServiceHttp(() => backendUrl, () => publicKey, () => scope, () => "default", () => sessionB, () => null) { requireSecureTransport = true };

            async Task<AuthResponse> SignInAsync(string name)
            {
                var result = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
                {
                    provider = "system-uuid",
                    credentials = new Dictionary<string, string> { ["deviceId"] = "unity-live-" + Guid.NewGuid().ToString("N"), ["displayName"] = name }
                });
                Assert.IsTrue(result.success, result.error);
                return result.data;
            }

            var a = await SignInAsync("Alice");
            var b = await SignInAsync("Bob");
            sessionA = a.sessionToken;
            sessionB = b.sessionToken;
            var dataA = new PlayerDataService(asA);
            var filesA = new PlayerFilesService(asA);
            var server = new PlayerServerClient(backendUrl, secretKey, scope);
            try
            {
                // A writes one value for everyone and one for herself, and a public file; her server marks a hidden one public.
                var shown = await dataA.SetAsync("appearance", "crown", new PlayerDataWriteOptions { visibility = PlayerVisibility.Public });
                Assert.IsTrue(shown.success, shown.error);
                Assert.AreEqual(PlayerVisibility.Public, shown.data.visibility);
                var mine = await dataA.SetAsync("settings", 3);
                Assert.AreEqual(PlayerVisibility.Owner, mine.data.visibility);
                // Left out on a later write, the visibility stays.
                Assert.AreEqual(PlayerVisibility.Public, (await dataA.SetAsync("appearance", "crown2")).data.visibility);
                Assert.IsTrue((await server.Data(a.playerId).SetAsync("private.ban", true, new PlayerDataWriteOptions { visibility = PlayerVisibility.Public })).success);
                var emblem = await filesA.UploadAsync("emblem.png", new byte[] { 1, 2, 3 }, "image/png", PlayerVisibility.Public);
                Assert.IsTrue(emblem.success, emblem.error);
                Assert.AreEqual(PlayerVisibility.Public, emblem.data.visibility);
                Assert.IsTrue((await filesA.UploadAsync("save.dat", new byte[] { 9 })).success);
                // A player cannot make a server's name public.
                Assert.AreEqual(PlayerDataErrors.ServerOnly, (await dataA.SetAsync("server.rank", "x", new PlayerDataWriteOptions { visibility = PlayerVisibility.Public })).errorCode);

                // B sees only the public value and file.
                var players = new PlayersService(asB);
                var listed = await players.Data(a.playerId).ListAsync();
                Assert.IsTrue(listed.success, listed.error);
                CollectionAssert.AreEqual(new[] { "appearance" }, listed.data.entries.Select(e => e.key).ToArray());
                Assert.AreEqual("crown2", (await players.Data(a.playerId).GetAsync<string>("appearance")).data.value);
                var missing = await players.Data(a.playerId).GetAsync<int>("never-written");
                Assert.AreEqual(PlayerDataErrors.NotFound, missing.errorCode);
                foreach (var key in new[] { "settings", "private.ban" })
                {
                    var hidden = await players.Data(a.playerId).GetAsync<object>(key);
                    Assert.AreEqual(missing.statusCode, hidden.statusCode, key);
                    Assert.AreEqual(PlayerDataErrors.NotFound, hidden.errorCode, key);
                }
                CollectionAssert.AreEqual(new[] { "emblem.png" }, (await players.Files(a.playerId).ListAsync()).data.files.Select(f => f.name).ToArray());
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, (await players.Files(a.playerId).DownloadAsync("emblem.png")).data);
                Assert.AreEqual(PlayerDataErrors.NotFound, (await players.Files(a.playerId).DownloadAsync("save.dat")).errorCode);

                // Made owner-only again, it is gone for B at once.
                Assert.IsTrue((await dataA.SetAsync("appearance", "crown3", new PlayerDataWriteOptions { visibility = PlayerVisibility.Owner })).success);
                Assert.AreEqual(PlayerDataErrors.NotFound, (await players.Data(a.playerId).GetAsync<string>("appearance")).errorCode);
            }
            finally
            {
                await server.DeleteAllAsync(a.playerId);
                await server.DeleteAllAsync(b.playerId);
            }
        }

        /// <summary>The project's default policy: characters the server creates and the player reads.</summary>
        [Test]
        public async Task TheServerCreatesACharacterAndThePlayerReadsWhatItHolds()
        {
            var websiteUrl = Setting("PURR_LIVE_WEBSITE_URL");
            var backendUrl = Setting("PURR_LIVE_BACKEND_URL");
            var publicKey = Setting("PURR_LIVE_PUBLIC_KEY");
            var secretKey = Setting("PURR_LIVE_SECRET_KEY");
            var scope = LiveScope;
            string session = null;

            var website = new ServiceHttp(() => websiteUrl, () => publicKey, () => scope, () => "default", () => null, () => null);
            var asPlayer = new ServiceHttp(() => backendUrl, () => publicKey, () => scope, () => "default", () => session, () => null) { requireSecureTransport = true };
            var signedIn = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
            {
                provider = "system-uuid",
                credentials = new Dictionary<string, string> { ["deviceId"] = "unity-live-" + Guid.NewGuid().ToString("N"), ["displayName"] = "Cleo" }
            });
            Assert.IsTrue(signedIn.success, signedIn.error);
            session = signedIn.data.sessionToken;
            var playerId = signedIn.data.playerId;
            var player = new PlayerEntitiesService(asPlayer);
            var server = new PlayerServerClient(backendUrl, secretKey, scope);
            try
            {
                // The player's client cannot make one: characters are the server's.
                Assert.AreEqual(PlayerDataErrors.ServerOnly, (await player.CreateAsync(PlayerEntityTypes.Characters, "Mine")).errorCode);
                Assert.AreEqual(PlayerDataErrors.UnknownEntityType, (await player.ListAsync("dragons")).errorCode);

                var created = await server.Entities(playerId).CreateAsync(PlayerEntityTypes.Characters, "Hero");
                Assert.IsTrue(created.success, created.error);
                var hero = created.data;
                Assert.IsTrue(PlayerEntityTypes.IsValidId(hero.id), hero.id);
                Assert.IsTrue((await server.Entities(playerId).Entity(hero).data.SetAsync("server.level", 7)).success);

                var listed = await player.ListAsync(PlayerEntityTypes.Characters);
                Assert.IsTrue(listed.success, listed.error);
                CollectionAssert.AreEqual(new[] { hero.id }, listed.data.entities.Select(e => e.id).ToArray());
                var mine = player.Entity(hero);
                Assert.AreEqual(7, (await mine.data.GetAsync<int>("server.level")).data.value);
                Assert.AreEqual(PlayerDataErrors.ServerOnly, (await mine.data.SetAsync("server.level", 99)).errorCode);
                Assert.IsTrue((await mine.data.SetAsync("loadout", "sword")).success, "the player's own names on it are theirs");
                Assert.AreEqual(PlayerDataErrors.ServerOnly, (await player.RenameAsync(hero.type, hero.id, "Mine")).errorCode);
                Assert.AreEqual(PlayerDataErrors.ServerOnly, (await player.DeleteAsync(hero.type, hero.id)).errorCode);

                var found = await player.LookupAsync(hero.id);
                Assert.IsTrue(found.success, found.error);
                Assert.AreEqual((IdKind.Entity, playerId, "Hero"), (found.data.kind, found.data.playerId, found.data.name));
                Assert.AreEqual(IdKind.Player, (await server.LookupAsync(playerId)).data.kind);

                Assert.IsTrue((await server.Entities(playerId).DeleteAsync(hero.type, hero.id)).data.deleted);
                Assert.AreEqual(PlayerDataErrors.NotFound, (await mine.data.GetAsync<int>("server.level")).errorCode);
            }
            finally
            {
                await server.DeleteAllAsync(playerId);
            }
        }

        /// <summary>
        /// A shop: the server grants gold, the player buys at the price shown, a stale price is refused, a potion is used.
        /// Ignored when the backend has no inventory routes (an older one). The catalog part needs PURR_LIVE_ADMIN_KEY;
        /// the catalog in force before is put back afterwards.
        /// </summary>
        [Test]
        public async Task TheServerGrantsGoldAndThePlayerBuysAtThePriceShown()
        {
            var websiteUrl = Setting("PURR_LIVE_WEBSITE_URL");
            var backendUrl = Setting("PURR_LIVE_BACKEND_URL");
            var publicKey = Setting("PURR_LIVE_PUBLIC_KEY");
            var secretKey = Setting("PURR_LIVE_SECRET_KEY");
            var scope = LiveScope;
            string session = null;

            var website = new ServiceHttp(() => websiteUrl, () => publicKey, () => scope, () => "default", () => null, () => null);
            var asPlayer = new ServiceHttp(() => backendUrl, () => publicKey, () => scope, () => "default", () => session, () => null) { requireSecureTransport = true };
            var signedIn = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
            {
                provider = "system-uuid",
                credentials = new Dictionary<string, string> { ["deviceId"] = "unity-live-" + Guid.NewGuid().ToString("N"), ["displayName"] = "Shopper" }
            });
            Assert.IsTrue(signedIn.success, signedIn.error);
            session = signedIn.data.sessionToken;
            var playerId = signedIn.data.playerId;
            var player = new PlayerInventoryService(asPlayer);
            var server = new PlayerServerClient(backendUrl, secretKey, scope);
            try
            {
                var catalog = await player.GetCatalogAsync();
                if (catalog.statusCode == 404)
                    Assert.Ignore("This backend has no inventory routes (GET /api/catalog is 404): an older backend");
                Assert.IsTrue(catalog.success, catalog.error);

                // Nobody adds to the catalog by writing, a server included.
                var unknown = await server.Inventory(playerId).GrantAsync("never-defined-" + Guid.NewGuid().ToString("N").Substring(0, 8), 1);
                Assert.AreEqual(PlayerDataErrors.UnknownItem, unknown.errorCode);
                Assert.AreEqual(0, (await player.GetAsync()).data.items.Length);

                var adminKey = Environment.GetEnvironmentVariable("PURR_LIVE_ADMIN_KEY");
                if (string.IsNullOrWhiteSpace(adminKey))
                    Assert.Ignore("PURR_LIVE_ADMIN_KEY is not set: the catalog part needs it");
                var admin = LiveAdmin(backendUrl, adminKey, scope);
                var before = await admin.GetItemCatalogAsync();
                Assert.IsTrue(before.success, before.error);
                try
                {
                    var items = new List<ItemDefinition>(before.data.definitions.items.Where(i => i.name != "live.gold" && i.name != "live.potion"))
                    {
                        new ItemDefinition { name = "live.gold", kind = ItemKind.Currency },
                        new ItemDefinition { name = "live.potion", maxStack = 5, price = new Dictionary<string, long> { ["live.gold"] = 50 }, consume = ItemConsumer.Player },
                    };
                    Assert.IsTrue((await admin.SetItemCatalogAsync(new ItemCatalog { items = items.ToArray() })).success);

                    var shop = (await player.GetCatalogAsync()).data;
                    var potion = shop.Find("live.potion");
                    Assert.AreEqual(50L, potion.price["live.gold"]);

                    Assert.AreEqual(PlayerDataErrors.ServerOnly, (await ((IPlayerInventoryClient)player).UpdateAsync(new[] { InventoryOperation.Grant("live.gold", 1) })).errorCode);
                    Assert.AreEqual(PlayerDataErrors.InsufficientItems, (await player.PurchaseAsync(potion, 1)).errorCode);
                    Assert.AreEqual(120L, (await server.Inventory(playerId).GrantAsync("live.gold", 120)).data.CountOf("live.gold"));

                    var stale = await player.PurchaseAsync("live.potion", 1, new Dictionary<string, long> { ["live.gold"] = 40 });
                    Assert.AreEqual(PlayerDataErrors.PriceChanged, stale.errorCode);
                    Assert.AreEqual("live.potion", stale.errorDetail.item);
                    Assert.AreEqual(50L, stale.errorDetail.price["live.gold"]);

                    var bought = await player.PurchaseAsync(potion, 2);
                    Assert.IsTrue(bought.success, bought.error);
                    Assert.AreEqual((2L, 20L), (bought.data.CountOf("live.potion"), bought.data.CountOf("live.gold")));
                    Assert.AreEqual(1L, (await player.ConsumeAsync("live.potion")).data.CountOf("live.potion"));
                    Assert.AreEqual(PlayerDataErrors.StackLimit, (await server.Inventory(playerId).GrantAsync("live.potion", 5)).errorCode);
                }
                finally
                {
                    if (before.data.isDefault) await admin.ResetItemCatalogAsync();
                    else await admin.SetItemCatalogAsync(before.data.definitions);
                }
            }
            finally
            {
                await server.DeleteAllAsync(playerId);
            }
        }

        /// <summary>
        /// Inventory part 2 against a running backend, in this run's own scope: a membership bought twice runs twice as
        /// long and a server revokes it; a bundle bought once, a second time refused by its limit; a rune the server makes
        /// with its own data and later updates; history paged by its cursor; a season that starts a few seconds after the
        /// calendar is set, its battle pass claimed free then premium; and a trade of that rune for gold between two
        /// players, accepted. Ignored when the backend has no part 2 routes (an older one) or no admin key is set.
        /// </summary>
        [Test]
        public async Task MembershipBundleInstancesSeasonPassAndATradeBetweenTwoPlayers()
        {
            var websiteUrl = Setting("PURR_LIVE_WEBSITE_URL");
            var backendUrl = Setting("PURR_LIVE_BACKEND_URL");
            var publicKey = Setting("PURR_LIVE_PUBLIC_KEY");
            var secretKey = Setting("PURR_LIVE_SECRET_KEY");
            var adminKey = Setting("PURR_LIVE_ADMIN_KEY");
            var scope = LiveScope;
            var website = new ServiceHttp(() => websiteUrl, () => publicKey, () => scope, () => "default", () => null, () => null);
            async Task<(string playerId, ServiceHttp http)> SignInAsync(string name)
            {
                var signedIn = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
                {
                    provider = "system-uuid",
                    credentials = new Dictionary<string, string> { ["deviceId"] = "unity-live-" + Guid.NewGuid().ToString("N"), ["displayName"] = name }
                });
                Assert.IsTrue(signedIn.success, signedIn.error);
                var token = signedIn.data.sessionToken;
                return (signedIn.data.playerId, new ServiceHttp(() => backendUrl, () => publicKey, () => scope, () => "default", () => token, () => null) { requireSecureTransport = true });
            }

            var (aliceId, aliceHttp) = await SignInAsync("Alice");
            var (bobId, bobHttp) = await SignInAsync("Bob");
            var server = new PlayerServerClient(backendUrl, secretKey, scope);
            var admin = LiveAdmin(backendUrl, adminKey, scope);
            var alice = new PlayerInventoryService(aliceHttp);
            var bob = new PlayerInventoryService(bobHttp);
            var aliceSeasons = new PlayerSeasonsService(aliceHttp);
            ItemCatalogState catalogBefore = null;
            StatDefinitionsState statsBefore = null;
            try
            {
                if ((await aliceSeasons.GetSeasonsAsync()).statusCode == 404)
                    Assert.Ignore("This backend has no seasons, battle passes or trades (GET /api/seasons is 404): an older backend");

                catalogBefore = (await admin.GetItemCatalogAsync()).data;
                statsBefore = (await admin.GetStatDefinitionsAsync()).data;
                Assert.IsNotNull(catalogBefore);
                Assert.IsNotNull(statsBefore);

                // A season starting in a few seconds (a new one is always ahead of now), so its pass can be claimed in this run.
                var seasonName = "live-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var startsAt = DateTime.UtcNow.AddSeconds(4);
                var calendar = await admin.SetSeasonCalendarAsync(new SeasonCalendar
                {
                    seasons = new[] { new Season { name = seasonName, startsAt = SeasonCalendar.Time(startsAt), endsAt = SeasonCalendar.Time(startsAt.AddDays(1)), description = "live" } }
                });
                Assert.IsTrue(calendar.success, calendar.error);
                Assert.IsTrue((await admin.SetStatDefinitionsAsync(new StatDefinitions
                {
                    stats = new[] { new StatDefinition { name = "live.xp", aggregation = StatAggregation.Sum, reset = StatReset.Season, min = 0 } }
                })).success);
                var catalog = await admin.SetItemCatalogAsync(new ItemCatalog
                {
                    items = new[]
                    {
                        new ItemDefinition { name = "live.gold", kind = ItemKind.Currency, tradable = true },
                        new ItemDefinition { name = "live.gems", kind = ItemKind.Currency },
                        new ItemDefinition { name = "live.membership", duration = 3600, price = new Dictionary<string, long> { ["live.gems"] = 10 } },
                        new ItemDefinition
                        {
                            name = "live.pack", price = new Dictionary<string, long> { ["live.gems"] = 5 }, contents = new Dictionary<string, long> { ["live.gold"] = 50 },
                            purchaseLimit = new PurchaseLimit { count = 1, per = PurchasePeriod.Ever },
                        },
                        new ItemDefinition { name = "live.rune", instanced = true, maxStack = 10, data = new JObject { ["power"] = 1 }, tradable = true },
                        new ItemDefinition { name = "live.pass", price = new Dictionary<string, long> { ["live.gems"] = 1 } },
                        new ItemDefinition { name = "live.retired", price = new Dictionary<string, long> { ["live.gems"] = 1 }, listed = false },
                    },
                    passes = new[]
                    {
                        new PassDefinition
                        {
                            season = seasonName, stat = "live.xp", pass = "live.pass",
                            tiers = new[]
                            {
                                new PassTier { at = 10, free = new Dictionary<string, long> { ["live.gold"] = 5 } },
                                new PassTier { at = 20, premium = new Dictionary<string, long> { ["live.gems"] = 3 } },
                            }
                        }
                    },
                    trading = new TradingSettings { with = TradeWith.Anyone },
                });
                Assert.IsTrue(catalog.success, catalog.error);
                var view = (await admin.GetItemPlayerViewAsync()).data;
                Assert.That(view.leftOut, Has.Some.Matches<ItemLeftOut>(l => l.name == "live.retired" && l.reason == "unlisted"));
                var shop = (await alice.GetCatalogAsync()).data;
                Assert.IsNull(shop.Find("live.retired"), "players never read an unlisted item");
                Assert.IsTrue(shop.trading.isOn);
                Assert.AreEqual(PlayerDataErrors.NotListed, (await alice.PurchaseAsync("live.retired")).errorCode);

                // A membership: bought twice it runs twice as long; a server revokes it.
                Assert.IsTrue((await server.Inventory(aliceId).GrantAsync("live.gems", 100)).success);
                var member = await alice.PurchaseAsync(shop.Find("live.membership"));
                Assert.IsTrue(member.success, member.error);
                var stack = member.data.Find("live.membership");
                Assert.IsTrue(stack.active);
                var firstEnd = stack.expiresAtUtc.Value;
                Assert.That(firstEnd, Is.EqualTo(DateTime.UtcNow.AddHours(1)).Within(TimeSpan.FromMinutes(2)));
                var longer = (await alice.PurchaseAsync(shop.Find("live.membership"))).data.Find("live.membership").expiresAtUtc.Value;
                Assert.That(longer - firstEnd, Is.EqualTo(TimeSpan.FromHours(1)).Within(TimeSpan.FromSeconds(2)), "extended from when it runs out");
                Assert.AreEqual(PlayerDataErrors.NotConsumable, (await server.Inventory(aliceId).ConsumeAsync("live.membership")).errorCode, "a timed item runs out; nobody consumes it");
                Assert.AreEqual(PlayerDataErrors.ServerOnly, (await ((IPlayerInventoryClient)alice).UpdateAsync(new[] { InventoryOperation.Revoke("live.membership") })).errorCode);
                Assert.IsTrue((await server.Inventory(aliceId).RevokeAsync("live.membership")).success);
                Assert.IsNull((await alice.GetAsync()).data.Find("live.membership"), "a timed item that ended is not listed");

                // A bundle, once per player: its contents arrive instead of it; the second purchase is refused whole.
                var pack = await alice.PurchaseAsync(shop.Find("live.pack"));
                Assert.IsTrue(pack.success, pack.error);
                Assert.AreEqual(50L, pack.data.CountOf("live.gold"));
                Assert.AreEqual(0L, pack.data.CountOf("live.pack"), "a bundle is never held");
                var again = await alice.PurchaseAsync(shop.Find("live.pack"));
                Assert.AreEqual(PlayerDataErrors.PurchaseLimit, again.errorCode);
                Assert.AreEqual(("live.pack", (long?)1, PurchasePeriod.Ever), (again.errorDetail.item, again.errorDetail.limit, again.errorDetail.per));
                Assert.AreEqual(75L, (await alice.GetAsync()).data.CountOf("live.gems"), "nothing of the refused purchase was paid");

                // A rune the server makes with its own data, then changes; a player never changes one.
                var made = await server.Inventory(aliceId).GrantAsync("live.rune", 1, new Dictionary<string, object> { ["power"] = 7 });
                Assert.IsTrue(made.success, made.error);
                var rune = made.data.InstancesOf("live.rune").Single();
                Assert.AreEqual((7, 1, false), ((int)rune.data["power"], rune.version, rune.bound));
                Assert.AreEqual(PlayerDataErrors.ServerOnly, (await ((IPlayerInventoryClient)alice).UpdateAsync(new[] { InventoryOperation.Update(rune.id, new { power = 99 }) })).errorCode);
                var stale = await server.Inventory(aliceId).UpdateInstanceAsync(rune.id, new { power = 8 }, ifVersion: 5);
                Assert.AreEqual(PlayerDataErrors.VersionConflict, stale.errorCode);
                var updated = await server.Inventory(aliceId).UpdateInstanceAsync(rune.id, new { power = 8 }, ifVersion: 1);
                Assert.IsTrue(updated.success, updated.error);
                rune = updated.data.InstancesOf("live.rune").Single();
                Assert.AreEqual((8, 2), ((int)rune.data["power"], rune.version));
                var notBobs = await server.Inventory(bobId).ConsumeInstancesAsync("live.rune", new[] { rune.id });
                Assert.AreEqual(PlayerDataErrors.NotFound, notBobs.errorCode, "another player's instance is nobody's to them, a server's change included");
                Assert.AreEqual(rune.id, notBobs.errorDetail.instance);

                // History, newest first, a page at a time.
                var page = await alice.GetHistoryAsync(2);
                Assert.IsTrue(page.success, page.error);
                Assert.AreEqual(2, page.data.entries.Length);
                Assert.AreEqual(InventoryHistoryOp.Update, page.data.entries[0].op);
                Assert.IsNotNull(page.data.next);
                var older = await alice.GetHistoryAsync(100, page.data.next);
                Assert.IsTrue(older.success, older.error);
                Assert.That(older.data.entries, Has.Some.Matches<InventoryHistoryEntry>(e => e.op == InventoryHistoryOp.Bundle && e.@ref == "live.pack"));
                Assert.AreEqual(PlayerDataErrors.InvalidCursor, (await bob.GetHistoryAsync(10, page.data.next)).errorCode, "a cursor opens for its own holder only");

                // The season starts; the server writes progress; the free tier is claimed, the premium one after buying the pass.
                var wait = startsAt - DateTime.UtcNow + TimeSpan.FromSeconds(1);
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                var running = (await aliceSeasons.GetSeasonsAsync()).data;
                Assert.AreEqual(seasonName, running.current?.name, "the season this run set is running");
                Assert.IsTrue((await server.Stats(aliceId).UpdateAsync(new[] { new StatUpdate("live.xp", 25) })).success);
                var pass = (await aliceSeasons.GetPassesAsync()).data.Find(seasonName);
                Assert.AreEqual(((long?)25, false, false), (pass.progress, pass.passHeld, pass.misconfigured));
                CollectionAssert.AreEqual(new[] { 1 }, pass.ClaimableTiers());
                Assert.AreEqual(PlayerDataErrors.PassRequired, (await aliceSeasons.ClaimAsync(seasonName, new[] { 2 })).errorCode);
                var claimed = await aliceSeasons.ClaimAsync(seasonName);
                Assert.IsTrue(claimed.success, claimed.error);
                Assert.AreEqual((1, SeasonTrack.Free), (claimed.data.claimed.Single().tier, claimed.data.claimed.Single().track));
                Assert.IsTrue((await alice.PurchaseAsync(shop.Find("live.pass"))).success);
                var premium = await aliceSeasons.ClaimAsync(seasonName, new[] { 2 });
                Assert.IsTrue(premium.success, premium.error);
                Assert.AreEqual((2, SeasonTrack.Premium), (premium.data.claimed.Single().tier, premium.data.claimed.Single().track));
                Assert.AreEqual(PlayerDataErrors.TierClaimed, (await aliceSeasons.ClaimAsync(seasonName, new[] { 1 })).errorCode);
                var gold = (await alice.GetAsync()).data.CountOf("live.gold");

                // A trade: Alice offers the rune to Bob for 40 gold; he accepts; the rune moves with its id, data and version.
                Assert.IsTrue((await server.Inventory(bobId).GrantAsync("live.gold", 100)).success);
                var aliceTrades = new PlayerTradesService(aliceHttp);
                var bobTrades = new PlayerTradesService(bobHttp);
                Assert.AreEqual(PlayerDataErrors.NotTradable, (await aliceTrades.OfferAsync(bobId, new[] { TradeLine.Items("live.gems", 1) })).errorCode);
                var offer = await aliceTrades.OfferAsync(bobId, new[] { TradeLine.Instance(rune.id) }, new[] { TradeLine.Items("live.gold", 40) });
                Assert.IsTrue(offer.success, offer.error);
                Assert.AreEqual((TradeState.Open, aliceId, bobId), (offer.data.trade.state, offer.data.trade.from, offer.data.trade.to));
                Assert.AreEqual(8, (int)offer.data.trade.give[0].data["power"], "the receiver accepts exactly what they read");
                var incoming = (await bobTrades.GetAsync()).data.incoming;
                Assert.That(incoming, Has.Some.Matches<TradeOffer>(t => t.id == offer.data.trade.id));
                var accepted = await bobTrades.AcceptAsync(offer.data.trade.id);
                Assert.IsTrue(accepted.success, accepted.error);
                Assert.AreEqual(TradeState.Done, accepted.data.trade.state);
                Assert.AreEqual(PlayerDataErrors.TradeClosed, (await bobTrades.AcceptAsync(offer.data.trade.id)).errorCode);
                var bobRune = (await bob.GetAsync()).data.InstancesOf("live.rune").Single();
                Assert.AreEqual((rune.id, 8, 2), (bobRune.id, (int)bobRune.data["power"], bobRune.version));
                Assert.AreEqual(60L, (await bob.GetAsync()).data.CountOf("live.gold"));
                var aliceAfter = (await alice.GetAsync()).data;
                Assert.AreEqual(gold + 40, aliceAfter.CountOf("live.gold"));
                Assert.AreEqual(0, aliceAfter.InstancesOf("live.rune").Length);
                Assert.AreEqual(TradeState.Done, (await server.Trades.GetAsync(offer.data.trade.id)).data.trade.state);

                // An offer cancelled by its sender, one declined by its receiver.
                var gift = await bobTrades.OfferAsync(aliceId, new[] { TradeLine.Items("live.gold", 1) });
                Assert.IsTrue(gift.success, gift.error);
                Assert.AreEqual(TradeState.Declined, (await aliceTrades.DeclineAsync(gift.data.trade.id)).data.trade.state);
                var takenBack = await bobTrades.OfferAsync(aliceId, new[] { TradeLine.Items("live.gold", 1) });
                Assert.AreEqual(TradeState.Cancelled, (await bobTrades.CancelAsync(takenBack.data.trade.id)).data.trade.state);
            }
            finally
            {
                await server.DeleteAllAsync(aliceId);
                await server.DeleteAllAsync(bobId);
                if (catalogBefore != null)
                {
                    if (catalogBefore.isDefault) await admin.ResetItemCatalogAsync();
                    else await admin.SetItemCatalogAsync(catalogBefore.definitions);
                }
                if (statsBefore != null)
                {
                    if (statsBefore.isDefault) await admin.ResetStatDefinitionsAsync();
                    else await admin.SetStatDefinitionsAsync(statsBefore.definitions);
                }
                // The season started, so it stays until its claims close: this run's scope keeps it, nothing else does.
            }
        }

        /// <summary>
        /// The player's purchases, sent again once after the wait a 429 asks for: a player may make
        /// <see cref="PlayerDataLimits.PurchasesPerMinute"/> purchase writes a minute, and the test makes more.
        /// </summary>
        sealed class PacedPurchases : IPlayerPurchasesClient
        {
            readonly IPlayerPurchasesClient _purchases;

            public PacedPurchases(IPlayerPurchasesClient purchases) => _purchases = purchases;

            static async Task<HttpResult<T>> Paced<T>(Func<Task<HttpResult<T>>> send)
            {
                var result = await send();
                if (result.statusCode != 429) return result;
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, result.retryAfterSeconds) + 1));
                return await send();
            }

            public Task<HttpResult<PurchaseOrderResult>> GetAsync(string orderId, System.Threading.CancellationToken cancellationToken = default) => _purchases.GetAsync(orderId, cancellationToken);
            public Task<HttpResult<PurchaseOrderList>> ListAsync(System.Threading.CancellationToken cancellationToken = default) => _purchases.ListAsync(cancellationToken);
            public Task<HttpResult<PaymentOptions>> GetOptionsAsync(string platform = null, System.Threading.CancellationToken cancellationToken = default) => _purchases.GetOptionsAsync(platform, cancellationToken);
            public Task<HttpResult<PurchaseOrderResult>> RedeemAsync(string provider, object receipt, System.Threading.CancellationToken cancellationToken = default) =>
                Paced(() => _purchases.RedeemAsync(provider, receipt, cancellationToken));
            public Task<HttpResult<PurchaseOrderResult>> RedeemAsync(PurchaseReceipt receipt, System.Threading.CancellationToken cancellationToken = default) =>
                Paced(() => _purchases.RedeemAsync(receipt, cancellationToken));
            public Task<HttpResult<CheckoutResult>> CheckoutAsync(string provider, string productId, IReadOnlyDictionary<string, object> fields = null,
                System.Threading.CancellationToken cancellationToken = default) =>
                Paced(() => _purchases.CheckoutAsync(provider, productId, fields, cancellationToken));
            public Task<HttpResult<PurchaseOrderResult>> FinishAsync(string orderId, IReadOnlyDictionary<string, object> fields = null,
                System.Threading.CancellationToken cancellationToken = default) =>
                Paced(() => _purchases.FinishAsync(orderId, fields, cancellationToken));
        }

        /// <summary>
        /// Real money through the test store, in this run's own scope: the products a game is offered, a checkout approved
        /// and granted, one cancelled, a product's limit met so that a paid order waits (paid, its grant refused) and is
        /// refunded by the server, and a granted order refunded with what it granted taken back. Ignored when the backend
        /// takes no payments (no payments key) or has no payment routes, or no admin key is set.
        /// </summary>
        [Test]
        public async Task RealMoneyThroughTheTestStoreGrantsOnceAndARefundTakesItBack()
        {
            var websiteUrl = Setting("PURR_LIVE_WEBSITE_URL");
            var backendUrl = Setting("PURR_LIVE_BACKEND_URL");
            var publicKey = Setting("PURR_LIVE_PUBLIC_KEY");
            var secretKey = Setting("PURR_LIVE_SECRET_KEY");
            var adminKey = Setting("PURR_LIVE_ADMIN_KEY");
            var scope = LiveScope;
            var website = new ServiceHttp(() => websiteUrl, () => publicKey, () => scope, () => "default", () => null, () => null);
            var signedIn = await website.PostAsync<AuthResponse>("/api/lobby/auth", new AuthRequest
            {
                provider = "system-uuid",
                credentials = new Dictionary<string, string> { ["deviceId"] = "unity-live-" + Guid.NewGuid().ToString("N"), ["displayName"] = "Buyer" }
            });
            Assert.IsTrue(signedIn.success, signedIn.error);
            var token = signedIn.data.sessionToken;
            var playerId = signedIn.data.playerId;
            var http = new ServiceHttp(() => backendUrl, () => publicKey, () => scope, () => "default", () => token, () => null) { requireSecureTransport = true };
            var purchases = new PacedPurchases(new PlayerPurchasesService(http));
            var inventory = new PlayerInventoryService(http);
            var server = new PlayerServerClient(backendUrl, secretKey, scope);
            var admin = LiveAdmin(backendUrl, adminKey, scope);
            ItemCatalogState catalogBefore = null;
            try
            {
                var store = await admin.GetPaymentProviderAsync(PaymentProviderIds.Test);
                if (store.statusCode == 404 && store.errorCode != PlayerDataErrors.UnknownProvider)
                    Assert.Ignore("This backend has no payment routes (404): an older backend");
                if (store.errorCode == PlayerDataErrors.PaymentsUnavailable)
                    Assert.Ignore("This backend takes no payments (PURR_BACKEND_PAYMENTS_KEY is not set); npm run demo sets one");
                Assert.IsTrue(store.success, store.error);

                catalogBefore = (await admin.GetItemCatalogAsync()).data;
                Assert.IsNotNull(catalogBefore);
                JObject Test() => new JObject();
                var catalog = await admin.SetItemCatalogAsync(new ItemCatalog
                {
                    items = new[]
                    {
                        new ItemDefinition { name = "live.gems", kind = ItemKind.Currency, maxStack = 1000 },
                        new ItemDefinition { name = "live.gold", kind = ItemKind.Currency },
                    },
                    products = new[]
                    {
                        new ProductDefinition
                        {
                            id = "live.gems_100", title = "100 gems", grants = new Dictionary<string, long> { ["live.gems"] = 100 },
                            prices = new Dictionary<string, long> { ["USD"] = 99, ["EUR"] = 95 }, stores = new Dictionary<string, JObject> { ["test"] = Test() },
                        },
                        new ProductDefinition
                        {
                            id = "live.starter", title = "Starter", description = "Once per player", limit = 1,
                            grants = new Dictionary<string, long> { ["live.gems"] = 10, ["live.gold"] = 500 },
                            prices = new Dictionary<string, long> { ["USD"] = 199 }, stores = new Dictionary<string, JObject> { ["test"] = Test() },
                        },
                    },
                });
                Assert.IsTrue(catalog.success, catalog.error);

                // Switched off, the test store is not offered; switched on, it is, with both products at their prices.
                Assert.IsTrue((await admin.SetPaymentProviderAsync(PaymentProviderIds.Test, false)).success);
                var off = await purchases.GetOptionsAsync(PaymentPlatform.Editor);
                Assert.IsTrue(off.success, off.error);
                Assert.IsNull(off.data.Find(PaymentProviderIds.Test));
                Assert.AreEqual(PlayerDataErrors.ProviderUnavailable, (await purchases.CheckoutAsync(PaymentProviderIds.Test, "live.gems_100")).errorCode);
                Assert.IsTrue((await admin.SetPaymentProviderAsync(PaymentProviderIds.Test, true)).success);
                var options = (await purchases.GetOptionsAsync(PaymentPlatform.Editor)).data;
                var test = options.Find(PaymentProviderIds.Test);
                Assert.IsNotNull(test, "the test store is offered outside production");
                Assert.AreEqual(PaymentFlow.Checkout, test.flow);
                Assert.AreEqual(99L, test.Find("live.gems_100").prices["USD"]);
                Assert.AreEqual(1, test.Find("live.starter").limit);
                Assert.AreEqual("0.99 USD", PaidCurrencyValue.Of(options, "live.gems").Format(100));
                Assert.IsNotNull((await purchases.GetOptionsAsync(PaymentPlatform.Steam)).data.Find(PaymentProviderIds.Test), "offered on every platform");

                // Bought and approved: granted once; finishing again answers the same order.
                var started = await purchases.CheckoutAsync(PaymentProviderIds.Test, "live.gems_100");
                Assert.IsTrue(started.success, started.error);
                Assert.IsTrue(started.data.next.isTest);
                Assert.IsTrue(started.data.order.isPending);
                Assert.IsTrue(started.data.order.sandbox);
                var granted = await purchases.FinishAsync(started.data.order.id, PurchaseFields.TestFinish(true));
                Assert.IsTrue(granted.success, granted.error);
                Assert.IsTrue(granted.data.order.isGranted);
                Assert.AreEqual(("USD", 99L), (granted.data.order.paid.currency, granted.data.order.paid.amount));
                Assert.AreEqual(("live.gems", 100L), (granted.data.order.granted[0].item, granted.data.order.granted[0].amount));
                Assert.IsTrue((await purchases.FinishAsync(started.data.order.id, PurchaseFields.TestFinish(true))).data.order.isGranted);
                Assert.AreEqual(100L, (await inventory.GetAsync()).data.CountOf("live.gems"), "granted once");
                var waited = await new PlayerPurchasesService(http).WaitForOrderAsync(started.data.order.id, TimeSpan.FromSeconds(5));
                Assert.IsTrue(waited.data.order.isGranted, "an order that is not pending answers at once");

                // Cancelled: failed, nothing granted, and it cannot be finished any more.
                var cancelled = await purchases.CheckoutAsync(PaymentProviderIds.Test, "live.gems_100");
                Assert.IsTrue((await purchases.FinishAsync(cancelled.data.order.id, PurchaseFields.TestFinish(false))).data.order.isFailed);
                var closed = await purchases.FinishAsync(cancelled.data.order.id, PurchaseFields.TestFinish(true));
                Assert.AreEqual(PlayerDataErrors.OrderClosed, closed.errorCode);
                Assert.AreEqual(PurchaseOrderState.Failed, closed.errorDetail?.state);
                Assert.AreEqual(PlayerDataErrors.InvalidFinish, (await purchases.FinishAsync((await purchases.CheckoutAsync(PaymentProviderIds.Test, "live.gems_100")).data.order.id)).errorCode);
                Assert.AreEqual(PlayerDataErrors.UnknownProduct, (await purchases.CheckoutAsync(PaymentProviderIds.Test, "live.nothing")).errorCode);
                Assert.AreEqual(100L, (await inventory.GetAsync()).data.CountOf("live.gems"));

                // The starter once. The limit is counted when a checkout starts (backend, 2026-11-20): a second one is
                // never started, so nobody pays for what they could not receive. (A paid order whose grant is refused
                // is kept as paid; the backend's own tests cover that, the test store can no longer reach it.)
                var first = await purchases.CheckoutAsync(PaymentProviderIds.Test, "live.starter");
                Assert.IsTrue((await purchases.FinishAsync(first.data.order.id, PurchaseFields.TestFinish(true))).data.order.isGranted);
                var second = await purchases.CheckoutAsync(PaymentProviderIds.Test, "live.starter");
                Assert.IsFalse(second.success, "a second starter is never started");
                Assert.AreEqual(PlayerDataErrors.ProductLimit, second.errorCode, second.error);
                Assert.AreEqual(500L, (await inventory.GetAsync()).data.CountOf("live.gold"), "the starter's gold arrived once");

                // The server records a refund: what is still held of the grant is taken back, the rest is owed.
                var refunded = await server.Purchases(playerId).RefundAsync(started.data.order.id);
                Assert.IsTrue(refunded.success, refunded.error);
                Assert.IsTrue(refunded.data.order.isRefunded);
                Assert.AreEqual(10L, (await inventory.GetAsync()).data.CountOf("live.gems"), "the 100 gems of the refunded order are taken back; the starter's 10 stay");
                Assert.IsTrue((await server.Purchases(playerId).RefundAsync(started.data.order.id)).data.order.isRefunded, "a refund again answers it as it is");
                Assert.AreEqual(PlayerDataErrors.OrderClosed, (await server.Purchases(playerId).RetryGrantAsync(cancelled.data.order.id)).errorCode);

                // The player's orders, newest first, and the server sees the same ones.
                var mine = (await purchases.ListAsync()).data;
                Assert.That(mine.orders.Length, Is.GreaterThanOrEqualTo(4));
                Assert.IsTrue(mine.Find(started.data.order.id).isRefunded);
                Assert.IsTrue(mine.Find(cancelled.data.order.id).isFailed);
                Assert.AreEqual(mine.orders.Length, (await server.Purchases(playerId).ListAsync()).data.orders.Length);
                Assert.AreEqual(PlayerDataErrors.OrderNotFound, (await purchases.GetAsync("ord_" + new string('z', 22))).errorCode);
                var export = await new PlayerAccountService(http).ExportAsync();
                Assert.IsTrue(export.success, export.error);
                Assert.AreEqual(mine.orders.Length, export.data.orders.Length, "orders are the player's data");
            }
            finally
            {
                await server.DeleteAllAsync(playerId);
                await admin.DeletePaymentProviderAsync(PaymentProviderIds.Test);
                if (catalogBefore != null)
                {
                    if (catalogBefore.isDefault) await admin.ResetItemCatalogAsync();
                    else await admin.SetItemCatalogAsync(catalogBefore.definitions);
                }
            }
        }
    }
}
