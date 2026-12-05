using System.Diagnostics;
using cartservice.services;
using cartservice.store;
using Google.Protobuf;
using Grpc.Core;
using Hipstershop;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using StackExchange.Redis;
using Xunit;

namespace cartservice.tests
{
    /// <summary>
    /// Failure paths of <see cref="RedisCartStore"/> against a stubbed cache (no Redis needed): what the client sees,
    /// the deadline, the caller's cancellation and the client span. Waits are bounded by a generous guard, never measured.
    /// </summary>
    public class RedisCartStoreFailureTests
    {
        private const string Secret = "redis-secret-host.internal:6379 password=hunter2";
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        private static RedisCartStore Store(IDistributedCache cache, int timeoutMs = 100) =>
            new(cache, NullLogger<RedisCartStore>.Instance, new CartStoreOptions { RedisTimeout = TimeSpan.FromMilliseconds(timeoutMs) });

        private static Mock<IDistributedCache> Failing(Exception ex)
        {
            Mock<IDistributedCache> cache = new();
            _ = cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(ex);
            _ = cache.Setup(c => c.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<DistributedCacheEntryOptions>(), It.IsAny<CancellationToken>())).ThrowsAsync(ex);
            return cache;
        }

        /// <summary>A cache whose calls never complete and ignore the token (the worst case for a deadline).</summary>
        private static Mock<IDistributedCache> Hanging()
        {
            Mock<IDistributedCache> cache = new();
            TaskCompletionSource<byte[]?> never = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(never.Task);
            _ = cache.Setup(c => c.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<DistributedCacheEntryOptions>(), It.IsAny<CancellationToken>())).Returns(new TaskCompletionSource().Task);
            return cache;
        }

        private static async Task<RpcException> Fails(Func<RedisCartStore, Task> call, RedisCartStore store) =>
            await Assert.ThrowsAsync<RpcException>(() => call(store).WaitAsync(Guard));

        // ── No internals to the client ────────────────────────────────────────────

        [Fact]
        public async Task AddItem_RedisFails_IsUnavailableWithoutTheExceptionText()
        {
            RedisCartStore store = Store(Failing(new InvalidOperationException(Secret)).Object);
            RpcException ex = await Fails(s => s.AddItemAsync("u1", "p1", 1, CancellationToken.None), store);
            Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
            AssertGeneric(ex);
        }

        [Fact]
        public async Task GetCart_RedisFails_IsUnavailableWithoutTheExceptionText()
        {
            RedisCartStore store = Store(Failing(new InvalidOperationException(Secret)).Object);
            RpcException ex = await Fails(s => s.GetCartAsync("u1", CancellationToken.None), store);
            Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
            AssertGeneric(ex);
        }

        [Fact]
        public async Task EmptyCart_RedisFails_IsUnavailableWithoutTheExceptionText()
        {
            RedisCartStore store = Store(Failing(new InvalidOperationException(Secret)).Object);
            RpcException ex = await Fails(s => s.EmptyCartAsync("u1", CancellationToken.None), store);
            Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
            AssertGeneric(ex);
        }

        [Fact]
        public async Task GetCart_CorruptValue_IsInternalWithoutDetail()
        {
            Mock<IDistributedCache> cache = new();
            _ = cache.Setup(c => c.GetAsync("u1", It.IsAny<CancellationToken>())).ReturnsAsync([0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
            RpcException ex = await Fails(s => s.GetCartAsync("u1", CancellationToken.None), Store(cache.Object));
            Assert.Equal(StatusCode.Internal, ex.StatusCode);
            AssertGeneric(ex);
        }

        private static void AssertGeneric(RpcException ex)
        {
            Assert.DoesNotContain("hunter2", ex.Status.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("redis-secret-host", ex.Status.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("InvalidOperation", ex.Status.Detail, StringComparison.Ordinal);
            Assert.Null(ex.Status.DebugException);
        }

        // ── Deadline and cancellation ─────────────────────────────────────────────

        [Fact]
        public async Task GetCart_RedisNeverAnswers_IsDeadlineExceeded()
        {
            RpcException ex = await Fails(s => s.GetCartAsync("u1", CancellationToken.None), Store(Hanging().Object));
            Assert.Equal(StatusCode.DeadlineExceeded, ex.StatusCode);
        }

        [Fact]
        public async Task AddItem_RedisNeverAnswers_IsDeadlineExceeded()
        {
            RpcException ex = await Fails(s => s.AddItemAsync("u1", "p1", 1, CancellationToken.None), Store(Hanging().Object));
            Assert.Equal(StatusCode.DeadlineExceeded, ex.StatusCode);
        }

        [Fact]
        public async Task EmptyCart_RedisNeverAnswers_IsDeadlineExceeded()
        {
            RpcException ex = await Fails(s => s.EmptyCartAsync("u1", CancellationToken.None), Store(Hanging().Object));
            Assert.Equal(StatusCode.DeadlineExceeded, ex.StatusCode);
        }

        [Fact]
        public async Task GetCart_CallerCancels_IsCancelledNotDeadlineExceeded()
        {
            using CancellationTokenSource caller = new();
            // the configured bound is the maximum allowed, so only the caller can end the call here
            RedisCartStore store = Store(Hanging().Object, CartStoreOptions.MaxRedisTimeoutMs);
            Task<Cart> call = store.GetCartAsync("u1", caller.Token);
            await caller.CancelAsync();
            RpcException ex = await Assert.ThrowsAsync<RpcException>(() => call.WaitAsync(Guard));
            Assert.Equal(StatusCode.Cancelled, ex.StatusCode);
        }

        [Fact]
        public async Task Ping_RedisNeverAnswers_ReturnsFalse() =>
            Assert.False(await Store(Hanging().Object).PingAsync(CancellationToken.None).WaitAsync(Guard));

        [Fact]
        public async Task Ping_RedisFails_ReturnsFalse() =>
            Assert.False(await Store(Failing(new InvalidOperationException(Secret)).Object).PingAsync(CancellationToken.None).WaitAsync(Guard));

        [Fact]
        public async Task TheTokenOfTheCallReachesTheCache()
        {
            using CancellationTokenSource caller = new();
            CancellationToken seen = default;
            Mock<IDistributedCache> cache = new();
            _ = cache.Setup(c => c.GetAsync("u1", It.IsAny<CancellationToken>()))
                .Callback<string, CancellationToken>((_, ct) => seen = ct).ReturnsAsync((byte[]?)null);
            _ = await Store(cache.Object).GetCartAsync("u1", caller.Token);
            Assert.True(seen.CanBeCanceled);
        }

        // ── Quantity limit of one line ────────────────────────────────────────────

        [Fact]
        public async Task AddItem_LineWouldExceedTheLimit_IsInvalidArgumentAndNothingIsWritten()
        {
            Cart existing = new() { UserId = "u1" };
            existing.Items.Add(new CartItem { ProductId = "p1", Quantity = CartValidation.MaxQuantityPerLine });
            Mock<IDistributedCache> cache = new();
            _ = cache.Setup(c => c.GetAsync("u1", It.IsAny<CancellationToken>())).ReturnsAsync(existing.ToByteArray());

            RpcException ex = await Fails(s => s.AddItemAsync("u1", "p1", 1, CancellationToken.None), Store(cache.Object));

            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
            cache.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<DistributedCacheEntryOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task AddItem_SumOfTwoInts_DoesNotWrapAround()
        {
            Cart existing = new() { UserId = "u1" };
            existing.Items.Add(new CartItem { ProductId = "p1", Quantity = int.MaxValue });
            Mock<IDistributedCache> cache = new();
            _ = cache.Setup(c => c.GetAsync("u1", It.IsAny<CancellationToken>())).ReturnsAsync(existing.ToByteArray());

            RpcException ex = await Fails(s => s.AddItemAsync("u1", "p1", 100, CancellationToken.None), Store(cache.Object));
            Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
        }

        // ── Options ───────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(null, 2000)]
        [InlineData("", 2000)]
        [InlineData("abc", 2000)]
        [InlineData("-5", 2000)]
        [InlineData("0", 2000)]
        [InlineData("49", 2000)]
        [InlineData("30001", 2000)]
        [InlineData("99999999999", 2000)]
        [InlineData("50", 50)]
        [InlineData(" 750 ", 750)]
        [InlineData("30000", 30000)]
        public void RedisTimeout_FromEnvironment_FallsBackToTheDefault(string? value, int expectedMs)
        {
            CartStoreOptions o = CartStoreOptions.FromEnvironment(name => name == "REDIS_TIMEOUT_MS" ? value : null);
            Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), o.RedisTimeout);
        }

        // ── No user id in logs and spans (OB-13) ──────────────────────────────────

        private const string UserId = "sess-Q0xPU0VEX1RPS0VOX1ZBTFVF";

        /// <summary>The first 8 hex characters of SHA-256(UserId), computed outside the service (sha256sum).</summary>
        private const string Fingerprint = "5f70f1e2";

        [Fact]
        public void Fingerprint_IsTheSameAsInTheFrontend() => Assert.Equal(Fingerprint, SessionFingerprint.Of(UserId));

        [Fact]
        public async Task EveryCall_LogsTheFingerprint_NeverTheUserId()
        {
            CapturingLogger logger = new();
            Mock<IDistributedCache> cache = new();
            RedisCartStore store = new(cache.Object, logger);

            await store.AddItemAsync(UserId, "p1", 1, CancellationToken.None);
            _ = await store.GetCartAsync(UserId, CancellationToken.None);
            await store.EmptyCartAsync(UserId, CancellationToken.None);

            Assert.Equal(3, logger.Entries.Count);
            Assert.All(logger.Entries, e => AssertOnlyFingerprint(e.Text));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FailedCall_NeitherLogNorSpanCarriesTheUserId(bool exceptionNamesTheKey)
        {
            // what a Redis client puts into its texts when it is allowed to: the command and its key
            string text = exceptionNamesTheKey ? $"Timeout performing HMGET {UserId}" : "Timeout performing HMGET";
            CapturingLogger logger = new();
            RedisCartStore store = new(Failing(new TimeoutException(text, new InvalidOperationException(text))).Object, logger);
            List<Activity> done = [];
            using ActivityListener listener = new()
            {
                ShouldListenTo = s => s.Name is RedisCartStore.ActivitySourceName or "cartservice.tests",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (done) { done.Add(a); } },
            };
            ActivitySource.AddActivityListener(listener);
            using ActivitySource testSource = new("cartservice.tests");
            using Activity parent = testSource.StartActivity("test")!;

            _ = await Assert.ThrowsAsync<RpcException>(() => store.GetCartAsync(UserId, CancellationToken.None));

            Assert.Equal(2, logger.Entries.Count);
            Assert.All(logger.Entries, e => AssertOnlyFingerprint(e.Text));
            Exception logged = logger.Entries[1].Exception!;
            Assert.Equal($"TimeoutException: {text.Replace(UserId, Fingerprint, StringComparison.Ordinal)}", JsonLog.ErrorString(logged));
            Assert.DoesNotContain(UserId, logged.ToString(), StringComparison.Ordinal);
            Assert.Contains("InvalidOperationException", JsonLog.StackString(logged), StringComparison.Ordinal);

            List<Activity> spans;
            lock (done)
            {
                spans = [.. done.Where(a => a.ParentSpanId == parent.SpanId)];
            }

            Activity span = Assert.Single(spans);
            ActivityEvent exception = Assert.Single(span.Events, e => e.Name == "exception");
            Dictionary<string, object?> tags = exception.Tags.ToDictionary(t => t.Key, t => t.Value);
            Assert.Equal(typeof(TimeoutException).FullName, tags["exception.type"]);
            Assert.All(tags.Values, v => Assert.DoesNotContain(UserId, v?.ToString() ?? string.Empty, StringComparison.Ordinal));
            Assert.All(span.TagObjects, t => Assert.DoesNotContain(UserId, t.Value?.ToString() ?? string.Empty, StringComparison.Ordinal));
        }

        private static void AssertOnlyFingerprint(string text)
        {
            Assert.DoesNotContain(UserId, text, StringComparison.Ordinal);
            Assert.Contains(Fingerprint, text, StringComparison.Ordinal);
        }

        /// <summary>Keeps the rendered message plus every structured value of each log call: what any provider could publish.</summary>
        private sealed class CapturingLogger : ILogger<RedisCartStore>
        {
            public List<(string Text, Exception? Exception)> Entries { get; } = [];

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                string values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(' ', pairs.Select(p => p.Value)) : string.Empty;
                lock (Entries) // the client's connection events log from other threads
                {
                    Entries.Add(($"{formatter(state, exception)} {values} {exception}", exception));
                }
            }
        }

        // ── REDIS_ADDR ────────────────────────────────────────────────────────────

        [Fact]
        public void RedisAddr_TlsUserAndPassword_AreRead_AndKeysStayOutOfExceptionTexts()
        {
            ConfigurationOptions o = RedisSettings.Parse("cache.example:6379,ssl=true,user=cart,password=s3cretValue");
            Assert.True(o.Ssl);
            Assert.Equal("cart", o.User);
            Assert.Equal("s3cretValue", o.Password);
            Assert.False(o.IncludeDetailInExceptions);
        }

        [Theory]
        [InlineData("cache:6379,password=abc,SECRETPART=x")]
        [InlineData("cache:6379,ssl=SECRETPART")]
        [InlineData("cache:6379,connectTimeout=SECRETPART")]
        [InlineData(",,")]
        public void RedisAddr_Invalid_FailsWithoutRepeatingTheString(string value)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => RedisSettings.Parse(value));
            Assert.Contains("REDIS_ADDR", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRETPART", ex.ToString(), StringComparison.Ordinal);
            Assert.Null(ex.InnerException);
        }

        // ── Connection ────────────────────────────────────────────────────────────

        /// <summary>Port 1 of the loopback interface: nothing listens there.</summary>
        private const string Unreachable = "127.0.0.1:1,password=s3cretValue,connectTimeout=200,connectRetry=1";

        [Fact]
        public async Task ConnectionAttemptThatFails_IsLoggedWithoutThePassword()
        {
            CapturingLogger logger = new();

            _ = await Assert.ThrowsAsync<RedisConnectionException>(() => RedisConnection.ConnectAsync(RedisSettings.Parse(Unreachable), logger).WaitAsync(Guard));

            (string text, Exception? exception) = Assert.Single(logger.Entries);
            Assert.StartsWith("Redis connection attempt failed", text, StringComparison.Ordinal);
            Assert.IsType<RedisConnectionException>(exception);
            Assert.DoesNotContain("s3cretValue", text, StringComparison.Ordinal);
        }

        [Fact]
        public async Task CommandFailure_OfTheRealClient_NamesNeitherTheKeyNorThePassword()
        {
            // abortConnect=false: the client exists without a server, so a command fails with the client's own exception text
            ConfigurationOptions options = RedisSettings.Parse($"{Unreachable},abortConnect=false,asyncTimeout=200");
            using IConnectionMultiplexer redis = await RedisConnection.ConnectAsync(options, new CapturingLogger()).WaitAsync(Guard);

            Exception ex = await Assert.ThrowsAnyAsync<Exception>(() => redis.GetDatabase().HashGetAsync(UserId, "data").WaitAsync(Guard));

            Assert.Matches("HM?GET", ex.ToString()); // the command is named ...
            Assert.DoesNotContain(UserId, ex.ToString(), StringComparison.Ordinal); // ... its key is not
            Assert.DoesNotContain("s3cretValue", ex.ToString(), StringComparison.Ordinal);
        }

        // ── Client span ───────────────────────────────────────────────────────────

        [Fact]
        public async Task RedisFailure_IsRecordedOnAClientSpanWithErrorStatus()
        {
            List<Activity> done = [];
            using ActivityListener listener = new()
            {
                ShouldListenTo = s => s.Name is RedisCartStore.ActivitySourceName or "cartservice.tests",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (done) { done.Add(a); } },
            };
            ActivitySource.AddActivityListener(listener);

            // other tests run in parallel and create spans of the same source: only the children of this test's own parent count
            using ActivitySource testSource = new("cartservice.tests");
            using Activity parent = testSource.StartActivity("test")!;
            _ = await Fails(s => s.GetCartAsync("span-user", CancellationToken.None), Store(Failing(new InvalidOperationException(Secret)).Object));

            Activity span = Assert.Single(done, a => a.OperationName == "redis GetCart" && a.ParentSpanId == parent.SpanId);
            Assert.Equal(ActivityKind.Client, span.Kind);
            Assert.Equal(ActivityStatusCode.Error, span.Status);
            Assert.Equal("redis", span.GetTagItem("db.system.name"));
            Assert.Contains(span.Events, e => e.Name == "exception");
            Assert.DoesNotContain(span.TagObjects, t => t.Value?.ToString()?.Contains("span-user", StringComparison.Ordinal) == true); // no ids on spans
        }
    }
}
