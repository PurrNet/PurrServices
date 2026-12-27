using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using PurrNet.Services.Capture;
using PurrNet.Transports;
using UnityEditor;
using UnityEngine;

namespace PurrNet.Services.Editor.Capture
{
    internal static class BuildSyncWanted
    {
        const string Route = "/api/services/data-sharing";
        static string AnswerFile => LongPath.Of("Library/PurrServices/capture-wanted.tsv");
        const int AskTimeoutMs = 15000;
        const int BatchWaitMs = 2000;
        const double RefreshHours = 1;

        [Serializable]
        struct Status
        {
            public bool dataSharing;
            public bool capture;
        }

        static SyncRequest _ask;
        static string _askedFor;
        static bool _polling;

        public static bool? Read(string project) => Read(project, out _);

        static bool? Read(string project, out DateTime at)
        {
            at = default;
            try
            {
                if (string.IsNullOrEmpty(project) || !File.Exists(AnswerFile))
                    return null;
                var parts = File.ReadAllText(AnswerFile).Split('\t');
                if (parts.Length < 3 || parts[0] != project || !long.TryParse(parts[2], out long ticks))
                    return null;
                at = new DateTime(ticks, DateTimeKind.Utc);
                return parts[1] == "1";
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static void Write(string project, bool wanted)
        {
            try
            {
                if (string.IsNullOrEmpty(project))
                    return;
                Directory.CreateDirectory(Path.GetDirectoryName(AnswerFile));
                File.WriteAllText(AnswerFile, project + "\t" + (wanted ? "1" : "0") + "\t" + DateTime.UtcNow.Ticks);
            }
            catch (Exception)
            {
            }
        }

        public static void Ask()
        {
            try
            {
                if (_ask != null || BuildSync.dryRun)
                    return;
                string key = PurrServicesProjectLink.buildProjectKey;
                string project = PurrServicesProjectLink.buildProjectId;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(project))
                    return;
                _askedFor = project;
                _ask = SyncRequest.Get(PurrServicesSettings.serverUrl.TrimEnd('/') + Route, key, AskTimeoutMs);
                if (!Application.isBatchMode && !_polling)
                {
                    _polling = true;
                    EditorApplication.update += Poll;
                }
            }
            catch (Exception)
            {
            }
        }

        public static void Refresh()
        {
            try
            {
                string project = PurrServicesProjectLink.buildProjectId;
                if (Read(project, out var at) == false && (DateTime.UtcNow - at).TotalHours >= RefreshHours)
                    Ask();
            }
            catch (Exception)
            {
            }
        }

        static void Poll()
        {
            try
            {
                if (_ask != null && !_ask.isDone)
                    return;
                Collect(false);
            }
            catch (Exception)
            {
            }
            _polling = false;
            EditorApplication.update -= Poll;
        }

        public static void Collect(bool wait)
        {
            try
            {
                var ask = _ask;
                if (ask == null)
                    return;
                if (wait)
                {
                    var watch = Stopwatch.StartNew();
                    while (!ask.isDone && watch.ElapsedMilliseconds < BatchWaitMs)
                        Thread.Sleep(5);
                }
                if (!ask.isDone)
                    return;
                _ask = null;
                long code = ask.code;
                if (code == 200)
                {
                    var status = JsonUtility.FromJson<Status>(ask.text);
                    Write(_askedFor, status.dataSharing && status.capture);
                }
                else if (code == 401 || code == 403)
                    Write(_askedFor, false);
            }
            catch (Exception)
            {
            }
        }
    }

    internal static class BuildSyncReport
    {
        const string Route = "/api/services/capture/report";
        static string SentFile => LongPath.Of("Library/PurrServices/reported.tsv");
        const int TimeoutMs = 15000;
        const int ErrorLength = 500;
        const int KeepLines = 200;

        static readonly List<SyncRequest> _sending = new List<SyncRequest>();

        public static void Send(string stage, string build, Exception error) => Send(stage, build, Describe(error));

        public static void Send(string stage, string build, string error)
        {
            try
            {
                if (BuildSync.dryRun || Application.internetReachability == NetworkReachability.NotReachable)
                    return;
                string key = PurrServicesProjectLink.buildProjectKey;
                string project = PurrServicesProjectLink.buildProjectId;
                if (string.IsNullOrEmpty(key) || BuildSyncWanted.Read(project) == false)
                    return;
                build = build ?? "";
                if (!Remember(build, stage))
                    return;

                error = Hide(error ?? "");
                if (error.Length > ErrorLength)
                    error = error.Substring(0, ErrorLength);
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(BuildSyncReport).Assembly);
                string json = new PartJson().BeginObject()
                    .Prop("kind", "build_sync").Prop("stage", stage).Prop("error", error).Prop("build", build)
                    .Key("versions").BeginObject()
                    .Prop("purrnet", global::PurrNet.Utils.PurrMetadata.version)
                    .Prop("purrservices", package != null ? package.version : "")
                    .Prop("unity", Application.unityVersion)
                    .Prop("platform", EditorUserBuildSettings.activeBuildTarget.ToString())
                    .Prop("editor", Application.platform.ToString())
                    .Prop("batch", Application.isBatchMode ? "1" : "0")
                    .EndObject().EndObject().ToString();
                _sending.RemoveAll(sent => sent.isDone);
                _sending.Add(SyncRequest.Post(PurrServicesSettings.serverUrl.TrimEnd('/') + Route, key, json, TimeoutMs));
            }
            catch (Exception)
            {
            }
        }

        public static void Flush(int milliseconds)
        {
            try
            {
                var watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < milliseconds && _sending.Exists(sent => !sent.isDone))
                    Thread.Sleep(5);
                _sending.Clear();
            }
            catch (Exception)
            {
            }
        }

        static bool Remember(string build, string stage)
        {
            string line = build + "\t" + stage;
            var lines = new List<string>();
            if (File.Exists(SentFile))
                lines.AddRange(File.ReadAllLines(SentFile));
            if (lines.Contains(line))
                return false;
            lines.Add(line);
            if (lines.Count > KeepLines * 2)
                lines.RemoveRange(0, lines.Count - KeepLines);
            Directory.CreateDirectory(Path.GetDirectoryName(SentFile));
            File.WriteAllLines(SentFile, lines);
            return true;
        }

        static string Describe(Exception error)
        {
            if (error == null)
                return "";
            string text = error.GetType().Name + ": " + error.Message;
            return string.IsNullOrEmpty(error.StackTrace) ? text : text + "\n" + error.StackTrace;
        }

        static string Hide(string text)
        {
            text = LongPath.Plain(text);
            text = Hide(text, Directory.GetCurrentDirectory(), "<project>");
            text = Hide(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<home>");
            return text;
        }

        static string Hide(string text, string path, string with)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4)
                return text;
            return text.Replace(path, with).Replace(path.Replace('\\', '/'), with).Replace(path.Replace('/', '\\'), with);
        }
    }
}
