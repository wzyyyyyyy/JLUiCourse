using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Helpers;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using iCourse.Tests.Fakes;
using Xunit.Abstractions;

namespace iCourse.Tests.Helpers;

// Only in-memory handlers, fake dialogs and a fake lifetime; no login or real requests.
public sealed class OfflineEntryAuditTests(ITestOutputHelper output)
{
    private const string Favorites = "/xsxk/sc/clazz/list";
    private const string Submit = "/xsxk/sc/clazz/addxk";
    private const string ValidCourse = """
        {"KCM":"Test","KXH":"01","SKJS":"Test","XQ":"Test","YPSJDD":"Test",
         "secretVal":"fake","JXBID":"fake-id","KCXZ":"选修","teachingClassType":"XGKC"}
        """;
    private const string OneFavorite = $$"""{"code":200,"data":[{{ValidCourse}}]}""";
    private const string Success = """{"code":200,"msg":"成功"}""";
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StartSelectClassAsync_Favorites429_ReportsLimitWithoutImmediateRetry()
    {
        var calls = 0;
        var handler = new OfflineHandler((_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.Add("Retry-After", "60");
                return Task.FromResult(limited);
            }

            return Task.FromResult(Ok("""{"code":200,"data":[]}"""));
        });
        using var fixture = new Fixture(handler);

        await fixture.RunAsync();

        Assert.Equal(Favorites, Assert.Single(handler.Requests).Path);
        Assert.Contains("请求受限", Assert.Single(fixture.Banners).Text);
        Assert.False(Assert.Single(fixture.Completed).WasCancelled);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    [InlineData(1000)]
    public async Task StartSelectClassAsync_SlowFavorites_BlocksFirstSubmissionUntilResponse(int delayMs)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new OfflineHandler(async (path, token) =>
        {
            if (path == Favorites)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Ok(OneFavorite);
            }

            return Ok(Success);
        });
        using var fixture = new Fixture(handler);

        var run = fixture.RunAsync();
        TimeSpan releasedAt;
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await Task.Delay(delayMs);
            Assert.Equal(Favorites, Assert.Single(handler.Requests).Path);
            Assert.False(run.IsCompleted);
        }
        finally
        {
            releasedAt = handler.Clock.Elapsed;
            release.TrySetResult();
            await run;
        }

        var requests = handler.Requests.ToArray();
        var firstSubmit = Assert.Single(requests, r => r.Path == Submit).At;
        var racing = fixture.Snapshots.First(s => s.State == CourseSelectionState.Racing);
        var final = Assert.Single(fixture.Snapshots, s => s.IsFinal);
        output.WriteLine($"Favorites held for {delayMs} ms (observed {(releasedAt - requests[0].At).TotalMilliseconds:F2} ms); " +
                         $"start -> first submit: {firstSubmit.TotalMilliseconds:F2} ms; " +
                         $"engine first racing: {racing.Elapsed.TotalMilliseconds:F2} ms; " +
                         $"engine final: {final.Elapsed.TotalMilliseconds:F2} ms");
        Assert.True(firstSubmit >= releasedAt);
        Assert.Equal(CourseSelectionState.Succeeded, final.State);
        Assert.Empty(fixture.Banners);
    }

    [Fact]
    public async Task StartSelectClassAsync_MissingTeacherIsOptional_InvalidAndDuplicateRowsAreIsolated()
    {
        const string missingTeacher = """
            {"KCM":"Other","KXH":"02","XQ":"Test","YPSJDD":"Test",
             "secretVal":"fake","JXBID":"other-id","KCXZ":"选修","teachingClassType":"XGKC"}
            """;
        const string mixed = $$"""
            {"code":200,"data":[null,{},17,{"JXBID":"fake-id"},{"secretVal":"s"},
             {"JXBID":{},"secretVal":"s"},{{ValidCourse}},{{missingTeacher}},{{ValidCourse}}]}
            """;
        var handler = new OfflineHandler((path, _) => Task.FromResult(Ok(path == Favorites ? mixed : Success)));
        using var fixture = new Fixture(handler);
        fixture.Api.PriorityCourseId = " other-id ";

        await fixture.RunAsync();

        Assert.Equal([Favorites, Submit, Submit], handler.Requests.Select(r => r.Path));
        Assert.Equal(["other-id", "fake-id"], Assert.Single(fixture.Started).Snapshots.Select(s => s.CourseId));
        Assert.Equal(2, fixture.Snapshots.Count(s => s.State == CourseSelectionState.Succeeded));
        var banner = Assert.Single(fixture.Banners);
        Assert.Equal(SystemBannerSeverity.Warning, banner.Severity);
        Assert.Contains("无效收藏 6 条、重复收藏 1 条", banner.Text);
        Assert.False(Assert.Single(fixture.Completed).WasCancelled);
    }

    [Fact]
    public async Task KeepOnline_MaintenanceHtmlWithHttp200_WarnsOnceWithoutRestartOrLogout()
    {
        var handler = new OfflineHandler((_, _) => Task.FromResult(
            Ok("<html><body>系统维护中</body></html>", "text/html")));
        using var fixture = new Fixture(handler);

        Assert.True(await fixture.Api.RefreshFavoritesAsync(CancellationToken.None));
        Assert.True(await fixture.Api.RefreshFavoritesAsync(CancellationToken.None));

        Assert.Contains("维护", Assert.Single(fixture.Banners).Text);
        Assert.Empty(fixture.Expired);
        Assert.False(fixture.Lifetime.Restarted.Task.IsCompleted);
    }

    [Fact]
    public async Task KeepOnline_SingleWorker_StopCancelsAndJoinsInFlightRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new OfflineHandler(async (_, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { exited.TrySetResult(); }
            return Ok(OneFavorite);
        });
        using var fixture = new Fixture(handler);
        await fixture.Api.StartKeepOnlineAsync();
        try
        {
            await entered.Task.WaitAsync(Deadline);
            await fixture.Api.StartKeepOnlineAsync();
        }
        finally { await fixture.Api.StopKeepOnlineAsync().WaitAsync(Deadline); }
        Assert.True(exited.Task.IsCompleted);
        Assert.Equal(Favorites, Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public async Task StartSelectClassAsync_RecentPollCache_IsOptInAndSavesOneRoundTrip()
    {
        var handler = new OfflineHandler((path, _) => Task.FromResult(Ok(path == Favorites ? OneFavorite : Success)));
        using var fixture = new Fixture(handler);
        Assert.False(fixture.Api.UseFavoriteCache);
        fixture.Api.UseFavoriteCache = true;
        Assert.True(await fixture.Api.RefreshFavoritesAsync(CancellationToken.None));

        await fixture.RunAsync();

        Assert.Equal([Favorites, Submit], handler.Requests.Select(r => r.Path));
        var first = Assert.Single(handler.Requests, r => r.Path == Submit).At;
        var final = Assert.Single(fixture.Snapshots, s => s.IsFinal);
        output.WriteLine($"Cache hit: start -> first submit: {first.TotalMilliseconds:F2} ms; " +
                         $"engine final: {final.Elapsed.TotalMilliseconds:F2} ms; " +
                         $"total: {handler.Clock.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(CourseSelectionState.Succeeded, final.State);
        await fixture.RunAsync();
        Assert.Equal([Favorites, Submit, Favorites, Submit], handler.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("expired")]
    [InlineData("batch")]
    [InlineData("changed")]
    [InlineData("failure")]
    [InlineData("toggle")]
    public async Task StartSelectClassAsync_UnusablePollCache_FetchesAgain(string scenario)
    {
        var fail = false;
        var handler = new OfflineHandler((path, _) => Task.FromResult(Ok(path == Favorites
            ? fail ? "<html>维护</html>" : OneFavorite : Success)));
        using var fixture = new Fixture(handler);
        fixture.Api.UseFavoriteCache = scenario != "disabled";
        Assert.True(await fixture.Api.RefreshFavoritesAsync(CancellationToken.None));
        switch (scenario)
        {
            case "expired": fixture.Time.Advance(TimeSpan.FromSeconds(6)); break;
            case "batch": fixture.Batch.batchId = "different"; break;
            case "changed": await fixture.Api.AddToFavoritesAsync(new Course { CourseId = "new", SecretVal = "s" }); break;
            case "failure":
                fail = true;
                Assert.True(await fixture.Api.RefreshFavoritesAsync(CancellationToken.None));
                fail = false;
                break;
            case "toggle":
                fixture.Api.UseFavoriteCache = false;
                fixture.Api.UseFavoriteCache = true;
                break;
        }
        handler.Requests.Clear();
        await fixture.RunAsync();
        Assert.Equal([Favorites, Submit], handler.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepOnline_OnlyConfirmedExpiryCancelsActiveSelection(bool expired)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new OfflineHandler(async (path, token) =>
        {
            if (path == Favorites)
            {
                if (!started.Task.IsCompleted) return Ok(OneFavorite);
                return expired ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Ok("<html>维护</html>");
            }
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return Ok(Success);
        });
        using var fixture = new Fixture(handler);
        var run = fixture.RunAsync();
        try
        {
            await started.Task.WaitAsync(Deadline);
            Assert.Equal(!expired, await fixture.Api.RefreshFavoritesAsync(CancellationToken.None));
            if (expired) await run;
            else Assert.False(run.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await run;
        }
        Assert.Equal(expired, Assert.Single(fixture.Completed).WasCancelled);
        Assert.False(fixture.Lifetime.Restarted.Task.IsCompleted);
        if (expired)
        {
            Assert.Single(fixture.Expired);
            Assert.Contains("重新登录", Assert.Single(fixture.Banners).Text);
        }
        else Assert.Empty(fixture.Expired);
    }

    private static HttpResponseMessage Ok(string body, string mediaType = "application/json") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private sealed class OfflineHandler(
        Func<string, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public Stopwatch Clock { get; } = new();
        public ConcurrentQueue<(string Path, TimeSpan At)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((path, Clock.Elapsed));
            return respond(path, cancellationToken);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Logger logger;
        private readonly Http http;
        private readonly StrongReferenceMessenger messenger = new();
        private readonly OfflineHandler handler;

        public JLUiCourseApi Api { get; }
        public BatchInfo Batch { get; } = new() { batchId = "test" };
        public ManualClock Time { get; } = new();
        public FakeLifetime Lifetime { get; } = new();
        public ConcurrentQueue<SessionExpiredMessage> Expired { get; } = new();
        public ConcurrentQueue<CourseSelectionRunStartedMessage> Started { get; } = new();
        public ConcurrentQueue<SystemBannerMessage> Banners { get; } = new();
        public ConcurrentQueue<CourseSelectionSnapshot> Snapshots { get; } = new();
        public ConcurrentQueue<CourseSelectionRunCompletedMessage> Completed { get; } = new();

        public Fixture(OfflineHandler handler)
        {
            this.handler = handler;
            var paths = new FakeAppPaths(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
            logger = new Logger(paths); // No file sink or credential load in these tests.
            http = new Http(Deadline, logger, handler);
            Api = new JLUiCourseApi(logger, new UserCredentials(paths), new FakeDialogs(), Lifetime,
                new CourseSelectionEngine(new CourseSelectionResponseClassifier(),
                    new AggressiveCourseSelectionDelay(), new CourseSelectionOptions()), messenger) { Clock = Time };
            typeof(JLUiCourseApi).GetField("client", PrivateInstance)!.SetValue(Api, http);
            typeof(JLUiCourseApi).GetField("batch", PrivateInstance)!.SetValue(Api, Batch);
            messenger.Register<SessionExpiredMessage>(this, (_, message) => Expired.Enqueue(message));
            messenger.Register<CourseSelectionRunStartedMessage>(this, (_, message) => Started.Enqueue(message));
            messenger.Register<SystemBannerMessage>(this, (_, message) => Banners.Enqueue(message));
            messenger.Register<CourseSelectionStatusChangedMessage>(this, (_, message) => Snapshots.Enqueue(message.Snapshot));
            messenger.Register<CourseSelectionRunCompletedMessage>(this, (_, message) => Completed.Enqueue(message));
        }

        public async Task RunAsync()
        {
            handler.Clock.Restart();
            var run = Api.StartSelectClassAsync();
            try
            {
                await run.WaitAsync(Deadline);
            }
            finally
            {
                if (!run.IsCompleted)
                {
                    Api.StopSelectClass();
                    await run.WaitAsync(Deadline);
                }
            }
        }

        public void Dispose()
        {
            messenger.UnregisterAll(this);
            http.Dispose();
            logger.Dispose();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public void Advance(TimeSpan amount) => timestamp += amount.Ticks;
    }

    private sealed class FakeLifetime : IAppLifetime
    {
        public TaskCompletionSource Restarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Restart() => Restarted.TrySetResult();
        public void Shutdown() { }
    }

    private sealed class FakeDialogs : IDialogService
    {
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> ShowCaptchaAsync(string base64Image) => Task.FromResult<string?>(null);
        public Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches) => Task.FromResult<BatchInfo?>(null);
        public Task ShowQueryCoursesAsync() => Task.CompletedTask;
    }
}
