using System.Collections;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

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

        // Explicit: entering Play Mode runs the open scene's game (sign-ins, saves), which a test run must not do unasked
        // in someone's project. Run it by name.
        [UnityTest, Explicit("Enters Play Mode, which runs the open scene")]
        public IEnumerator LeavingPlayModeLeavesNoServicesObjectBehind()
        {
            yield return new EnterPlayMode();
            Assert.IsTrue(PurrServices.instance, "the services should exist in Play Mode");
            Assert.IsNotNull(PurrServices.auth, "the services should be set up in Play Mode");

            yield return new ExitPlayMode();

            // A leftover keeps its sessions and connections in the Editor, and one more piles up every Play session.
            Assert.AreEqual(0, AllAlive().Length, "leaving Play Mode should destroy the services object");
        }

        // The Edit Mode tests below would pass outside Play Mode anyway (nothing is made there): this one quits in Play Mode.
        [UnityTest, Explicit("Enters Play Mode, which runs the open scene")]
        public IEnumerator AskingWhileTheGameQuitsInPlayModeMakesNoNewObject()
        {
            yield return new EnterPlayMode();
            try
            {
                PurrServices services = PurrServices.instance;
                Assert.IsTrue(services, "the services should exist in Play Mode");

                // What the game's quit does: the quitting event, then Unity destroying the object.
                Invoke("OnApplicationQuitting");
                Object.DestroyImmediate(services.gameObject);

                Assert.IsFalse(PurrServices.instance, "if (PurrServices.instance) while quitting should be false");
                Assert.IsNull(PurrServices.auth);
                Assert.IsNull(PurrServices.instance.lobbies);
                Assert.AreEqual(0, AllAlive().Length, "no services object should be made while the game quits");
            }
            finally
            {
                Invoke("ResetStatics");
            }
            yield return new ExitPlayMode();
        }

        [Test]
        public void AskingWhileTheGameQuitsMakesNoNewObject()
        {
            Invoke("OnApplicationQuitting");

            Assert.IsFalse(PurrServices.instance, "if (PurrServices.instance) while quitting should be false");
            Assert.IsNull(PurrServices.auth, "PurrServices.auth while quitting should be null");
            Assert.IsNull(PurrServices.lobbies, "PurrServices.lobbies while quitting should be null");
            Assert.IsFalse(PurrServices.isAuthenticated);
            Assert.IsFalse(PurrServices.isConfigured);
            Assert.IsFalse(PurrServices.isBackendStandalone);
            Assert.IsNull(PurrServices.activePlayerToken);
            Assert.AreEqual(0, AllAlive().Length, "no services object should be made while the game quits");
        }

        [Test]
        public void AskingOutsidePlayModeMakesNoObject()
        {
            // Outside Play Mode Unity runs no Awake, so an object made here would have no services (auth null) and would
            // sit hidden in the open scene. Editor code reads nulls and false instead, and nothing is made.
            Assert.DoesNotThrow(() =>
            {
                Assert.IsFalse(PurrServices.instance, "if (PurrServices.instance) outside Play Mode should be false");
                Assert.IsNull(PurrServices.auth);
                Assert.IsNull(PurrServices.instance.lobbies);
                Assert.IsFalse(PurrServices.isConfigured);
                Assert.IsFalse(PurrServices.isAuthenticated);
            });
            Assert.AreEqual(0, AllAlive().Length, "no services object should be made outside Play Mode");
        }

        [Test]
        public void ReadingThroughInstanceWhileTheGameQuitsGivesNullsNotAnException()
        {
            Invoke("OnApplicationQuitting");

            // PurrServices.instance.x is the form downstream code uses (PurrLobby's IsConfigured among them), and an
            // OnDestroy may run it while the game quits: it reads null or false there, as the static members do.
            Assert.DoesNotThrow(() =>
            {
                Assert.IsFalse(PurrServices.instance.isConfigured);
                Assert.IsNull(PurrServices.instance.auth);
                Assert.IsNull(PurrServices.instance.lobbies);
            });
            Assert.AreEqual(0, AllAlive().Length, "no services object should be made while the game quits");
        }
    }
}
