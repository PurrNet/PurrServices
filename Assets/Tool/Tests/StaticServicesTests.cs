using System.Collections;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// The services straight off the type (<c>PurrServices.auth</c>), and the older way in
    /// (<c>PurrServices.instance.auth</c>) still working and giving the very same objects.
    /// </summary>
    public class StaticServicesTests
    {
        [UnityTest]
        public IEnumerator StaticAndInstanceGiveTheSameServices()
        {
            yield return new EnterPlayMode();
            try
            {
                Assert.IsNotNull(PurrServices.auth, "PurrServices.auth in Play Mode");
                Assert.AreSame(PurrServices.auth, PurrServices.instance.auth);
                Assert.AreSame(PurrServices.backendAuth, PurrServices.instance.backendAuth);
                Assert.IsNotNull(PurrServices.lobbies);
                Assert.AreSame(PurrServices.lobbies, PurrServices.instance.lobbies);
                Assert.AreSame(PurrServices.matchmaking, PurrServices.instance.matchmaking);
                Assert.IsNotNull(PurrServices.data);
                Assert.AreSame(PurrServices.data, PurrServices.instance.data);
                Assert.AreSame(PurrServices.files, PurrServices.instance.files);
                Assert.AreSame(PurrServices.account, PurrServices.instance.account);
                Assert.AreSame(PurrServices.links, PurrServices.instance.links);
                Assert.AreSame(PurrServices.publisher, PurrServices.instance.publisher);
                Assert.AreSame(PurrServices.projectData, PurrServices.instance.projectData);
                Assert.AreSame(PurrServices.stats, PurrServices.instance.stats);
                Assert.AreSame(PurrServices.friends, PurrServices.instance.friends);
                Assert.AreSame(PurrServices.players, PurrServices.instance.players);
                Assert.AreSame(PurrServices.entities, PurrServices.instance.entities);
                Assert.AreSame(PurrServices.inventory, PurrServices.instance.inventory);
                Assert.AreSame(PurrServices.seasons, PurrServices.instance.seasons);
                Assert.AreSame(PurrServices.trades, PurrServices.instance.trades);
                Assert.AreSame(PurrServices.purchases, PurrServices.instance.purchases);
                Assert.AreSame(PurrServices.functions, PurrServices.instance.functions);
                Assert.AreSame(PurrServices.dataSharing, PurrServices.instance.dataSharing);

                Assert.AreEqual(PurrServices.serverUrl, PurrServices.instance.serverUrl);
                Assert.AreEqual(PurrServices.backendUrl, PurrServices.instance.backendUrl);
                Assert.AreEqual(PurrServices.isConfigured, PurrServices.instance.isConfigured);
                Assert.AreEqual(PurrServices.isAuthenticated, PurrServices.instance.isAuthenticated);
                Assert.AreEqual(PurrServices.isBackendStandalone, PurrServices.instance.isBackendStandalone);

                // One player token, whichever way it is set.
                var before = PurrServices.activePlayerToken;
                PurrServices.instance.activePlayerToken = "token-a";
                Assert.AreEqual("token-a", PurrServices.activePlayerToken);
                PurrServices.activePlayerToken = "token-b";
                Assert.AreEqual("token-b", PurrServices.instance.activePlayerToken);
                PurrServices.activePlayerToken = before;

                // Code that kept the component itself (a MonoBehaviour) still gets it.
                PurrServices component = PurrServices.instance;
                Assert.IsTrue(component);
                Assert.IsTrue(component.isActiveAndEnabled);
                Assert.AreSame(component, PurrServices.instance.component);
                Assert.IsTrue(PurrServices.instance);
            }
            finally
            {
                PurrServices.activePlayerToken = null;
            }
            yield return new ExitPlayMode();
        }

        [Test]
        public void EveryInstanceMemberHasAStaticOfTheSameName()
        {
            var instanceType = typeof(PurrServices).GetProperty("instance", BindingFlags.Public | BindingFlags.Static).PropertyType;
            var forwarded = instanceType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            Assert.IsNotEmpty(forwarded);
            foreach (var p in forwarded.Where(p => p.Name != "component"))
            {
                var s = typeof(PurrServices).GetProperty(p.Name, BindingFlags.Public | BindingFlags.Static);
                Assert.IsNotNull(s, $"PurrServices.{p.Name} (static)");
                Assert.AreEqual(p.PropertyType, s.PropertyType, p.Name);
            }
        }
    }
}
