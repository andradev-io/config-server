using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using ConfigServer.Application.Api;
using ConfigServer.Application.Api.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Api
{
    [TestClass]
    public class LocalAuthApiTests
    {
        private const string AdminPassword = "correct horse battery";

        private sealed class LocalHost : IDisposable
        {
            public string Dir { get; } = Path.Combine(Path.GetTempPath(), "cfglocal-" + Guid.NewGuid().ToString("N"));
            public string DataDir { get; }
            public WebApplicationFactory<Program> Factory { get; }
            public HttpClient Client { get; }

            public LocalHost(IDictionary<string, string> extra = null)
            {
                var configDir = Path.Combine(Dir, "config");
                DataDir = Path.Combine(Dir, "data");
                AuthTestHost.Seed(configDir);
                var values = new Dictionary<string, string>
                {
                    ["ConfigSource:Path"] = configDir,
                    ["ConfigSource:AllowWrite"] = "true",
                    ["Auth:Mode"] = "Local",
                    ["Auth:Local:UsersPath"] = Path.Combine(DataDir, "users.json"),
                    ["Auth:Local:SigningKeyPath"] = Path.Combine(DataDir, "signing.key"),
                    ["Auth:Local:AdminPassword"] = AdminPassword,
                    ["ApiKeys:StorePath"] = Path.Combine(DataDir, "api-keys.json")
                };
                foreach (var pair in extra ?? new Dictionary<string, string>()) values[pair.Key] = pair.Value;
                Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values)));
                Client = Factory.CreateClient();
            }

            public async Task<string> LoginAsync(string username, string password)
            {
                var response = await Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: JsonSerializer.Serialize(new { username, password })));
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
                return Json(await response.Content.ReadAsStringAsync()).GetProperty("token").GetString();
            }

            public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string token, object body = null)
                => Client.SendAsync(AuthTestHost.Request(method, url, bearer: token, json: body == null ? null : JsonSerializer.Serialize(body)));

            public void Dispose()
            {
                Client.Dispose();
                Factory.Dispose();
                try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch (IOException) { }
            }
        }

        private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

        private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) => Json(await response.Content.ReadAsStringAsync());

        [TestMethod]
        public async Task InfoReportsLocalMode()
        {
            using var host = new LocalHost();
            var body = await BodyAsync(await host.Client.GetAsync("api/auth/info"));
            Assert.AreEqual("local", body.GetProperty("mode").GetString());
            Assert.AreEqual(JsonValueKind.Null, body.GetProperty("oidc").ValueKind);
        }

        [TestMethod]
        public async Task ConfigRequiresSignIn()
        {
            using var host = new LocalHost();
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("api/apps")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Get, "api/apps", "not-a-token")).StatusCode);
        }

        [TestMethod]
        public async Task AdminSignsInWithTheConfiguredPasswordAndIsGlobalAdmin()
        {
            using var host = new LocalHost();
            var token = await host.LoginAsync("admin", AdminPassword);

            var me = await BodyAsync(await host.SendAsync(HttpMethod.Get, "api/auth/me", token));
            Assert.AreEqual("local", me.GetProperty("via").GetString());
            Assert.AreEqual("Administrator", me.GetProperty("name").GetString());
            Assert.AreEqual("admin", me.GetProperty("grants")[0].GetProperty("permission").GetString());
            Assert.AreEqual(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Get, "api/apps", token)).StatusCode);
        }

        [TestMethod]
        public async Task UsernameIsCaseInsensitiveAndWrongCredentialsAreRejectedTheSameWay()
        {
            using var host = new LocalHost();
            await host.LoginAsync("ADMIN", AdminPassword);

            var wrongPassword = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: "{\"username\":\"admin\",\"password\":\"nope-nope-nope\"}"));
            var unknownUser = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: "{\"username\":\"ghost\",\"password\":\"nope-nope-nope\"}"));
            Assert.AreEqual(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
            Assert.AreEqual(await wrongPassword.Content.ReadAsStringAsync(), await unknownUser.Content.ReadAsStringAsync());
        }

        [TestMethod]
        public async Task RepeatedFailuresLockTheUserOut()
        {
            using var host = new LocalHost(new Dictionary<string, string> { ["Auth:Local:MaxFailedAttempts"] = "3" });
            for (var i = 0; i < 3; i++)
                Assert.AreEqual(HttpStatusCode.Unauthorized,
                    (await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: "{\"username\":\"admin\",\"password\":\"wrong-wrong-wrong\"}"))).StatusCode);

            var locked = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: JsonSerializer.Serialize(new { username = "admin", password = AdminPassword })));
            Assert.AreEqual((HttpStatusCode)429, locked.StatusCode);
            Assert.IsTrue(locked.Headers.Contains("Retry-After"));
        }

        [TestMethod]
        public async Task TokenSignedWithAnotherKeyIsRejected()
        {
            using var host = new LocalHost();
            using var other = new LocalHost();
            var foreign = await other.LoginAsync("admin", AdminPassword);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Get, "api/apps", foreign)).StatusCode);
        }

        [TestMethod]
        public async Task SigningKeyFileSurvivesARestart()
        {
            using var host = new LocalHost();
            var token = await host.LoginAsync("admin", AdminPassword);
            var values = new Dictionary<string, string>
            {
                ["ConfigSource:Path"] = Path.Combine(host.Dir, "config"),
                ["Auth:Mode"] = "Local",
                ["Auth:Local:UsersPath"] = Path.Combine(host.DataDir, "users.json"),
                ["Auth:Local:SigningKeyPath"] = Path.Combine(host.DataDir, "signing.key"),
                ["ApiKeys:StorePath"] = Path.Combine(host.DataDir, "api-keys.json")
            };
            using var second = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values)));
            using var client = second.CreateClient();
            var response = await client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "api/apps", bearer: token));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestMethod]
        public async Task AdminManagesUsersAndTheirRolesApplyAtOnce()
        {
            using var host = new LocalHost();
            var admin = await host.LoginAsync("admin", AdminPassword);

            var created = await host.SendAsync(HttpMethod.Post, "api/users", admin,
                new { username = "Bob", password = "bobs long password", roles = new[] { "config:read:web:dev" }, displayName = "Bob B." });
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
            Assert.IsFalse((await created.Content.ReadAsStringAsync()).Contains("pbkdf2", StringComparison.Ordinal), "hash must not be returned");

            var bob = await host.LoginAsync("bob", "bobs long password");
            Assert.AreEqual(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Get, "config/web/dev", bob)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, "config/web/prod", bob)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.SendAsync(HttpMethod.Get, "api/users", bob)).StatusCode);

            // role change: effective on the next request with the same token
            var update = await host.SendAsync(HttpMethod.Put, "api/users/bob", admin, new { roles = new[] { "config:read" } });
            Assert.AreEqual(HttpStatusCode.OK, update.StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Get, "config/web/prod", bob)).StatusCode);

            // disable: the token stops working at once, and sign-in is refused
            Assert.AreEqual(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Put, "api/users/bob", admin, new { disabled = true })).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendAsync(HttpMethod.Get, "api/apps", bob)).StatusCode);
            var refused = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: "{\"username\":\"bob\",\"password\":\"bobs long password\"}"));
            Assert.AreEqual(HttpStatusCode.Unauthorized, refused.StatusCode);

            Assert.AreEqual(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete, "api/users/bob", admin)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete, "api/users/bob", admin)).StatusCode);
        }

        [TestMethod]
        public async Task UserValidation()
        {
            using var host = new LocalHost();
            var admin = await host.LoginAsync("admin", AdminPassword);

            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Post, "api/users", admin, new { username = "x y", password = "long enough pw" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Post, "api/users", admin, new { username = "short", password = "tiny" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Post, "api/users", admin, new { username = "scoped", password = "long enough pw", roles = new[] { "config:admin:web" } })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Post, "api/users", admin, new { username = "wrong", password = "long enough pw", roles = new[] { "editor" } })).StatusCode);
            Assert.AreEqual(HttpStatusCode.Conflict, (await host.SendAsync(HttpMethod.Post, "api/users", admin, new { username = "ADMIN", password = "long enough pw" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.SendAsync(HttpMethod.Put, "api/users/ghost", admin, new { disabled = true })).StatusCode);
        }

        [TestMethod]
        public async Task TheLastAdministratorCannotBeRemoved()
        {
            using var host = new LocalHost();
            var admin = await host.LoginAsync("admin", AdminPassword);

            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Delete, "api/users/admin", admin)).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Put, "api/users/admin", admin, new { disabled = true })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendAsync(HttpMethod.Put, "api/users/admin", admin, new { roles = new[] { "config:read" } })).StatusCode);

            await host.SendAsync(HttpMethod.Post, "api/users", admin, new { username = "second", password = "second admin pw", roles = new[] { "config:admin" } });
            Assert.AreEqual(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Delete, "api/users/second", admin)).StatusCode);
        }

        [TestMethod]
        public async Task UserChangesOwnPassword()
        {
            using var host = new LocalHost();
            var admin = await host.LoginAsync("admin", AdminPassword);

            var wrong = await host.SendAsync(HttpMethod.Post, "api/auth/password", admin, new { currentPassword = "not it at all", newPassword = "a brand new password" });
            Assert.AreEqual(HttpStatusCode.BadRequest, wrong.StatusCode);
            var weak = await host.SendAsync(HttpMethod.Post, "api/auth/password", admin, new { currentPassword = AdminPassword, newPassword = "short" });
            Assert.AreEqual(HttpStatusCode.BadRequest, weak.StatusCode);

            var ok = await host.SendAsync(HttpMethod.Post, "api/auth/password", admin, new { currentPassword = AdminPassword, newPassword = "a brand new password" });
            Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
            await host.LoginAsync("admin", "a brand new password");
            var old = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: JsonSerializer.Serialize(new { username = "admin", password = AdminPassword })));
            Assert.AreEqual(HttpStatusCode.Unauthorized, old.StatusCode);
        }

        [TestMethod]
        public async Task AdminResetsAForgottenPassword()
        {
            using var host = new LocalHost();
            var admin = await host.LoginAsync("admin", AdminPassword);
            await host.SendAsync(HttpMethod.Post, "api/users", admin, new { username = "carol", password = "carols first password", roles = new[] { "config:read" } });

            Assert.AreEqual(HttpStatusCode.NoContent, (await host.SendAsync(HttpMethod.Post, "api/users/carol/password", admin, new { password = "carols second password" })).StatusCode);
            await host.LoginAsync("carol", "carols second password");
        }

        [TestMethod]
        public async Task RefreshIssuesAFreshToken()
        {
            using var host = new LocalHost();
            var token = await host.LoginAsync("admin", AdminPassword);
            var response = await host.SendAsync(HttpMethod.Post, "api/auth/refresh", token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var fresh = (await BodyAsync(response)).GetProperty("token").GetString();
            Assert.AreEqual(HttpStatusCode.OK, (await host.SendAsync(HttpMethod.Get, "api/apps", fresh)).StatusCode);
        }

        [TestMethod]
        public async Task ApiKeysStillWorkInLocalMode()
        {
            using var host = new LocalHost();
            var admin = await host.LoginAsync("admin", AdminPassword);
            var created = await host.SendAsync(HttpMethod.Post, "api/keys", admin, new { name = "ci", permission = "read" });
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            var secret = (await BodyAsync(created)).GetProperty("secret").GetString();

            var viaKey = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "config/web/dev", apiKey: secret));
            Assert.AreEqual(HttpStatusCode.OK, viaKey.StatusCode);
            // a key can neither manage users nor change a password
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "api/users", apiKey: secret))).StatusCode);
        }

        [TestMethod]
        public async Task LocalEndpointsAreDisabledInOtherModes()
        {
            using var host = new AuthTestHost();
            var login = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, "api/auth/login", json: "{\"username\":\"a\",\"password\":\"b\"}"));
            Assert.AreEqual(HttpStatusCode.NotImplemented, login.StatusCode);
            var users = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "api/users", bearer: host.Token(new[] { "cfg-admins" })));
            Assert.AreEqual(HttpStatusCode.NotImplemented, users.StatusCode);
        }

        [TestMethod]
        public void OptionsAreValidated()
        {
            static void Fails(Dictionary<string, string> values, string fragment)
            {
                var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
                var options = AuthOptions.Load(config);
                var ex = Assert.Throws<InvalidOperationException>(() => options.Validate(null));
                StringAssert.Contains(ex.Message, fragment);
            }

            Fails(new() { ["Auth:Mode"] = "Local", ["Auth:Local:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(8)) }, "SigningKey");
            Fails(new() { ["Auth:Mode"] = "Local", ["Auth:Local:SigningKey"] = "not base64!" }, "base64");
            Fails(new() { ["Auth:Mode"] = "Local", ["Auth:Local:AdminPassword"] = "short" }, "AdminPassword");
            Fails(new() { ["Auth:Mode"] = "Local", ["Auth:Local:TokenLifetimeMinutes"] = "1" }, "TokenLifetimeMinutes");

            var valid = AuthOptions.Load(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Auth:Mode"] = "Local" }).Build());
            valid.Validate(null);
            Assert.AreEqual(AuthMode.Local, valid.Mode);
        }

        [TestMethod]
        public void UsersFileInsideTheConfigSourceIsRefused()
        {
            var dir = Path.Combine(Path.GetTempPath(), "cfglocal-" + Guid.NewGuid().ToString("N"));
            AuthTestHost.Seed(dir);
            try
            {
                var values = new Dictionary<string, string>
                {
                    ["ConfigSource:Path"] = dir,
                    ["Auth:Mode"] = "Local",
                    ["Auth:Local:UsersPath"] = Path.Combine(dir, "users.json")
                };
                using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values)));
                var ex = Assert.ThrowsExactly<InvalidOperationException>(() => factory.CreateClient());
                StringAssert.Contains(ex.Message, "Auth:Local:UsersPath");
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }
}
