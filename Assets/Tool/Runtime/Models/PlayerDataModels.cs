using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PurrNet.Services
{
    // One set of types for player data and files. A player's client, and any trusted
    // server client added later, return these same types: an entry read by a dedicated
    // server can be handed to code written for the player API and the other way round.
    // Do not add a second type with the same shape (or the same name) for another caller.

    /// <summary>One saved value of a player.</summary>
    [Serializable]
    public sealed class PlayerDataEntry<T>
    {
        public string key;
        public T value;
        /// <summary>1 after the first write, +1 after every write. Pass it back to write only if nobody else did.</summary>
        public int version;
        /// <summary>ISO 8601, UTC.</summary>
        public string updatedAt;
        /// <summary>
        /// Who besides the player and the game's servers may read it: one of <see cref="PlayerVisibility"/>. Null for
        /// publisher data and project data, which have none.
        /// </summary>
        public string visibility;
    }

    /// <summary>
    /// Who besides a value's or file's owner (and the game's servers) may read it. Set by whoever writes it; a write
    /// that does not say keeps what is stored. The project's access policy keeps the last word: a name hidden from
    /// players (<c>private.*</c> by default) is never shown to anyone else, whatever its visibility, and a player sets
    /// visibility only on names they may write (<c>server.*</c> is the server's: <see cref="PlayerDataErrors.ServerOnly"/>).
    /// </summary>
    public static class PlayerVisibility
    {
        /// <summary>Only the owner's client and the game's servers read it. The default.</summary>
        public const string Owner = "owner";
        /// <summary>Every signed-in player of the same project and scope reads it too, through <c>PurrServices.players</c>.</summary>
        public const string Public = "public";

        public static bool IsValid(string visibility) => visibility == Owner || visibility == Public;

        /// <summary>The visibility, or an <see cref="ArgumentException"/> naming <paramref name="parameter"/> when it is not one.</summary>
        public static string Require(string visibility, string parameter)
        {
            if (!IsValid(visibility))
                throw new ArgumentException($"A visibility is PlayerVisibility.Owner (\"owner\") or PlayerVisibility.Public (\"public\"); it was {(visibility == null ? "null" : "\"" + visibility + "\"")}", parameter);
            return visibility;
        }
    }

    /// <summary>How a value is written by <see cref="IPlayerDataClient.SetAsync{T}(string, T, PlayerDataWriteOptions, System.Threading.CancellationToken)"/>.</summary>
    public sealed class PlayerDataWriteOptions
    {
        /// <summary>Write only if the stored version is this (0 = only if the key does not exist yet). Null: whatever is there.</summary>
        public int? ifVersion;
        /// <summary>One of <see cref="PlayerVisibility"/>. Null: what is stored stays (<see cref="PlayerVisibility.Owner"/> for a new key).</summary>
        public string visibility;
    }

    /// <summary>Every saved value of a player, ordered by key. Read a value with <c>entry.value.ToObject&lt;T&gt;()</c>.</summary>
    [Serializable]
    public sealed class PlayerDataList
    {
        public PlayerDataEntry<JToken>[] entries;
    }

    /// <summary>
    /// One change of a <see cref="IPlayerDataClient.BatchAsync"/>: made with <see cref="Set{T}(string, T)"/> or
    /// <see cref="Delete(string)"/>, with or without a version to hold it to.
    /// </summary>
    public sealed class PlayerDataOperation
    {
        public const string SetOp = "set";
        public const string DeleteOp = "delete";

        [JsonProperty("op")] public readonly string op;
        [JsonProperty("key")] public readonly string key;
        [JsonProperty("value")] public readonly object value;
        [JsonProperty("ifVersion", NullValueHandling = NullValueHandling.Ignore)] public readonly int? ifVersion;
        /// <summary>A set: one of <see cref="PlayerVisibility"/>, or null to keep what is stored.</summary>
        [JsonProperty("visibility", NullValueHandling = NullValueHandling.Ignore)] public readonly string visibility;

        PlayerDataOperation(string op, string key, object value, int? ifVersion, string visibility = null)
        {
            this.op = op;
            this.key = PlayerDataName.Require(key, nameof(key));
            this.value = value;
            this.ifVersion = ifVersion;
            this.visibility = visibility;
        }

        // A delete carries no value, not even null: the service refuses a field an operation does not take.
        public bool ShouldSerializevalue() => op == SetOp;

        /// <summary>Write a value, replacing whatever is there.</summary>
        public static PlayerDataOperation Set<T>(string key, T value) => new PlayerDataOperation(SetOp, key, value, null);

        /// <summary>Write only if the stored version is <paramref name="ifVersion"/> (0 = only if the key does not exist yet).</summary>
        public static PlayerDataOperation Set<T>(string key, T value, int ifVersion)
        {
            if (ifVersion < 0) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A version is zero (the key must not exist) or greater");
            return new PlayerDataOperation(SetOp, key, value, ifVersion);
        }

        /// <summary>Write a value with <paramref name="options"/>: a version to hold it to, a visibility, or both.</summary>
        public static PlayerDataOperation Set<T>(string key, T value, PlayerDataWriteOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.ifVersion < 0) throw new ArgumentOutOfRangeException(nameof(options), "A version is zero (the key must not exist) or greater");
            var visibility = options.visibility == null ? null : PlayerVisibility.Require(options.visibility, nameof(options));
            return new PlayerDataOperation(SetOp, key, value, options.ifVersion, visibility);
        }

        /// <summary>Delete a value; nothing fails when there is none.</summary>
        public static PlayerDataOperation Delete(string key) => new PlayerDataOperation(DeleteOp, key, null, null);

        /// <summary>Delete only if the stored version is <paramref name="ifVersion"/> (1 or more).</summary>
        public static PlayerDataOperation Delete(string key, int ifVersion)
        {
            if (ifVersion < 1) throw new ArgumentOutOfRangeException(nameof(ifVersion), "A delete's version is 1 or greater: there is nothing to delete at 0");
            return new PlayerDataOperation(DeleteOp, key, null, ifVersion);
        }
    }

    /// <summary>What one operation of a batch did, in the order the operations were sent.</summary>
    [Serializable]
    public sealed class PlayerDataOperationResult
    {
        /// <summary><see cref="PlayerDataOperation.SetOp"/> or <see cref="PlayerDataOperation.DeleteOp"/>.</summary>
        public string op;
        public string key;
        /// <summary>A set: the value stored. Read it with <c>value.ToObject&lt;T&gt;()</c>.</summary>
        public JToken value;
        /// <summary>A set: the new version.</summary>
        public int version;
        /// <summary>A set: ISO 8601, UTC.</summary>
        public string updatedAt;
        /// <summary>A set: one of <see cref="PlayerVisibility"/>, as stored now.</summary>
        public string visibility;
        /// <summary>A delete: false when there was nothing to delete.</summary>
        public bool deleted;
    }

    [Serializable]
    public sealed class PlayerDataBatchResult
    {
        public PlayerDataOperationResult[] results;
    }

    /// <summary>One saved file of a player. The bytes come from <see cref="PlayerFilesService.DownloadAsync"/>.</summary>
    [Serializable]
    public sealed class PlayerFileInfo
    {
        public string name;
        public long size;
        public string contentType;
        /// <summary>SHA-256 of the content, lower-case hex. Compare it to skip a download you already have.</summary>
        public string etag;
        /// <summary>ISO 8601, UTC.</summary>
        public string updatedAt;
        /// <summary>Who besides the player and the game's servers may download it: one of <see cref="PlayerVisibility"/>.</summary>
        public string visibility;
        /// <summary>Only in a <see cref="PlayerDataExport"/>: the service path the bytes are downloaded from.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string download;
    }

    [Serializable]
    public sealed class PlayerFileList
    {
        public PlayerFileInfo[] files;
    }

    /// <summary>The answer to a delete: false when there was nothing to delete.</summary>
    [Serializable]
    public sealed class PlayerDeleteResult
    {
        public bool deleted;
        /// <summary>When an account was deleted: whether there was an account to remove.</summary>
        public bool account;
        /// <summary>
        /// When a player deleted their account: how many items were kept. Zero unless the project's
        /// access policy marks something to keep (see <see cref="PlayerAccessRule.retain"/>).
        /// </summary>
        public int kept;
        /// <summary>
        /// The kept items counted by reason (<see cref="PlayerRetain"/>), for telling the player what
        /// was and was not deleted. Never names them.
        /// </summary>
        public Dictionary<string, int> retained;
    }

    /// <summary>The player an export is about.</summary>
    [Serializable]
    public sealed class PlayerExportProfile
    {
        public string playerId;
        public string displayName;
        public string provider;
        /// <summary>When the player last renamed themselves (ISO 8601, UTC); null when never. In an export only.</summary>
        public string renamedAt;
        /// <summary>The display names the player holds or keeps where names are unique. In an export only; null when none.</summary>
        public NameClaim[] nameClaims;
    }

    /// <summary>
    /// A copy of what is saved for one player: the answer to "what data do you have about me".
    /// Values are raw JSON; read one with <c>entry.value.ToObject&lt;T&gt;()</c>.
    /// </summary>
    [Serializable]
    public sealed class PlayerDataExport
    {
        public string format;
        public int version;
        /// <summary>ISO 8601, UTC.</summary>
        public string exportedAt;
        public string projectId;
        public string scope;
        public PlayerExportProfile player;
        public PlayerDataEntry<JToken>[] data;
        public PlayerFileInfo[] files;
        /// <summary>
        /// The player's earlier deletion and export requests, and each time support looked at their data:
        /// what happened, who asked, when. Never more than that.
        /// </summary>
        public PlayerPrivacyRequest[] requests;
        /// <summary>Every stat value held for the player, every period kept (the current and the previous one).</summary>
        public PlayerStatValue[] stats;
        /// <summary>The name the player is shown under on leaderboards; null when none was ever stored.</summary>
        public string leaderboardName;
        /// <summary>Every stack the player holds, whatever the catalog says of it now (<see cref="InventoryStack.kind"/> is null).</summary>
        public InventoryStack[] inventory;
        /// <summary>Every change of the player's own inventory still kept, newest first.</summary>
        public InventoryHistoryEntry[] inventoryHistory;
        /// <summary>The player's purchases of limited items, counted per period.</summary>
        public PurchaseCount[] purchaseCounts;
        /// <summary>Every battle pass tier the player claimed (<see cref="SeasonTierClaim.season"/> and <see cref="SeasonTierClaim.claimedAt"/> set).</summary>
        public SeasonTierClaim[] seasonClaims;
        /// <summary>Every trade offer the player sent or received that is still kept.</summary>
        public TradeList trades;
        /// <summary>What the player sent in trades today, counted for the daily limits, as the service keeps it.</summary>
        public JToken tradeCounts;
        /// <summary>Every purchase the player made with real money (<see cref="PurchaseOrder"/>), newest first.</summary>
        public PurchaseOrder[] orders;
        /// <summary>
        /// The player's own side of their friends: friends, requests both ways, follows and blocks. Other players'
        /// rows about them (who follows or blocked them) are those players' own and are not in it.
        /// </summary>
        public FriendEntry[] friends;
        /// <summary>
        /// How many of the player's blocks are of accounts deleted since. Kept so that deleting an account and signing
        /// in again under the same id never lifts a block; they name the deleted account by no id, so only the count.
        /// </summary>
        public int keptBlocks;
        /// <summary>The player's friend code (<c>7K3QM-X9PDA</c>); null when they never had one.</summary>
        public string friendCode;
        /// <summary>
        /// What the player's entities hold (<see cref="PlayerEntity"/>), one per entity; null when there are none. A
        /// player's own export lists only entities of types their client may see; a server's lists everything.
        /// </summary>
        public PlayerEntityExport[] entities;
        /// <summary>The unique names the player's entities hold, and old ones kept for them after a rename; null when none.</summary>
        public NameClaim[] entityNames;
        /// <summary>
        /// Events about the player still waiting for a rule's function (the backend's events and rules): kept only until
        /// delivered or given up. Null from a backend without rules.
        /// </summary>
        public PlayerExportEvents events;
        /// <summary>
        /// The player's events in the project's Telemetry (what the game sent with <c>PurrTelemetry.Track</c> under their
        /// ids, and the backend's analytics events), which PurrNet keeps apart: a copy is made in the background, so the
        /// first export usually says <c>preparing</c>; export again a few minutes later for the
        /// <see cref="PlayerTelemetryExport.download"/> link. Null when there is no Telemetry (a standalone backend).
        /// </summary>
        public PlayerTelemetryExport telemetry;
    }

    /// <summary>The Telemetry part of an export: <see cref="PlayerDataExport.telemetry"/>.</summary>
    [Serializable]
    public sealed class PlayerTelemetryExport
    {
        /// <summary>
        /// <c>preparing</c> (being made: export again later), <c>ready</c> (<see cref="download"/> is set), <c>busy</c>
        /// (too many being made for this game right now: try again later) or <c>unavailable</c> (cannot be made now).
        /// </summary>
        public string status;
        /// <summary>ISO 8601, UTC. When this copy was asked for.</summary>
        public string requestedAt;
        /// <summary>ISO 8601, UTC. When it was ready; null until then.</summary>
        public string readyAt;
        /// <summary>ISO 8601, UTC. After this the link stops working; export again for a new copy.</summary>
        public string expiresAt;
        /// <summary>How many events the copy holds.</summary>
        public long events;
        /// <summary>Its size in bytes.</summary>
        public long bytes;
        /// <summary>
        /// A link to the copy (one JSON object per line). Anyone holding it can download the copy until
        /// <see cref="expiresAt"/>: show it to the player, never log it or send it elsewhere.
        /// </summary>
        public string download;
    }

    /// <summary>The events part of an export: <see cref="PlayerDataExport.events"/>.</summary>
    [Serializable]
    public sealed class PlayerExportEvents
    {
        public PendingPlayerEvent[] pending;
    }

    /// <summary>An event about the player waiting for a rule: which rule, what type, and when it was raised. Never its data.</summary>
    [Serializable]
    public sealed class PendingPlayerEvent
    {
        public string rule;
        public string type;
        /// <summary>ISO 8601, UTC.</summary>
        public string at;
    }

    /// <summary>One entity of a player, as an export lists it: what it is and everything it holds.</summary>
    [Serializable]
    public sealed class PlayerEntityExport
    {
        public string entityId;
        /// <summary>
        /// Null, as are <see cref="name"/> and <see cref="createdAt"/>, only in a server's export, for what a deleted
        /// account's entity left behind (kept by a <see cref="PlayerAccessRule.retain"/> rule): there is no entity any more.
        /// </summary>
        public string type;
        public string name;
        /// <summary>ISO 8601, UTC.</summary>
        public string createdAt;
        /// <summary>When the player last renamed it (ISO 8601, UTC), for the rename cooldown; null when never.</summary>
        public string renamedAt;
        public PlayerDataEntry<JToken>[] data;
        /// <summary>Each with <see cref="PlayerFileInfo.download"/> while the entity and its type still exist.</summary>
        public PlayerFileInfo[] files;
        /// <summary>Every stat value held for the entity, every period kept.</summary>
        public PlayerStatValue[] stats;
        /// <summary>Every stack the entity holds, whatever the catalog says of it now (<see cref="InventoryStack.kind"/> is null).</summary>
        public InventoryStack[] inventory;
        /// <summary>Every change of the entity's inventory still kept, newest first.</summary>
        public InventoryHistoryEntry[] inventoryHistory;
        /// <summary>The entity's purchases of limited items, counted per period.</summary>
        public PurchaseCount[] purchaseCounts;
        /// <summary>Every battle pass tier claimed for the entity.</summary>
        public SeasonTierClaim[] seasonClaims;
    }

    /// <summary>
    /// Something a player has under their account, with values, files and stats of its own: a character, a pet, a
    /// save slot. The kinds are the project's choice (<see cref="PlayerEntityType"/>, in the access policy). The same
    /// type whoever reads it: the player, a server, a lookup.
    /// </summary>
    [Serializable]
    public sealed class PlayerEntity
    {
        /// <summary><c>ent_</c> and 22 letters, digits, '_' or '-'. Opaque: the type is not in it.</summary>
        public string id;
        /// <summary>The entity type, e.g. <see cref="PlayerEntityTypes.Characters"/>.</summary>
        public string type;
        /// <summary>1-64 characters of plain text. Show it as plain text, never as rich text: a player may have chosen it.</summary>
        public string name;
        /// <summary>ISO 8601, UTC.</summary>
        public string createdAt;
    }

    /// <summary>A player's entities of one type, oldest first.</summary>
    [Serializable]
    public sealed class PlayerEntityList
    {
        public PlayerEntity[] entities;
    }

    /// <summary>
    /// The entity types there are (<see cref="IPlayerEntitiesClient.ListTypesAsync"/>): for a player's client the
    /// ones not closed to it, for a server every declared one. The access policy's types only, the same for every
    /// player; <see cref="PlayerEntityType.description"/> is never sent here.
    /// </summary>
    [Serializable]
    public sealed class PlayerEntityTypeList
    {
        public PlayerEntityType[] types;
    }

    /// <summary>What an id names (<see cref="PlayerEntitiesService.LookupAsync"/>): one of <see cref="IdKind"/>.</summary>
    [Serializable]
    public sealed class IdLookup
    {
        public string id;
        /// <summary>One of <see cref="IdKind"/>.</summary>
        public string kind;
        /// <summary>An entity: its type. Null for a player.</summary>
        public string type;
        /// <summary>A player: the id itself. An entity: the player it belongs to.</summary>
        public string playerId;
        /// <summary>An entity: its name. Null for a player.</summary>
        public string name;
    }

    /// <summary>What an id names.</summary>
    public static class IdKind
    {
        /// <summary>
        /// A player id, answered from its form alone: it says nothing about whether the id has an account.
        /// </summary>
        public const string Player = "player";
        /// <summary>An entity the caller may see.</summary>
        public const string Entity = "entity";
    }

    /// <summary>Entity types, and the rules for their names and ids, checked before anything is sent.</summary>
    public static class PlayerEntityTypes
    {
        /// <summary>
        /// The one type a project has when its access policy declares none: three per player, created, renamed and
        /// deleted by the game's server only (<see cref="PlayerAccess.Read"/> for the player), not shown to other players.
        /// </summary>
        public const string Characters = "characters";
        /// <summary>The longest entity name.</summary>
        public const int MaxNameLength = 64;

        /// <summary>A type name: 1-32 characters, lower-case letters, digits and '-', starting with a letter.</summary>
        public static bool IsValidType(string type)
        {
            if (string.IsNullOrEmpty(type) || type.Length > 32 || type[0] < 'a' || type[0] > 'z')
                return false;
            foreach (var c in type)
            {
                if ((c < 'a' || c > 'z') && (c < '0' || c > '9') && c != '-')
                    return false;
            }
            return true;
        }

        /// <summary>An entity id: <c>ent_</c> and 22 letters, digits, '_' or '-'.</summary>
        public static bool IsValidId(string entityId) => PlayerDataName.IsRandomId(entityId, "ent_");

        /// <summary>The type, or an <see cref="ArgumentException"/> naming <paramref name="parameter"/>.</summary>
        public static string RequireType(string type, string parameter)
        {
            if (!IsValidType(type))
                throw new ArgumentException("An entity type is 1-32 characters (lower-case letters, digits, '-'), starting with a letter, e.g. \"characters\"", parameter);
            // Every allowed character is safe in a URL path as it is.
            return type;
        }

        /// <summary>The id, or an <see cref="ArgumentException"/> naming <paramref name="parameter"/>.</summary>
        public static string RequireId(string entityId, string parameter)
        {
            if (!IsValidId(entityId))
                throw new ArgumentException("An entity id is the ent_... string PlayerEntity.id holds", parameter);
            return entityId;
        }

        /// <summary>
        /// The name, or an <see cref="ArgumentException"/>: 1-<see cref="MaxNameLength"/> characters with something
        /// visible. The service also removes control and invisible characters and trims it, and answers
        /// <see cref="PlayerDataErrors.InvalidEntityName"/> when nothing is left.
        /// </summary>
        public static string RequireName(string name, string parameter)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
                throw new ArgumentException($"An entity name is 1-{MaxNameLength} characters of plain text", parameter);
            return name;
        }
    }

    /// <summary>
    /// One kind of entity a project declares in its access policy (<see cref="PlayerAccessPolicy.entities"/>). The
    /// backend publishes the format at <c>/api/schema/policy</c>.
    /// </summary>
    [Serializable]
    public sealed class PlayerEntityType
    {
        /// <summary>1-32 characters, lower-case letters, digits and '-', starting with a letter: the path segment of its routes.</summary>
        public string name;
        /// <summary>
        /// What a player's own client may do with the entities themselves, one of <see cref="PlayerAccess"/>:
        /// <see cref="PlayerAccess.Write"/> creates, renames and deletes; <see cref="PlayerAccess.Read"/> lists and
        /// reads (only the game's server manages them); <see cref="PlayerAccess.None"/>: to the client the type does
        /// not exist (<see cref="PlayerDataErrors.UnknownEntityType"/>). What an entity holds follows the data and
        /// files rules, like the player's own.
        /// </summary>
        public string player = PlayerAccess.Read;
        /// <summary>The most of this type one player may have: 1 to <see cref="PlayerDataLimits.MaxEntitiesPerPlayer"/>.</summary>
        public int maxPerPlayer = 3;
        /// <summary>
        /// Whether other signed-in players may look an entity of this type up and read the values and files made
        /// <see cref="PlayerVisibility.Public"/> on it (and see its name on leaderboards).
        /// </summary>
        [JsonProperty("public")]
        public bool isPublic;
        /// <summary>A note for whoever reads the policy next. No effect.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string description;
        /// <summary>See <see cref="PlayerAccessPolicy.otherFields"/>.</summary>
        [JsonExtensionData]
        public Dictionary<string, JToken> otherFields;
    }

    /// <summary>Where the signed-in player stands with another player, from their own side.</summary>
    public static class FriendState
    {
        /// <summary>The player asked; the other has not answered.</summary>
        public const string Outgoing = "outgoing";
        /// <summary>The other asked the player: accept or decline.</summary>
        public const string Incoming = "incoming";
        /// <summary>Both agreed.</summary>
        public const string Friends = "friends";
        /// <summary>The player follows the other, one-way: nothing is on the other's side.</summary>
        public const string Following = "following";
        /// <summary>The player blocked the other. The one blocked is never told.</summary>
        public const string Blocked = "blocked";
    }

    /// <summary>One player on one of the signed-in player's lists.</summary>
    [Serializable]
    public sealed class FriendEntry
    {
        public string playerId;
        /// <summary>
        /// The name the other player is shown under on leaderboards, only when they made themselves known to the player
        /// (a friend, a request received, a follower); null otherwise, and until they have used friends, stats or
        /// leaderboards. Show it as plain text, never as rich text: another player chose it.
        /// </summary>
        public string displayName;
        /// <summary>One of <see cref="FriendState"/>.</summary>
        public string state;
        /// <summary>When it reached this state; ISO 8601, UTC.</summary>
        public string since;
        /// <summary>
        /// Only on a waiting request that took the place of the player's own follow of the other: when that follow
        /// began. Taken back or declined, the request turns back into the follow. Null otherwise.
        /// </summary>
        public string followingSince;
    }

    /// <summary>
    /// One of the player's lists. Only the array of the list asked for is set: <see cref="friends"/> (friends and
    /// requests both ways), <see cref="following"/> or <see cref="blocked"/>.
    /// </summary>
    [Serializable]
    public sealed class FriendList
    {
        public FriendEntry[] friends;
        public FriendEntry[] following;
        public FriendEntry[] blocked;
    }

    /// <summary>What a request, an accept, a follow or a block left: the player's own row about the other.</summary>
    [Serializable]
    public sealed class FriendChange
    {
        public FriendEntry friend;
    }

    /// <summary>Whether a removal (unfriend, decline, unfollow, removing a follower, unblock) found something to remove.</summary>
    [Serializable]
    public sealed class FriendRemoval
    {
        public bool removed;
    }

    /// <summary>The signed-in player's friend code, as players see it (<c>7K3QM-X9PDA</c>).</summary>
    [Serializable]
    public sealed class FriendCode
    {
        public string code;
    }

    /// <summary>Who holds a friend code: pass <see cref="playerId"/> to a friend call.</summary>
    [Serializable]
    public sealed class FriendCodeHolder
    {
        public string playerId;
        /// <summary>The name they are shown under on leaderboards; null when not known yet. Plain text, never rich text.</summary>
        public string displayName;
    }

    /// <summary>The checks and query strings of the name routes, one place for the player's and the server's.</summary>
    internal static class NameQuery
    {
        /// <summary>A display name or an entity's name: 1-64 characters, not only spaces (the service's own bound).</summary>
        public static string Require(string name, string parameter)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 64)
                throw new ArgumentException("A name is 1-64 characters", parameter);
            return name;
        }

        /// <summary><c>?name=..[&amp;type=..]</c>, each value escaped; <paramref name="entityType"/> null for a display name.</summary>
        public static string Of(string name, string entityType, string parameter)
        {
            var query = "?name=" + Uri.EscapeDataString(Require(name, parameter));
            if (entityType != null) query += "&type=" + PlayerEntityTypes.RequireType(entityType, nameof(entityType));
            return query;
        }
    }

    /// <summary>Whether a name is free for the signed-in player now: never who holds it.</summary>
    [Serializable]
    public sealed class NameCheck
    {
        /// <summary>The name as the service would keep it (control characters removed, trimmed).</summary>
        public string name;
        /// <summary>False when names there may repeat: then every name is <see cref="available"/>.</summary>
        public bool unique;
        /// <summary>
        /// True when a rename to it would not be <see cref="PlayerDataErrors.NameTaken"/> now: nobody holds it, or the
        /// player does (their own name, or one kept for them after a rename). Someone may still take it first.
        /// </summary>
        public bool available;
    }

    /// <summary>A player and their display name: one found by name, or one a server renamed.</summary>
    [Serializable]
    public sealed class NamedPlayer
    {
        public string playerId;
        /// <summary>Plain text, never rich text: a player chose it.</summary>
        public string displayName;
    }

    /// <summary>Who holds a name, for a studio's moderation (secret key).</summary>
    [Serializable]
    public sealed class NameHolding
    {
        /// <summary><c>players</c>, <c>type:&lt;entity type&gt;</c> or <c>group:&lt;name group&gt;</c>.</summary>
        public string pool;
        /// <summary>Null when nobody holds it (or names there may repeat).</summary>
        public NameHolder holder;
    }

    [Serializable]
    public sealed class NameHolder
    {
        public string playerId;
        /// <summary>The entity whose name it is; null for the player's own display name.</summary>
        public string entityId;
        /// <summary>
        /// Set when it is an old name kept for the player after a rename, until then (ISO 8601, UTC): only such a name is
        /// freed by <see cref="PlayerServerClient.ReleaseNameAsync"/>. Null: the holder goes by it now.
        /// </summary>
        public string reservedUntil;
    }

    /// <summary>A kept name freed by a studio: <see cref="released"/> is always true on success.</summary>
    [Serializable]
    public sealed class NameRelease
    {
        public string pool;
        public bool released;
    }

    /// <summary>A unique name a player or their entity holds or keeps, as an export lists it.</summary>
    [Serializable]
    public sealed class NameClaim
    {
        public string pool;
        /// <summary>The name as it is compared (lower case, look-alike forms folded), not as shown.</summary>
        public string key;
        public string entityId;
        /// <summary>ISO 8601, UTC.</summary>
        public string claimedAt;
        /// <summary>Set for an old name kept for the player after a rename, until then; null for the name in use.</summary>
        public string reservedUntil;
    }

    /// <summary>Someone who follows the signed-in player.</summary>
    [Serializable]
    public sealed class FollowerEntry
    {
        public string playerId;
        public string displayName;
        /// <summary>When they started following; ISO 8601, UTC.</summary>
        public string since;
    }

    /// <summary>A page of followers, ordered by player id.</summary>
    [Serializable]
    public sealed class FollowerPage
    {
        public FollowerEntry[] followers;
        /// <summary>Pass as <c>after</c> for the next page; null when this is the last one.</summary>
        public string next;
    }

    /// <summary>How friends work in a project (the <c>friends</c> section of its access policy).</summary>
    public static class FriendsMode
    {
        /// <summary>Two-way: a request, then an answer. The default.</summary>
        public const string Mutual = "mutual";
        /// <summary>One-way: follow anyone at once; nothing reaches them.</summary>
        public const string Follow = "follow";
        /// <summary>Players can do either.</summary>
        public const string Both = "both";
    }

    /// <summary>
    /// The friends section of an access policy: <see cref="mode"/> (one of <see cref="FriendsMode"/>) and what a
    /// player's own client may do with their friends (<see cref="player"/>, one of <see cref="PlayerAccess"/>:
    /// "read" lets only the game's server change them, "none" lets only the server see them).
    /// </summary>
    [Serializable]
    public sealed class PlayerFriendsSettings
    {
        public string mode = FriendsMode.Mutual;
        public string player = PlayerAccess.Write;
        /// <summary>See <see cref="PlayerAccessPolicy.otherFields"/>.</summary>
        [JsonExtensionData]
        public Dictionary<string, JToken> otherFields;
    }

    /// <summary>
    /// One change of a <see cref="IPlayerStatsClient.UpdateAsync"/>: the stat and the value to apply with the stat's
    /// aggregation (replace, keep the higher, keep the lower, or add). Checked when it is made.
    /// </summary>
    public sealed class StatUpdate
    {
        [JsonProperty("name")] public readonly string name;
        [JsonProperty("value")] public readonly long value;

        public StatUpdate(string name, long value)
        {
            this.name = PlayerDataName.Require(name, nameof(name));
            if (value < -PlayerDataLimits.MaxStatValue || value > PlayerDataLimits.MaxStatValue)
                throw new ArgumentException($"A stat value is a whole number from -{PlayerDataLimits.MaxStatValue} to {PlayerDataLimits.MaxStatValue} (max {PlayerDataLimits.MaxStatValue}); it was {value}", nameof(value));
            this.value = value;
        }
    }

    /// <summary>
    /// One stat of a player: the value in the current period (null while they have none) and the stat's definition,
    /// so a game can show a stat its player never wrote and when it starts over. What
    /// <see cref="IPlayerStatsClient.GetAsync"/> lists for every defined stat, and what a write answers for each
    /// stat it wrote.
    /// </summary>
    [Serializable]
    public sealed class PlayerStat
    {
        public string name;
        /// <summary>Null while the player has no value in the current period.</summary>
        public long? value;
        /// <summary>The current period: <c>all</c> (never resets), <c>2026-11-17</c> (daily), <c>2026-W47</c> (weekly, ISO) or <c>2026-11</c> (monthly). UTC.</summary>
        public string period;
        /// <summary>ISO 8601, UTC: when the value last changed; null with no value. Equal values rank by it, earliest first.</summary>
        public string updatedAt;
        /// <summary>One of <see cref="StatAggregation"/>.</summary>
        public string aggregation;
        /// <summary>One of <see cref="StatOrder"/>.</summary>
        public string order;
        /// <summary>One of <see cref="StatReset"/>.</summary>
        public string reset;
        /// <summary>One of <see cref="StatWriter"/>.</summary>
        public string writes;
        /// <summary>The lowest value the stat may hold; null when it has no bound but <see cref="PlayerDataLimits.MaxStatValue"/>.</summary>
        public long? min;
        /// <summary>The highest value the stat may hold; null when it has no bound but <see cref="PlayerDataLimits.MaxStatValue"/>.</summary>
        public long? max;
        /// <summary>The most one write may move the value, up or down; null when there is no such limit. See <see cref="StatDefinition.maxChange"/>.</summary>
        public long? maxChange;
        /// <summary>The entity type the stat is kept per (see <see cref="StatDefinition.entity"/>); null for a stat kept per player.</summary>
        public string entity;
        /// <summary>The note the stat was defined with; null when none.</summary>
        public string description;
        /// <summary>ISO 8601, UTC: when the current period ends and the value starts over; null for a stat that never resets.</summary>
        public string nextResetAt;
    }

    /// <summary>One stat value held for a player in one period, as an export lists it (every period kept).</summary>
    [Serializable]
    public sealed class PlayerStatValue
    {
        public string name;
        public long value;
        /// <summary>See <see cref="PlayerStat.period"/>.</summary>
        public string period;
        /// <summary>ISO 8601, UTC: when the value last changed.</summary>
        public string updatedAt;
    }

    [Serializable]
    public sealed class PlayerStatList
    {
        public PlayerStat[] stats;
    }

    /// <summary>
    /// One row of a leaderboard: nothing else of the player is ever shown. On a board of entities
    /// (<see cref="LeaderboardPage.entity"/> set) the row is an entity: <see cref="entityId"/>, <see cref="type"/> and
    /// <see cref="name"/> are set, and <see cref="playerId"/> and <see cref="displayName"/> are its player's.
    /// </summary>
    [Serializable]
    public sealed class LeaderboardEntry
    {
        /// <summary>1 is first.</summary>
        public int rank;
        public string playerId;
        /// <summary>The name the player had when they last used stats or leaderboards; null when never known.</summary>
        public string displayName;
        public long value;
        /// <summary>A board of entities: the entity ranked. Null on a board of players.</summary>
        public string entityId;
        /// <summary>A board of entities: the entity's type. Null on a board of players.</summary>
        public string type;
        /// <summary>
        /// A board of entities: the entity's name, shown to a server always and to players only when the type is
        /// public (<see cref="PlayerEntityType.isPublic"/>); null otherwise, and on a board of players. Plain text.
        /// </summary>
        public string name;
    }

    [Serializable]
    public sealed class LeaderboardPage
    {
        public string name;
        /// <summary>The period ranked (see <see cref="PlayerStat.period"/>).</summary>
        public string period;
        /// <summary>The entity type this board ranks (see <see cref="StatDefinition.entity"/>); null for a board of players.</summary>
        public string entity;
        public LeaderboardEntry[] entries;
        /// <summary>The offset of the next page; null when this is the last one.</summary>
        public int? next;
    }

    /// <summary>The signed-in player's place on a leaderboard, and the entries around it.</summary>
    [Serializable]
    public sealed class LeaderboardAroundMe
    {
        public string name;
        public string period;
        /// <summary>
        /// Null while the player has no value in this period, and when they rank below <see cref="beyond"/>
        /// (then <see cref="value"/> is set).
        /// </summary>
        public int? rank;
        public long? value;
        /// <summary>
        /// Set only when the player has a value but ranks deeper than the deepest rank "around me" counts
        /// (<see cref="PlayerDataLimits.MaxLeaderboardRank"/>): show it as "10001+". Null otherwise.
        /// </summary>
        public int? beyond;
        /// <summary>The player's own entry and those above and below it; empty while they have no value or rank.</summary>
        public LeaderboardEntry[] entries;
    }

    /// <summary>How a write changes a stat.</summary>
    public static class StatAggregation
    {
        /// <summary>The value written replaces the stored one.</summary>
        public const string Set = "set";
        /// <summary>Kept only when higher (a best score).</summary>
        public const string Max = "max";
        /// <summary>Kept only when lower (a best time).</summary>
        public const string Min = "min";
        /// <summary>Added to the stored one (kills, games played).</summary>
        public const string Sum = "sum";
    }

    /// <summary>Which end of a leaderboard ranks first.</summary>
    public static class StatOrder
    {
        public const string Desc = "desc";
        public const string Asc = "asc";
    }

    /// <summary>When every player's value of a stat starts over, in UTC.</summary>
    public static class StatReset
    {
        public const string Never = "never";
        public const string Daily = "daily";
        /// <summary>Monday 00:00 UTC (ISO weeks).</summary>
        public const string Weekly = "weekly";
        public const string Monthly = "monthly";
        /// <summary>
        /// Each season of the project's calendar (<see cref="SeasonCalendar"/>): a ranked board, or a battle pass's
        /// progress. The period is <c>season:&lt;name&gt;@&lt;startsAt&gt;</c>; written while no season runs is
        /// <see cref="PlayerDataErrors.NoSeason"/>.
        /// </summary>
        public const string Season = "season";
    }

    /// <summary>Who may write a stat.</summary>
    public static class StatWriter
    {
        /// <summary>Only the game's server (secret key).</summary>
        public const string Server = "server";
        /// <summary>The player's own client too. Anything a client sends can be made up: such a stat can be cheated.</summary>
        public const string Player = "player";
    }

    /// <summary>One stat of a project. The backend publishes the format at <c>/api/schema/stats</c>.</summary>
    [Serializable]
    public sealed class StatDefinition
    {
        public string name;
        /// <summary>One of <see cref="StatAggregation"/>.</summary>
        public string aggregation;
        /// <summary>One of <see cref="StatOrder"/>.</summary>
        public string order = StatOrder.Desc;
        /// <summary>One of <see cref="StatReset"/>.</summary>
        public string reset = StatReset.Never;
        /// <summary>One of <see cref="StatWriter"/>. A stat players write can be cheated: never one with prizes.</summary>
        public string writes = StatWriter.Server;
        /// <summary>
        /// The lowest value the stat may hold, or null for none. A write that would store less is refused,
        /// <see cref="PlayerDataErrors.StatOutOfBounds"/>: for <see cref="StatAggregation.Sum"/> the new total, for
        /// the others the value sent. Changing it does not change values already stored.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? min;
        /// <summary>The highest value the stat may hold, or null for none; at least <see cref="min"/>. See <see cref="min"/>.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? max;
        /// <summary>
        /// The most one write may move the stored value, up or down, or null for no limit: 1 to
        /// <see cref="PlayerDataLimits.MaxStatValue"/>. A write that would move it further is refused,
        /// <see cref="PlayerDataErrors.StatChangeTooLarge"/>, for the game's server too. Nothing stored counts as 0:
        /// a sum moves by the value sent, a set by the difference, a max or min by how far a new best moves it.
        /// It caps one write, not a minute: a modified client can still send as many writes as its rate limit allows.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? maxChange;
        /// <summary>
        /// Null: the stat is kept per player. An entity type the access policy declares (e.g.
        /// <see cref="PlayerEntityTypes.Characters"/>): kept per entity of that type, written through the entity's
        /// stats (<see cref="PlayerEntityHandle.stats"/>), and its leaderboard ranks those entities. Changing it removes
        /// the stat's values. A stat of a type closed to players' clients (or not declared) exists for a server only.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string entity;
        /// <summary>A note for whoever reads the definitions next. No effect.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string description;
    }

    /// <summary>
    /// Every stat of one project and scope. Removing a stat deletes every value held for it, and so does
    /// changing its <see cref="StatDefinition.reset"/>.
    /// </summary>
    [Serializable]
    public sealed class StatDefinitions
    {
        public int version = 1;
        public StatDefinition[] stats = Array.Empty<StatDefinition>();
    }

    /// <summary>The stat definitions in force, and whether none were ever set.</summary>
    [Serializable]
    public sealed class StatDefinitionsState
    {
        public StatDefinitions definitions;
        public bool isDefault;
    }

    /// <summary>What an item of the catalog is.</summary>
    public static class ItemKind
    {
        /// <summary>Something held, like a sword or a potion.</summary>
        public const string Item = "item";
        /// <summary>Something items are paid with, like gold or gems. Only a currency can be named in a price.</summary>
        public const string Currency = "currency";

        public static bool IsValid(string kind) => kind == Item || kind == Currency;
    }

    /// <summary>Who may take an item away (consume it).</summary>
    public static class ItemConsumer
    {
        /// <summary>Only the game's server (secret key).</summary>
        public const string Server = "server";
        /// <summary>
        /// The player's own client too. Anything a client sends can be made up: let players consume only what it does
        /// not matter if they waste.
        /// </summary>
        public const string Player = "player";

        public static bool IsValid(string consume) => consume == Server || consume == Player;
    }

    /// <summary>
    /// One item of a project's catalog: an item (a sword, a potion) or a currency (gold, gems). The same type in the
    /// catalog players read (<see cref="IItemCatalogClient.GetCatalogAsync"/>, every field filled in) and in the
    /// definitions the admin key sets (<c>BackendAdminClient.SetItemCatalogAsync</c>, where a field left null takes
    /// the service's default). The backend publishes the format at <c>/api/schema/items</c>.
    /// </summary>
    [Serializable]
    public sealed class ItemDefinition
    {
        /// <summary>How games refer to it: the naming rule of keys (<see cref="PlayerDataName"/>).</summary>
        public string name;
        /// <summary>One of <see cref="ItemKind"/>.</summary>
        public string kind = ItemKind.Item;
        /// <summary>
        /// The most of it one holder may have: 1 to <see cref="PlayerDataLimits.MaxItemCount"/>. Null when defining:
        /// 1 for an item, <see cref="PlayerDataLimits.MaxItemCount"/> for a currency. Lowering it cuts nothing already
        /// held; it holds from the next change that adds to the stack.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? maxStack;
        /// <summary>
        /// What one costs, as <c>{ currency: amount }</c>: 1 to <see cref="PlayerDataLimits.MaxPriceCurrencies"/>
        /// currencies of the catalog kept at the same level as the item. Null: it is not for sale, only ever granted.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, long> price;
        /// <summary>One of <see cref="ItemConsumer"/>.</summary>
        public string consume = ItemConsumer.Server;
        /// <summary>
        /// Null: kept per player, in the player's inventory. An entity type the access policy declares (e.g.
        /// <see cref="PlayerEntityTypes.Characters"/>): kept per entity of that type, in the entity's inventory
        /// (<see cref="PlayerEntityHandle.inventory"/>). Changing it deletes every stack held of the item.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string entity;
        /// <summary>A note of at most <see cref="PlayerDataLimits.MaxItemDescriptionLength"/> characters. Every player sees it.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string description;
        /// <summary>
        /// A timed item (a membership, a boost): seconds, <see cref="PlayerDataLimits.MinItemDuration"/> to
        /// <see cref="PlayerDataLimits.MaxItemDuration"/>. Each one granted or bought extends it by this much from when
        /// it runs out (or from now); the stack reads <see cref="InventoryStack.active"/> and
        /// <see cref="InventoryStack.expiresAt"/>. Never consumed: it runs out, or a server revokes it. Null: not timed.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? duration;
        /// <summary>
        /// A bundle (a starter pack): <c>{ item: amount }</c>, 1 to <see cref="PlayerDataLimits.MaxGrantEntries"/> items
        /// of the catalog, granted instead of the bundle itself (which is never held). Null: not a bundle.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, long> contents;
        /// <summary>
        /// What consuming one grants, in the same step (a chest, a bond): <c>{ item: amount }</c>, as
        /// <see cref="contents"/>. Who may consume it is still <see cref="consume"/>.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, long> consumeGrants;
        /// <summary>
        /// How many one holder may buy per UTC period (<see cref="PlayerDataErrors.PurchaseLimit"/> past it). Only on an
        /// item with a <see cref="price"/>. Null: no limit.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public PurchaseLimit purchaseLimit;
        /// <summary>
        /// Each unit held is an instance with its own id and <see cref="InventoryInstance.data"/> (gear with its own
        /// stats), listed under the stack (<see cref="InventoryStack.instances"/>). Consumed by id only.
        /// </summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool instanced;
        /// <summary>
        /// The data a new instance starts with: a JSON object of at most
        /// <see cref="PlayerDataLimits.MaxInstanceDataBytes"/> bytes. Only on an <see cref="instanced"/> item. Every
        /// player sees it.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public JObject data;
        /// <summary>Players may trade it with each other, by the catalog's <see cref="ItemCatalog.trading"/> settings.</summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool tradable;
        /// <summary>
        /// False: left out of the catalog players read and bought by nobody (<see cref="PlayerDataErrors.NotListed"/>),
        /// still held, granted, consumed and traded. Its holders find it on their stack
        /// (<see cref="InventoryStack.definition"/>).
        /// </summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        [System.ComponentModel.DefaultValue(true)]
        public bool listed = true;
        /// <summary>
        /// A currency players buy with real money (a <see cref="ProductDefinition"/> grants it). A shop shows what an item
        /// priced in it is worth in real money next to its price, as the EU consumer authorities' principles on in-game
        /// virtual currencies ask (<see cref="PaidCurrencyValue"/>). Only on a currency; nothing is enforced by it.
        /// </summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool paid;

        /// <summary>Whether it has a price: a player's client, or the game's server, can buy it.</summary>
        [JsonIgnore] public bool isForSale => price != null && price.Count > 0;
        /// <summary>Whether it is a timed item (<see cref="duration"/>).</summary>
        [JsonIgnore] public bool isTimed => duration != null;
        /// <summary>Whether it is a bundle (<see cref="contents"/>): never held, its contents are.</summary>
        [JsonIgnore] public bool isBundle => contents != null && contents.Count > 0;
        /// <summary>Whether the player's own client may consume it (<see cref="ItemConsumer.Player"/>).</summary>
        [JsonIgnore] public bool playerConsumes => consume == ItemConsumer.Player;
        /// <summary>Whether it is a currency (<see cref="ItemKind.Currency"/>).</summary>
        [JsonIgnore] public bool isCurrency => kind == ItemKind.Currency;
    }

    /// <summary>
    /// A project's item catalog for one scope. What players read (<see cref="IItemCatalogClient.GetCatalogAsync"/>:
    /// prices included, without the items of an entity type closed to players) and what the admin key sets. Removing an
    /// item, or changing its <see cref="ItemDefinition.entity"/>, deletes every stack held of it.
    /// </summary>
    [Serializable]
    public sealed class ItemCatalog
    {
        public int version = 1;
        public ItemDefinition[] items = Array.Empty<ItemDefinition>();
        /// <summary>
        /// The battle passes, one per season per level (<see cref="PassDefinition"/>). Null in the catalog players read
        /// (they read their passes with <see cref="IBattlePassClient.GetPassesAsync"/>) and when none are defined.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public PassDefinition[] passes;
        /// <summary>
        /// How players trade with each other. Players read every setting, the defaults filled in; null when setting the
        /// catalog: nobody trades (<see cref="TradeWith.None"/>).
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public TradingSettings trading;
        /// <summary>
        /// What real money buys, sold through payment providers (at most <see cref="PlayerDataLimits.MaxProducts"/>). Set
        /// with the admin key; a game reads what it can sell with <see cref="IPlayerPurchasesClient.GetOptionsAsync"/>.
        /// Null in the catalog players read and when none are defined.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public ProductDefinition[] products;

        /// <summary>The item named <paramref name="name"/>, or null when the catalog has none.</summary>
        public ItemDefinition Find(string name)
        {
            if (items == null) return null;
            foreach (var item in items)
                if (item != null && item.name == name) return item;
            return null;
        }
    }

    /// <summary>How many of an item one holder may buy, per UTC period (<see cref="ItemDefinition.purchaseLimit"/>).</summary>
    [Serializable]
    public sealed class PurchaseLimit
    {
        /// <summary>1 to <see cref="PlayerDataLimits.MaxPurchaseLimit"/>.</summary>
        public int count;
        /// <summary>One of <see cref="PurchasePeriod"/>.</summary>
        public string per = PurchasePeriod.Ever;
    }

    /// <summary>The periods a purchase limit counts in, in UTC, as stats count them.</summary>
    public static class PurchasePeriod
    {
        public const string Ever = "ever";
        public const string Daily = "daily";
        /// <summary>An ISO week, from Monday.</summary>
        public const string Weekly = "weekly";
        /// <summary>A calendar month.</summary>
        public const string Monthly = "monthly";

        public static bool IsValid(string per) => per == Ever || per == Daily || per == Weekly || per == Monthly;
    }

    /// <summary>
    /// A battle pass for one season of the calendar, in the item catalog: a holder's value of <see cref="stat"/> in
    /// that season unlocks tiers; holders of the <see cref="pass"/> item get the premium rewards too.
    /// </summary>
    [Serializable]
    public sealed class PassDefinition
    {
        /// <summary>A season of the calendar (<see cref="Season.name"/>).</summary>
        public string season;
        /// <summary>
        /// The progress: a stat with <see cref="StatReset.Season"/>, <see cref="StatWriter.Server"/>, aggregation
        /// sum or max, kept at the pass item's level.
        /// </summary>
        public string stat;
        /// <summary>The pass item, whose holders get the premium rewards: bought or granted only while the season runs.</summary>
        public string pass;
        /// <summary>1 to <see cref="PlayerDataLimits.MaxPassTiers"/>, <see cref="PassTier.at"/> strictly increasing.</summary>
        public PassTier[] tiers = Array.Empty<PassTier>();
    }

    /// <summary>One tier of a battle pass, as the catalog defines it.</summary>
    [Serializable]
    public sealed class PassTier
    {
        /// <summary>The progress that unlocks it.</summary>
        public long at;
        /// <summary>For every holder who unlocked it, <c>{ item: amount }</c>; null: none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, long> free;
        /// <summary>For a holder of the pass, <c>{ item: amount }</c>; null: none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, long> premium;
    }

    /// <summary>Who may trade with whom (<see cref="TradingSettings.with"/>).</summary>
    public static class TradeWith
    {
        /// <summary>Nobody trades.</summary>
        public const string None = "none";
        /// <summary>Only two friends.</summary>
        public const string Friends = "friends";
        /// <summary>Any two players of the project and scope who did not block each other.</summary>
        public const string Anyone = "anyone";

        public static bool IsValid(string with) => with == None || with == Friends || with == Anyone;
    }

    /// <summary>
    /// How players trade in a game: the catalog's <c>trading</c> object. Players read every setting, the defaults
    /// filled in. When setting it, a field left null takes the service's default.
    /// </summary>
    [Serializable]
    public sealed class TradingSettings
    {
        /// <summary>One of <see cref="TradeWith"/>; null when setting: <see cref="TradeWith.None"/>.</summary>
        [JsonProperty("with", NullValueHandling = NullValueHandling.Ignore)]
        public string with;
        /// <summary>
        /// <c>none</c>, or <c>server</c>: an accepted trade waits (<see cref="TradeState.PendingApproval"/>) until the game's
        /// server approves it (<see cref="IServerTradesClient.ApproveAsync"/>) or rejects it.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string approval;
        /// <summary>Seconds an accepted trade waits for approval, from the accept: 300 to 604 800. Default 3600.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? approvalWindow;
        /// <summary>Seconds what a player receives in a trade is held (not traded on, consumed or spent by them): 0 to 2 592 000. Default 0.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? hold;
        /// <summary>Open offers one player may have sent: 1 to 50. Default 10.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? maxOpenOffers;
        /// <summary>Of those, how many to the same other player: 1 to 50. Default 3.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? maxOffersPerPair;
        /// <summary>Lines per side of an offer: 1 to <see cref="PlayerDataLimits.MaxTradeLines"/>. Default 10.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? maxLines;
        /// <summary>Seconds an offer stays open, and the longest it may ask for: 300 to 604 800. Default 86 400.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public long? offerTtl;
        /// <summary>Per tradable item: the most one player may send in trades per UTC day. Null: no limit.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, long> dailyLimit;
        /// <summary>Whether currencies are traded at all (each still needs <see cref="ItemDefinition.tradable"/>). Default true.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? currencies;

        /// <summary>Whether players trade at all in this game.</summary>
        [JsonIgnore] public bool isOn => with == TradeWith.Friends || with == TradeWith.Anyone;
        /// <summary>Whether an accepted trade waits for the game's server.</summary>
        [JsonIgnore] public bool needsApproval => approval == "server";
    }

    /// <summary>
    /// What players read of the catalog in this scope, and each item it leaves out with why
    /// (<c>BackendAdminClient.GetItemPlayerViewAsync</c>).
    /// </summary>
    [Serializable]
    public sealed class ItemPlayerView
    {
        /// <summary>Exactly what <see cref="IItemCatalogClient.GetCatalogAsync"/> answers players.</summary>
        public ItemDefinition[] items = Array.Empty<ItemDefinition>();
        public TradingSettings trading;
        public ItemLeftOut[] leftOut = Array.Empty<ItemLeftOut>();
    }

    /// <summary>An item the players' catalog leaves out, and why.</summary>
    [Serializable]
    public sealed class ItemLeftOut
    {
        public string name;
        /// <summary><c>unlisted</c>, <c>entity_hidden</c> (kept per a type closed to players) or <c>entity_undeclared</c>.</summary>
        public string reason;
    }

    /// <summary>The item catalog in force, and whether none was ever set.</summary>
    [Serializable]
    public sealed class ItemCatalogState
    {
        public ItemCatalog definitions;
        public bool isDefault;
    }

    /// <summary>One thing wrong with a configuration: where (a JSON pointer such as <c>/items/2/price/gold</c>) and why.</summary>
    [Serializable]
    public sealed class DefinitionProblem
    {
        public string path;
        public string message;
    }

    /// <summary>
    /// What replacing the catalog would do, judged against the stored one, with nothing stored
    /// (<c>BackendAdminClient.CheckItemCatalogAsync</c>).
    /// </summary>
    [Serializable]
    public sealed class ItemCatalogCheck
    {
        /// <summary>False: <see cref="problems"/> says why, and the rest is null.</summary>
        public bool valid;
        /// <summary>The catalog as it would be stored, every default filled in.</summary>
        public ItemCatalog definitions;
        /// <summary>The items whose stacks the replacement would delete (removed, or kept per something else now).</summary>
        public string[] stacksDeleted;
        /// <summary>
        /// The stored catalog cannot be read: the stacks of every item this one does not name would go, unnamed
        /// (<see cref="stacksDeleted"/> is then empty).
        /// </summary>
        public bool storedUnreadable;
        public DefinitionProblem[] problems;
    }

    /// <summary>
    /// One stack a holder (a player, or one of their entities) has: an item and how many. A count that reaches 0
    /// removes the stack; a change's answer names it with <see cref="count"/> 0.
    /// </summary>
    [Serializable]
    public sealed class InventoryStack
    {
        public string item;
        /// <summary>One of <see cref="ItemKind"/>. Null in an export, which lists what is held whatever the catalog says.</summary>
        public string kind;
        /// <summary>0 to <see cref="PlayerDataLimits.MaxItemCount"/> (a timed item: 1 while it is active).</summary>
        public long count;
        /// <summary>ISO 8601, UTC: when the count last changed.</summary>
        public string updatedAt;
        /// <summary>Held now: false only for a timed item that ran out (or one a change just ended), and a count of 0.</summary>
        public bool active;
        /// <summary>ISO 8601, UTC: when a timed item runs out. Null for any item that is not timed.</summary>
        public string expiresAt;
        /// <summary>
        /// Only on a stack of an unlisted item (<see cref="ItemDefinition.listed"/> false), which the catalog players
        /// read leaves out: the item as the catalog would answer it, so a game can still show what it holds. Null otherwise.
        /// </summary>
        public ItemDefinition definition;
        /// <summary>
        /// How many of <see cref="count"/> were received in a trade and are still held (<see cref="TradingSettings.hold"/>):
        /// not traded on, consumed or spent by the player until <see cref="heldUntil"/>. Null when none is.
        /// </summary>
        public long? held;
        /// <summary>ISO 8601, UTC: until when <see cref="held"/> units are held; null when none is.</summary>
        public string heldUntil;
        /// <summary>An instanced item's units, oldest first: <see cref="count"/> of them. Null for any other item.</summary>
        public InventoryInstance[] instances;

        /// <summary>Whether it is a timed item (<see cref="expiresAt"/> set).</summary>
        [JsonIgnore] public bool isTimed => expiresAt != null;
        /// <summary>When a timed item runs out, as a UTC time; null for any other item.</summary>
        [JsonIgnore] public DateTime? expiresAtUtc => ParseTime(expiresAt);

        internal static DateTime? ParseTime(string iso) =>
            iso != null && DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : (DateTime?)null;
    }

    /// <summary>
    /// One unit of an instanced item (<see cref="ItemDefinition.instanced"/>): its own id and data. It moves in a trade
    /// with its id, data and version; never copied.
    /// </summary>
    [Serializable]
    public sealed class InventoryInstance
    {
        /// <summary><c>ins_</c> and 22 characters: what consumes, updates and trades name.</summary>
        public string id;
        /// <summary>The instance's data, a JSON object: the catalog's <see cref="ItemDefinition.data"/> when it was made, or what a server wrote since.</summary>
        public JObject data;
        /// <summary>From 1; each server update adds 1 (<see cref="InventoryOperation.Update"/>'s <c>ifVersion</c>).</summary>
        public int version;
        /// <summary>Marked by the game's server: never traded, whatever its item says (soulbound gear).</summary>
        public bool bound;
        /// <summary>ISO 8601, UTC.</summary>
        public string createdAt;
        /// <summary>ISO 8601, UTC: while it is held from a trade, until when; null otherwise.</summary>
        public string heldUntil;

        /// <summary><see cref="data"/> as <typeparamref name="T"/>; default when it has none.</summary>
        public T DataAs<T>() => data == null ? default : data.ToObject<T>();

        /// <summary>Whether <paramref name="id"/> has the shape of an instance id (<c>ins_</c> and 22 letters, digits, <c>_</c> or <c>-</c>).</summary>
        public static bool IsWellFormedId(string id) => PlayerDataName.IsRandomId(id, "ins_");
    }

    /// <summary>
    /// A holder's stacks, sorted by item (<see cref="IPlayerInventoryClient.GetAsync"/>), or every stack a change
    /// touched, prices paid included, after it (<see cref="IPlayerInventoryClient.UpdateAsync"/>).
    /// </summary>
    [Serializable]
    public sealed class InventoryList
    {
        public InventoryStack[] items = Array.Empty<InventoryStack>();

        /// <summary>How many of <paramref name="item"/> this list holds: 0 when it names none.</summary>
        public long CountOf(string item) => Find(item)?.count ?? 0;

        /// <summary>The stack of <paramref name="item"/>, or null when this list names none.</summary>
        public InventoryStack Find(string item)
        {
            if (items == null) return null;
            foreach (var stack in items)
                if (stack != null && stack.item == item) return stack;
            return null;
        }

        /// <summary>The instances held of an instanced <paramref name="item"/>, oldest first; empty when none.</summary>
        public InventoryInstance[] InstancesOf(string item) => Find(item)?.instances ?? Array.Empty<InventoryInstance>();
    }

    /// <summary>Who made an inventory change (<see cref="InventoryHistoryEntry.actor"/>).</summary>
    public static class InventoryActor
    {
        public const string Player = "player";
        public const string Server = "server";
        /// <summary>A catalog change that deleted stacks.</summary>
        public const string Admin = "admin";
    }

    /// <summary>What an inventory history entry records (<see cref="InventoryHistoryEntry.op"/>).</summary>
    public static class InventoryHistoryOp
    {
        public const string Grant = "grant";
        public const string Consume = "consume";
        public const string Purchase = "purchase";
        /// <summary>A timed item ended early by a server.</summary>
        public const string Revoke = "revoke";
        /// <summary>A battle pass reward; <see cref="InventoryHistoryEntry.@ref"/> is the season.</summary>
        public const string Claim = "claim";
        /// <summary>A price paid; <see cref="InventoryHistoryEntry.@ref"/> is what it bought.</summary>
        public const string Pay = "pay";
        /// <summary>An item of a bundle's contents; <see cref="InventoryHistoryEntry.@ref"/> is the bundle.</summary>
        public const string Bundle = "bundle";
        /// <summary>What consuming an item granted; <see cref="InventoryHistoryEntry.@ref"/> is what was consumed.</summary>
        public const string Use = "use";
        /// <summary>An instance's data or <see cref="InventoryInstance.bound"/> changed (delta 0).</summary>
        public const string Update = "update";
        /// <summary>What a trade took; <see cref="InventoryHistoryEntry.@ref"/> is the trade's id.</summary>
        public const string TradeOut = "trade_out";
        /// <summary>What a trade gave; <see cref="InventoryHistoryEntry.@ref"/> is the trade's id.</summary>
        public const string TradeIn = "trade_in";
        /// <summary>A stack a catalog change deleted.</summary>
        public const string Removed = "removed";
    }

    /// <summary>One item one change moved, in a holder's inventory history.</summary>
    [Serializable]
    public sealed class InventoryHistoryEntry
    {
        /// <summary>ISO 8601, UTC.</summary>
        public string at;
        /// <summary>One of <see cref="InventoryActor"/>.</summary>
        public string actor;
        /// <summary>One of <see cref="InventoryHistoryOp"/>.</summary>
        public string op;
        public string item;
        /// <summary>What it added (positive) or took; for a timed item, in seconds; for one instance 1, -1 or 0.</summary>
        public long delta;
        /// <summary>The instance it is about (one entry per instance); null for any other entry.</summary>
        public string instance;
        /// <summary>What the holder had of the item after the whole change.</summary>
        public long count;
        /// <summary>A timed item's end after the change; null otherwise.</summary>
        public string expiresAt;
        /// <summary>What the entry refers to (see <see cref="InventoryHistoryOp"/>); never another player. Null when nothing.</summary>
        public string @ref;
    }

    /// <summary>
    /// One page of a holder's inventory history, newest first (<see cref="IPlayerInventoryClient.GetHistoryAsync"/>).
    /// </summary>
    [Serializable]
    public sealed class InventoryHistoryPage
    {
        public InventoryHistoryEntry[] entries = Array.Empty<InventoryHistoryEntry>();
        /// <summary>
        /// Pass it as <c>before</c> for the next page; null on the last one. Opaque: it opens only for this holder.
        /// </summary>
        public string next;
    }

    /// <summary>How many of a limited item a holder bought in one period, as an export lists it.</summary>
    [Serializable]
    public sealed class PurchaseCount
    {
        public string item;
        public string period;
        public long count;
        public string updatedAt;
    }

    /// <summary>
    /// One operation of an <see cref="IPlayerInventoryClient.UpdateAsync"/>: grant (the game's server only), consume or
    /// purchase an amount of an item, consume instances by id, revoke a timed item or update an instance (the game's
    /// server only). Checked when it is made.
    /// </summary>
    public sealed class InventoryOperation
    {
        public const string GrantOp = "grant";
        public const string ConsumeOp = "consume";
        public const string PurchaseOp = "purchase";
        public const string RevokeOp = "revoke";
        public const string UpdateOp = "update";

        [JsonProperty("op")] public readonly string op;
        /// <summary>The item; null only on an <see cref="UpdateOp"/>, which names an instance.</summary>
        [JsonProperty("item", NullValueHandling = NullValueHandling.Ignore)] public readonly string item;
        /// <summary>Null on a revoke, a consume by instances and an update.</summary>
        [JsonProperty("amount", NullValueHandling = NullValueHandling.Ignore)] public readonly long? amount;
        /// <summary>A purchase's price for one as the game showed it; null: the catalog's price when it lands.</summary>
        [JsonProperty("price", NullValueHandling = NullValueHandling.Ignore)]
        public readonly IReadOnlyDictionary<string, long> price;
        /// <summary>A consume of an instanced item: the ids taken.</summary>
        [JsonProperty("instances", NullValueHandling = NullValueHandling.Ignore)]
        public readonly IReadOnlyList<string> instances;
        /// <summary>An update: the instance changed.</summary>
        [JsonProperty("instance", NullValueHandling = NullValueHandling.Ignore)]
        public readonly string instance;
        /// <summary>A server's grant of an instanced item (each instance starts with it), or an update (the new data).</summary>
        [JsonProperty("data", NullValueHandling = NullValueHandling.Ignore)]
        public readonly JObject data;
        /// <summary>An update: bind the instance (never traded) or free it again; null: unchanged.</summary>
        [JsonProperty("bound", NullValueHandling = NullValueHandling.Ignore)]
        public readonly bool? bound;
        /// <summary>An update: change it only at this version (<see cref="PlayerDataErrors.VersionConflict"/> otherwise).</summary>
        [JsonProperty("ifVersion", NullValueHandling = NullValueHandling.Ignore)]
        public readonly int? ifVersion;

        InventoryOperation(string op, string item, long? amount, IReadOnlyDictionary<string, long> price,
            IReadOnlyList<string> instances = null, string instance = null, JObject data = null, bool? bound = null, int? ifVersion = null)
        {
            this.op = op;
            // Every operation but an update names an item; an update names an instance instead.
            this.item = op == UpdateOp ? null : PlayerDataName.Require(item, nameof(item));
            if (amount != null && (amount < 1 || amount > PlayerDataLimits.MaxItemCount))
                throw new ArgumentException($"An amount is a whole number of at least 1 and at most {PlayerDataLimits.MaxItemCount} (max {PlayerDataLimits.MaxItemCount}); it was {amount}", nameof(amount));
            this.amount = amount;
            this.price = price == null ? null : CopyPrice(price);
            this.instances = instances;
            this.instance = instance;
            this.data = data;
            this.bound = bound;
            this.ifVersion = ifVersion;
        }

        /// <summary>
        /// Adds <paramref name="amount"/> of <paramref name="item"/>. The game's server only: a player's client is
        /// refused with <see cref="PlayerDataErrors.ServerOnly"/>.
        /// </summary>
        public static InventoryOperation Grant(string item, long amount) => new InventoryOperation(GrantOp, item, amount, null);

        /// <summary>
        /// Adds <paramref name="amount"/> instances of an instanced <paramref name="item"/>, each starting with
        /// <paramref name="data"/> (any value that serializes to a JSON object of at most
        /// <see cref="PlayerDataLimits.MaxInstanceDataBytes"/> bytes) instead of the catalog's. The game's server only;
        /// at most <see cref="PlayerDataLimits.MaxInstancesPerRequest"/>. An item that is not instanced is
        /// <see cref="PlayerDataErrors.NotInstanced"/>.
        /// </summary>
        public static InventoryOperation Grant(string item, long amount, object data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (amount > PlayerDataLimits.MaxInstancesPerRequest)
                throw new ArgumentException($"A change creates at most {PlayerDataLimits.MaxInstancesPerRequest} instances (max {PlayerDataLimits.MaxInstancesPerRequest}); asked for {amount}", nameof(amount));
            return new InventoryOperation(GrantOp, item, amount, null, data: InstanceData(data, nameof(data)));
        }

        /// <summary>
        /// Takes <paramref name="amount"/> of <paramref name="item"/> away. A player's client only for an item with
        /// <see cref="ItemConsumer.Player"/> (else <see cref="PlayerDataErrors.ServerOnly"/>); fewer held is
        /// <see cref="PlayerDataErrors.InsufficientItems"/>. An instanced item is consumed by id
        /// (<see cref="ConsumeInstances"/>); a timed item or a bundle never (<see cref="PlayerDataErrors.NotConsumable"/>).
        /// </summary>
        public static InventoryOperation Consume(string item, long amount) => new InventoryOperation(ConsumeOp, item, amount, null);

        /// <summary>
        /// Takes the instances <paramref name="instanceIds"/> of an instanced <paramref name="item"/> away: 1 to
        /// <see cref="PlayerDataLimits.MaxInstancesPerRequest"/> ids, each once. One the holder does not hold (another
        /// player's, of another item, of nobody) is <see cref="PlayerDataErrors.NotFound"/> with
        /// <see cref="ServiceErrorDetail.instance"/>, and nothing changes.
        /// </summary>
        public static InventoryOperation ConsumeInstances(string item, IReadOnlyList<string> instanceIds)
        {
            if (instanceIds == null) throw new ArgumentNullException(nameof(instanceIds));
            if (instanceIds.Count < 1 || instanceIds.Count > PlayerDataLimits.MaxInstancesPerRequest)
                throw new ArgumentException($"A consume names 1 to {PlayerDataLimits.MaxInstancesPerRequest} instances (max {PlayerDataLimits.MaxInstancesPerRequest}); this one names {instanceIds.Count}", nameof(instanceIds));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in instanceIds)
            {
                if (!InventoryInstance.IsWellFormedId(id))
                    throw new ArgumentException("An instance id is ins_ and 22 letters, digits, '_' or '-'", nameof(instanceIds));
                if (!seen.Add(id)) throw new ArgumentException($"Instance '{id}' is named twice: each once", nameof(instanceIds));
            }
            return new InventoryOperation(ConsumeOp, item, null, null, instances: new List<string>(instanceIds));
        }

        /// <summary>
        /// Ends a timed item now (a refund, a ban). The game's server only. An item that is not timed is
        /// <see cref="PlayerDataErrors.NotTimed"/>; one not held changes nothing.
        /// </summary>
        public static InventoryOperation Revoke(string item) => new InventoryOperation(RevokeOp, item, null, null);

        /// <summary>
        /// Changes one instance the holder holds: replaces its data with <paramref name="data"/> (any value that serializes
        /// to a JSON object of at most <see cref="PlayerDataLimits.MaxInstanceDataBytes"/> bytes; null: unchanged), binds it
        /// (never traded) or frees it (<paramref name="bound"/>; null: unchanged), and adds 1 to its version. With
        /// <paramref name="ifVersion"/>, only at that version (else <see cref="PlayerDataErrors.VersionConflict"/>). At
        /// least one of <paramref name="data"/> and <paramref name="bound"/>. The game's server only.
        /// </summary>
        public static InventoryOperation Update(string instanceId, object data = null, bool? bound = null, int? ifVersion = null)
        {
            if (!InventoryInstance.IsWellFormedId(instanceId))
                throw new ArgumentException("An instance id is ins_ and 22 letters, digits, '_' or '-'", nameof(instanceId));
            if (data == null && bound == null) throw new ArgumentException("An update changes the data, bound, or both", nameof(data));
            if (ifVersion != null && ifVersion < 1) throw new ArgumentException($"ifVersion is a version, from 1; it was {ifVersion}", nameof(ifVersion));
            return new InventoryOperation(UpdateOp, null, null, null, instance: instanceId,
                data: data == null ? null : InstanceData(data, nameof(data)), bound: bound, ifVersion: ifVersion);
        }

        /// <summary>
        /// <paramref name="value"/> as the JSON object the service keeps, or an <see cref="ArgumentException"/> when it is
        /// not an object or is over <see cref="PlayerDataLimits.MaxInstanceDataBytes"/> bytes as JSON (UTF-8).
        /// </summary>
        internal static JObject InstanceData(object value, string parameter)
        {
            var token = value as JToken ?? JToken.Parse(ServiceHttp.Serialize(value));
            if (!(token is JObject json)) throw new ArgumentException("Instance data is a JSON object (a class, a dictionary or a JObject)", parameter);
            var bytes = System.Text.Encoding.UTF8.GetByteCount(json.ToString(Formatting.None));
            if (bytes > PlayerDataLimits.MaxInstanceDataBytes)
                throw new ArgumentException($"Instance data is at most {PlayerDataLimits.MaxInstanceDataBytes} bytes as JSON (max {PlayerDataLimits.MaxInstanceDataBytes}); this is {bytes}", parameter);
            return (JObject)json.DeepClone();
        }

        /// <summary>
        /// Adds <paramref name="amount"/> of <paramref name="item"/> and pays its price times the amount from the same
        /// holder, in one step. <paramref name="expectedPrice"/> is the price for one the game showed: if the catalog's
        /// differs in any way, nothing changes and the answer is <see cref="PlayerDataErrors.PriceChanged"/> with the
        /// catalog's price in <see cref="ServiceErrorDetail.price"/>. Null: whatever the catalog says when it lands.
        /// </summary>
        public static InventoryOperation Purchase(string item, long amount, IReadOnlyDictionary<string, long> expectedPrice = null) =>
            new InventoryOperation(PurchaseOp, item, amount, expectedPrice);

        static Dictionary<string, long> CopyPrice(IReadOnlyDictionary<string, long> price)
        {
            if (price.Count < 1 || price.Count > PlayerDataLimits.MaxPriceCurrencies)
                throw new ArgumentException($"A price names 1 to {PlayerDataLimits.MaxPriceCurrencies} currencies (max {PlayerDataLimits.MaxPriceCurrencies}); this one names {price.Count}", nameof(price));
            var copy = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var pair in price)
            {
                PlayerDataName.Require(pair.Key, nameof(price));
                if (pair.Value < 1 || pair.Value > PlayerDataLimits.MaxItemCount)
                    throw new ArgumentException($"A price of '{pair.Key}' is a whole number from 1 to {PlayerDataLimits.MaxItemCount} (max {PlayerDataLimits.MaxItemCount}); it was {pair.Value}", nameof(price));
                copy[pair.Key] = pair.Value;
            }
            return copy;
        }
    }

    /// <summary>
    /// One season of a project's calendar: what players read (<see cref="ISeasonsClient.GetSeasonsAsync"/>) and what the
    /// admin key sets (<c>BackendAdminClient.SetSeasonCalendarAsync</c>).
    /// </summary>
    [Serializable]
    public sealed class Season
    {
        /// <summary>The naming rule of keys (<see cref="PlayerDataName"/>).</summary>
        public string name;
        /// <summary>ISO 8601 in UTC, ending in <c>Z</c> (<see cref="SeasonCalendar.Time"/> writes one).</summary>
        public string startsAt;
        /// <summary>ISO 8601 in UTC, after <see cref="startsAt"/> and at most <see cref="PlayerDataLimits.MaxSeasonDays"/> days after it.</summary>
        public string endsAt;
        /// <summary>At most 200 characters; null: none.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string description;

        [JsonIgnore] public DateTime? startsAtUtc => InventoryStack.ParseTime(startsAt);
        [JsonIgnore] public DateTime? endsAtUtc => InventoryStack.ParseTime(endsAt);
    }

    /// <summary>
    /// A project's season calendar for one scope: seasons one after another, never overlapping, kept in order of their
    /// start. A season that started is history: its name and start never change.
    /// </summary>
    [Serializable]
    public sealed class SeasonCalendar
    {
        public int version = 1;
        public Season[] seasons = Array.Empty<Season>();

        /// <summary>A time as the calendar keeps it: ISO 8601, UTC, milliseconds, ending in <c>Z</c>.</summary>
        public static string Time(DateTime at) =>
            at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The season calendar in force, and whether none was ever set.</summary>
    [Serializable]
    public sealed class SeasonCalendarState
    {
        public SeasonCalendar definitions;
        public bool isDefault;
    }

    /// <summary>What replacing the calendar would do now, with nothing stored (<c>BackendAdminClient.CheckSeasonCalendarAsync</c>).</summary>
    [Serializable]
    public sealed class SeasonCalendarCheck
    {
        /// <summary>False: <see cref="problems"/> says why (a refused change of a started season has <c>code</c> <c>season_started</c>).</summary>
        public bool valid;
        public SeasonCalendar definitions;
        /// <summary>Seasons that started whose end or description it changes.</summary>
        public string[] startedChanged;
        /// <summary>Ended seasons whose claims closed that it removes, with every claim of them.</summary>
        public string[] prunedSeasons;
        /// <summary>The stored calendar cannot be read: replacing it needs <c>confirm</c>.</summary>
        public bool storedUnreadable;
        public DefinitionProblem[] problems;
    }

    /// <summary>The season running, the next one and the last one that ended, as a player reads them.</summary>
    [Serializable]
    public sealed class SeasonsNow
    {
        /// <summary>The service's time of the answer, ISO 8601 UTC: count down from it.</summary>
        public string at;
        /// <summary>Null when no season runs.</summary>
        public Season current;
        public Season upcoming;
        public Season previous;
    }

    /// <summary>The two reward tracks of a battle pass tier.</summary>
    public static class SeasonTrack
    {
        public const string Free = "free";
        public const string Premium = "premium";
    }

    /// <summary>
    /// One battle pass, as its holder reads it (<see cref="IBattlePassClient.GetPassesAsync"/>): listed from its season's
    /// start until its claims close (<see cref="claimsUntil"/>).
    /// </summary>
    [Serializable]
    public sealed class BattlePass
    {
        public string season;
        public string startsAt;
        public string endsAt;
        /// <summary>ISO 8601 UTC: the last moment tiers may be claimed, <see cref="PlayerDataLimits.SeasonClaimDays"/> days after <see cref="endsAt"/>.</summary>
        public string claimsUntil;
        /// <summary>The stat whose value in the season is the progress.</summary>
        public string stat;
        /// <summary>The pass item: buy it (or be granted it) for the premium rewards.</summary>
        public string pass;
        /// <summary>The holder's value of <see cref="stat"/> in the season; null when <see cref="misconfigured"/>.</summary>
        public long? progress;
        /// <summary>Whether the holder has the pass item (or had it when the season ended).</summary>
        public bool passHeld;
        /// <summary>The stat or the season does not fit a battle pass: nothing can be claimed until the studio fixes it.</summary>
        public bool misconfigured;
        public BattlePassTier[] tiers = Array.Empty<BattlePassTier>();

        /// <summary>The tiers with something this holder may claim now (free, or premium with the pass).</summary>
        public int[] ClaimableTiers()
        {
            var claimable = new List<int>();
            if (tiers == null) return claimable.ToArray();
            foreach (var tier in tiers)
                if (tier != null && tier.HasClaimable(passHeld)) claimable.Add(tier.tier);
            return claimable.ToArray();
        }

        /// <summary>The first tier not unlocked yet, or null when every tier is.</summary>
        public BattlePassTier NextTier()
        {
            if (tiers == null) return null;
            foreach (var tier in tiers)
                if (tier != null && !tier.unlocked) return tier;
            return null;
        }
    }

    /// <summary>One tier of a battle pass, with the holder's state of it.</summary>
    [Serializable]
    public sealed class BattlePassTier
    {
        /// <summary>From 1.</summary>
        public int tier;
        /// <summary>The progress that unlocks it.</summary>
        public long at;
        /// <summary><c>{ item: amount }</c> for everyone who unlocked it; null: none.</summary>
        public Dictionary<string, long> free;
        /// <summary><c>{ item: amount }</c> for holders of the pass; null: none.</summary>
        public Dictionary<string, long> premium;
        public bool unlocked;
        public BattlePassClaimed claimed = new BattlePassClaimed();

        /// <summary>Whether something of it may be claimed now, with or without the pass.</summary>
        public bool HasClaimable(bool passHeld) =>
            unlocked && ((free != null && !(claimed?.free ?? false)) || (passHeld && premium != null && !(claimed?.premium ?? false)));
    }

    /// <summary>Which tracks of a tier the holder claimed.</summary>
    [Serializable]
    public sealed class BattlePassClaimed
    {
        public bool free;
        public bool premium;
    }

    /// <summary>A holder's battle passes.</summary>
    [Serializable]
    public sealed class BattlePassList
    {
        public BattlePass[] passes = Array.Empty<BattlePass>();

        /// <summary>The pass of <paramref name="season"/>, or null.</summary>
        public BattlePass Find(string season)
        {
            if (passes == null) return null;
            foreach (var pass in passes)
                if (pass != null && pass.season == season) return pass;
            return null;
        }
    }

    /// <summary>One track of one tier claimed.</summary>
    [Serializable]
    public sealed class SeasonTierClaim
    {
        public int tier;
        /// <summary>One of <see cref="SeasonTrack"/>.</summary>
        public string track;
        /// <summary>In an export: the season and when it was claimed. Null in a claim's answer.</summary>
        public string season;
        public string claimedAt;
    }

    /// <summary>What a claim granted (<see cref="IBattlePassClient.ClaimAsync"/>).</summary>
    [Serializable]
    public sealed class BattlePassClaim
    {
        public string season;
        /// <summary>Each track of each tier claimed; empty when nothing was left.</summary>
        public SeasonTierClaim[] claimed = Array.Empty<SeasonTierClaim>();
        /// <summary>Every stack the rewards touched, after the claim.</summary>
        public InventoryStack[] items = Array.Empty<InventoryStack>();
    }

    /// <summary>Where a trade offer is (<see cref="TradeOffer.state"/>).</summary>
    public static class TradeState
    {
        public const string Open = "open";
        /// <summary>Accepted, waiting for the game's server (<see cref="TradingSettings.approval"/>).</summary>
        public const string PendingApproval = "pending_approval";
        /// <summary>Both sides moved.</summary>
        public const string Done = "done";
        public const string Cancelled = "cancelled";
        /// <summary>Declined by the receiver, or rejected by the server.</summary>
        public const string Declined = "declined";
        public const string Expired = "expired";
    }

    /// <summary>
    /// One line of a trade offer: <c>{ item, amount }</c> (a stack or a currency) or <c>{ instance }</c> (an instanced
    /// item, by id; a wanted one may add the <c>version</c> it is taken at). Make one with <see cref="Items"/> or
    /// <see cref="Instance"/>. In an answer, a given instance also carries the <see cref="item"/>, <see cref="version"/>
    /// and <see cref="data"/> it had when offered: the receiver accepts exactly that.
    /// </summary>
    [Serializable]
    public sealed class TradeLine
    {
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string item;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public long? amount;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string instance;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public int? version;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public JObject data;

        /// <summary>Whether it names one instance.</summary>
        [JsonIgnore] public bool isInstance => instance != null;

        /// <summary><paramref name="amount"/> of a stackable <paramref name="item"/> or a currency.</summary>
        public static TradeLine Items(string item, long amount)
        {
            PlayerDataName.Require(item, nameof(item));
            if (amount < 1 || amount > PlayerDataLimits.MaxItemCount)
                throw new ArgumentException($"An amount is a whole number of at least 1 and at most {PlayerDataLimits.MaxItemCount} (max {PlayerDataLimits.MaxItemCount}); it was {amount}", nameof(amount));
            return new TradeLine { item = item, amount = amount };
        }

        /// <summary>
        /// One instance, by id. <paramref name="version"/>, only on a wanted line: take it only at that version (else
        /// <see cref="PlayerDataErrors.TradeUnavailable"/> at accept).
        /// </summary>
        public static TradeLine Instance(string instanceId, int? version = null)
        {
            if (!InventoryInstance.IsWellFormedId(instanceId))
                throw new ArgumentException("An instance id is ins_ and 22 letters, digits, '_' or '-'", nameof(instanceId));
            if (version != null && version < 1) throw new ArgumentException($"A version is from 1; it was {version}", nameof(version));
            return new TradeLine { instance = instanceId, version = version };
        }
    }

    /// <summary>
    /// A trade offer between two players of a project: <see cref="from"/> gives <see cref="give"/> for <see cref="want"/>
    /// (empty: a gift). The same type for the two players, the server and an export.
    /// </summary>
    [Serializable]
    public sealed class TradeOffer
    {
        /// <summary><c>trd_</c> and 22 characters.</summary>
        public string id;
        public string from;
        public string to;
        public TradeLine[] give = Array.Empty<TradeLine>();
        public TradeLine[] want = Array.Empty<TradeLine>();
        /// <summary>One of <see cref="TradeState"/>, as it reads now.</summary>
        public string state;
        public string createdAt;
        /// <summary>When it expires unless accepted; while waiting for approval, when that ends.</summary>
        public string expiresAt;
        /// <summary>When it was done, cancelled, declined or rejected; null while open or waiting, or expired.</summary>
        public string settledAt;

        /// <summary>Whether <paramref name="id"/> has the shape of a trade id.</summary>
        public static bool IsWellFormedId(string id) => PlayerDataName.IsRandomId(id, "trd_");
    }

    /// <summary>One offer, as a trade route answers it.</summary>
    [Serializable]
    public sealed class TradeResult
    {
        public TradeOffer trade;
    }

    /// <summary>A player's offers (<see cref="IPlayerTradesClient.GetAsync"/>).</summary>
    [Serializable]
    public sealed class TradeList
    {
        /// <summary>Open (or waiting) offers received, newest first; at most <see cref="PlayerDataLimits.TradeOffersShown"/>.</summary>
        public TradeOffer[] incoming = Array.Empty<TradeOffer>();
        /// <summary>Open (or waiting) offers sent, newest first.</summary>
        public TradeOffer[] outgoing = Array.Empty<TradeOffer>();
        /// <summary>The newest settled or expired offers, sent or received.</summary>
        public TradeOffer[] settled = Array.Empty<TradeOffer>();
    }

    /// <summary>A one-time ticket that proves the signed-in player to the game's server.</summary>
    [Serializable]
    public sealed class ServerTicket
    {
        /// <summary>Hand this to the game's server, never anything else of the session.</summary>
        public string ticket;
        /// <summary>ISO 8601, UTC: after this the server can no longer redeem it.</summary>
        public string expiresAt;

        /// <summary><c>pt_</c> and 43 characters of base64url: what the service issues, checked before a server sends one on.</summary>
        public static bool IsWellFormed(string ticket)
        {
            if (ticket == null || ticket.Length != 46 || !ticket.StartsWith("pt_", StringComparison.Ordinal))
                return false;
            for (int i = 3; i < ticket.Length; i++)
            {
                var c = ticket[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                    return false;
            }
            return true;
        }
    }

    /// <summary>The answer to a ticket check: the player is who they say.</summary>
    [Serializable]
    public sealed class ServerTicketCheck
    {
        public bool valid;
        public string playerId;
    }

    /// <summary>A player id's ban (<see cref="PlayerServerClient.BanAsync"/>): <c>expiresAt</c> null is for good.</summary>
    [Serializable]
    public sealed class PlayerBan
    {
        public bool banned;
        public string expiresAt;
    }

    /// <summary>The answer to lifting a ban: false when none was in force.</summary>
    [Serializable]
    public sealed class PlayerBanLifted
    {
        public bool lifted;
    }

    /// <summary>One earlier request about a player's data, as their export lists it.</summary>
    [Serializable]
    public sealed class PlayerPrivacyRequest
    {
        /// <summary>One of <see cref="PlayerPrivacyAction"/>.</summary>
        public string action;
        /// <summary>One of <see cref="PlayerPrivacyActor"/>.</summary>
        public string actor;
        /// <summary>ISO 8601, UTC.</summary>
        public string at;
    }

    /// <summary>What a privacy record is about.</summary>
    public static class PlayerPrivacyAction
    {
        public const string AccountDeleted = "account_deleted";
        public const string DataExported = "data_exported";
        /// <summary>The project's owner looked at the player's saved data on the dashboard, to help them.</summary>
        public const string DataViewed = "data_viewed";
    }

    /// <summary>Who asked for what a privacy record records.</summary>
    public static class PlayerPrivacyActor
    {
        /// <summary>The player, through the game.</summary>
        public const string Player = "player";
        /// <summary>The studio's server, with the secret key.</summary>
        public const string Server = "server";
        /// <summary>The project's owner, on the dashboard.</summary>
        public const string Support = "support";
    }

    /// <summary>
    /// Why something is kept when its player deletes their account. The app stores accept these
    /// reasons only, and what is kept has to be disclosed in the game's privacy policy.
    /// </summary>
    public static class PlayerRetain
    {
        /// <summary>A law or regulator requires keeping it.</summary>
        public const string Legal = "legal";
        public const string Security = "security";
        /// <summary>For example a ban, so that deleting the account and signing up again does not lift it.</summary>
        public const string FraudPrevention = "fraud_prevention";
    }

    /// <summary>What a player's own game client may do with one of that player's keys or files.</summary>
    public static class PlayerAccess
    {
        /// <summary>Read, write and delete.</summary>
        public const string Write = "write";
        /// <summary>Read only: only a server (secret key) can change it.</summary>
        public const string Read = "read";
        /// <summary>Invisible to the player, as if it did not exist: only a server can read or change it.</summary>
        public const string None = "none";
    }

    /// <summary>
    /// One rule of an access policy. Rules are checked in order and the first that matches decides.
    /// </summary>
    [Serializable]
    public sealed class PlayerAccessRule
    {
        /// <summary>An exact name ("coins"), or a prefix followed by * ("server.*"). * alone covers everything.</summary>
        public string match;
        /// <summary>One of <see cref="PlayerAccess"/>.</summary>
        public string player;
        /// <summary>
        /// Leave null and what this rule matches is deleted with the player's account. Set it to one of
        /// <see cref="PlayerRetain"/> only for data that must be kept, and say so in the privacy policy.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string retain;
        /// <summary>A note for whoever reads the policy next. No effect.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string description;
        /// <summary>See <see cref="PlayerAccessPolicy.otherFields"/>.</summary>
        [JsonExtensionData]
        public Dictionary<string, JToken> otherFields;
    }

    [Serializable]
    public sealed class PlayerAccessSection
    {
        /// <summary>What a player may do with a name no rule matches. One of <see cref="PlayerAccess"/>.</summary>
        [JsonProperty("default")]
        public string defaultAccess = PlayerAccess.Write;
        public PlayerAccessRule[] rules = Array.Empty<PlayerAccessRule>();
        /// <summary>See <see cref="PlayerAccessPolicy.otherFields"/>.</summary>
        [JsonExtensionData]
        public Dictionary<string, JToken> otherFields;
    }

    /// <summary>
    /// What a player's own game client may do with that player's data and files, for one project
    /// and scope. A server using the project's secret key is never restricted by it. With no policy
    /// set, keys and files named <c>server.*</c> are read-only for the player and <c>private.*</c>
    /// are hidden from them; everything else is the player's own.
    /// The format, with a description of every field, is published by the backend at
    /// <c>/api/schema/policy</c>.
    /// </summary>
    [Serializable]
    public sealed class PlayerAccessPolicy
    {
        public int version = 1;
        public PlayerAccessSection data = new PlayerAccessSection();
        public PlayerAccessSection files = new PlayerAccessSection();
        /// <summary>How friends work; null leaves it out, which is two-way friends players manage themselves.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public PlayerFriendsSettings friends;
        /// <summary>
        /// The kinds of entity players have (at most <see cref="PlayerDataLimits.MaxEntityTypes"/>). Null leaves it
        /// out, which is one type, <see cref="PlayerEntityTypes.Characters"/>, managed by the game's server only; an
        /// empty array means none. A type removed hides its entities; declaring it again shows them.
        /// </summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public PlayerEntityType[] entities;
        /// <summary>Fields the service knows and this version of the package has no member for, by their name in the policy. Kept, so
        /// that reading the policy, changing it and saving it loses nothing. Null when there are none.</summary>
        [JsonExtensionData]
        public Dictionary<string, JToken> otherFields;
    }

    /// <summary>The policy in force, and whether it is the built-in default (none was set).</summary>
    [Serializable]
    public sealed class PlayerAccessPolicyState
    {
        public PlayerAccessPolicy policy;
        public bool isDefault;
    }

    /// <summary>
    /// The values of <see cref="HttpResult{T}.errorCode"/> PurrNet Backend answers with.
    /// </summary>
    public static class PlayerDataErrors
    {
        /// <summary>Publisher data is not available for this project: the service does not know which account owns it (HTTP 503).</summary>
        public const string PublisherUnknown = "publisher_unknown";
        /// <summary>No legacy account is staged under that source and id (<see cref="PlayerServerClient.GetImportAsync"/>, <see cref="PlayerServerClient.ApplyImportAsync"/>; HTTP 404).</summary>
        public const string ImportNotFound = "import_not_found";
        /// <summary>The staged legacy account was already taken by another player (HTTP 409).</summary>
        public const string ImportClaimed = "import_claimed";
        /// <summary>This player already took another legacy account of the same source: <see cref="ServiceErrorDetail.legacyId"/> names it (HTTP 409).</summary>
        public const string PlayerAlreadyImported = "player_already_imported";
        /// <summary>The staged data does not fit the project's setup (an unknown entity type, a value over a limit): <see cref="ServiceErrorDetail.problems"/> lists what (HTTP 400 or 409).</summary>
        public const string ImportInvalid = "import_invalid";
        /// <summary>The legacy id is not one a legacy id may be (HTTP 400).</summary>
        public const string InvalidLegacyId = "invalid_legacy_id";
        /// <summary>The import source is not a valid source name (HTTP 400).</summary>
        public const string InvalidImportSource = "invalid_import_source";
        /// <summary>The key or file does not exist (HTTP 404).</summary>
        public const string NotFound = "not_found";
        /// <summary>A versioned write lost: someone else wrote first. Read again, merge, retry (HTTP 409).</summary>
        public const string VersionConflict = "version_conflict";
        /// <summary>The player already has the maximum number of keys (HTTP 403).</summary>
        public const string KeyLimit = "key_limit";
        /// <summary>The value is larger than one value may be (HTTP 413).</summary>
        public const string ValueTooLarge = "value_too_large";
        /// <summary>The player already has the maximum number of files (HTTP 403).</summary>
        public const string FileLimit = "file_limit";
        /// <summary>The player's files would exceed their total size allowance (HTTP 403).</summary>
        public const string ByteLimit = "byte_limit";
        /// <summary>PurrNet Backend is not enabled for the linked project (HTTP 403).</summary>
        public const string BackendNotEnabled = "backend_not_enabled";
        /// <summary>A configuration route was called with a key other than the project's admin key (HTTP 403).</summary>
        public const string AdminKeyRequired = "admin_key_required";
        /// <summary>A secret or admin key was sent from a game client. Neither belongs there: revoke it (HTTP 403).</summary>
        public const string PublicKeyRequired = "public_key_required";
        /// <summary>A server route was called with a public key (HTTP 403).</summary>
        public const string SecretKeyRequired = "secret_key_required";
        /// <summary>The player may read this key or file but only the game's server can change it (HTTP 403).</summary>
        public const string ServerOnly = "server_only";
        /// <summary>The access policy sent is not valid; the error says where and why (HTTP 400).</summary>
        public const string InvalidPolicy = "invalid_policy";
        /// <summary>A visibility that is not <see cref="PlayerVisibility.Owner"/> or <see cref="PlayerVisibility.Public"/> (HTTP 400; checked before sending).</summary>
        public const string InvalidVisibility = "invalid_visibility";

        // Requests this client built wrongly, or that the service could not read (HTTP 400).

        /// <summary>The body is not JSON, not an object, or misses a required field.</summary>
        public const string InvalidJson = "invalid_json";
        /// <inheritdoc cref="InvalidJson"/>
        public const string InvalidBody = "invalid_body";
        /// <summary>The body has a field this request does not take; <see cref="ServiceErrorDetail.field"/> and <see cref="ServiceErrorDetail.allowed"/> say which.</summary>
        public const string UnknownField = "unknown_field";
        /// <summary>The key breaks the naming rule (<see cref="PlayerDataName"/>).</summary>
        public const string InvalidKey = "invalid_key";
        /// <summary>The file name breaks the naming rule (<see cref="PlayerDataName"/>).</summary>
        public const string InvalidFileName = "invalid_file_name";
        /// <summary><c>ifVersion</c> is not a whole number from 0 (writes) or 1 (deletes).</summary>
        public const string InvalidIfVersion = "invalid_if_version";
        /// <summary>A batch operation is malformed; <see cref="ServiceErrorDetail.index"/> names it.</summary>
        public const string InvalidOperation = "invalid_operation";
        /// <summary>A batch changes the same key twice.</summary>
        public const string DuplicateKey = "duplicate_key";
        /// <summary>A batch has more than <see cref="PlayerDataLimits.MaxBatchOperations"/> operations.</summary>
        public const string TooManyOperations = "too_many_operations";
        public const string InvalidScope = "invalid_scope";
        public const string InvalidPlayerId = "invalid_player_id";
        public const string InvalidUrl = "invalid_url";
        /// <summary>A page size out of range (1 to 200).</summary>
        public const string InvalidLimit = "invalid_limit";
        /// <summary>A <c>before</c> that is not a record id from an earlier page.</summary>
        public const string InvalidCursor = "invalid_cursor";
        public const string InvalidDisplayName = "invalid_display_name";
        /// <summary>A sign-in the identity service refused as malformed.</summary>
        public const string InvalidRequest = "invalid_request";

        // Who is asking (HTTP 401, 403).

        /// <summary>No project key was sent (HTTP 401).</summary>
        public const string MissingApiKey = "missing_api_key";
        /// <summary>A key no project has, or a revoked one (HTTP 401).</summary>
        public const string InvalidApiKey = "invalid_api_key";
        /// <summary>No player session was sent: sign in first (HTTP 401).</summary>
        public const string SessionRequired = "session_required";
        /// <summary>The session is unknown or expired: sign in again (HTTP 401).</summary>
        public const string SessionInvalid = "session_invalid";
        /// <summary>A sign-in whose credentials were refused (HTTP 401).</summary>
        public const string Unauthorized = "unauthorized";
        /// <summary>A support route was called with a key: only the dashboard's support view reaches it (HTTP 403).</summary>
        public const string SupportGrantRequired = "support_grant_required";
        /// <summary>The identity service refused this project (HTTP 403).</summary>
        public const string Forbidden = "forbidden";

        // The route itself (HTTP 404, 405, 501).

        public const string NoSuchRoute = "no_such_route";
        /// <summary>This is done at the website, not at the backend (HTTP 404 or 501).</summary>
        public const string ManagedByWebsite = "managed_by_website";
        public const string MethodNotAllowed = "method_not_allowed";

        // Size and rate (HTTP 413, 429).

        /// <summary>The request body is over its limit; <see cref="ServiceErrorDetail.maxBytes"/> is the limit (HTTP 413).</summary>
        public const string BodyTooLarge = "body_too_large";
        /// <summary>Too many requests; wait <see cref="HttpResult{T}.retryAfterSeconds"/> (HTTP 429).</summary>
        public const string RateLimited = "rate_limited";
        /// <summary>
        /// More requests for this player at once than the service runs and lets wait; nothing was done (HTTP 429).
        /// Sent again by the client itself (<see cref="ServiceHttp.busyRetries"/>): a game sees it only when every try
        /// was refused. Send fewer requests at once.
        /// </summary>
        public const string TooManyConcurrentRequests = "too_many_concurrent_requests";

        // In-flight limits: each answered before anything was sent, read or done, so the client sends the request again
        // by itself (ServiceHttp.busyRetries), like TooManyConcurrentRequests. A game sees one only when every try was
        // refused.

        /// <summary>The project's server, admin and grant requests running or waiting at once are at their limit (HTTP 429).</summary>
        public const string ProjectRequestsBusy = "project_requests_busy";
        /// <summary>The player already has the most file downloads and uploads in flight (HTTP 429).</summary>
        public const string TooManyFileTransfers = "too_many_file_transfers";
        /// <summary>The project's file bytes in flight are at their limit (HTTP 429).</summary>
        public const string ProjectFileTransfersBusy = "project_file_transfers_busy";
        /// <summary>The service's file bytes in flight, every project together, are at their limit (HTTP 503).</summary>
        public const string FileTransfersBusy = "file_transfers_busy";
        /// <summary>The player (or network) already has the most large answers and file transfers in flight (HTTP 429).</summary>
        public const string TooManyLargeAnswers = "too_many_large_answers";
        /// <summary>The project's large answers and file transfers in flight are at their limit (HTTP 429).</summary>
        public const string ProjectLargeAnswersBusy = "project_large_answers_busy";
        /// <summary>The service's large answers and file transfers in flight are at their limit (HTTP 503).</summary>
        public const string LargeAnswersBusy = "large_answers_busy";

        // Failures of the service's own: send the same request again (HTTP 5xx).

        /// <summary>A failure of the service; nothing else is said (HTTP 500).</summary>
        public const string InternalError = "internal_error";
        /// <summary>The identity service could not be reached (HTTP 503).</summary>
        public const string IdentityUnavailable = "identity_unavailable";
        /// <summary>A store could not be reached (HTTP 503).</summary>
        public const string Unavailable = "unavailable";
        /// <summary>
        /// The service had no database connection free in time; nothing was done (HTTP 503). Sent again by the client
        /// itself (<see cref="ServiceHttp.busyRetries"/>): a game sees it only when every try found it busy.
        /// </summary>
        public const string DatabaseBusy = "database_busy";
        /// <summary>
        /// The change could not be written to the privacy log or the change history. For a deletion nothing past
        /// the data is done yet and sending it again is safe; an admin's configuration change stands; a server's
        /// stats write that would have created a stat did nothing at all, so sending it again is safe (HTTP 503).
        /// </summary>
        public const string NotRecorded = "not_recorded";
        /// <summary>The file is being replaced right now (HTTP 503).</summary>
        public const string FileChanging = "file_changing";
        /// <summary>The data is deleted, the account at the identity service not yet: send it again (HTTP 502 or 503).</summary>
        public const string AccountNotDeleted = "account_not_deleted";
        /// <summary>
        /// The account is deleted, but something written while it was being deleted could not be removed. Your
        /// game server finishes it by deleting the player (HTTP 500).
        /// </summary>
        public const string DeletionIncomplete = "deletion_incomplete";
        /// <summary>
        /// The player's account was deleted while this request ran: what it wrote was removed again, unless written
        /// again since, and nothing else (HTTP 410).
        /// </summary>
        public const string AccountDeleted = "account_deleted";
        /// <summary>
        /// The player's account is being deleted right now; nothing was written. Send it again in a moment: an old
        /// session is then refused for good, a new account under the same id goes through (HTTP 409, Retry-After).
        /// </summary>
        public const string AccountBeingDeleted = "account_being_deleted";
        /// <summary>A conflict that named no code of its own (HTTP 409).</summary>
        public const string Conflict = "conflict";
        /// <summary>The service does not do that here (HTTP 501).</summary>
        public const string NotImplemented = "not_implemented";

        // Server tickets.

        /// <summary>Not shaped like a ticket (HTTP 400).</summary>
        public const string InvalidTicket = "invalid_ticket";
        /// <summary>The ticket does not prove this player: unknown, expired, already used or another player's. Always the same (HTTP 403).</summary>
        public const string TicketRejected = "ticket_rejected";
        /// <summary>
        /// The player is banned by the game's server (HTTP 403): on every player request but deleting the account and
        /// the export, on sign-in to a standalone backend, and on a real ticket of theirs. The error's <c>expiresAt</c>
        /// says until when (null: for good).
        /// </summary>
        public const string PlayerBanned = "player_banned";
        /// <summary>The player already holds <see cref="PlayerDataLimits.MaxTicketsPerPlayer"/> unused tickets (HTTP 403).</summary>
        public const string TicketLimit = "ticket_limit";

        // Stats and leaderboards.

        /// <summary>
        /// No stat of that name is defined in this project and scope, or it was removed: a player's write or a
        /// leaderboard read. A server's write creates the stat instead (HTTP 404).
        /// </summary>
        public const string UnknownStat = "unknown_stat";
        /// <summary>
        /// A server's write would create a stat, and the project and scope already have <see cref="PlayerDataLimits.MaxStats"/>;
        /// <see cref="ServiceErrorDetail.index"/> and <see cref="ServiceErrorDetail.name"/> say which. Nothing was changed (HTTP 403).
        /// </summary>
        public const string StatLimit = "stat_limit";
        /// <summary>The stat definitions sent are not valid; the error says where and why (HTTP 400).</summary>
        public const string InvalidStats = "invalid_stats";
        /// <summary>A stat name breaks the naming rule (<see cref="PlayerDataName"/>) (HTTP 400).</summary>
        public const string InvalidStatName = "invalid_stat_name";
        /// <summary>A stat value is not a whole number within <see cref="PlayerDataLimits.MaxStatValue"/> (HTTP 400).</summary>
        public const string InvalidStatValue = "invalid_stat_value";
        /// <summary>A stats update is not an object with a name and a value (HTTP 400).</summary>
        public const string InvalidUpdate = "invalid_update";
        /// <summary>A stats update names the same stat twice (HTTP 400).</summary>
        public const string DuplicateStat = "duplicate_stat";
        /// <summary>More than <see cref="PlayerDataLimits.MaxStatUpdates"/> updates in one request (HTTP 400).</summary>
        public const string TooManyUpdates = "too_many_updates";
        /// <summary>A sum would leave the range a stat holds; nothing was changed (HTTP 400).</summary>
        public const string StatOutOfRange = "stat_out_of_range";
        /// <summary>
        /// A write would leave the stat's own <see cref="StatDefinition.min"/> or <see cref="StatDefinition.max"/>: a sum by
        /// the total it would store, the others by the value sent. <see cref="ServiceErrorDetail.index"/>,
        /// <see cref="ServiceErrorDetail.name"/>, <see cref="ServiceErrorDetail.min"/> and <see cref="ServiceErrorDetail.max"/>
        /// say which stat and its bounds. Nothing was changed (HTTP 400).
        /// </summary>
        public const string StatOutOfBounds = "stat_out_of_bounds";
        /// <summary>
        /// A write would move the stat further than its <see cref="StatDefinition.maxChange"/>.
        /// <see cref="ServiceErrorDetail.index"/>, <see cref="ServiceErrorDetail.name"/> and
        /// <see cref="ServiceErrorDetail.maxChange"/> say which stat and its limit. Nothing was changed (HTTP 400).
        /// </summary>
        public const string StatChangeTooLarge = "stat_change_too_large";
        /// <summary>A leaderboard offset out of range (0 to <see cref="PlayerDataLimits.MaxLeaderboardOffset"/>) (HTTP 400).</summary>
        public const string InvalidOffset = "invalid_offset";
        /// <summary>An around-me radius out of range (0 to <see cref="PlayerDataLimits.MaxLeaderboardRadius"/>) (HTTP 400).</summary>
        public const string InvalidRadius = "invalid_radius";
        /// <summary>A period that is not "current" or "previous", or "previous" of a stat that never resets (HTTP 400).</summary>
        public const string InvalidPeriod = "invalid_period";
        /// <summary>A query parameter the route does not take (HTTP 400).</summary>
        public const string UnknownParameter = "unknown_parameter";
        /// <summary>A query parameter given twice (HTTP 400).</summary>
        public const string DuplicateParameter = "duplicate_parameter";
        /// <summary>
        /// The stat definitions (or the item catalog) kept changing while a stats update (or an inventory change) was
        /// written; nothing was changed: send it again (HTTP 409).
        /// </summary>
        public const string DefinitionsChanged = "definitions_changed";

        // Friends.

        /// <summary>A player asking, accepting, following or blocking themselves (HTTP 400).</summary>
        public const string CannotFriendSelf = "cannot_friend_self";
        /// <summary>The player blocked this one: unblock before asking or accepting. Never said to the one blocked (HTTP 409).</summary>
        public const string Blocked = "blocked";
        /// <summary>The player has <see cref="PlayerDataLimits.MaxFriendsPerPlayer"/> friends plus requests sent (HTTP 403).</summary>
        public const string FriendLimit = "friend_limit";
        /// <summary>The player follows <see cref="PlayerDataLimits.MaxFollowingPerPlayer"/> players (HTTP 403).</summary>
        public const string FollowingLimit = "following_limit";
        /// <summary>The player blocked <see cref="PlayerDataLimits.MaxBlockedPerPlayer"/> players (HTTP 403).</summary>
        public const string BlockedLimit = "blocked_limit";
        /// <summary>A follow of a player who asked the caller to be friends: accept or decline that first (HTTP 409).</summary>
        public const string RequestWaiting = "request_waiting";
        /// <summary>A friend code that is not 10 letters and digits once dashes and spaces are dropped (HTTP 400).</summary>
        public const string InvalidFriendCode = "invalid_friend_code";
        /// <summary>
        /// The project's friends are the other kind: one-way refuses requests, two-way refuses follows;
        /// <see cref="ServiceErrorDetail.mode"/> says which (HTTP 403).
        /// </summary>
        public const string FriendsMode = "friends_mode";

        // Entities.

        /// <summary>An entity id that is not <c>ent_</c> and 22 letters, digits, '_' or '-' (HTTP 400; checked before sending).</summary>
        public const string InvalidEntityId = "invalid_entity_id";
        /// <summary>A lookup of something that is neither a player id nor an entity id (HTTP 400; checked before sending).</summary>
        public const string InvalidId = "invalid_id";
        /// <summary>An entity name that is not 1-64 characters of plain text, once cleaned; <see cref="ServiceErrorDetail.field"/> is "name" (HTTP 400).</summary>
        public const string InvalidEntityName = "invalid_entity_name";
        /// <summary>
        /// The project's access policy declares no entity type of that name, or it is closed to players' clients
        /// (<see cref="PlayerAccess.None"/>): the same answer for both (HTTP 404).
        /// </summary>
        public const string UnknownEntityType = "unknown_entity_type";
        /// <summary>
        /// The player has the most entities of this type (<see cref="PlayerEntityType.maxPerPlayer"/>);
        /// <see cref="ServiceErrorDetail.limit"/> and <see cref="ServiceErrorDetail.type"/> say which (HTTP 403).
        /// </summary>
        public const string EntityLimit = "entity_limit";
        /// <summary>The player has <see cref="PlayerDataLimits.MaxEntitiesPerPlayer"/> entities of all types together (HTTP 403).</summary>
        public const string EntityTotalLimit = "entity_total_limit";
        /// <summary>
        /// A player deleting an entity that holds something the access policy keeps past account deletion (a ban on a
        /// character): only the game's server deletes it. Says nothing of what is kept (HTTP 409).
        /// </summary>
        public const string EntityRetained = "entity_retained";
        /// <summary>
        /// The type keeps names unique (<c>uniqueNames</c> in the access policy) and another entity of its pool holds the
        /// name, compared ignoring case, look-alike forms and invisible characters. <see cref="ServiceErrorDetail.field"/>
        /// is "name", <see cref="ServiceErrorDetail.pool"/> the pool. Nothing was created or renamed (HTTP 409).
        /// </summary>
        public const string NameTaken = "name_taken";
        /// <summary>
        /// A rename of a type with a <c>renameCost</c> takes <see cref="ServiceErrorDetail.amount"/> of
        /// <see cref="ServiceErrorDetail.item"/> from the player's own inventory, and the player has fewer. Nothing was
        /// changed (HTTP 402).
        /// </summary>
        public const string RenameItemRequired = "rename_item_required";
        /// <summary>
        /// The type's <c>renameCost</c> names an item the catalog cannot take now (<see cref="ServiceErrorDetail.item"/>):
        /// the studio fixes the catalog or the policy. Nothing was changed (HTTP 409).
        /// </summary>
        public const string RenameCostUnavailable = "rename_cost_unavailable";
        /// <summary>
        /// The player renamed themselves (or this entity) sooner than the project's <c>renameCooldown</c> allows:
        /// <see cref="ServiceErrorDetail.until"/> says when they may again. Nothing was changed, nothing was taken (HTTP 409).
        /// </summary>
        public const string RenameCooldown = "rename_cooldown";
        /// <summary>
        /// The project does not let players find each other by name (<c>players.findByName</c> in the access policy): use a
        /// friend code (HTTP 403).
        /// </summary>
        public const string FindByNameOff = "find_by_name_off";
        /// <summary>
        /// A studio freeing a name its holder goes by now: only an old name kept after a rename is freed; rename the
        /// holder instead (HTTP 409).
        /// </summary>
        public const string NameInUse = "name_in_use";
        /// <summary>
        /// A stat kept per player written through an entity's stats, or one kept per an entity type written through the
        /// player's or another type's. <see cref="ServiceErrorDetail.index"/>, <see cref="ServiceErrorDetail.name"/> and
        /// <see cref="ServiceErrorDetail.entity"/> (the type it is kept per; null: per player) say which. Nothing was changed (HTTP 400).
        /// </summary>
        public const string StatWrongEntity = "stat_wrong_entity";
        /// <summary>"Around me" or the friends board of a stat that ranks entities, not players (HTTP 400).</summary>
        public const string EntityLeaderboard = "entity_leaderboard";
        /// <summary>This deployment of the backend has no entities (HTTP 503).</summary>
        public const string EntitiesUnavailable = "entities_unavailable";

        // Items and inventory. Every refusal of a change changes nothing of it.

        /// <summary>The item catalog sent is not valid; the error says where and why (HTTP 400).</summary>
        public const string InvalidItems = "invalid_items";
        /// <summary>An operation's item breaks the naming rule (<see cref="PlayerDataName"/>) (HTTP 400; checked before sending).</summary>
        public const string InvalidItemName = "invalid_item_name";
        /// <summary>An item appears twice in one change (HTTP 400; checked before sending).</summary>
        public const string DuplicateItem = "duplicate_item";
        /// <summary>An amount that is not a whole number from 1 to <see cref="PlayerDataLimits.MaxItemCount"/> (HTTP 400; checked before sending).</summary>
        public const string InvalidAmount = "invalid_amount";
        /// <summary>
        /// A purchase's expected price that is not 1 to <see cref="PlayerDataLimits.MaxPriceCurrencies"/> currencies,
        /// each a whole number from 1 to <see cref="PlayerDataLimits.MaxItemCount"/> (HTTP 400; checked before sending).
        /// </summary>
        public const string InvalidPrice = "invalid_price";
        /// <summary>
        /// An item kept per player changed through an entity's inventory, or one kept per an entity type through the
        /// player's or another type's. <see cref="ServiceErrorDetail.index"/>, <see cref="ServiceErrorDetail.item"/> and
        /// <see cref="ServiceErrorDetail.entity"/> (the type it is kept per; null: per player) say which (HTTP 400).
        /// </summary>
        public const string ItemWrongEntity = "item_wrong_entity";
        /// <summary>A purchase of an item with no price: it is only ever granted (HTTP 400).</summary>
        public const string NotForSale = "not_for_sale";
        /// <summary>
        /// A purchase's expected price is not the catalog's price for the item (an amount, a currency missing or extra).
        /// <see cref="ServiceErrorDetail.index"/>, <see cref="ServiceErrorDetail.item"/> and
        /// <see cref="ServiceErrorDetail.price"/> (the catalog's current price for one) say which. Show the new price
        /// and let the player decide again (HTTP 409).
        /// </summary>
        public const string PriceChanged = "price_changed";
        /// <summary>A price times an amount, or a stack's count, would pass <see cref="PlayerDataLimits.MaxItemCount"/> (HTTP 400).</summary>
        public const string ItemOutOfRange = "item_out_of_range";
        /// <summary>
        /// No item of that name is in the project's catalog, or it is kept per an entity type closed to players (the same
        /// answer). A server never adds one (HTTP 404).
        /// </summary>
        public const string UnknownItem = "unknown_item";
        /// <summary>
        /// A change would leave a count below 0: the item consumed, or the currency a purchase pays with
        /// (<see cref="ServiceErrorDetail.item"/> names it) (HTTP 409).
        /// </summary>
        public const string InsufficientItems = "insufficient_items";
        /// <summary>
        /// A change would leave a stack above its <see cref="ItemDefinition.maxStack"/>, and above what it held;
        /// <see cref="ServiceErrorDetail.item"/> and <see cref="ServiceErrorDetail.maxStack"/> say which (HTTP 409).
        /// </summary>
        public const string StackLimit = "stack_limit";
        /// <summary>
        /// A purchase of an item the catalog marks <see cref="ItemDefinition.listed"/> false, by a player or the game's
        /// server: not for sale now (still granted, held, consumed and traded) (HTTP 400).
        /// </summary>
        public const string NotListed = "not_listed";
        /// <summary>
        /// A grant or purchase would leave a timed item running more than ten years from now;
        /// <see cref="ServiceErrorDetail.max"/> is that, in seconds (HTTP 409).
        /// </summary>
        public const string DurationLimit = "duration_limit";
        /// <summary>
        /// A purchase past the item's <see cref="ItemDefinition.purchaseLimit"/> in the current UTC period;
        /// <see cref="ServiceErrorDetail.item"/>, <see cref="ServiceErrorDetail.limit"/> and <see cref="ServiceErrorDetail.per"/>
        /// say which. Two purchases at once never pass it together (HTTP 409).
        /// </summary>
        public const string PurchaseLimit = "purchase_limit";
        /// <summary>A consume of a timed item (it runs out, or a server revokes it) or of a bundle (never held), by anyone (HTTP 400).</summary>
        public const string NotConsumable = "not_consumable";
        /// <summary>A revoke of an item that is not timed (HTTP 400).</summary>
        public const string NotTimed = "not_timed";
        /// <summary>An instance id that is not <c>ins_</c> and 22 characters (HTTP 400; checked before sending).</summary>
        public const string InvalidInstance = "invalid_instance";
        /// <summary>An instance named twice in one change or offer; <see cref="ServiceErrorDetail.instance"/> names it (HTTP 400; checked before sending).</summary>
        public const string DuplicateInstance = "duplicate_instance";
        /// <summary>
        /// More than <see cref="PlayerDataLimits.MaxInstancesPerRequest"/> instances named, or created (bundles and
        /// <see cref="ItemDefinition.consumeGrants"/> included), by one change; <see cref="ServiceErrorDetail.limit"/> (HTTP 400).
        /// </summary>
        public const string TooManyInstances = "too_many_instances";
        /// <summary>
        /// A grant's or update's data that is not a JSON object of at most <see cref="PlayerDataLimits.MaxInstanceDataBytes"/>
        /// bytes (HTTP 400; checked before sending).
        /// </summary>
        public const string InvalidInstanceData = "invalid_instance_data";
        /// <summary>
        /// An instanced item consumed by amount (it is consumed by id, <see cref="InventoryOperation.ConsumeInstances"/>),
        /// or offered in a trade by amount (it is traded by id, <see cref="TradeLine.Instance"/>) (HTTP 400).
        /// </summary>
        public const string InstancesRequired = "instances_required";
        /// <summary>Instance ids (a consume) or data (a grant) for an item that is not instanced (HTTP 400).</summary>
        public const string NotInstanced = "not_instanced";
        /// <summary>
        /// A change would leave the holder with more than <see cref="PlayerDataLimits.MaxInstancesPerHolder"/> instances
        /// of all items together; <see cref="ServiceErrorDetail.limit"/> (HTTP 409).
        /// </summary>
        public const string InstanceLimit = "instance_limit";
        /// <summary>
        /// A player's consume, or a price paid, would take units received in a trade that are still held
        /// (<see cref="InventoryStack.held"/>); <see cref="ServiceErrorDetail.item"/> and, for an instance,
        /// <see cref="ServiceErrorDetail.instance"/>. A server's takes them (HTTP 409).
        /// </summary>
        public const string ItemHeld = "item_held";

        // Trading. A refusal never says what is on the other player's side.

        /// <summary>The game does not trade (<see cref="TradingSettings.with"/> is <see cref="TradeWith.None"/>) (HTTP 403).</summary>
        public const string TradingDisabled = "trading_disabled";
        /// <summary>
        /// This offer cannot be made, or accepted, between these two: a block, or with <see cref="TradeWith.Friends"/>
        /// not friends, or no such player. Always the same answer: it never says which (HTTP 403).
        /// </summary>
        public const string TradeRefused = "trade_refused";
        /// <summary>An offer to oneself, or sides that are not lists of lines; <see cref="ServiceErrorDetail.side"/> (HTTP 400; checked before sending).</summary>
        public const string InvalidTrade = "invalid_trade";
        /// <summary>A side with more lines than the game's <see cref="TradingSettings.maxLines"/>; <see cref="ServiceErrorDetail.side"/> and <see cref="ServiceErrorDetail.limit"/> (HTTP 400).</summary>
        public const string TooManyLines = "too_many_lines";
        /// <summary>A line that is neither <c>{ item, amount }</c> nor <c>{ instance }</c> (HTTP 400; checked before sending).</summary>
        public const string InvalidTradeLine = "invalid_trade_line";
        /// <summary>An <c>expiresIn</c> outside 300 seconds to the game's <see cref="TradingSettings.offerTtl"/>; <see cref="ServiceErrorDetail.min"/>, <see cref="ServiceErrorDetail.max"/> (HTTP 400).</summary>
        public const string InvalidExpiresIn = "invalid_expires_in";
        /// <summary>
        /// A line names an item that is not <see cref="ItemDefinition.tradable"/>, not in the catalog, kept per entity, or
        /// a currency while the game trades none; <see cref="ServiceErrorDetail.side"/>, <see cref="ServiceErrorDetail.index"/>,
        /// <see cref="ServiceErrorDetail.item"/> (HTTP 400).
        /// </summary>
        public const string NotTradable = "not_tradable";
        /// <summary>The sender has the game's <see cref="TradingSettings.maxOpenOffers"/> open; <see cref="ServiceErrorDetail.limit"/> (HTTP 409).</summary>
        public const string OpenOfferLimit = "open_offer_limit";
        /// <summary>The sender has <see cref="TradingSettings.maxOffersPerPair"/> open to this player; <see cref="ServiceErrorDetail.limit"/> (HTTP 409).</summary>
        public const string PairOfferLimit = "pair_offer_limit";
        /// <summary>
        /// What the trade moves is no longer held as offered (or would not fit); never says which, nor on which side.
        /// Nothing changed and the offer stays open. When offering: the sender does not hold what they give (HTTP 409).
        /// </summary>
        public const string TradeUnavailable = "trade_unavailable";
        /// <summary>The offer is not open (or not waiting for approval); <see cref="ServiceErrorDetail.state"/> says where it is (HTTP 409).</summary>
        public const string TradeClosed = "trade_closed";
        /// <summary>
        /// A line above the item's <see cref="TradingSettings.dailyLimit"/>, or the caller's own trades today plus this one
        /// would pass it; <see cref="ServiceErrorDetail.item"/>, <see cref="ServiceErrorDetail.limit"/>,
        /// <see cref="ServiceErrorDetail.side"/> (HTTP 409).
        /// </summary>
        public const string DailyLimit = "daily_limit";
        /// <summary>This deployment cannot see blocks from its inventory store, so it trades nothing (HTTP 503).</summary>
        public const string TradesUnavailable = "trades_unavailable";

        // Seasons and battle passes.

        /// <summary>The season calendar sent is not valid; the error says where and why (HTTP 400).</summary>
        public const string InvalidSeasons = "invalid_seasons";
        /// <summary>
        /// A calendar change would change a season that started in a way that is never allowed; <see cref="ServiceErrorDetail.season"/>
        /// names it. See <c>BackendAdminClient.CheckSeasonCalendarAsync</c> (HTTP 409).
        /// </summary>
        public const string SeasonStarted = "season_started";
        /// <summary>The stored calendar cannot be read: replace or remove it with <c>confirm</c> (HTTP 409).</summary>
        public const string SeasonsUnreadable = "seasons_unreadable";
        /// <summary><c>?confirm=</c> with any value but <c>true</c> (HTTP 400).</summary>
        public const string InvalidConfirm = "invalid_confirm";
        /// <summary>A write to a stat with <see cref="StatReset.Season"/> (or its board) while no season runs (HTTP 409).</summary>
        public const string NoSeason = "no_season";
        /// <summary>
        /// A pass item granted or bought while its season is not running, or a claim before the season starts or after its
        /// claims closed; <see cref="ServiceErrorDetail.season"/> (HTTP 409).
        /// </summary>
        public const string SeasonClosed = "season_closed";
        /// <summary>A claim of a season with no battle pass at the holder's level; <see cref="ServiceErrorDetail.season"/> (HTTP 404).</summary>
        public const string UnknownSeason = "unknown_season";
        /// <summary>
        /// The battle pass's season is not in the calendar, or its stat does not fit (it must reset each season, be written by
        /// the server, sum or max); <see cref="ServiceErrorDetail.season"/>, <see cref="ServiceErrorDetail.stat"/> (HTTP 409).
        /// </summary>
        public const string SeasonMisconfigured = "season_misconfigured";
        /// <summary>A claim's tiers that are not 1 to <see cref="PlayerDataLimits.MaxPassTiers"/> distinct tier numbers of the pass (HTTP 400; checked before sending as far as known).</summary>
        public const string InvalidTiers = "invalid_tiers";
        /// <summary>A tier named that the progress has not unlocked; <see cref="ServiceErrorDetail.tier"/>, <see cref="ServiceErrorDetail.at"/>, <see cref="ServiceErrorDetail.progress"/> (HTTP 409).</summary>
        public const string TierLocked = "tier_locked";
        /// <summary>A tier named with nothing left to claim; <see cref="ServiceErrorDetail.tier"/> (HTTP 409).</summary>
        public const string TierClaimed = "tier_claimed";
        /// <summary>A tier named whose only rewards left are premium, without the pass; <see cref="ServiceErrorDetail.tier"/>, <see cref="ServiceErrorDetail.pass"/> (HTTP 409).</summary>
        public const string PassRequired = "pass_required";
        /// <summary>A claim would create more than 25 instances: name fewer tiers; <see cref="ServiceErrorDetail.limit"/> (HTTP 409).</summary>
        public const string ClaimTooLarge = "claim_too_large";
        /// <summary>A negative write to a sum stat a battle pass reads as its progress: progress only grows (HTTP 400).</summary>
        public const string StatOnlyGrows = "stat_only_grows";

        // Payments: real money into the catalog. Nothing is granted by a refusal.

        /// <summary>This deployment takes no payments (no payments key), or a provider is not set up for this game (HTTP 503).</summary>
        public const string PaymentsUnavailable = "payments_unavailable";
        /// <summary>A platform that is not one of <see cref="PaymentPlatform"/> (HTTP 400; checked before sending).</summary>
        public const string InvalidPlatform = "invalid_platform";
        /// <summary>No such payment provider in this backend; <see cref="ServiceErrorDetail.provider"/> when it was a plain id (HTTP 404).</summary>
        public const string UnknownProvider = "unknown_provider";
        /// <summary>
        /// A receipt provider sent to checkout, or a checkout provider to redeem; <see cref="ServiceErrorDetail.provider"/>
        /// and <see cref="ServiceErrorDetail.flow"/> say which way it takes (HTTP 400).
        /// </summary>
        public const string ProviderFlow = "provider_flow";
        /// <summary>The provider is not switched on in this project and scope (the test store never is in <c>production</c>) (HTTP 409).</summary>
        public const string ProviderUnavailable = "provider_unavailable";
        /// <summary>No such product is sold through the provider here; <see cref="ServiceErrorDetail.product"/> (HTTP 404).</summary>
        public const string UnknownProduct = "unknown_product";
        /// <summary>
        /// The order's product is no longer in the catalog: a checkout paid for it is kept <see cref="PurchaseOrderState.Paid"/>
        /// and not granted yet; <see cref="ServiceErrorDetail.product"/> (HTTP 409).
        /// </summary>
        public const string ProductUnavailable = "product_unavailable";
        /// <summary>One player may buy the product only <see cref="ServiceErrorDetail.limit"/> times; <see cref="ServiceErrorDetail.product"/> (HTTP 409).</summary>
        public const string ProductLimit = "product_limit";
        /// <summary>
        /// This store transaction was redeemed already by another player. The same player redeeming it again gets their
        /// order back (a success), not this (HTTP 409).
        /// </summary>
        public const string ReceiptUsed = "receipt_used";
        /// <summary>A sandbox (test) payment in the <c>production</c> scope: never granted there (HTTP 409).</summary>
        public const string SandboxPayment = "sandbox_payment";
        /// <summary>No order of this id for this player (HTTP 404).</summary>
        public const string OrderNotFound = "order_not_found";
        /// <summary>The order is no longer pending (finished, failed or refunded); <see cref="ServiceErrorDetail.state"/> says where it is (HTTP 409).</summary>
        public const string OrderClosed = "order_closed";
        /// <summary>The store has not confirmed the payment yet: finish again in a moment (HTTP 402).</summary>
        public const string PaymentPending = "payment_pending";
        /// <summary>The player has <see cref="PlayerDataLimits.MaxPendingOrders"/> checkouts waiting: finish or cancel one first (HTTP 409).</summary>
        public const string TooManyPendingOrders = "too_many_pending_orders";
        /// <summary>This provider tells the backend itself when an order is paid (a web checkout): there is nothing to finish (HTTP 400).</summary>
        public const string NotFinishable = "not_finishable";
        /// <summary>The store could not be reached or answered something unexpected; nothing was charged or granted here. Try again (HTTP 502).</summary>
        public const string StoreUnavailable = "store_unavailable";
        /// <summary>The store refused the studio's credentials (HTTP 502).</summary>
        public const string StoreAuthFailed = "store_auth_failed";
        /// <summary>The provider's settings for this game are not usable (HTTP 500 or 502).</summary>
        public const string PaymentSettingsInvalid = "payment_settings_invalid";
        /// <inheritdoc cref="PaymentSettingsInvalid"/>
        public const string SettingsInvalid = "settings_invalid";
        /// <summary>The provider's settings cannot be read on this deployment (HTTP 503).</summary>
        public const string PaymentSettingsUnreadable = "payment_settings_unreadable";
        /// <summary>The receipt is not one the store issued, or not well formed (HTTP 400).</summary>
        public const string ReceiptInvalid = "receipt_invalid";
        /// <summary>The receipt is for another app (bundle id, package name) (HTTP 400).</summary>
        public const string ReceiptNotOurs = "receipt_not_ours";
        /// <summary>The store refunded or revoked this purchase (HTTP 402).</summary>
        public const string ReceiptRevoked = "receipt_revoked";
        /// <summary>The receipt is longer than the store's ever are (HTTP 400; checked before sending).</summary>
        public const string ReceiptTooLarge = "receipt_too_large";
        /// <summary>A subscription or other kind of purchase the backend does not take yet (HTTP 400).</summary>
        public const string ReceiptTypeUnsupported = "receipt_type_unsupported";
        /// <summary>An App Store purchase shared by Family Sharing: only the buyer's own transaction is redeemed; nothing was granted (HTTP 400).</summary>
        public const string ReceiptFamilyShared = "receipt_family_shared";
        /// <summary>
        /// The purchase carries another player's buyer token (<see cref="PaymentProviderOption.buyerToken"/>): it was bought
        /// for another account. Nothing was granted and the purchase stays its buyer's: do not finish it (HTTP 400).
        /// </summary>
        public const string ReceiptOtherBuyer = "receipt_other_buyer";
        /// <summary>
        /// The purchase was made without the player's buyer token and the studio requires one (the provider's
        /// <c>requireBuyerToken</c> setting); nothing was granted (HTTP 400). Set it before buying: <see cref="PlayerPurchasesService.PrepareStoreAsync"/>.
        /// </summary>
        public const string ReceiptBuyerMissing = "receipt_buyer_missing";
        /// <summary>Buying on Steam needs a Steam sign-in or a <c>steamTicket</c> (<see cref="PurchaseFields.SteamCheckout"/>) (HTTP 400).</summary>
        public const string SteamIdRequired = "steam_id_required";
        /// <summary>The Steam ticket is not hex, or Steam did not accept it for this game (HTTP 400).</summary>
        public const string SteamTicketInvalid = "steam_ticket_invalid";
        /// <summary>This Steam account cannot make purchases (HTTP 409).</summary>
        public const string SteamPurchaseLocked = "steam_purchase_locked";
        /// <summary>The order was not started on Steam (HTTP 409).</summary>
        public const string SteamOrderUnknown = "steam_order_unknown";
        /// <summary>The product has no price in the currency the store or the player asked for (HTTP 400 or 409).</summary>
        public const string CurrencyUnavailable = "currency_unavailable";
        /// <summary>A currency that is not an ISO 4217 code in upper case (HTTP 400; checked before sending).</summary>
        public const string InvalidCurrency = "invalid_currency";
        /// <summary>A country that is not an ISO 3166-1 alpha-2 code in upper case (HTTP 400).</summary>
        public const string InvalidCountry = "invalid_country";
        /// <summary>An Xsolla Store purchase needs the player's country (HTTP 400).</summary>
        public const string CountryRequired = "country_required";
        /// <summary>A finish whose fields the provider does not take (the test store: only <c>approve</c>) (HTTP 400).</summary>
        public const string InvalidFinish = "invalid_finish";
    }
}
