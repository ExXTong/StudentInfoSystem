using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StudentInfoSystem.Portal
{
    /// <summary>
    /// 为学生门户客户端增加短期会话缓存，避免同一用户每次请求都重新登录。
    /// 同一用户的操作通过信号量串行化，保证 CookieContainer 安全。
    /// </summary>
    public class CachedStudentPortalClient : IStudentPortalClient
    {
        private static readonly ConcurrentDictionary<string, Entry> Cache = new();
        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

        private readonly Func<HttpStudentPortalClient> _factory;
        private string _username = "";
        private Entry? _entry;

        public CachedStudentPortalClient(Func<HttpStudentPortalClient> factory)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        }

        /// <summary>
        /// 密码凭据摘要：随机盐 + SHA-256，只用于判断"缓存会话是否属于同一个密码"。
        /// 不存明文密码；盐随条目随机生成，因此无法用彩虹表反推。
        /// 真正的密码校验仍由上游 LoginService / 教务系统负责，这里只是补上
        /// "缓存命中不等于密码正确"这一道检查。
        /// </summary>
        private static string DigestPassword(string password, byte[] salt)
        {
            var passwordBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
            var buffer = new byte[salt.Length + passwordBytes.Length];
            Buffer.BlockCopy(salt, 0, buffer, 0, salt.Length);
            Buffer.BlockCopy(passwordBytes, 0, buffer, salt.Length, passwordBytes.Length);
            return Convert.ToHexString(SHA256.HashData(buffer));
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a.Length != b.Length) return false;
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
        }



        public static void ClearUser(string username)
        {
            if (Cache.TryRemove(username, out var entry))
            {
                try { entry.Client.Dispose(); } catch { }
            }
        }

        public static IReadOnlyList<string> GetActiveUsernames()
        {
            return Cache.Keys.ToList();
        }

        public static void ClearAll()
        {
            foreach (var entry in Cache.Values)
            {
                try { entry.Client.Dispose(); } catch { }
            }
            Cache.Clear();
        }

        public async Task<bool> LoginAsync(string username, string password)
        {
            _username = username;

            if (Cache.TryGetValue(username, out var cached) && !cached.IsExpired)
            {
                // 缓存命中时必须校验密码摘要：旧实现直接 return true，
                // 等于"用户名即凭证"——任何人拿别人的学号 + 任意密码就能读到
                // 该用户正在会话中的成绩/课表/学籍。
                if (FixedTimeEquals(cached.PasswordDigest, DigestPassword(password, cached.PasswordSalt)))
                {
                    _entry = cached;
                    await cached.Gate.WaitAsync();
                    try
                    {
                        return true;
                    }
                    finally
                    {
                        cached.Gate.Release();
                    }
                }

                // 密码不符：丢弃这个缓存条目，走正常登录流程
                if (Cache.TryRemove(username, out var stale))
                {
                    try { stale.Client.Dispose(); } catch { }
                }
            }

            var client = _factory();
            var ok = await client.LoginAsync(username, password);
            if (ok)
            {
                var entry = new Entry(client, password);
                _entry = entry;
                if (Cache.TryGetValue(username, out var previous))
                {
                    // 释放被替换的旧会话（已过期或并发重复登录），避免连接泄漏
                    try { previous.Client.Dispose(); } catch { }
                }
                Cache[username] = entry;
            }

            return ok;
        }

        public Task<string> GetHomePageAsync() => ExecuteAsync(c => c.GetHomePageAsync());
        public Task<string> GetStudentDetailAsync() => ExecuteAsync(c => c.GetStudentDetailAsync());
        public Task<string> GetGradePageAsync() => ExecuteAsync(c => c.GetGradePageAsync());
        public Task<string> GetHistoryGradeAsync() => ExecuteAsync(c => c.GetHistoryGradeAsync());
        public Task<string> GetGradeSearchAsync(string semesterId, string projectType) =>
            ExecuteAsync(c => c.GetGradeSearchAsync(semesterId, projectType));
        public Task<string> GetCourseTablePageAsync() => ExecuteAsync(c => c.GetCourseTablePageAsync());
        public Task<string> GetCourseTableDataAsync(string semesterId, string projectId, string ids, string kind) =>
            ExecuteAsync(c => c.GetCourseTableDataAsync(semesterId, projectId, ids, kind));

        /// <summary>
        /// 本次调用结束。只丢弃本实例的引用，<b>不</b>清除共享缓存。
        /// 各服务在请求 finally 里应调用本方法而不是 LogoutAsync ——
        /// 后者会把共享缓存条目删掉，导致"每个请求都重新登录教务系统"，
        /// 缓存形同虚设，同时管理端活跃用户列表恒为空。
        /// </summary>
        public Task ReleaseAsync()
        {
            _entry = null;
            return Task.CompletedTask;
        }

        public async Task LogoutAsync()
        {
            if (_entry == null)
            {
                return;
            }

            var entry = _entry;
            _entry = null;

            // 先摘掉缓存条目再登出：否则登出过程中的并发请求会拿到正在失效的会话
            if (Cache.TryRemove(_username, out var removed))
            {
                entry = removed;
            }

            await entry.Gate.WaitAsync();
            try
            {
                await entry.Client.LogoutAsync();
            }
            finally
            {
                entry.Gate.Release();
                // 旧实现只把条目从字典里移除、从不释放 HttpClient，
                // 每次请求都会泄漏一个连接池
                try { entry.Client.Dispose(); } catch { }
            }
        }

        private async Task<T> ExecuteAsync<T>(Func<IStudentPortalClient, Task<T>> action)
        {
            if (_entry == null)
            {
                throw new InvalidOperationException("尚未登录学生门户");
            }

            await _entry.Gate.WaitAsync();
            try
            {
                return await action(_entry.Client);
            }
            finally
            {
                _entry.Gate.Release();
            }
        }

        private class Entry
        {
            public Entry(HttpStudentPortalClient client, string password)
            {
                Client = client;
                CreatedAt = DateTime.UtcNow;
                PasswordSalt = RandomNumberGenerator.GetBytes(16);
                PasswordDigest = DigestPassword(password, PasswordSalt);
            }

            public HttpStudentPortalClient Client { get; }
            public SemaphoreSlim Gate { get; } = new(1, 1);
            public DateTime CreatedAt { get; }
            public bool IsExpired => DateTime.UtcNow - CreatedAt > CacheTtl;

            /// <summary>该会话建立时所用密码的加盐摘要（不存明文）。</summary>
            public byte[] PasswordSalt { get; }
            public string PasswordDigest { get; }
        }
    }
}
