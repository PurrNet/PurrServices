using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace PurrNet.Services.Editor
{
    /// <summary>Build the game for the web, publish it and share the link (<see cref="WebGamePublisher"/>).</summary>
    public sealed class WebGameWindow : EditorWindow
    {
        // Switching to the Web platform and building reload the editor's code, which ends every task: what is being
        // published is kept over it, and TakeNextStep goes on whenever the editor is ready for it.
        const string PendingKey = "PurrServices.webGamePending";
        const string NoProject = "None (temporary link, no account)";

        [Serializable]
        sealed class Pending
        {
            public string title;
            public string projectId;
            public bool built;
        }

        [SerializeField] string _title;
        [SerializeField] int _project;
        [SerializeField] string _url;
        [SerializeField] string _keepUrl;
        [SerializeField] string _listUrl;
        [SerializeField] int _days;
        // Kept over a code reload: asking after every one would use up the publishes an hour allows.
        [SerializeField] WebGamePublisher.TemporaryGame[] _temporary;
        [SerializeField] bool _askedForTemporary;
        EditorHostingClient.SessionProject[] _projects = Array.Empty<EditorHostingClient.SessionProject>();
        string _userName;
        string _userCode;
        string _signInUrl;
        CancellationTokenSource _signIn;
        string _error;
        string _status;
        float _progress = -1;
        bool _busy;

        [MenuItem("Tools/PurrNet/Publish Web Game", false, -95)]
        public static void ShowWindow()
        {
            var window = GetWindow<WebGameWindow>();
            window.titleContent = new GUIContent("Publish Web Game");
            window.minSize = new Vector2(420, 300);
            window.Show();
        }

        void OnEnable()
        {
            if (string.IsNullOrEmpty(_title)) _title = Application.productName;
            EditorApplication.update += TakeNextStep;
            _ = Run(LoadProjects);
        }

        // Not OnInspectorUpdate: a hidden tab, or an editor in the background during a long build, may not get that one.
        void TakeNextStep()
        {
            if (_busy || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode) return;
            var pending = JsonUtility.FromJson<Pending>(SessionState.GetString(PendingKey, ""));
            if (pending == null) return;
            if (pending.built) _ = Run(() => Publish(pending));
            else Build(pending);
        }

        void OnDisable()
        {
            EditorApplication.update -= TakeNextStep;
            _signIn?.Cancel();
        }

        // Closed by hand (a code reload does not come here): opening it again later must not publish on its own.
        void OnDestroy() => SessionState.EraseString(PendingKey);

        void OnGUI()
        {
            EditorGUILayout.LabelField("Play it in the browser", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Builds your game for the web and gives you a link. Whoever opens it plays, with nothing to install.", EditorStyles.wordWrappedLabel);
            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(_busy || SessionState.GetString(PendingKey, "") != ""))
            {
                DrawAccount();
                DrawTemporary();
                _title = EditorGUILayout.TextField("Game name", _title);
                EditorGUILayout.Space();
                using (new EditorGUI.DisabledScope(!WebGamePublisher.canBuild || string.IsNullOrWhiteSpace(_title)))
                    if (GUILayout.Button("Build and publish", GUILayout.Height(30))) BuildAndPublish();
                if (!WebGamePublisher.canBuild)
                    EditorGUILayout.HelpBox($"Unity {Application.unityVersion} has no Web build support. Add the \"Web Build Support\" module to it in the Unity Hub, then restart the editor.", MessageType.Warning);
            }
            if (_progress >= 0) EditorGUI.ProgressBar(EditorGUILayout.GetControlRect(), _progress, $"Uploading {Mathf.FloorToInt(_progress * 100)}%");
            if (!string.IsNullOrEmpty(_error)) EditorGUILayout.HelpBox(_error, MessageType.Error);
            if (!string.IsNullOrEmpty(_status)) EditorGUILayout.HelpBox(_status, MessageType.Info);
            DrawLink();
        }

        void DrawAccount()
        {
            if (_userCode != null) return;
            if (_userName == null)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("Project", NoProject);
                    if (GUILayout.Button("Sign in", GUILayout.Width(70))) _ = SignIn();
                }
                return;
            }
            var names = new[] { NoProject }.Concat(_projects.Select(p => p.name.Replace('/', '\u2215'))).ToArray();
            _project = EditorGUILayout.Popup("Project", Mathf.Clamp(_project, 0, names.Length - 1), names);
        }

        bool offersTemporary => _userName != null && _projects.Length > 0 && _temporary != null && _temporary.Length > 0;

        void DrawTemporary()
        {
            if (!offersTemporary) return;
            var project = _project > 0 && _project <= _projects.Length ? _projects[_project - 1] : null;
            EditorGUILayout.HelpBox("You published these with a temporary link. Move them into a project and they stay up, at the same link."
                                    + (project == null ? " Pick the project above." : ""), MessageType.Info);
            foreach (var game in _temporary)
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(new GUIContent(game.title, game.url));
                    if (GUILayout.Button("Play", GUILayout.Width(50))) Application.OpenURL(game.url);
                    using (new EditorGUI.DisabledScope(project == null))
                        if (GUILayout.Button(project == null ? "Keep" : $"Keep in {project.name}", GUILayout.MaxWidth(200))) _ = Run(() => KeepTemporary(game, project.id));
                }
            EditorGUILayout.Space();
        }

        async Task FindTemporary()
        {
            _askedForTemporary = true;
            _temporary = await WebGamePublisher.FindTemporaryAsync();
        }

        async Task KeepTemporary(WebGamePublisher.TemporaryGame game, string projectId)
        {
            _status = null;
            var kept = await WebGamePublisher.KeepAsync(game.gameId, projectId);
            if (!kept.ok)
            {
                _error = $"{kept.error} [{kept.code}]";
                return;
            }
            _temporary = _temporary.Where(g => g.gameId != game.gameId).ToArray();
            _url = kept.url;
            _keepUrl = null;
            _listUrl = kept.listUrl;
            _status = $"{game.title} is in the project now. If it has online rooms, link the project in Tools > PurrNet > PurrServices, then build and publish again: rooms with no project work in temporary games only.";
        }

        void DrawLink()
        {
            if (_userCode != null)
            {
                EditorGUILayout.LabelField("Type this code on the page that opened:");
                EditorGUILayout.SelectableLabel(_userCode, new GUIStyle(EditorStyles.boldLabel) { fontSize = 28, alignment = TextAnchor.MiddleCenter }, GUILayout.Height(44));
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Open the page again")) Application.OpenURL(_signInUrl);
                    if (GUILayout.Button("Cancel")) _signIn?.Cancel();
                }
                return;
            }
            if (string.IsNullOrEmpty(_url)) return;
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Your game", EditorStyles.boldLabel);
            EditorGUILayout.SelectableLabel(_url, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Copy link")) EditorGUIUtility.systemCopyBuffer = _url;
                if (GUILayout.Button("Play")) Application.OpenURL(_url);
            }
            // Only opens the page: what everybody reads about the game is written and confirmed there.
            if (!string.IsNullOrEmpty(_listUrl) && GUILayout.Button("Show it on the games site")) Application.OpenURL(_listUrl);
            if (string.IsNullOrEmpty(_keepUrl)) return;
            EditorGUILayout.HelpBox($"A temporary link for testing, not for a real release: it is deleted after {_days} days without a play.", MessageType.Warning);
            if (!offersTemporary && GUILayout.Button("Keep it in a PurrNet project")) Application.OpenURL(_keepUrl);
        }

        async Task LoadProjects()
        {
            _userName = null;
            _projects = Array.Empty<EditorHostingClient.SessionProject>();
            if (!PurrBackendEditor.isSignedIn || PurrBackendEditor.usesHostingKey) return;
            var session = await PurrBackendEditor.SessionAsync();
            // Signed out on the website: a temporary link still works, so that is no error here.
            if (!session.ok) return;
            _userName = session.data.userName ?? "";
            _projects = (session.data.projects ?? Array.Empty<EditorHostingClient.SessionProject>()).Where(p => p.role == "owner").ToArray();
            var linked = Array.FindIndex(_projects, p => p.id == PurrBackendEditor.linkedProjectId);
            if (_project == 0 && linked >= 0) _project = linked + 1;
            if (!_askedForTemporary) await FindTemporary();
        }

        async Task SignIn()
        {
            await Run(async () =>
            {
                var started = await PurrBackendEditor.StartSignInAsync();
                if (!started.ok)
                {
                    _error = started.error;
                    return;
                }
                _userCode = started.data.userCode;
                _signInUrl = started.data.url;
                _signIn = new CancellationTokenSource();
                Application.OpenURL(_signInUrl);
                Repaint();
                try
                {
                    var done = await PurrBackendEditor.WaitForSignInAsync(started.data, _signIn.Token);
                    if (!done.ok && done.code != "cancelled") _error = done.error;
                    if (done.ok) await LoadProjects();
                }
                finally
                {
                    _userCode = null;
                }
            });
        }

        void BuildAndPublish()
        {
            var project = _project > 0 && _project <= _projects.Length ? _projects[_project - 1].id : null;
            _url = _keepUrl = _listUrl = _error = null;
            _status = "Building for the web. The first build of a project takes a while.";
            Keep(new Pending { title = _title, projectId = project });
            Repaint();
        }

        static void Keep(Pending pending) => SessionState.SetString(PendingKey, JsonUtility.ToJson(pending));

        void Build(Pending pending)
        {
            string problem;
            try
            {
                problem = WebGamePublisher.Build();
            }
            catch (Exception e)
            {
                problem = "The web build failed: " + e.Message;
            }
            // Switched to the Web platform: the next step builds, once the scripts are compiled for it.
            if (problem == WebGamePublisher.SwitchedToWeb) return;
            if (problem == null)
            {
                pending.built = true;
                Keep(pending);
                return;
            }
            SessionState.EraseString(PendingKey);
            _status = null;
            _error = problem;
            Repaint();
        }

        async Task Publish(Pending pending)
        {
            SessionState.EraseString(PendingKey);
            _status = null;
            _progress = 0;
            // A code change saved meanwhile must not cut the upload.
            EditorApplication.LockReloadAssemblies();
            try
            {
                var done = await WebGamePublisher.PublishAsync(title: pending.title, projectId: string.IsNullOrEmpty(pending.projectId) ? null : pending.projectId, progress: value =>
                {
                    _progress = value;
                    Repaint();
                });
                if (!done.ok) _error = $"{done.error} [{done.code}]";
                else
                {
                    _url = done.url;
                    _keepUrl = done.keepUrl;
                    _listUrl = done.listUrl;
                    _days = done.daysWithoutPlay;
                    _status = "Published. Open it once to check that it starts.";
                    if (done.temporary && _userName != null) await FindTemporary();
                }
            }
            finally
            {
                EditorApplication.UnlockReloadAssemblies();
                _progress = -1;
            }
        }

        async Task Run(Func<Task> work)
        {
            if (_busy) return;
            _busy = true;
            _error = null;
            Repaint();
            try
            {
                await work();
            }
            catch (Exception e)
            {
                _error = "Something failed in the editor: " + e.Message;
            }
            finally
            {
                _busy = false;
                Repaint();
            }
        }
    }
}
