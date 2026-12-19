using System;
using System.Collections;
using System.Text;
using PurrNet.Transports;
using UnityEngine;
using UnityEngine.Networking;

namespace PurrNet.Services.Capture
{
    internal static class CaptureReport
    {
        const string Route = "/api/services/capture/report";
        const string PrefsKey = "PurrServices.Capture.reported";
        const int TimeoutSeconds = 15;
        const int ErrorLength = 500;

        public static void Send(MonoBehaviour runner, string stage, Exception error)
        {
            try
            {
                if (Application.isEditor || !runner || !runner.isActiveAndEnabled)
                    return;
                if (!CapturePermission.wanted || !DataRegion.dataCollectionAllowed)
                    return;
                string key = PurrServicesProjectLink.projectKey;
                string server = PurrServicesSettings.serverUrl;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(server))
                    return;
                var reach = Application.internetReachability;
                if (reach == NetworkReachability.NotReachable ||
                    (reach == NetworkReachability.ReachableViaCarrierDataNetwork && !RelayCapture.uploadOverMobileData))
                    return;

                string build = RelayCapture.build ?? "";
                if (!Remember(build, stage))
                    return;

                string json = new PartJson().BeginObject()
                    .Prop("kind", "part").Prop("stage", stage).Prop("error", Describe(error)).Prop("build", build)
                    .Key("versions").BeginObject()
                    .Prop("purrnet", global::PurrNet.Utils.PurrMetadata.version)
                    .Prop("unity", Application.unityVersion)
                    .Prop("platform", Application.platform.ToString())
                    .Prop("input", CaptureInput.Backend)
                    .EndObject().EndObject().ToString();
                runner.StartCoroutine(CaptureQuiet.Run(Post(server.TrimEnd('/') + Route, key, json)));
            }
            catch (Exception)
            {
            }
        }

        static bool Remember(string build, string stage)
        {
            string stored = PlayerPrefs.GetString(PrefsKey, "");
            int split = stored.IndexOf('|');
            string stages = split >= 0 && stored.Substring(0, split) == build ? stored.Substring(split + 1) : "";
            if (("," + stages + ",").IndexOf("," + stage + ",", StringComparison.Ordinal) >= 0)
                return false;
            PlayerPrefs.SetString(PrefsKey, build + "|" + (stages.Length > 0 ? stages + "," : "") + stage);
            PlayerPrefs.Save();
            return true;
        }

        static string Describe(Exception error)
        {
            if (error == null)
                return "";
            string text = error.GetType().Name + ": " + error.Message;
            string trace = error.StackTrace;
            if (!string.IsNullOrEmpty(trace))
                text += "\n" + trace;
            text = Hide(text, Application.temporaryCachePath, "<cache>");
            text = Hide(text, Application.persistentDataPath, "<data>");
            text = Hide(text, Application.dataPath, "<game>");
            return text.Length > ErrorLength ? text.Substring(0, ErrorLength) : text;
        }

        static string Hide(string text, string path, string with)
        {
            if (string.IsNullOrEmpty(path))
                return text;
            return text.Replace(path, with).Replace(path.Replace('/', '\\'), with);
        }

        static IEnumerator Post(string url, string key, string json)
        {
            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
            {
                request.timeout = TimeoutSeconds;
                request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Authorization", "Bearer " + key);
                yield return request.SendWebRequest();
            }
        }
    }
}
