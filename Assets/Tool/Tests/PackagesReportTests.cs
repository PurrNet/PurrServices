using System.Collections.Generic;
using NUnit.Framework;
using PurrNet.Services.Editor;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// The editor's report of the game's PurrNet packages to its linked project (PackagesReport): only dev.purrnet.*
    /// packages with a version, and the same report is not sent twice.
    /// </summary>
    public class PackagesReportTests
    {
        [Test]
        public void KeepsOnlyPurrNetPackagesWithAVersion()
        {
            var installed = new[]
            {
                new KeyValuePair<string, string>("dev.purrnet.purrnet", "1.25.1"),
                new KeyValuePair<string, string>("dev.purrnet.purrdiction", "1.5.0-beta.6"),
                new KeyValuePair<string, string>("com.unity.ugui", "2.0.0"),
                new KeyValuePair<string, string>("dev.purrnet.voice", ""),
                new KeyValuePair<string, string>("DEV.PURRNET.SERVICES", "1.4.0"),
            };

            var kept = PackagesReport.PurrNetPackages(installed);

            Assert.AreEqual(3, kept.Count);
            Assert.AreEqual("1.25.1", kept["dev.purrnet.purrnet"]);
            Assert.AreEqual("1.5.0-beta.6", kept["dev.purrnet.purrdiction"]);
            Assert.AreEqual("1.4.0", kept["dev.purrnet.services"]);
        }

        [Test]
        public void TheSameReportHasTheSameFingerprintWhateverTheOrder()
        {
            var a = new Dictionary<string, string> { ["dev.purrnet.purrnet"] = "1.25.1", ["dev.purrnet.services"] = "1.4.0" };
            var b = new Dictionary<string, string> { ["dev.purrnet.services"] = "1.4.0", ["dev.purrnet.purrnet"] = "1.25.1" };

            Assert.AreEqual(PackagesReport.Fingerprint("p1", a, "6000.3.8f1"), PackagesReport.Fingerprint("p1", b, "6000.3.8f1"));
        }

        [Test]
        public void AChangedVersionProjectOrUnityIsANewReport()
        {
            var a = new Dictionary<string, string> { ["dev.purrnet.purrnet"] = "1.25.1" };
            var newer = new Dictionary<string, string> { ["dev.purrnet.purrnet"] = "1.26.0" };
            var start = PackagesReport.Fingerprint("p1", a, "6000.3.8f1");

            Assert.AreNotEqual(start, PackagesReport.Fingerprint("p1", newer, "6000.3.8f1"));
            Assert.AreNotEqual(start, PackagesReport.Fingerprint("p2", a, "6000.3.8f1"));
            Assert.AreNotEqual(start, PackagesReport.Fingerprint("p1", a, "6000.4.0f1"));
        }
    }
}
