using System.IO;
using NUnit.Framework;
using PurrNet.Services.Editor;

namespace PurrNet.Services.Tests
{
    public class SecretKeyGuardTests
    {
        // Not a real key: the right shape, made of one repeated digit.
        static readonly string FakeSecret = "sk_" + new string('a', 64);

        [Test]
        public void OnlyTheExactShapeOfAnIssuedSecretKeyIsAMatch()
        {
            Assert.IsTrue(SecretKeyScanner.ContainsSecretKey(FakeSecret));
            Assert.IsTrue(SecretKeyScanner.ContainsSecretKey("{ \"key\": \"" + FakeSecret + "\" }"));
            Assert.IsTrue(SecretKeyScanner.ContainsSecretKey("const string k = \"" + FakeSecret + "\";"));

            // An admin key is no more welcome in a project's files than a secret key.
            Assert.IsTrue(SecretKeyScanner.ContainsSecretKey("ak_" + new string('a', 64)));
            Assert.IsTrue(SecretKeyScanner.ContainsSecretKey("PURR_ADMIN_KEY=ak_" + new string('0', 64)));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("ak_local"));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("ak_" + new string('a', 63)));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("Environment.GetEnvironmentVariable(\"PURR_ADMIN_KEY\")"));

            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey(null));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey(""));
            // Public keys are meant to ship; the local development key is not a real secret.
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("pk_pub_" + new string('a', 64)));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("sk_local"));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("sk_" + new string('a', 63)));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("task_" + new string('g', 64)));
            Assert.IsFalse(SecretKeyScanner.ContainsSecretKey("Environment.GetEnvironmentVariable(\"PURR_SECRET_KEY\")"));
        }

        [Test]
        public void AKeyOfAnyShapeWithASecretOrAdminPrefixIsNoClientKey()
        {
            Assert.IsTrue(SecretKeyScanner.HasSecretPrefix("sk_local"));
            Assert.IsTrue(SecretKeyScanner.HasSecretPrefix("ak_local"));
            Assert.IsTrue(SecretKeyScanner.HasSecretPrefix(FakeSecret));
            Assert.IsFalse(SecretKeyScanner.HasSecretPrefix("pk_pub_" + new string('a', 64)));
            Assert.IsFalse(SecretKeyScanner.HasSecretPrefix("task_1"));
            Assert.IsFalse(SecretKeyScanner.HasSecretPrefix(null));
        }

        [Test]
        public void AKeyInALargeSceneOrOnAChunkBoundaryIsStillFound()
        {
            var root = Path.Combine(Path.GetTempPath(), "purr-secret-scan-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                // Over 1 MB, which the scan used to skip, with the key across the 64 KiB chunk boundary.
                var padding = new string('x', 64 * 1024 - 10);
                File.WriteAllText(Path.Combine(root, "Big.unity"), padding + FakeSecret + new string('y', 2 * 1024 * 1024));
                File.WriteAllText(Path.Combine(root, "plugin.jslib"), "var k = '" + FakeSecret + "';");
                var found = SecretKeyScanner.FindFilesWithSecretKeys(new[] { root });
                Assert.AreEqual(2, found.Count);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Test]
        public void AScanNamesTheFilesAndNeverTheKey()
        {
            var root = Path.Combine(Path.GetTempPath(), "purr-secret-scan-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "Scripts"));
            try
            {
                File.WriteAllText(Path.Combine(root, "Scripts", "Leaky.cs"), "class Leaky { const string key = \"" + FakeSecret + "\"; }");
                File.WriteAllText(Path.Combine(root, "config.json"), "{\"secret\":\"" + FakeSecret + "\"}");
                File.WriteAllText(Path.Combine(root, "Fine.cs"), "class Fine { const string key = \"pk_pub_" + new string('b', 64) + "\"; }");
                // Not a text file by extension: a texture that happens to contain the bytes is not a pasted key.
                File.WriteAllText(Path.Combine(root, "image.png"), FakeSecret);

                var found = SecretKeyScanner.FindFilesWithSecretKeys(new[] { root, Path.Combine(root, "does-not-exist") });
                Assert.AreEqual(2, found.Count);
                Assert.IsTrue(found.Exists(f => f.EndsWith("Scripts/Leaky.cs")));
                Assert.IsTrue(found.Exists(f => f.EndsWith("config.json")));
                foreach (var path in found) StringAssert.DoesNotContain(FakeSecret, path);

                // A single file can be named directly, as the build guard does for the baked constants.
                Assert.AreEqual(1, SecretKeyScanner.FindFilesWithSecretKeys(new[] { Path.Combine(root, "config.json") }).Count);
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }
    }
}
