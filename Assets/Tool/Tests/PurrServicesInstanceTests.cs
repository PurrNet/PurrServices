using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// When the services object may be made. While the game quits, Unity destroys it; a script that asks for the services
    /// afterwards (in its own OnDestroy or OnApplicationQuit) must get null, never a new object made in the middle of
    /// the teardown ("Some objects were not cleaned up when closing the scene").
    /// </summary>
    public class PurrServicesInstanceTests
    {
        static readonly BindingFlags Statics = BindingFlags.NonPublic | BindingFlags.Static;

        /// <summary>
        /// Every services object alive, hidden ones included: FindObjectsByType does not see an object with
        /// HideFlags.DontSave, which is exactly the kind that leaks.
        /// </summary>
        static PurrServices[] AllAlive() => Resources.FindObjectsOfTypeAll<PurrServices>()
            .Where(s => !UnityEditor.EditorUtility.IsPersistent(s)).ToArray();

        static void Invoke(string method) => typeof(PurrServices).GetMethod(method, Statics)!.Invoke(null, null);

        [SetUp]
        [TearDown]
        public void Clean()
        {
            Invoke("ResetStatics");
            foreach (var services in AllAlive())
                Object.DestroyImmediate(services.gameObject);
        }

        [Test]
        public void AskingWhileTheGameQuitsMakesNoNewObject()
        {
            Invoke("OnApplicationQuitting");

            Assert.IsTrue(PurrServices.instance == null, "PurrServices.instance while quitting should be null");
            Assert.IsNull(PurrServices.auth, "PurrServices.auth while quitting should be null");
            Assert.IsNull(PurrServices.lobbies, "PurrServices.lobbies while quitting should be null");
            Assert.IsFalse(PurrServices.isAuthenticated);
            Assert.IsFalse(PurrServices.isConfigured);
            Assert.IsFalse(PurrServices.isBackendStandalone);
            Assert.IsNull(PurrServices.activePlayerToken);
            Assert.AreEqual(0, AllAlive().Length, "no services object should be made while the game quits");
        }
    }
}
