using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Networking;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// Publishes a web build of the game to PurrNet and gives back a link anyone can play it from: what
    /// Tools > PurrNet > Publish Web Game does, as calls for editor scripts, CI and AI agents.
    /// <code>
    /// var built = WebGamePublisher.Build();                       // null when it worked, else what to fix
    /// var published = await WebGamePublisher.PublishAsync(title: "My game");
    /// Debug.Log(published.ok ? published.url : published.error);
    /// </code>
    /// With a project (the editor signed in, <see cref="PurrBackendEditor.StartSignInAsync"/>) the game stays up. With
    /// none it needs no account and is temporary: it is deleted after days without a play. Publishing again updates the
    /// same link.
    /// </summary>
    public static class WebGamePublisher
    {
        /// <summary>Where <see cref="Build"/> puts the web build, inside the Unity project and outside its Assets.</summary>
        public const string DefaultFolder = "Builds/WebGame";

        /// <summary>What <see cref="Build"/> answers when it had to switch the project to the Web platform first.</summary>
        public const string SwitchedToWeb = "The project was switched to the Web platform: build again once Unity has finished compiling.";

        // The links published from this machine and, for temporary games, the token that manages them. UserSettings is one
        // person's own and is left out of version control by Unity's own ignore file.
        internal const string NotePath = "UserSettings/PurrNetWebGames.json";

        const int Attempts = 5;
        const int LongestWaitSeconds = 60;
        const int ParallelUploads = 4;
        // The most the website answers for in one request.
        const int GamesPerAsk = 20;
        const int RequestTimeoutSeconds = 300;

        // What Unity writes beside a build and names itself, and what systems leave behind.
        static readonly Regex Skipped = new Regex(@"^\.|^__MACOSX$|^Thumbs\.db$|^desktop\.ini$|_(DoNotShip|ButDontShipItWithYourGame)$", RegexOptions.CultureInvariant);

        public sealed class Published
        {
            public bool ok;
            /// <summary>The link to play the game.</summary>
            public string url;
            /// <summary>Whether the game belongs to no project and is deleted after <see cref="daysWithoutPlay"/> days without a play.</summary>
            public bool temporary;
            public int daysWithoutPlay;
            /// <summary>For a temporary game: the page that moves it into a project. Whoever has this link manages the game.</summary>
            public string keepUrl;
            /// <summary>For a project's game: the page that shows it to everybody on purrnet.dev/games. It is not there by itself.</summary>
            public string listUrl;
            public string code;
            /// <summary>What went wrong and what to do; null when <see cref="ok"/>.</summary>
            public string error;
        }

        /// <summary>A game published from this Unity project that is still in no PurrNet project.</summary>
        [Serializable]
        public sealed class TemporaryGame
        {
            public string gameId;
            public string title;
            public string url;
        }

        internal sealed class Request
        {
            public string method;
            public string url;
            public string token;
            public string contentType;
            public byte[] body;
        }

        internal sealed class Response
        {
            /// <summary>0 when nothing came back.</summary>
            public long status;
            public string text;
            public int retryAfterSeconds;
        }

        // How requests go out and how a wait passes. Tests set them.
        internal static Func<Request, Task<Response>> send = SendWithUnity;
        internal static Func<int, Task> wait = seconds => Task.Delay(TimeSpan.FromSeconds(seconds));

        sealed class Refused : Exception
        {
            public readonly string code;
            public Refused(string code, string message) : base(message) => this.code = code;
        }

        sealed class Note
        {
            [JsonProperty("gameId")] public string gameId;
            [JsonProperty("manageToken")] public string manageToken;
        }

        sealed class Plan
        {
            [JsonProperty("gameId")] public string gameId;
            [JsonProperty("buildId")] public string buildId;
            [JsonProperty("uploadToken")] public string uploadToken;
            [JsonProperty("manageToken")] public string manageToken;
            [JsonProperty("chunkBytes")] public int chunkBytes;
            [JsonProperty("files")] public PlannedFile[] files;
        }

        internal sealed class PlannedFile
        {
            [JsonProperty("idx")] public int idx;
            [JsonProperty("path")] public string path;
            [JsonProperty("size")] public long size;
            [JsonProperty("chunks")] public int chunks;
        }

        /// <summary>Whether this Unity version has its Web build support installed.</summary>
        public static bool canBuild => BuildPipeline.IsBuildTargetSupported(BuildTargetGroup.WebGL, BuildTarget.WebGL);

        /// <summary>
        /// Builds the scenes of the build settings for the web. Null when it worked, else what went wrong. It replaces
        /// what <paramref name="folder"/> held only when an earlier call built that (or it is empty). In a project on another
        /// platform the first call only switches it to Web and answers <see cref="SwitchedToWeb"/>: call it again once
        /// Unity has finished compiling.
        /// </summary>
        public static string Build(string folder = DefaultFolder)
        {
            if (!canBuild) return $"Unity {Application.unityVersion} has no Web build support: add the \"Web Build Support\" module to it in the Unity Hub.";
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            if (scenes.Length == 0) return "No scene is in the build: add the game's scenes in File > Build Profiles (Scene List).";
            var problem = FolderProblem(folder);
            if (problem != null) return problem;
            // Built from another platform, scripts with fields only the web has fail the build. Switching recompiles them.
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.WebGL)
                return EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.WebGL, BuildTarget.WebGL)
                    ? SwitchedToWeb
                    : "Unity could not switch the project to the Web platform: switch it in File > Build Profiles; the Console says why.";
            if (EditorApplication.isCompiling) return "Unity is still compiling scripts: build once it has finished.";
            // A file of the last build that this one does not write would be published with it.
            try
            {
                EmptyFolder(folder);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return $"The last web build in {folder} could not be deleted: {e.Message} Close what uses it and build again.";
            }
            var report = WithoutLinkTimeOptimization(() => BuildPipeline.BuildPlayer(new BuildPlayerOptions { scenes = scenes, locationPathName = folder, target = BuildTarget.WebGL, targetGroup = BuildTargetGroup.WebGL }));
            // Again: Unity may have cleared the folder itself.
            if (Directory.Exists(folder)) MarkFolder(folder);
            return report.summary.result == BuildResult.Succeeded
                ? null
                : $"The web build failed ({report.summary.result}, {report.summary.totalErrors} errors): the Console says why.";
        }

        // "with LTO" links on one core and takes 20 minutes and more in a real game, for a slightly smaller download. The
        // setting is the editor's, so it stays on after a release build made with it. Read by name: its class is only
        // there with Web Build Support installed.
        internal static T WithoutLinkTimeOptimization<T>(Func<T> build)
        {
            const string platform = "WebGL", name = "CodeOptimization", slow = "LTO";
            var chosen = EditorUserBuildSettings.GetPlatformSettings(platform, name) ?? "";
            if (!chosen.EndsWith(slow, StringComparison.OrdinalIgnoreCase)) return build();
            EditorUserBuildSettings.SetPlatformSettings(platform, name, chosen.Substring(0, chosen.Length - slow.Length));
            try
            {
                return build();
            }
            finally
            {
                EditorUserBuildSettings.SetPlatformSettings(platform, name, chosen);
            }
        }

        // Says that Build made the folder, so its content may go with the next build. Never published: hidden files are left out.
        internal const string BuildMark = ".purrnet-web-build";

        static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        /// <summary>Why the folder's content may not be replaced by a build, or null.</summary>
        internal static string FolderProblem(string folder)
        {
            if (!Directory.Exists(folder)) return null;
            var inside = Path.GetFullPath(folder).TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(Application.dataPath).StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                return $"{folder} contains this Unity project: build to a folder of its own, such as {DefaultFolder}.";
            if (IsLink(folder)) return $"{folder} is a link to another folder: build to a folder of its own, such as {DefaultFolder}.";
            if (Directory.EnumerateFileSystemEntries(folder).Any() && !File.Exists(Path.Combine(folder, BuildMark)))
                return $"{folder} was not built by PurrNet, and building would delete what is in it: empty it yourself, or build to another folder.";
            return null;
        }

        /// <summary>Leaves the folder there with nothing but the mark in it.</summary>
        internal static void EmptyFolder(string folder)
        {
            var problem = FolderProblem(folder);
            if (problem != null) throw new InvalidOperationException(problem);
            Directory.CreateDirectory(folder);
            // First, so a build that fails halfway can be repeated.
            MarkFolder(folder);
            foreach (var path in Directory.GetFileSystemEntries(folder))
                if (Path.GetFileName(path) != BuildMark) Delete(path);
        }

        static void MarkFolder(string folder) => File.WriteAllText(Path.Combine(folder, BuildMark), "PurrNet made this folder and replaces what is in it with every web build.\n");

        // A link inside is removed itself, never what it leads to.
        static void Delete(string path)
        {
            if (!Directory.Exists(path))
            {
                File.Delete(path);
                return;
            }
            if (!IsLink(path))
                foreach (var inner in Directory.GetFileSystemEntries(path)) Delete(inner);
            Directory.Delete(path, false);
        }

        /// <summary>Publishes the web build in <paramref name="folder"/>.</summary>
        /// <param name="title">The game's name on its page; the project's product name when left out.</param>
        /// <param name="projectId">The PurrNet project that keeps the game, or null for a temporary one.</param>
        /// <param name="newLink">Publishes a new game instead of updating the one published before.</param>
        /// <param name="progress">From 0 to 1, on the main thread.</param>
        public static Task<Published> PublishAsync(string folder = DefaultFolder, string title = null, string projectId = null, bool newLink = false, Action<float> progress = null) =>
            OrProblem(() => Publish(folder, string.IsNullOrWhiteSpace(title) ? Application.productName : title.Trim(), projectId, newLink, progress));

        /// <summary>
        /// The temporary games published from this Unity project that are still up and in no PurrNet project, to offer
        /// with <see cref="KeepAsync"/>. Empty as well when PurrNet cannot say now. Needs no sign-in.
        /// </summary>
        public static async Task<TemporaryGame[]> FindTemporaryAsync()
        {
            var site = (PurrServicesSettings.serverUrl ?? "").TrimEnd('/');
            var notes = TemporaryNotes(ReadNotes(), site).Select(n => n.Value).Take(GamesPerAsk).ToArray();
            if (notes.Length == 0 || !ServiceHttp.IsSecureUrl(site)) return Array.Empty<TemporaryGame>();
            try
            {
                var answer = await Call<JObject>(site + "/api/web-games", "POST", null, new JObject { ["action"] = "show", ["games"] = JArray.FromObject(notes) });
                return answer["games"]?.ToObject<TemporaryGame[]>(JsonSerializer.Create()) ?? Array.Empty<TemporaryGame>();
            }
            catch (Refused)
            {
                return Array.Empty<TemporaryGame>();
            }
        }

        /// <summary>
        /// Moves a temporary game published from this Unity project into a PurrNet project of the signed-in account: it
        /// stays up at the same link, and publishing the same folder to that project updates it.
        /// </summary>
        public static Task<Published> KeepAsync(string gameId, string projectId) => OrProblem(() => Keep(gameId, projectId));

        static async Task<Published> Keep(string gameId, string projectId)
        {
            var session = Session("Sign in to PurrNet first: the game goes into a project of your account.");
            var site = Site();
            var note = TemporaryNotes(ReadNotes(), site).FirstOrDefault(n => n.Value.gameId == gameId).Value;
            if (note == null) throw new Refused("game_not_found", "This Unity project has published no such temporary game: open the link you got when you published it.");
            var done = await Call<JObject>(site + "/api/web-games", "POST", session, new JObject { ["action"] = "claim", ["projectId"] = projectId, ["gameId"] = gameId, ["manageToken"] = note.manageToken });
            // Read again: another publish may have written them meanwhile.
            var notes = ReadNotes();
            foreach (var old in TemporaryNotes(notes, site).Where(n => n.Value.gameId == gameId).ToArray())
            {
                notes.Remove(old.Key);
                var key = NoteKey(site, projectId, old.Key.Substring(NoteKey(site, null, "").Length));
                // A game the project already has from this folder keeps its link.
                if (!notes.ContainsKey(key)) notes[key] = new Note { gameId = gameId };
            }
            WriteNotes(notes);
            return new Published { ok = true, url = (string)done["url"], listUrl = ListUrl(site, projectId, gameId) };
        }

        static string NoteKey(string site, string projectId, string folderName) => site + " " + (projectId ?? "temporary") + " " + folderName;

        static IEnumerable<KeyValuePair<string, Note>> TemporaryNotes(Dictionary<string, Note> notes, string site) =>
            notes.Where(n => n.Key.StartsWith(NoteKey(site, null, ""), StringComparison.Ordinal) && n.Value?.gameId != null && n.Value.manageToken != null);

        static string ListUrl(string site, string projectId, string gameId) => $"{site}/dashboard/{projectId}/web-games?list={gameId}";

        static string Session(string problem)
        {
            var session = EditorPrefs.GetString(PurrBackendEditor.sessionPref, null);
            return string.IsNullOrEmpty(session) ? throw new Refused("sign_in_required", problem) : session;
        }

        // The sign-in goes with the request: only over https, except to this machine.
        static string Site()
        {
            var site = (PurrServicesSettings.serverUrl ?? "").TrimEnd('/');
            return ServiceHttp.IsSecureUrl(site) ? site : throw new Refused("not_configured", $"The PurrNet address \"{site}\" is not an https address: set it in Tools > PurrNet > PurrServices.");
        }

        static async Task<Published> OrProblem(Func<Task<Published>> work)
        {
            try
            {
                return await work();
            }
            catch (Refused refused)
            {
                return new Published { code = refused.code, error = refused.Message };
            }
            catch (IOException e)
            {
                return new Published { code = "file_problem", error = $"A file of the build could not be read or written: {e.Message}" };
            }
            catch (UnauthorizedAccessException e)
            {
                return new Published { code = "file_problem", error = $"A file of the build could not be read or written: {e.Message}" };
            }
        }

        static async Task<Published> Publish(string folder, string title, string projectId, bool newLink, Action<float> progress)
        {
            if (!File.Exists(Path.Combine(folder, "index.html")))
                throw new Refused("no_build", $"There is no web build in {folder} (no index.html): build the game for the web first.");
            var session = projectId == null ? null : Session("Sign in to PurrNet first, or publish without a project for a temporary link.");
            var site = Site();
            var notes = ReadNotes();
            // The folder too: publishing another build must not replace the game of the first.
            var noteKey = NoteKey(site, projectId, FolderName(folder));
            var known = newLink || !notes.TryGetValue(noteKey, out var note) ? null : note;
            var files = Files(folder);
            var list = JArray.FromObject(files.Select(f => new { path = f.path, size = f.size }));

            // Call sends the same body again after a lost answer: with the same id that is the same upload, not a second game.
            Task<Plan> Begin(Note game) => Call<Plan>(site + "/api/web-games", "POST", session, new JObject
            {
                ["requestId"] = NewRequestId(),
                ["action"] = "publish", ["title"] = title, ["projectId"] = projectId, ["gameId"] = game?.gameId, ["manageToken"] = game?.manageToken, ["files"] = list,
            });
            Plan plan;
            try
            {
                plan = await Begin(known);
            }
            catch (Refused refused) when (known != null && refused.code == "game_not_found")
            {
                // Deleted on the website, or a temporary game nobody played: a new one, with a new link.
                known = null;
                plan = await Begin(null);
            }
            var manageToken = plan.manageToken ?? known?.manageToken;
            // Before the upload, so one that is cut off can still be continued under the same link.
            notes[noteKey] = new Note { gameId = plan.gameId, manageToken = manageToken };
            WriteNotes(notes);
            // The website says which files it wants: only ones that were listed for it, never another file of this machine.
            var listed = files.ToDictionary(f => f.path, f => f.size);
            var unknown = plan.files.FirstOrDefault(f => !listed.TryGetValue(f.path ?? "", out var size) || size != f.size);
            if (unknown != null) throw new Refused("wrong_plan", $"PurrNet asked for \"{unknown.path}\", which is not one of the files of this build. Nothing was sent: publish again, and tell us if it stays.");

            var total = Math.Max(1, files.Sum(f => f.size));
            long sent = 0;
            var queue = new Queue<PlannedFile>(plan.files);
            async Task Worker()
            {
                try
                {
                    while (queue.Count > 0)
                    {
                        var file = queue.Dequeue();
                        for (var chunk = 0; chunk < file.chunks; chunk++)
                        {
                            var piece = ReadChunk(folder, file, chunk, plan.chunkBytes);
                            await Call<JObject>($"{site}/api/web-games/uploads/{plan.buildId}/{file.idx}/{chunk}", "PUT", plan.uploadToken, null, piece);
                            sent += piece.Length;
                            progress?.Invoke((float)((double)sent / total));
                        }
                    }
                }
                catch
                {
                    // One file that cannot go up ends the publish: the others stop with it.
                    queue.Clear();
                    throw;
                }
            }
            await Task.WhenAll(Enumerable.Range(0, ParallelUploads).Select(_ => Worker()));
            var done = await Call<JObject>($"{site}/api/web-games/uploads/{plan.buildId}/finish", "POST", plan.uploadToken);
            var temporary = (bool?)done["temporary"] ?? false;
            return new Published
            {
                ok = true, url = (string)done["url"], temporary = temporary, daysWithoutPlay = (int?)done["daysWithoutPlay"] ?? 0,
                keepUrl = temporary && manageToken != null ? $"{site}/keep-game#game={plan.gameId}&token={manageToken}" : null,
                listUrl = temporary ? null : ListUrl(site, projectId, plan.gameId),
            };
        }

        // The same for every way to write the folder, and inside the project the same after the project has moved.
        static string FolderName(string folder)
        {
            var full = Path.GetFullPath(folder).Replace('\\', '/').TrimEnd('/');
            var project = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath)).Replace('\\', '/').TrimEnd('/') + "/";
            return full.StartsWith(project, StringComparison.OrdinalIgnoreCase) ? full.Substring(project.Length) : full;
        }

        /// <summary>The build's files, with the paths they are served at.</summary>
        internal static List<PlannedFile> Files(string folder)
        {
            var found = new List<PlannedFile>();
            void Add(string directory, string at)
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory).OrderBy(p => p, StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(path);
                    var attributes = File.GetAttributes(path);
                    // A link could bring in files from anywhere on this machine.
                    if (Skipped.IsMatch(name) || (attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0) Add(path, at + name + "/");
                    else found.Add(new PlannedFile { path = at + name, size = new FileInfo(path).Length });
                }
            }
            Add(folder, "");
            return found;
        }

        static string NewRequestId()
        {
            var bytes = new byte[32];
            using (var random = System.Security.Cryptography.RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return string.Concat(bytes.Select(b => b.ToString("x2")));
        }

        static byte[] ReadChunk(string folder, PlannedFile file, int chunk, int chunkBytes)
        {
            var start = (long)chunk * chunkBytes;
            var piece = new byte[Math.Min(chunkBytes, file.size - start)];
            using (var stream = File.OpenRead(Path.Combine(folder, file.path)))
            {
                stream.Seek(start, SeekOrigin.Begin);
                var filled = 0;
                while (filled < piece.Length)
                {
                    var read = stream.Read(piece, filled, piece.Length - filled);
                    if (read == 0) throw new Refused("file_changed", $"{file.path} changed while it was being published: wait for the build to finish and publish again.");
                    filled += read;
                }
            }
            return piece;
        }

        static async Task<T> Call<T>(string url, string method, string token, JObject json = null, byte[] body = null)
        {
            for (var attempt = 1; ; attempt++)
            {
                var response = await send(new Request
                {
                    method = method, url = url, token = token, contentType = json != null ? "application/json" : "application/octet-stream",
                    body = json != null ? Encoding.UTF8.GetBytes(json.ToString(Formatting.None)) : body ?? Array.Empty<byte>(),
                });
                JObject answer = null;
                try
                {
                    if (!string.IsNullOrEmpty(response.text)) answer = JToken.Parse(response.text) as JObject;
                }
                catch (JsonException)
                {
                }
                var worked = response.status >= 200 && response.status < 300;
                if (worked && answer != null) return answer.ToObject<T>(JsonSerializer.Create()); // not the game's own JSON settings
                // Nothing came back, or a good answer was cut off on the way: every call here can be sent again.
                var lost = response.status == 0 || worked;
                var seconds = response.retryAfterSeconds > 0 ? response.retryAfterSeconds : 1 << attempt;
                var again = lost || response.status == 429 || response.status >= 500;
                if (!again || attempt >= Attempts || seconds > LongestWaitSeconds)
                    throw new Refused((string)answer?["code"] ?? (lost ? "unreachable" : "http_" + response.status), (string)answer?["error"] ??
                        (lost
                            ? "PurrNet could not be reached: check the internet connection and publish again."
                            : $"PurrNet answered {response.status} without a reason: try again in a few minutes."));
                await wait(seconds);
            }
        }

        static async Task<Response> SendWithUnity(Request request)
        {
            using (var web = new UnityWebRequest(request.url, request.method))
            {
                // An empty body still has to say so: the website refuses an upload of unknown length.
                web.uploadHandler = new UploadHandlerRaw(request.body) { contentType = request.contentType };
                web.downloadHandler = new DownloadHandlerBuffer();
                web.timeout = RequestTimeoutSeconds;
                // Never sent on to wherever an answer points: the token is for this address alone.
                web.redirectLimit = 0;
                if (!string.IsNullOrEmpty(request.token)) web.SetRequestHeader("Authorization", "Bearer " + request.token);
                var done = new TaskCompletionSource<bool>();
                web.SendWebRequest().completed += _ => done.TrySetResult(true);
                await done.Task;
                int.TryParse(web.GetResponseHeader("Retry-After"), out var retryAfter);
                return new Response { status = web.responseCode, text = web.downloadHandler.text, retryAfterSeconds = retryAfter };
            }
        }

        static Dictionary<string, Note> ReadNotes()
        {
            try
            {
                if (File.Exists(NotePath)) return JsonConvert.DeserializeObject<Dictionary<string, Note>>(File.ReadAllText(NotePath)) ?? new Dictionary<string, Note>();
            }
            catch (JsonException)
            {
                Debug.LogWarning($"{NotePath} could not be read, so this publishes under a new link.");
            }
            return new Dictionary<string, Note>();
        }

        static void WriteNotes(Dictionary<string, Note> notes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NotePath));
            File.WriteAllText(NotePath, JsonConvert.SerializeObject(notes, Formatting.Indented));
        }
    }
}
