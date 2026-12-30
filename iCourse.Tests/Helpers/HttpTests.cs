using System.Collections.Concurrent;
using System.Net;
using iCourse.Helpers;
using iCourse.Tests.Fakes;

namespace iCourse.Tests.Helpers;

public sealed class HttpTests
{
    [Fact]
    public async Task AmbiguousBatchWriteIsNeverReplayed()
    {
        var handler = new FailureHandler(HttpStatusCode.ServiceUnavailable);
        using var logger = CreateLogger();
        using var client = new Http(TimeSpan.FromSeconds(5), logger, handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.HttpPostOnceAsync("test", null));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3)]
    public async Task HttpPostAsync_RetriesOnlyTransientStatusesAndPreservesStatus(
        HttpStatusCode status, int attempts)
    {
        var handler = new FailureHandler(status);
        using var logger = CreateLogger();
        using var client = new Http(TimeSpan.FromSeconds(5), logger, handler);
        using var form = new StringContent("form");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.HttpPostAsync("test", form).WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(attempts, handler.Calls);
        Assert.Equal("form", await form.ReadAsStringAsync());
    }

    [Fact]
    public async Task HttpGetAsync_NetworkFailureHasFiniteRetryBudget()
    {
        var handler = new FailureHandler(null);
        using var logger = CreateLogger();
        using var client = new Http(TimeSpan.FromSeconds(5), logger, handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.HttpGetAsync("test").WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task HttpGetAsync_RateLimitAlsoBlocksKeepAliveUntilCancelled()
    {
        var handler = new FailureHandler(HttpStatusCode.TooManyRequests);
        using var logger = CreateLogger();
        using var client = new Http(TimeSpan.FromSeconds(5), logger, handler);
        using var stop = new CancellationTokenSource();

        await Assert.ThrowsAsync<HttpRequestException>(() => client.HttpGetAsync("test"));
        var pending = client.HttpPostAsync("keep-alive", null, stop.Token);
        Assert.False(pending.IsCompleted);
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Cooldown_ShorterDeadlineDoesNotOverrideLongerOneAndOtherClientsStayIndependent()
    {
        using var logger = CreateLogger();
        using var limited = new Http(TimeSpan.FromSeconds(5), logger, new FailureHandler(null));
        using var other = new Http(TimeSpan.FromSeconds(5), logger, new FailureHandler(null));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        limited.ObserveRateLimit(TimeSpan.FromMinutes(1));
        limited.ObserveRateLimit(TimeSpan.FromMilliseconds(1));

        var pending = limited.WaitForCooldownAsync(stop.Token);
        await other.WaitForCooldownAsync(stop.Token);
        await Task.Delay(30, stop.Token);
        Assert.False(pending.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private sealed class FailureHandler(HttpStatusCode? status) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (status is null)
            {
                throw new HttpRequestException("offline");
            }

            var response = new HttpResponseMessage(status.Value);
            if (status == HttpStatusCode.TooManyRequests)
            {
                response.Headers.Add("Retry-After", "60");
            }

            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task HttpPostAsync_ExternalCancellationStopsRetrying()
    {
        var handler = new CancellableHandler();
        using var logger = CreateLogger();
        using var client = new Http(TimeSpan.FromSeconds(5), logger, handler);
        using var cancellation = new CancellationTokenSource();

        var send = client.HttpPostAsync("test", null, cancellation.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            send.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(1, handler.CallCount);
        Assert.True(handler.SawCancellation);
    }

    [Fact]
    public async Task Requests_UseDynamicHeaderSnapshotsWithoutChangingDefaults()
    {
        var handler = new HeaderCapturingHandler();
        using var logger = CreateLogger();
        using var client = new Http(TimeSpan.FromSeconds(5), logger, handler);

        client.SetOrigin("https://origin.test");
        client.SetReferer("https://referrer.test/first");
        var first = client.HttpPostAsync("first", null);
        await handler.FirstRequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(1));

        client.SetReferer("https://referrer.test/second");
        var second = client.HttpGetAsync("second");
        handler.ReleaseFirst.TrySetResult();
        await Task.WhenAll(first, second);

        var requests = handler.Requests.OrderBy(request => request.Path).ToList();
        Assert.Collection(
            requests,
            request =>
            {
                Assert.Equal("/first", request.Path);
                Assert.Equal("https://origin.test", request.Origin);
                Assert.Equal("https://referrer.test/first", request.Referrer);
            },
            request =>
            {
                Assert.Equal("/second", request.Path);
                Assert.Equal("https://origin.test", request.Origin);
                Assert.Equal("https://referrer.test/second", request.Referrer);
            });
        Assert.False(client.DefaultRequestHeaders.Contains("Origin"));
        Assert.Null(client.DefaultRequestHeaders.Referrer);
    }

    private static Logger CreateLogger()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Logs"));
        var logger = new Logger(new FakeAppPaths(root));
        logger.Initialize();
        return logger;
    }

    private sealed class CancellableHandler : HttpMessageHandler
    {
        private int callCount;

        public int CallCount => Volatile.Read(ref callCount);

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SawCancellation { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref callCount);
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
            catch (OperationCanceledException)
            {
                SawCancellation = true;
                throw;
            }
        }
    }

    private sealed class HeaderCapturingHandler : HttpMessageHandler
    {
        private int callCount;

        public ConcurrentQueue<CapturedHeaders> Requests { get; } = new();

        public TaskCompletionSource FirstRequestSeen { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseFirst { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref callCount);
            request.Headers.TryGetValues("Origin", out var origins);
            Requests.Enqueue(new CapturedHeaders(
                request.RequestUri?.AbsolutePath ?? string.Empty,
                origins?.SingleOrDefault(),
                request.Headers.Referrer?.AbsoluteUri));

            if (call == 1)
            {
                FirstRequestSeen.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ok")
            };
        }
    }

    private sealed record CapturedHeaders(
        string Path,
        string? Origin,
        string? Referrer);
}
