using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// Email and password sign-in: the address is proven with a mailed code before an account is made, and a
    /// forgotten password is replaced with a code too. The server answers the code request the same whatever happened.
    /// </summary>
    public class EmailSignInTests
    {
        sealed class RecordingHttp : ServiceHttp
        {
            public string method;
            public string path;
            public JObject body;
            public int calls;
            public string response = "{}";

            public RecordingHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => null, () => null) { }

            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                calls++; method = requestMethod; path = requestPath;
                body = requestBody == null ? null : JObject.Parse(JsonConvert.SerializeObject(requestBody));
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(response) });
            }
        }

        static AuthService Create(ServiceHttp http) =>
            (AuthService)typeof(AuthService)
                .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(ServiceHttp), typeof(string) }, null)
                .Invoke(new object[] { http, "EmailTest" });

        static Dictionary<string, string> CredentialsOf(SignIn signIn) =>
            (Dictionary<string, string>)typeof(SignIn).GetProperty("Credentials", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(signIn);

        [Test]
        public void Email_sign_ins_carry_the_fields_the_server_documents()
        {
            var login = SignIn.Email("cat@example.com", "hunter22");
            Assert.AreEqual("email-password", login.Provider);
            Assert.IsNull(login.Problem);
            CollectionAssert.AreEquivalent(new Dictionary<string, string> { ["email"] = "cat@example.com", ["password"] = "hunter22", ["mode"] = "login" }, CredentialsOf(login));

            var register = SignIn.NewEmail("cat@example.com", "hunter22", "ABCD-EFGH", "Whiskers");
            Assert.IsNull(register.Problem);
            CollectionAssert.AreEquivalent(new Dictionary<string, string>
            {
                ["email"] = "cat@example.com", ["password"] = "hunter22", ["mode"] = "register", ["code"] = "ABCD-EFGH", ["displayName"] = "Whiskers",
            }, CredentialsOf(register));

            Assert.IsNotNull(SignIn.Email("", "hunter22").Problem);
            Assert.IsNotNull(SignIn.Email("cat@example.com", "").Problem);
            Assert.IsNotNull(SignIn.NewEmail("cat@example.com", "hunter22", "").Problem, "registering needs the mailed code");
        }

        [Test]
        public async Task A_code_is_asked_for_with_its_purpose_and_a_password_reset_sends_the_code()
        {
            var http = new RecordingHttp { response = "{\"accepted\":true,\"expiresInSeconds\":900}" };
            var auth = Create(http);

            var asked = await auth.RequestEmailCodeAsync("cat@example.com", EmailCodePurpose.Register);
            Assert.IsTrue(asked.success);
            Assert.AreEqual(900, asked.data.expiresInSeconds);
            Assert.AreEqual("POST", http.method); Assert.AreEqual("/api/lobby/auth/email/code", http.path);
            Assert.AreEqual("cat@example.com", (string)http.body["email"]);
            Assert.AreEqual("register", (string)http.body["purpose"]);
            await auth.RequestEmailCodeAsync("cat@example.com", EmailCodePurpose.Reset);
            Assert.AreEqual("reset", (string)http.body["purpose"]);

            http.response = "{\"reset\":true}";
            var reset = await auth.ResetPasswordAsync("cat@example.com", "ABCD-EFGH", "newpass1");
            Assert.IsTrue(reset.success && reset.data.reset);
            Assert.AreEqual("/api/lobby/auth/email/reset", http.path);
            CollectionAssert.AreEquivalent(new[] { "email", "code", "newPassword" }, ((IDictionary<string, JToken>)http.body).Keys);

            // Refused before anything is sent.
            var sent = http.calls;
            Assert.IsFalse((await auth.RequestEmailCodeAsync("", EmailCodePurpose.Register)).success);
            Assert.IsFalse((await auth.ResetPasswordAsync("cat@example.com", "", "newpass1")).success);
            Assert.IsFalse((await auth.ResetPasswordAsync("cat@example.com", "ABCD-EFGH", "")).success);
            Assert.AreEqual(sent, http.calls);
        }
    }
}
