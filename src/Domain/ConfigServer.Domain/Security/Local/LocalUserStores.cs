using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ConfigServer.Domain.Security.Local
{
    /// <summary>The list logic shared by the stores; subclasses only load and save the whole list under the gate.</summary>
    public abstract class LocalUserStoreBase : ILocalUserStore
    {
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public Task<IReadOnlyList<LocalUser>> ListAsync(CancellationToken cancellationToken = default)
            => WithGate<IReadOnlyList<LocalUser>>(async () => (await LoadAsync(cancellationToken)).ToList(), cancellationToken);

        public Task<LocalUser> GetAsync(string username, CancellationToken cancellationToken = default)
            => WithGate(async () => Find(await LoadAsync(cancellationToken), username), cancellationToken);

        public Task AddAsync(LocalUser user, CancellationToken cancellationToken = default)
            => WithGate(async () =>
            {
                var users = (await LoadAsync(cancellationToken)).ToList();
                if (Find(users, user.Username) != null) throw new LocalUserConflictException($"User '{user.Username}' already exists.");
                users.Add(user);
                await SaveAsync(users, cancellationToken);
                return true;
            }, cancellationToken);

        public Task<LocalUser> UpdateAsync(string username, Func<LocalUser, IReadOnlyList<LocalUser>, LocalUser> update, CancellationToken cancellationToken = default)
            => WithGate(async () =>
            {
                var users = (await LoadAsync(cancellationToken)).ToList();
                var index = users.FindIndex(u => Same(u.Username, username));
                if (index < 0) throw new LocalUserNotFoundException(username);
                var current = users[index];
                var updated = update(current, users);
                if (updated == null || ReferenceEquals(updated, current)) return current;
                users[index] = updated;
                await SaveAsync(users, cancellationToken);
                return updated;
            }, cancellationToken);

        public Task<bool> DeleteAsync(string username, Action<LocalUser, IReadOnlyList<LocalUser>> check = null, CancellationToken cancellationToken = default)
            => WithGate(async () =>
            {
                var users = (await LoadAsync(cancellationToken)).ToList();
                var current = Find(users, username);
                if (current == null) return false;
                check?.Invoke(current, users);
                users.Remove(current);
                await SaveAsync(users, cancellationToken);
                return true;
            }, cancellationToken);

        /// <summary>Caller holds the gate. The returned list must not be mutated.</summary>
        protected abstract Task<List<LocalUser>> LoadAsync(CancellationToken cancellationToken);

        /// <summary>Caller holds the gate.</summary>
        protected abstract Task SaveAsync(List<LocalUser> users, CancellationToken cancellationToken);

        private async Task<T> WithGate<T>(Func<Task<T>> action, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                return await action();
            }
            finally
            {
                _gate.Release();
            }
        }

        private static LocalUser Find(IEnumerable<LocalUser> users, string username) => users.FirstOrDefault(u => Same(u.Username, username));

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public sealed class InMemoryLocalUserStore : LocalUserStoreBase
    {
        private List<LocalUser> _users = new List<LocalUser>();

        protected override Task<List<LocalUser>> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(_users);

        protected override Task SaveAsync(List<LocalUser> users, CancellationToken cancellationToken)
        {
            _users = users;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Users in one JSON file (<c>{"version":1,"users":[...]}</c>, password hashes only). Writes are atomic (temp file + rename)
    /// and serialized by an in-process lock; the file is re-read when its timestamp or size changes. One server process per file.
    /// On Unix the file is created with mode 0600.
    /// </summary>
    public sealed class JsonFileLocalUserStore : LocalUserStoreBase
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

        private List<LocalUser> _cache;
        private DateTime _cacheWriteTime;
        private long _cacheLength = -1;

        public JsonFileLocalUserStore(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("User store path is required.", nameof(path));
            FilePath = Path.GetFullPath(path);
        }

        public string FilePath { get; }

        protected override async Task<List<LocalUser>> LoadAsync(CancellationToken cancellationToken)
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists)
            {
                _cache = new List<LocalUser>();
                _cacheLength = -1;
                return _cache;
            }
            if (_cache != null && info.LastWriteTimeUtc == _cacheWriteTime && info.Length == _cacheLength) return _cache;

            await using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            StoreDocument document;
            try
            {
                document = await JsonSerializer.DeserializeAsync<StoreDocument>(stream, JsonOptions, cancellationToken);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"The user store '{FilePath}' is not valid JSON: {ex.Message}", ex);
            }

            _cache = (document?.Users ?? new List<LocalUser>()).Where(u => u != null && !string.IsNullOrWhiteSpace(u.Username)).ToList();
            _cacheWriteTime = info.LastWriteTimeUtc;
            _cacheLength = info.Length;
            return _cache;
        }

        protected override async Task SaveAsync(List<LocalUser> users, CancellationToken cancellationToken)
        {
            var directory = Path.GetDirectoryName(FilePath);
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, "." + Path.GetFileName(FilePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                await using (var stream = new FileStream(temp, options))
                {
                    await JsonSerializer.SerializeAsync(stream, new StoreDocument { Version = 1, Users = users }, JsonOptions, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
                File.Move(temp, FilePath, overwrite: true);
            }
            catch
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }

            var info = new FileInfo(FilePath);
            _cache = users;
            _cacheWriteTime = info.LastWriteTimeUtc;
            _cacheLength = info.Length;
        }

        private sealed class StoreDocument
        {
            public int Version { get; set; }
            public List<LocalUser> Users { get; set; }
        }
    }
}
