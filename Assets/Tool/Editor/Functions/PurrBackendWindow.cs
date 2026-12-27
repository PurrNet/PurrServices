using System;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// PurrNet-hosted functions from the editor: sign in with a code, pick a project and scope, deploy the functions folder,
    /// see the versions and roll back, read the calls' logs. Everything goes through the PurrNet website as the signed-in
    /// member (<see cref="EditorHostingClient"/>); no key is pasted or stored.
    /// </summary>
    public sealed class PurrBackendWindow : EditorWindow
    {
        // The editor session: a device sign-in of this machine's user, revocable on the website's profile page. Per
        // website, so a local demo and purrnet.dev do not share one.
        // Shared with PurrBackendEditor, so signing in in either is enough.
        static string SessionPref => PurrBackendEditor.sessionPref;

        // A backend without the website (local identity) has no sign-in: its operator's standalone hosting key (akh_...)
        // instead, per backend, kept in this machine's EditorPrefs like the session (never in the project).
        static string HostingKeyPref => PurrBackendEditor.hostingKeyPref;

        EditorHostingClient _client;
        bool _showKey;
        string _keyInput = "";
        EditorHostingClient.Session _session;
        EditorHostingClient.SignInStart _signIn;
        EditorHostingClient.Versions _versions;
        EditorHostingClient.Logs _logs;
        EditorHostingClient.Result<EditorHostingClient.Versions> _lastDeploy;
        string _status;
        // What last failed, shown as an error apart from progress and results; cleared when the next action starts.
        string _error;
        bool _busy;
        int _projectIndex;
        string _scope;
        int _folderIndex;
        Vector2 _scroll;
        Vector2 _logScroll;

        // The folder scan reads every asmdef and every source file: done once, not on each of OnGUI's many calls a
        // frame (it made each draw take ~300 ms). Forgotten when assets change or the window gets focus again.
        System.Collections.Generic.List<FunctionsFolders.Folder> _folders;
        FunctionsFolders.Collected _collected;
        string _collectedFor;
        // The logs as one text, made when they load: one label instead of a text field per line.
        string _logText;
        float _logTextWidth = -1;
        float _logTextHeight;
        // The versions list and its warning as drawn, made when the versions load (SetVersions), never per draw.
        VersionRow[] _versionRows = Array.Empty<VersionRow>();
        string _liveSummary;
        string _brokenNotice;
        string _floorNotice;
        // Bumped by every deploy, rollback and change of project or scope: a re-check after a deploy that sees it changed stops.
        int _deployWatch;

        struct VersionRow
        {
            public string version;
            public string text;
            public bool live;
            /// <summary>Older than the rollback floor: the backend refuses a rollback to it.</summary>
            public bool belowFloor;
        }

        // The backend checks a new version about 1, 3 and 9 minutes after its deploy (twice, seconds apart, before it acts):
        // the window reads the versions again just after each, so a rollback by PurrNet shows without pressing Refresh.
        static readonly double[] CheckAfterDeployMinutes = { 1.5, 3.5, 9.5, 10.5 };

        [MenuItem("Tools/PurrNet/PurrBackend", false, -96)]
        public static void ShowWindow()
        {
            var window = GetWindow<PurrBackendWindow>();
            window.titleContent = new GUIContent("PurrBackend");
            window.minSize = new Vector2(420, 360);
            window.Show();
        }

        void OnEnable()
        {
            EditorApplication.projectChanged -= ForgetFolders;
            EditorApplication.projectChanged += ForgetFolders;
            _scope ??= PurrServicesProjectLink.Scope(PurrServicesProfile.Build) ?? PurrServicesSettings.DefaultBuildScope;
            if (!string.IsNullOrEmpty(EditorPrefs.GetString(HostingKeyPref, null)))
            {
                UseStandaloneKey();
                return;
            }
            _client = new EditorHostingClient(PurrServicesSettings.serverUrl, () => EditorPrefs.GetString(SessionPref, null));
            if (!string.IsNullOrEmpty(EditorPrefs.GetString(SessionPref, null))) _ = Run(LoadSession);
        }

        void OnDisable() => EditorApplication.projectChanged -= ForgetFolders;

        // Files may have changed in another program while the window was not looked at.
        void OnFocus() => ForgetFolders();

        void ForgetFolders()
        {
            _folders = null;
            _collected = null;
            _collectedFor = null;
            Repaint();
        }

        FunctionsFolders.Collected Collected(string directory)
        {
            if (_collected == null || _collectedFor != directory)
            {
                _collected = FunctionsFolders.Collect(directory);
                _collectedFor = directory;
            }
            return _collected;
        }

        void UseStandaloneKey()
        {
            _client = EditorHostingClient.Standalone(PurrServicesSettings.backendUrl, () => EditorPrefs.GetString(HostingKeyPref, null));
            // The key names its project: one entry, so the rest of the window works as it does when signed in.
            _session = new EditorHostingClient.Session
            {
                userName = "standalone hosting key",
                deviceName = PurrServicesSettings.backendUrl,
                projects = new[] { new EditorHostingClient.SessionProject { id = "standalone", name = "the key's project", backend = true } },
            };
            _ = Run(LoadVersions);
        }

        void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.LabelField("PurrNet-hosted functions", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(PurrServicesSettings.serverUrl, EditorStyles.miniLabel);
            EditorGUILayout.Space();

            using (new EditorGUI.DisabledScope(_busy))
            {
                if (_session == null) DrawSignIn();
                else
                {
                    DrawAccount();
                    EditorGUILayout.Space();
                    DrawTarget();
                    EditorGUILayout.Space();
                    DrawFolder();
                    EditorGUILayout.Space();
                    DrawVersions();
                    EditorGUILayout.Space();
                    DrawLogs();
                }
            }
            if (!string.IsNullOrEmpty(_error)) EditorGUILayout.HelpBox(_error, MessageType.Error);
            if (!string.IsNullOrEmpty(_status)) EditorGUILayout.HelpBox(_status, MessageType.Info);
            EditorGUILayout.EndScrollView();
        }

        void DrawSignIn()
        {
            if (_signIn == null)
            {
                EditorGUILayout.HelpBox("Sign in to deploy your functions to PurrNet. Your browser opens the PurrNet website; there you type the code this window shows.", MessageType.None);
                if (GUILayout.Button("Sign in with your browser", GUILayout.Height(28))) _ = Run(SignIn);
                EditorGUILayout.Space();
                _showKey = EditorGUILayout.Foldout(_showKey, "Backend without the website: standalone hosting key", true);
                if (_showKey)
                {
                    EditorGUILayout.HelpBox($"For a PurrNet Backend run by you without the PurrNet website ({PurrServicesSettings.backendUrl}): " +
                                            "its operator's akh_ key, kept on this machine only.", MessageType.None);
                    _keyInput = EditorGUILayout.PasswordField("Hosting key", _keyInput);
                    using (new EditorGUI.DisabledScope(!(_keyInput ?? "").Trim().StartsWith("akh_", StringComparison.Ordinal)))
                    {
                        if (GUILayout.Button("Use this key"))
                        {
                            EditorPrefs.SetString(HostingKeyPref, _keyInput.Trim());
                            _keyInput = "";
                            _status = null;
                            UseStandaloneKey();
                        }
                    }
                }
                return;
            }
            EditorGUILayout.LabelField("Type this code on the page that opened:");
            var big = new GUIStyle(EditorStyles.boldLabel) { fontSize = 28, alignment = TextAnchor.MiddleCenter };
            EditorGUILayout.SelectableLabel(_signIn.userCode, big, GUILayout.Height(44));
            EditorGUILayout.LabelField("Waiting for the website...", EditorStyles.centeredGreyMiniLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Open the page again")) Application.OpenURL(_signIn.url);
                if (GUILayout.Button("Cancel")) _signIn = null;
            }
        }

        void DrawAccount()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                if (_client.standalone)
                {
                    EditorGUILayout.LabelField($"Standalone hosting key for {_session.deviceName}");
                    if (GUILayout.Button("Forget key", GUILayout.Width(80))) ForgetKey();
                    return;
                }
                EditorGUILayout.LabelField($"Signed in as {_session.userName} ({_session.deviceName})");
                if (GUILayout.Button("Sign out", GUILayout.Width(80))) _ = Run(SignOut);
            }
        }

        EditorHostingClient.SessionProject[] Projects => (_session?.projects ?? Array.Empty<EditorHostingClient.SessionProject>()).Where(p => p.backend).ToArray();

        EditorHostingClient.SessionProject Project
        {
            get
            {
                var projects = Projects;
                return projects.Length == 0 ? null : projects[Mathf.Clamp(_projectIndex, 0, projects.Length - 1)];
            }
        }

        void DrawTarget()
        {
            var projects = Projects;
            if (projects.Length == 0)
            {
                EditorGUILayout.HelpBox("None of your projects is on PurrNet Backend yet. Turn it on from the project's dashboard, then press Refresh.", MessageType.Warning);
                if (GUILayout.Button("Refresh")) _ = Run(LoadSession);
                return;
            }
            EditorGUI.BeginChangeCheck();
            _projectIndex = EditorGUILayout.Popup("Project", Mathf.Clamp(_projectIndex, 0, projects.Length - 1), projects.Select(p => p.name).ToArray());
            _scope = EditorGUILayout.DelayedTextField("Scope", _scope);
            if (EditorGUI.EndChangeCheck())
            {
                SetVersions(null);
                _deployWatch++;
                _logs = null;
                _lastDeploy = null;
                _ = Run(LoadVersions);
            }
        }

        void DrawFolder()
        {
            EditorGUILayout.LabelField("Functions folder", EditorStyles.boldLabel);
            var folders = _folders ??= FunctionsFolders.Find();
            if (folders.Count == 0)
            {
                EditorGUILayout.HelpBox("Functions live in a folder of their own, built for the editor only, so none of them is in your game's builds.", MessageType.None);
                if (GUILayout.Button("Create " + FunctionsFolders.DefaultFolder))
                {
                    var name = SafeName(PlayerSettings.productName) + ".Functions";
                    FunctionsFolders.CreateFolder(FunctionsFolders.DefaultFolder, name);
                    AssetDatabase.Refresh();
                    ForgetFolders();
                }
                return;
            }
            _folderIndex = Mathf.Clamp(_folderIndex, 0, folders.Count - 1);
            if (folders.Count > 1) _folderIndex = EditorGUILayout.Popup("Folder", _folderIndex, folders.Select(f => f.directory).ToArray());
            var folder = folders[_folderIndex];
            EditorGUILayout.LabelField(folder.directory, EditorStyles.miniLabel);
            if (!folder.editorOnly)
            {
                EditorGUILayout.HelpBox($"{folder.asmdefPath} is built for players too: game builds stop until its Platforms are the Editor alone.", MessageType.Error);
                return;
            }
            var collected = Collected(folder.directory);
            foreach (var problem in collected.problems) EditorGUILayout.HelpBox(problem, MessageType.Warning);
            var hostingOff = _versions != null && _versions.hosting == null;
            if (hostingOff)
                EditorGUILayout.HelpBox(_client.standalone
                    ? $"PurrNet hosting is off for \"{_scope}\". Turn it on with the project's admin key: PUT /api/admin/functions/hosting."
                    : $"PurrNet hosting is off for \"{_scope}\". Turn it on from the project's Backend page on the dashboard (Cloud code).", MessageType.Warning);
            using (new EditorGUI.DisabledScope(collected.problems.Count > 0 || Project == null || _versions == null || hostingOff))
            {
                if (GUILayout.Button($"Deploy {collected.files.Count} file(s), {Math.Max(1, collected.bytes / 1024)} KB, to {Project?.name} / {_scope}", GUILayout.Height(28)))
                {
                    if (EditorUtility.DisplayDialog("Deploy functions",
                            $"Deploy {folder.directory} to {Project?.name}, scope \"{_scope}\"? Every player's call in that scope runs the new version as soon as it is live.",
                            "Deploy", "Cancel"))
                    {
                        // What is on disk now, not what the window last read: a save since must be in the deploy.
                        _collected = null;
                        var fresh = Collected(folder.directory);
                        if (fresh.problems.Count == 0) _ = Run(() => Deploy(fresh));
                    }
                }
            }
            if (_lastDeploy != null && !_lastDeploy.ok)
            {
                EditorGUILayout.HelpBox(string.IsNullOrEmpty(_lastDeploy.code) ? _lastDeploy.error : $"{_lastDeploy.error} [{_lastDeploy.code}]", MessageType.Error);
                foreach (var problem in _lastDeploy.problems)
                {
                    var where = problem.file == null ? "" : problem.file + (problem.line.HasValue ? $"({problem.line})" : "") + ": ";
                    if (GUILayout.Button($"{where}{problem.code} {problem.message}", EditorStyles.linkLabel) && problem.file != null)
                    {
                        var asset = AssetDatabase.LoadAssetAtPath<MonoScript>(folder.directory + "/" + problem.file);
                        if (asset != null) AssetDatabase.OpenAsset(asset, problem.line ?? 0);
                    }
                }
            }
        }

        void DrawVersions()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Versions", EditorStyles.boldLabel);
                if (GUILayout.Button("Refresh", GUILayout.Width(80))) _ = Run(LoadVersions);
            }
            var placeholder = VersionsPlaceholder(_versions != null, _versionRows.Length, _busy, _error, _client != null && _client.standalone, _scope);
            if (_versions == null)
            {
                EditorGUILayout.HelpBox(placeholder, MessageType.None);
                return;
            }
            if (_brokenNotice != null) EditorGUILayout.HelpBox(_brokenNotice, MessageType.Warning);
            if (_floorNotice != null) EditorGUILayout.HelpBox(_floorNotice, MessageType.Info);
            if (placeholder != null) EditorGUILayout.HelpBox(placeholder, MessageType.None);
            else EditorGUILayout.LabelField(_liveSummary, EditorStyles.wordWrappedLabel);
            foreach (var row in _versionRows)
            {
                using (var box = new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
                {
                    if (row.live)
                    {
                        EditorGUI.DrawRect(box.rect, LiveTint);
                        EditorGUI.DrawRect(new Rect(box.rect.x, box.rect.y, 4, box.rect.height), LiveColor);
                    }
                    EditorGUILayout.LabelField(row.text, row.live ? LiveRowStyle : EditorStyles.wordWrappedLabel);
                    if (row.live)
                    {
                        // Where the others have their button: there is nothing to roll back to here.
                        var badge = GUILayoutUtility.GetRect(80, 20, GUILayout.Width(80), GUILayout.Height(20));
                        EditorGUI.DrawRect(badge, LiveColor);
                        GUI.Label(badge, "LIVE", LiveBadgeStyle);
                        continue;
                    }
                    // Below the floor the backend refuses it anyway (and says so if this list is out of date).
                    using (new EditorGUI.DisabledScope(row.belowFloor))
                    {
                        var version = row.version;
                        if (GUILayout.Button("Roll back", GUILayout.Width(80)) &&
                            EditorUtility.DisplayDialog("Roll back", $"Make version {version} live again in \"{_scope}\"?", "Roll back", "Cancel"))
                            _ = Run(() => Rollback(version));
                    }
                }
            }
        }

        // The live version's row: dark enough for white text on both editor skins.
        static readonly Color LiveColor = new Color(0.13f, 0.5f, 0.27f);
        static readonly Color LiveTint = new Color(0.2f, 0.7f, 0.4f, 0.18f);

        static GUIStyle _liveRowStyle;
        static GUIStyle LiveRowStyle => _liveRowStyle ??= new GUIStyle(EditorStyles.wordWrappedLabel) { fontStyle = FontStyle.Bold };

        static GUIStyle _liveBadgeStyle;
        static GUIStyle LiveBadgeStyle => _liveBadgeStyle ??= new GUIStyle(EditorStyles.boldLabel)
        {
            alignment = TextAnchor.MiddleCenter,
            normal = { textColor = Color.white },
            hover = { textColor = Color.white },
        };

        void SetVersions(EditorHostingClient.Versions versions)
        {
            _versions = versions;
            _liveSummary = versions == null ? null : LiveSummary(versions, _scope);
            _versionRows = NewestFirst(versions?.versions)
                .Select(v => new VersionRow
                {
                    version = v.version,
                    text = VersionText(v, versions.live, versions.rollbackFloor),
                    live = v.version == versions.live,
                    belowFloor = BelowFloor(v.version, versions.rollbackFloor),
                })
                .ToArray();
            _brokenNotice = versions == null ? null : BrokenNotice(versions);
            _floorNotice = FloorNotice(versions);
        }

        // After a deploy: read the versions again just after each of the backend's checks, quietly (a failure here says
        // nothing; Refresh still does), until PurrNet marks the version broken or something else changes what is live.
        async Task WatchAfterDeploy(string projectId, string scope)
        {
            var watch = ++_deployWatch;
            var deployedAt = DateTime.UtcNow;
            foreach (var minutes in CheckAfterDeployMinutes)
            {
                var wait = deployedAt.AddMinutes(minutes) - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                if (this == null || watch != _deployWatch) return;
                if (_busy || _client == null) continue;
                var versions = await _client.VersionsAsync(projectId, scope);
                if (this == null || watch != _deployWatch || !versions.ok || versions.data == null) continue;
                SetVersions(versions.data);
                Repaint();
                if (_brokenNotice != null)
                {
                    // "Version N is live" from the deploy is no longer true, or no longer the news.
                    _status = null;
                    return;
                }
            }
        }

        void DrawLogs()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Logs", EditorStyles.boldLabel);
                if (GUILayout.Button("Refresh", GUILayout.Width(80))) _ = Run(LoadLogs);
            }
            var placeholder = LogsPlaceholder(_logs != null, _logs?.logs.Length ?? 0, _busy, _scope);
            if (placeholder != null)
            {
                EditorGUILayout.HelpBox(placeholder, MessageType.None);
                return;
            }
            _logScroll = EditorGUILayout.BeginScrollView(_logScroll, GUILayout.MinHeight(160), GUILayout.MaxHeight(400));
            // One selectable text for all of it; its height is measured again only when the width changes.
            var style = LogStyle;
            var width = position.width - 40;
            if (!Mathf.Approximately(width, _logTextWidth))
            {
                _logTextWidth = width;
                _logTextHeight = style.CalcHeight(new GUIContent(_logText), width);
            }
            EditorGUILayout.SelectableLabel(_logText, style, GUILayout.Height(_logTextHeight));
            EditorGUILayout.EndScrollView();
        }

        static GUIStyle _logStyle;

        // Text only: what a call logged is the studio's code's output and is never rendered as rich text.
        static GUIStyle LogStyle => _logStyle ??= new GUIStyle(EditorStyles.miniLabel) { wordWrap = true, richText = false };

        static string LogText(EditorHostingClient.Logs logs)
        {
            var text = new System.Text.StringBuilder();
            foreach (var entry in logs.logs)
            {
                text.Append(Short(entry.at)).Append("  ").Append(entry.function).Append("  ").Append(entry.outcome).Append("  ")
                    .Append(entry.playerId ?? "no player").Append('\n');
                foreach (var line in entry.lines) text.Append("    ").Append(line).Append('\n');
            }
            return text.ToString().TrimEnd('\n');
        }

        async Task SignIn()
        {
            var started = await _client.StartSignInAsync(SystemInfo.deviceName);
            if (!started.ok)
            {
                Fail(started);
                return;
            }
            _signIn = started.data;
            Application.OpenURL(_signIn.url);
            var until = DateTime.UtcNow.AddSeconds(Math.Max(60, _signIn.expiresIn));
            var pollToken = _signIn.pollToken;
            // The window stays usable (Cancel, Open the page again) while it waits.
            _busy = false;
            Repaint();
            while (_signIn != null && _signIn.pollToken == pollToken && DateTime.UtcNow < until)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(2, _signIn.interval)));
                if (_signIn == null || _signIn.pollToken != pollToken) return;
                var polled = await _client.PollSignInAsync(pollToken);
                if (!polled.ok)
                {
                    // Shown while it keeps waiting: a later poll may work.
                    Fail(polled);
                    continue;
                }
                _error = null;
                if (polled.data.status == "pending") continue;
                _signIn = null;
                if (polled.data.status != "signed_in" || string.IsNullOrEmpty(polled.data.sessionToken))
                {
                    _error = "The sign-in expired before the code was entered on the website. Sign in again.";
                    return;
                }
                EditorPrefs.SetString(SessionPref, polled.data.sessionToken);
                _status = null;
                await LoadSession();
                return;
            }
            if (_signIn?.pollToken == pollToken)
            {
                _signIn = null;
                _error = "The sign-in expired before the code was entered on the website. Sign in again.";
            }
        }

        async Task SignOut()
        {
            await _client.SignOutAsync();
            EditorPrefs.DeleteKey(SessionPref);
            _session = null;
            SetVersions(null);
            _deployWatch++;
            _logs = null;
            _status = "Signed out.";
        }

        void ForgetKey()
        {
            EditorPrefs.DeleteKey(HostingKeyPref);
            _session = null;
            SetVersions(null);
            _deployWatch++;
            _logs = null;
            _client = new EditorHostingClient(PurrServicesSettings.serverUrl, () => EditorPrefs.GetString(SessionPref, null));
            _status = "The hosting key was forgotten on this machine.";
        }

        async Task LoadSession()
        {
            var session = await _client.SessionAsync();
            if (!session.ok)
            {
                // Signed out on the website (or the session expired): forget it.
                if (session.status == 401) EditorPrefs.DeleteKey(SessionPref);
                _session = null;
                if (session.status == 401) _error = "Your editor was signed out (on the website, or the sign-in expired). Sign in again.";
                else Fail(session);
                return;
            }
            _session = session.data;
            var linked = PurrServicesProjectLink.ProjectId(PurrServicesProfile.Build);
            var index = Array.FindIndex(Projects, p => p.id == linked);
            if (index >= 0) _projectIndex = index;
            await LoadVersions();
        }

        async Task LoadVersions()
        {
            if (Project == null) return;
            var versions = await _client.VersionsAsync(Project.id, _scope);
            if (!Handle(versions)) return;
            SetVersions(versions.data);
        }

        async Task LoadLogs()
        {
            if (Project == null) return;
            var logs = await _client.LogsAsync(Project.id, _scope, 100);
            if (!Handle(logs)) return;
            _logs = logs.data;
            _logText = LogText(_logs);
            _logTextWidth = -1;
        }

        async Task Deploy(FunctionsFolders.Collected collected)
        {
            _status = "Building and checking the new version...";
            Repaint();
            // A scope's first deploy waits while PurrNet prepares its hosting (a few minutes), then goes on by itself.
            var deployed = await _client.DeployWhenReadyAsync(Project.id, _scope, collected.files, _versions?.live, async seconds =>
            {
                for (var left = seconds; left > 0; left--)
                {
                    _status = $"PurrNet is preparing hosting for this scope (the first deploy takes a few minutes). Deploying again in {left} s...";
                    Repaint();
                    await Task.Delay(1000);
                }
                _status = "Building and checking the new version...";
                Repaint();
            });
            _lastDeploy = deployed;
            if (!Handle(deployed, keepProblems: true)) return;
            SetVersions(deployed.data);
            if (deployed.data.unchanged)
            {
                _status = "Nothing changed: that source is already live.";
                return;
            }
            _status = $"Version {deployed.data.version} is live. For the next 10 minutes PurrNet checks that it still answers, and " +
                      "rolls it back by itself if it does not; this window says so if that happens.";
            _ = WatchAfterDeploy(Project.id, _scope);
        }

        async Task Rollback(string version)
        {
            _deployWatch++;
            var rolled = await _client.RollbackAsync(Project.id, _scope, version, _versions?.live);
            if (!Handle(rolled))
            {
                if (rolled.code == "below_rollback_floor")
                {
                    // Which floor, and that only the owner moves it; then the list, which shows the floor it did not know.
                    _error = RollbackRefusal(rolled, version);
                    _ = LoadVersions();
                }
                return;
            }
            SetVersions(rolled.data);
            _status = $"Version {version} is live again.";
        }

        bool Handle<T>(EditorHostingClient.Result<T> result, bool keepProblems = false)
        {
            if (result.ok)
            {
                _status = null;
                return true;
            }
            if (result.status == 401 && result.code == "editor_session_required")
            {
                EditorPrefs.DeleteKey(SessionPref);
                _session = null;
                _status = null;
                _error = "Your editor was signed out (on the website, or the sign-in expired). Sign in again.";
                return false;
            }
            _status = null;
            // A failed deploy shows its message (and a build's problems) next to the deploy button, not twice.
            if (keepProblems) _error = null;
            else Fail(result);
            // Someone deployed or rolled back meanwhile: show what is live now.
            if (result.code == "deploy_replaced") _ = LoadVersions();
            return false;
        }

        // The message says what happened and what to do; the code, in brackets, is what to search the docs for.
        void Fail<T>(EditorHostingClient.Result<T> result)
        {
            var message = string.IsNullOrEmpty(result.error) ? "The request failed without a reason." : result.error;
            _error = string.IsNullOrEmpty(result.code) ? message : $"{message} [{result.code}]";
        }

        async Task Run(Func<Task> work)
        {
            _busy = true;
            _error = null;
            Repaint();
            try
            {
                await work();
            }
            catch (Exception e)
            {
                _status = null;
                _error = "Something failed in the editor: " + e.Message;
            }
            finally
            {
                _busy = false;
                Repaint();
            }
        }

        /// <summary>Whether <paramref name="version"/> is older than the rollback floor (by number); false with no floor.</summary>
        public static bool BelowFloor(string version, string rollbackFloor) =>
            Number(rollbackFloor) is long floor && Number(version) is long number && number < floor;

        /// <summary>The versions as listed: the newest (highest number) on top, whatever order the answer has.</summary>
        public static EditorHostingClient.HostedVersion[] NewestFirst(EditorHostingClient.HostedVersion[] versions) =>
            (versions ?? Array.Empty<EditorHostingClient.HostedVersion>())
            .Where(v => v != null).OrderByDescending(v => Number(v.version) ?? long.MinValue).ToArray();

        /// <summary>The line above the list: which version players' calls run now.</summary>
        public static string LiveSummary(EditorHostingClient.Versions versions, string scope)
        {
            if (string.IsNullOrEmpty(versions.live)) return $"No version is live in \"{scope}\". Deploy, or roll back to one below.";
            var live = versions.versions.FirstOrDefault(v => v != null && v.version == versions.live);
            return $"Version {versions.live} is live in \"{scope}\"" + (live == null ? "." : $", deployed {Short(live.deployedAt)}.");
        }

        /// <summary>
        /// What the window shows under "Logs" when there is no call to list (null when there are some): that they are not
        /// loaded yet, or that nothing called a function and how to get a call.
        /// </summary>
        public static string LogsPlaceholder(bool loaded, int count, bool busy, string scope)
        {
            if (loaded)
                return count > 0 ? null
                    : $"No calls in \"{scope}\" in the last 7 days. Each call to a function, and what it logged, shows here: call one from " +
                      "your game with PurrServices.functions.CallAsync, then press Refresh.";
            return busy ? "Loading..." : "Press Refresh to load the calls of the last 7 days.";
        }

        /// <summary>
        /// What the window shows under "Versions" when there is no row to list (null when there are rows): that nothing
        /// is deployed yet, that the versions are loading, or that they could not be read and what to do.
        /// </summary>
        public static string VersionsPlaceholder(bool loaded, int count, bool busy, string error, bool standalone, string scope)
        {
            if (loaded) return count > 0 ? null : $"Nothing deployed to \"{scope}\" yet. Press Deploy above to make version 1.";
            if (busy) return "Loading the versions...";
            if (string.IsNullOrEmpty(error)) return "Press Refresh to load the versions.";
            // A standalone key is for a backend without the website: one that signs in through the website refuses it.
            return standalone
                ? "The versions could not be read with this standalone hosting key (the message below says why). If this backend " +
                  "signs in through the PurrNet website, press Forget key, then Sign in with your browser."
                : "The versions could not be read (the message below says why). Press Refresh to try again.";
        }

        /// <summary>The line above the versions when the scope has a rollback floor; null when it has none.</summary>
        public static string FloorNotice(EditorHostingClient.Versions versions)
        {
            var floor = versions?.rollbackFloor;
            if (string.IsNullOrEmpty(floor)) return null;
            return $"Rollback floor: version {floor}. PurrNet never rolls back past this: no version older than it goes live again, " +
                   "by a rollback here or by PurrNet's own after a broken deploy. " + FloorOwner;
        }

        const string FloorOwner = "Only the project's owner can change it, on the PurrNet dashboard (Backend > Cloud code > Hosted versions).";

        /// <summary>
        /// What the window says when a rollback is refused: for one below the rollback floor, which floor and who can change
        /// it; anything else, the answer's own message and code.
        /// </summary>
        public static string RollbackRefusal<T>(EditorHostingClient.Result<T> result, string version)
        {
            if (result.code == "below_rollback_floor")
            {
                var floor = string.IsNullOrEmpty(result.rollbackFloor) ? "set for this scope" : result.rollbackFloor;
                var floorName = string.IsNullOrEmpty(result.rollbackFloor) ? "the rollback floor set for this scope" : $"the rollback floor, version {floor}";
                var newer = string.IsNullOrEmpty(result.rollbackFloor) ? "the floor" : $"version {floor}";
                return $"Version {version} is older than {floorName}: PurrNet never rolls back past it, and nothing was changed. " +
                       $"{FloorOwner} Roll back to {newer} or newer, or deploy a fix. [below_rollback_floor]";
            }
            var message = string.IsNullOrEmpty(result.error) ? "The request failed without a reason." : result.error;
            return string.IsNullOrEmpty(result.code) ? message : $"{message} [{result.code}]";
        }

        static long? Number(string version) =>
            long.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : (long?)null;

        /// <summary>
        /// A version's entry in the list: number, live, when, its functions, whether it is the rollback floor or below it,
        /// and a mark if found broken after its deploy.
        /// </summary>
        public static string VersionText(EditorHostingClient.HostedVersion version, string live, string rollbackFloor = null)
        {
            var functions = string.Join(", ", (version.functions ?? Array.Empty<EditorHostingClient.HostedFunction>()).Select(f => f.name));
            var text = $"v{version.version}{(version.version == live ? "  (live)" : "")}  {Short(version.deployedAt)}\n{functions}";
            if (!string.IsNullOrEmpty(rollbackFloor) && version.version == rollbackFloor)
                text += "\nRollback floor: PurrNet never rolls back past this.";
            else if (BelowFloor(version.version, rollbackFloor))
                text += $"\nBelow the rollback floor (version {rollbackFloor}): it cannot go live again.";
            var mark = version.brokenAfterDeploy;
            if (mark == null) return text;
            return text + "\nBroken after its deploy" + (string.IsNullOrEmpty(mark.at) ? "" : $" ({Short(mark.at)})") + ": " +
                   (string.IsNullOrEmpty(mark.message) ? "the backend's check found it broken. Fix the code and deploy again." : mark.message);
        }

        /// <summary>
        /// What the window says when the newest version was found broken after its deploy: whether PurrNet rolled it back,
        /// what is live now and what to do. Null when the newest version is fine (a fix deployed since ends the warning).
        /// </summary>
        public static string BrokenNotice(EditorHostingClient.Versions versions)
        {
            var newest = Newest(versions?.versions);
            var mark = newest?.brokenAfterDeploy;
            if (mark == null) return null;
            if (mark.rolledBack)
                return $"PurrNet rolled back version {newest.version} by itself: the check after its deploy found it broken, so it made " +
                       $"version {mark.rolledBackTo} live again." + (versions.live == null ? "" : $" Version {versions.live} is live now.") +
                       " Fix the code and deploy again; the version's entry below says what failed.";
            return $"Version {newest.version} was found broken after its deploy and PurrNet could not roll it back" +
                   (mark.reason == "hosting_off" ? " (hosting is off for this scope)" : "") +
                   (versions.live == newest.version ? ": it is still live, so its calls may fail." : ".") +
                   " Fix the code and deploy again; the version's entry below says why.";
        }

        // The highest version number (the backend lists newest first; numbers decide anyway).
        static EditorHostingClient.HostedVersion Newest(EditorHostingClient.HostedVersion[] versions)
        {
            if (versions == null || versions.Length == 0) return null;
            EditorHostingClient.HostedVersion newest = null;
            long highest = long.MinValue;
            foreach (var version in versions)
            {
                if (version == null || !long.TryParse(version.version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)) continue;
                if (number > highest)
                {
                    highest = number;
                    newest = version;
                }
            }
            return newest ?? versions[0];
        }

        static string Short(string iso) => DateTime.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : iso;

        static string SafeName(string name)
        {
            var cleaned = new string((name ?? "").Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
            return cleaned.Length == 0 ? "Game" : cleaned;
        }
    }
}
