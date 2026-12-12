using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ConfigServer.Domain.Security.Local;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Domain
{
    [TestClass]
    public class LocalUserTests
    {
        [TestMethod]
        public void HashesVerifyAndAreSalted()
        {
            var a = PasswordHasher.Hash("a long password", 1000);
            var b = PasswordHasher.Hash("a long password", 1000);
            Assert.AreNotEqual(a, b);
            Assert.IsTrue(PasswordHasher.Verify("a long password", a));
            Assert.IsFalse(PasswordHasher.Verify("another password", a));
            Assert.IsFalse(PasswordHasher.Verify("a long password", "garbage"));
            Assert.IsFalse(PasswordHasher.Verify("a long password", "pbkdf2-sha256$x$y$z"));
            Assert.IsFalse(PasswordHasher.Verify(null, a));
        }

        [TestMethod]
        public async Task ManagerRules()
        {
            var manager = new LocalUserManager(new InMemoryLocalUserStore());
            var admin = await manager.CreateAsync(" Admin ", "long enough password", new[] { "config:admin", "config:admin" });
            Assert.AreEqual("admin", admin.Username);
            Assert.AreEqual(1, admin.Roles.Count);

            await Assert.ThrowsAsync<LocalUserConflictException>(() => manager.CreateAsync("ADMIN", "long enough password", null));
            await Assert.ThrowsAsync<LocalUserValidationException>(() => manager.CreateAsync("has space", "long enough password", null));
            await Assert.ThrowsAsync<LocalUserValidationException>(() => manager.CreateAsync("bob", "short", null));
            await Assert.ThrowsAsync<LocalUserValidationException>(() => manager.CreateAsync("bob", "long enough password", new[] { "config:admin:web" }));

            Assert.IsNotNull(await manager.AuthenticateAsync("Admin", "long enough password"));
            Assert.IsNull(await manager.AuthenticateAsync("admin", "wrong password!!"));
            Assert.IsNull(await manager.AuthenticateAsync("nobody", "long enough password"));
            Assert.IsNotNull((await manager.GetAsync("admin")).LastLoginAt);
        }

        [TestMethod]
        public async Task OneEnabledAdministratorAlwaysRemains()
        {
            var manager = new LocalUserManager(new InMemoryLocalUserStore());
            await manager.CreateAsync("a", "long enough password", new[] { "config:admin" });
            await manager.CreateAsync("b", "long enough password", new[] { "config:admin" });

            await manager.UpdateAsync("a", null, disabled: true, displayName: null);
            await Assert.ThrowsAsync<LocalUserValidationException>(() => manager.UpdateAsync("b", new[] { "config:read" }, null, null));
            await Assert.ThrowsAsync<LocalUserValidationException>(() => manager.DeleteAsync("b"));
            Assert.IsNull(await manager.AuthenticateAsync("a", "long enough password"), "a disabled user cannot sign in");

            await manager.UpdateAsync("a", null, disabled: false, displayName: null);
            Assert.IsTrue(await manager.DeleteAsync("b"));
        }

        [TestMethod]
        public async Task JsonFileStorePersistsAndReloads()
        {
            var path = Path.Combine(Path.GetTempPath(), "cfgusers-" + Guid.NewGuid().ToString("N"), "users.json");
            try
            {
                var first = new LocalUserManager(new JsonFileLocalUserStore(path));
                await first.CreateAsync("alice", "long enough password", new[] { "config:read:web" }, "Alice");

                var second = new LocalUserManager(new JsonFileLocalUserStore(path));
                var users = await second.ListAsync();
                Assert.AreEqual(1, users.Count);
                Assert.AreEqual("Alice", users[0].DisplayName);
                CollectionAssert.AreEqual(new[] { "config:read:web" }, users[0].Roles.ToArray());
                Assert.IsNotNull(await second.AuthenticateAsync("alice", "long enough password"));
                StringAssert.DoesNotMatch(File.ReadAllText(path), new System.Text.RegularExpressions.Regex("long enough password"));
            }
            finally
            {
                var dir = Path.GetDirectoryName(path);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }
}
