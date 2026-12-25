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

// Characterization of the current entry path, not the desired retry or restart policy.
public sealed class OfflineEntryAuditTests(ITestOutputHelper output)
{
    private const string Favorites = "/xsxk/sc/clazz/list";
    private const string Submit = "/xsxk/sc/clazz/addxk";
    private const string ValidCourse = """
        {"KCM":"Test","KXH":"01","SKJS":"Test","XQ":"Test","YPSJDD":"Test",
         "secretVal":"fake","JXBID":"fake-id","KCXZ":"选修","teachingClassType":"XGKC"}
        """;
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StartSelectClassAsync_Favorites429_RetriesBeforeRetryAfterExpires()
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

        var requests = handler.Requests.ToArray();
        Assert.Equal([Favorites, Favorites], requests.Select(r => r.Path));
        Assert.Equal("收藏中没有可选课程", Assert.Single(fixture.Banners).Text);
        var gap = requests[1].At - requests[0].At;
        output.WriteLine($"Favorites 429 (Retry-After: 60 s) -> retry: {gap.TotalMilliseconds:F2} ms");
        Assert.True(gap < Deadline, $"Retry took {gap}.");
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
                return Ok($$"""{"code":200,"data":[{{ValidCourse}}]}""");
            }

            return Ok("""{"code":200,"msg":"成功"}""");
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

        // Two lanes may submit concurrently; use the earliest handler entry, not the last.
        var requests = handler.Requests.ToArray();
        var firstSubmit = requests.Where(r => r.Path == Submit).Min(r => r.At);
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
    public async Task StartSelectClassAsync_SecondFavoriteMissingTeacher_AbortsBeforeSubmittingValidCourse()
    {
        const string missingTeacher = """
            {"KCM":"Other","KXH":"02","XQ":"Test","YPSJDD":"Test",
             "secretVal":"fake","JXBID":"other-id","KCXZ":"选修","teachingClassType":"XGKC"}
            """;
        var handler = new OfflineHandler((_, _) => Task.FromResult(
            Ok($$"""{"code":200,"data":[{{ValidCourse}},{{missingTeacher}}]}""")));
        using var fixture = new Fixture(handler);

        await fixture.RunAsync();

        Assert.Equal(Favorites, Assert.Single(handler.Requests).Path);
        Assert.Empty(fixture.Snapshots);
        var banner = Assert.Single(fixture.Banners);
        Assert.Equal(SystemBannerSeverity.Error, banner.Severity);
        Assert.Equal("选课任务发生异常，请查看日志", banner.Text);
        Assert.False(Assert.Single(fixture.Completed).WasCancelled);
    }

    [Fact]
    public async Task KeepOnline_MaintenanceHtmlWithHttp200_RequestsRestartAsIfLoggedOut()
    {
        var handler = new OfflineHandler((_, _) => Task.FromResult(
            Ok("<html><body>系统维护中</body></html>", "text/html")));
        using var fixture = new Fixture(handler);

        // Invoke just the poller, avoiding login, batch setup and credential persistence.
        // The HTML branch returns immediately after calling the fake lifetime's Restart.
        typeof(JLUiCourseApi).GetMethod("KeepOnline", PrivateInstance)!.Invoke(fixture.Api, null);
        await fixture.Lifetime.Restarted.Task.WaitAsync(Deadline);

        Assert.Equal(Favorites, Assert.Single(handler.Requests).Path);
        Assert.Equal("登录已失效，应用即将重启", Assert.Single(fixture.Banners).Text);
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
        public FakeLifetime Lifetime { get; } = new();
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
                    new AggressiveCourseSelectionDelay(), new CourseSelectionOptions()), messenger);
            typeof(JLUiCourseApi).GetField("client", PrivateInstance)!.SetValue(Api, http);
            typeof(JLUiCourseApi).GetField("batch", PrivateInstance)!.SetValue(Api, new BatchInfo { batchId = "test" });
            messenger.Register<SystemBannerMessage>(this, (_, message) => Banners.Enqueue(message));
            messenger.Register<CourseSelectionStatusChangedMessage>(this, (_, message) => Snapshots.Enqueue(message.Snapshot));
            messenger.Register<CourseSelectionRunCompletedMessage>(this, (_, message) => Completed.Enqueue(message));
        }

        public async Task RunAsync()
        {
            handler.Clock.Start();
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
