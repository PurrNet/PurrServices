using System;
using System.Collections;
using System.Globalization;
using UnityEngine;
using UnityEngine.Networking;

namespace PurrNet.Services.Capture
{
    /// <summary>Whether the linked project's owner allows capture, as answered by the PurrServices website.</summary>
    public static class CapturePermission
    {
        const string Path = "/api/services/data-sharing";
        const string PrefsKey = "PurrServices.Capture.wanted";
        const float RetrySeconds = 60f;
        const int TimeoutSeconds = 15;

        static int _answer = int.MinValue;
        static float _askAt;
        static bool _asking;
        static bool _due;

        /// <summary>Raised when the answer changes: true when capture is now wanted.</summary>
        public static event Action<bool> onChanged;

        static int answer
        {
            get
            {
                if (_answer == int.MinValue)
                    _answer = PlayerPrefs.GetInt(PrefsKey, -1);
                return _answer;
            }
        }

        /// <summary>Whether the website has ever answered.</summary>
        public static bool answered => answer >= 0;

        /// <summary>Whether the project wants capture.</summary>
        public static bool wanted => answer == 1;

        /// <summary>Whether the project refused capture.</summary>
        public static bool refused => answer == 0;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            _answer = int.MinValue;
            _askAt = 0;
            _asking = false;
            _due = false;
            onChanged = null;
        }

        internal static void SetAnswer(bool captureWanted)
        {
            int value = captureWanted ? 1 : 0;
            if (answer == value)
                return;
            _answer = value;
            PlayerPrefs.SetInt(PrefsKey, value);
            PlayerPrefs.Save();
            try
            {
                onChanged?.Invoke(captureWanted);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        internal static void SessionStarted()
        {
            _due = true;
            _askAt = 0;
        }

        internal static void Tick(MonoBehaviour runner, string serverUrl, string projectKey, bool playing)
        {
            if (!playing || !_due || _asking || Time.unscaledTime < _askAt || string.IsNullOrEmpty(serverUrl) || string.IsNullOrEmpty(projectKey))
                return;
            _asking = true;
            runner.StartCoroutine(CaptureQuiet.Run(Ask(serverUrl.TrimEnd('/') + Path, projectKey), e =>
            {
                _askAt = Time.unscaledTime + RetrySeconds;
                _asking = false;
                CaptureReport.Send(runner, "permission", e);
            }));
        }

        [Serializable]
        struct Status
        {
            public bool dataSharing;
            public bool capture;
        }

        static IEnumerator Ask(string url, string key)
        {
            float next = RetrySeconds;
            using (var request = UnityWebRequest.Get(url))
            {
                request.timeout = TimeoutSeconds;
                request.SetRequestHeader("Authorization", "Bearer " + key);
                yield return request.SendWebRequest();
                long code = request.responseCode;
                if (request.result == UnityWebRequest.Result.Success && code == 200)
                {
                    bool parsed = false;
                    Status status = default;
                    try
                    {
                        status = JsonUtility.FromJson<Status>(request.downloadHandler.text);
                        parsed = true;
                    }
                    catch (Exception)
                    {
                    }
                    if (parsed)
                    {
                        SetAnswer(status.dataSharing && status.capture);
                        _due = false;
                    }
                }
                else if (code == 429 || code == 503)
                {
                    if (float.TryParse(request.GetResponseHeader("Retry-After"), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out float after) && after > 0)
                        next = Math.Max(after, RetrySeconds);
                }
                else if (code == 401 || code == 403)
                {
                    SetAnswer(false);
                    _due = false;
                }
            }
            _askAt = Time.unscaledTime + next;
            _asking = false;
        }
    }
}
