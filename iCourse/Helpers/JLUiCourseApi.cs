using CommunityToolkit.Mvvm.Messaging;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace iCourse.Helpers;

public class JLUiCourseApi(
    Logger logger,
    UserCredentials credentials,
    IDialogService dialogs,
    IAppLifetime lifetime,
    CourseSelectionEngine selectionEngine,
    IMessenger messenger) : IJLUiCourseApi
{
    private Http client = null!;
    private string username = string.Empty;
    private string password = string.Empty;
    private string uuid = string.Empty;
    private string token = string.Empty;
    private BatchInfo batch = null!;
    private readonly CourseSelectionRunGuard runGuard = new();
    private readonly object cacheGate = new();
    private readonly SemaphoreSlim pollGate = new(1, 1);
    private CancellationTokenSource? pollCancellation;
    private Task pollTask = Task.CompletedTask;
    private volatile bool sessionExpired;
    private volatile bool selecting;
    private bool pollWarningShown;
    private int pendingChanges;
    private bool useFavoriteCache;
    private long cacheGeneration;
    private CachedFavorites? cache;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(5);
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public string PriorityCourseId { get; set; } = string.Empty;

    public bool UseFavoriteCache
    {
        get { lock (cacheGate) return useFavoriteCache; }
        set
        {
            lock (cacheGate)
            {
                if (useFavoriteCache == value) return;
                useFavoriteCache = value;
                InvalidateFavorites();
            }
        }
    }

    private async Task<string> FetchCaptchaAsync()
    {
        client.SetOrigin("https://icourses.jlu.edu.cn");
        client.SetReferer("https://icourses.jlu.edu.cn/xsxk/profile/index.html");

        const string captchaEndpoint = "xsxk/auth/captcha";

        var result = await client.HttpPostAsync(captchaEndpoint, null);
        var json = JObject.Parse(result);
        uuid = json["data"]?["uuid"]?.ToString() ?? string.Empty;
        var captchaImage = json["data"]?["captcha"]?.ToString() ?? string.Empty;
        return captchaImage[(captchaImage.IndexOf(',') + 1)..];
    }

    public async Task LoginAsync(string username_, string password_)
    {
        // Keep constructor compatibility without letting a network response restart the app.
        ArgumentNullException.ThrowIfNull(lifetime);
        StopSelectClass();
        await StopKeepOnlineAsync();
        InvalidateFavorites();
        client?.Dispose();
        batch = null!;
        token = string.Empty;
        client = new Http(TimeSpan.FromSeconds(5), logger);
        username = username_;
        password = password_;

        var captchaImage = await FetchCaptchaAsync();
        var captcha = await dialogs.ShowCaptchaAsync(captchaImage);
        if (!string.IsNullOrWhiteSpace(captcha))
        {
            await AttemptLoginAsync(captcha);
        }
    }

    public async Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize)
    {
        var content = new StringContent(
            $"{{\"teachingClassType\":\"ALLKC\",\"pageNumber\":{index},\"pageSize\":{pageMaxSize},\"orderBy\":\"\",\"teachingClassType\": \"XGKC\"}}",
            Encoding.UTF8, "application/json");
        var response = await client.HttpPostAsync("xsxk/elective/jlu/clazz/list", content);
        return ParseCourseListResponse(response);
    }

    public async Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key)
    {
        var content = new StringContent(
            $"{{\"teachingClassType\":\"ALLKC\",\"pageNumber\":{index},\"pageSize\":{pageMaxSize},\"orderBy\":\"\",\"teachingClassType\": \"XGKC\",\"KEY\":\"{key}\"}}",
            Encoding.UTF8, "application/json");
        var response = await client.HttpPostAsync("xsxk/elective/jlu/clazz/list", content);
        return ParseCourseListResponse(response);
    }

    public async Task AddToFavoritesAsync(Course course)
    {
        lock (cacheGate)
        {
            pendingChanges++;
            InvalidateFavorites();
        }
        try
        {
            client.SetReferer("https://icourses.jlu.edu.cn/xsxk/elective/grablessons?batchId=" + batch.batchId);
            client.SetOrigin("https://icourses.jlu.edu.cn");
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                {"clazzId", course.CourseId},
                {"secretVal", course.SecretVal},
                {"clazzType", "XGKC"}
            });
            var response = await client.HttpPostAsync("xsxk/sc/clazz/add", body);
            var success = !response.TrimStart().StartsWith('<') && JObject.Parse(response)["code"]?.ToString() == "200";
            logger.WriteLine(success ? "添加收藏成功" : "添加收藏失败");
        }
        finally
        {
            lock (cacheGate)
            {
                pendingChanges--;
                InvalidateFavorites();
            }
        }
    }

    public async Task SetBatchIdAsync(BatchInfo batch)
    {
        StopSelectClass();
        await StopKeepOnlineAsync();
        InvalidateFavorites();
        client.SetOrigin("https://icourses.jlu.edu.cn");
        client.SetReferer("https://icourses.jlu.edu.cn/xsxk/profile/index.html");
        client.AddHeader("Authorization", token);
        var response = await client.HttpPostAsync("xsxk/elective/user", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            {"batchId", batch.batchId}
        }));
        var json = JObject.Parse(response);
        if (json["code"]?.ToObject<int>() == 200)
        {
            this.batch = batch;
            sessionExpired = false;
            credentials.LastBatchId = batch.batchId;
            logger.WriteLine("选课批次设置成功");
        }
        else
        {
            var message = json["msg"]?.ToString() ?? "服务器未返回原因";
            logger.WriteLine("选课批次设置失败");
            messenger.Send(new SystemBannerMessage(
                $"选课批次设置失败：{message}",
                SystemBannerSeverity.Error));
            return;
        }

        client.SetReferer("https://icourses.jlu.edu.cn/xsxk/profile/index.html");
        await client.HttpGetAsync("xsxk/elective/grablessons?batchId=" + batch.batchId);
        messenger.Send(new SetBatchFinishedMessage(batch));
        await StartKeepOnlineAsync();
    }

    public async Task StartSelectClassAsync()
    {
        var elapsed = Stopwatch.StartNew();
        if (!runGuard.TryBegin(out var runToken))
        {
            messenger.Send(new SystemBannerMessage(
                "选课任务正在进行中",
                SystemBannerSeverity.Warning));
            return;
        }

        var wasCancelled = false;
        selecting = true;
        var cacheHit = false;
        TimedTransport? transport = null;
        try
        {
            if (sessionExpired) throw new SessionExpiredException();
            var activeClient = client;
            var batchId = batch.batchId;
            var cached = TakeFavorites(batchId);
            cacheHit = cached is not null;
            var favorites = cached ?? await ReadFavoritesAsync(activeClient, batchId, runToken);
            runToken.ThrowIfCancellationRequested();
            var priority = PriorityCourseId?.Trim();
            var courses = favorites.Courses;
            if (!string.IsNullOrEmpty(priority))
            {
                courses = courses.OrderByDescending(course => course.CourseId == priority).ToList();
            }

            messenger.Send(new CourseSelectionRunStartedMessage(
                courses.Select(CourseSelectionSnapshot.Waiting).ToList()));
            if (favorites.Invalid > 0 || favorites.Duplicates > 0)
            {
                messenger.Send(new SystemBannerMessage(
                    $"已跳过无效收藏 {favorites.Invalid} 条、重复收藏 {favorites.Duplicates} 条，剩余 {courses.Count} 条可选",
                    SystemBannerSeverity.Warning));
            }
            else if (courses.Count == 0)
            {
                messenger.Send(new SystemBannerMessage("收藏中没有可选课程", SystemBannerSeverity.Warning));
            }
            if (courses.Count == 0) return;

            transport = new TimedTransport(activeClient, batchId, elapsed, ExpireSession);
            var results = await selectionEngine.RunAsync(
                courses,
                transport,
                snapshot => messenger.Send(
                    new CourseSelectionStatusChangedMessage(snapshot)),
                runToken);

            wasCancelled = runToken.IsCancellationRequested;
            if (results.Any(result => result.State != CourseSelectionState.Succeeded)) InvalidateFavorites();
            LogSelectionResults(results, wasCancelled);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            wasCancelled = true;
            logger.WriteLine("选课任务已取消");
        }
        catch (SessionExpiredException)
        {
            ExpireSession();
        }
        catch (FavoriteCoursesException exception)
        {
            InvalidateFavorites();
            logger.WriteLine("读取收藏失败");
            messenger.Send(new SystemBannerMessage(
                $"读取收藏失败：{exception.Message}",
                SystemBannerSeverity.Error));
        }
        catch (Exception exception)
        {
            InvalidateFavorites();
            logger.WriteLine($"选课任务异常: {exception.GetType().Name}");
            messenger.Send(new SystemBannerMessage(
                "选课任务发生异常，请查看日志",
                SystemBannerSeverity.Error));
        }
        finally
        {
            wasCancelled |= runToken.IsCancellationRequested;
            if (wasCancelled) InvalidateFavorites();
            var first = transport?.FirstSend is { } at ? $"{at.TotalMilliseconds:F1} ms" : "未提交";
            logger.WriteLine($"选课入口：收藏缓存命中={cacheHit}，启动至首次提交={first}，总耗时={elapsed.Elapsed.TotalMilliseconds:F1} ms");
            selecting = false;
            runGuard.Complete();
            messenger.Send(new CourseSelectionRunCompletedMessage(wasCancelled));
            if (sessionExpired) ShowExpiredBanner();
        }
    }

    public void StopSelectClass() => runGuard.Cancel();

    private void LogSelectionResults(
        IReadOnlyList<CourseSelectionSnapshot> results,
        bool wasCancelled)
    {
        logger.WriteLine(
            $"选课{(wasCancelled ? "已取消" : "完成")}：" +
            $"成功 {results.Count(result => result.State == CourseSelectionState.Succeeded)}，" +
            $"失败 {results.Count(result => result.State == CourseSelectionState.Failed)}，" +
            $"取消 {results.Count(result => result.State == CourseSelectionState.Cancelled)}");
    }

    private List<Course> ParseCourseListResponse(string response)
    {
        if (response.StartsWith('<'))
        {
            logger.WriteLine("查询失败!");
            return [];
        }

        var json = JObject.Parse(response);

        if (json["code"]?.ToObject<int>() != 200)
        {
            logger.WriteLine("查询失败!");
            return [];
        }

        return json["data"]?["rows"] is JArray rows ? ParseFavorites(rows).Courses : [];
    }

    private async Task AttemptLoginAsync(string captcha)
    {
        var response = await PostLoginAsync(captcha);
        var json = JObject.Parse(response);

        var code = json["code"]?.ToObject<int>() ?? 0;
        var msg = json["msg"]?.ToString() ?? string.Empty;

        if (msg == "验证码错误")
        {
            logger.WriteLine("验证码错误");
            messenger.Send(new SystemBannerMessage(
                "验证码错误，请重新输入",
                SystemBannerSeverity.Warning));
            await LoginAsync(username, password);
            return;
        }

        if (code == 200 && json.ContainsKey("data"))
        {
            logger.WriteLine("登录成功");

            token = json["data"]?["token"]?.ToString() ?? string.Empty;

            messenger.Send(new LoginSuccessMessage());

            var batchInfos = GetBatchInfo(json);
            if (credentials.AutoSelectBatch && !string.IsNullOrEmpty(credentials.LastBatchId))
            {
                var matchedBatch = batchInfos.FirstOrDefault(batchInfo => batchInfo.batchId == credentials.LastBatchId);
                if (matchedBatch is not null)
                {
                    await SetBatchIdAsync(matchedBatch);
                    return;
                }
            }

            var selectedBatch = await dialogs.SelectBatchAsync(batchInfos);
            if (selectedBatch is not null)
            {
                await SetBatchIdAsync(selectedBatch);
            }

            return;
        }

        logger.WriteLine($"登录失败，错误码：{code}");
        messenger.Send(new SystemBannerMessage(
            string.IsNullOrWhiteSpace(msg) ? "登录失败" : $"登录失败：{msg}",
            SystemBannerSeverity.Error));
    }

    private async Task<string> PostLoginAsync(string captcha)
    {
        var encryptedPassword = await new EncryptHelper(client).EncryptWithAesAsync(password);
        return await client.HttpPostAsync("xsxk/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            {"loginname", username},
            {"password", encryptedPassword},
            {"captcha", captcha},
            {"uuid", uuid}
        }));
    }

    private static List<BatchInfo> GetBatchInfo(JObject loginResponse)
    {
        var batchInfos = new List<BatchInfo>();
        loginResponse["data"]?["student"]?["electiveBatchList"]?.ToList().ForEach(batch =>
        {
            var batchInfo = new BatchInfo
            {
                batchId = batch["code"]?.ToString() ?? string.Empty,
                batchName = batch["name"]?.ToString() ?? string.Empty,
                beginTime = batch["beginTime"]?.ToString() ?? string.Empty,
                endTime = batch["endTime"]?.ToString() ?? string.Empty,
                tacticName = batch["tacticName"]?.ToString() ?? string.Empty,
                noSelectReason = batch["noSelectReason"]?.ToString() ?? string.Empty,
                typeName = batch["typeName"]?.ToString() ?? string.Empty,
                canSelect = batch["canSelect"]?.ToString() != "0"
            };
            batchInfos.Add(batchInfo);
        });
        return batchInfos;
    }

    private sealed class TimedTransport : ICourseSelectionTransport
    {
        private long firstTicks = -1;
        private readonly CourseSelectionHttpTransport inner;
        private readonly Action expire;
        public TimeSpan? FirstSend => firstTicks < 0 ? null : TimeSpan.FromTicks(firstTicks);

        public TimedTransport(Http http, string batchId, Stopwatch elapsed, Action expire)
        {
            this.expire = expire;
            inner = new CourseSelectionHttpTransport(http, batchId)
            {
                OnSending = () => Interlocked.CompareExchange(ref firstTicks, elapsed.Elapsed.Ticks, -1)
            };
        }

        public async Task<CourseSelectionAttempt> SendAsync(Course course, CancellationToken token)
        {
            var attempt = await inner.SendAsync(course, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (attempt.StatusCode == HttpStatusCode.Unauthorized ||
                (attempt.StatusCode == HttpStatusCode.OK && IsExpiredResponse(attempt.Body)))
            {
                expire();
                token.ThrowIfCancellationRequested();
            }
            return attempt;
        }
    }

    private static bool IsExpiredResponse(string response)
    {
        if (response.TrimStart().StartsWith('<')) return IsLoginForm(response);
        if (!response.Contains("登录") && !response.Contains("401")) return false;
        try
        {
            var json = JObject.Parse(response);
            return IsExpiredMessage(json["code"]?.ToString(), json["msg"]?.ToString() ?? "");
        }
        catch (Newtonsoft.Json.JsonException) { return false; }
    }

    private static bool IsLoginForm(string response) =>
        response.Contains("<form", StringComparison.OrdinalIgnoreCase) &&
        response.Contains("password", StringComparison.OrdinalIgnoreCase) &&
        response.Contains("login", StringComparison.OrdinalIgnoreCase);

    private static bool IsExpiredMessage(string? code, string message) => code == "401" ||
        (code != "200" && (message.Contains("未登录") || message.Contains("重新登录") ||
            message.Contains("登录已失效") || message.Contains("登录过期") || message.Contains("登录已过期")));

    private sealed record Favorites(List<Course> Courses, int Invalid, int Duplicates);
    private sealed record CachedFavorites(string BatchId, long Timestamp, Favorites Value);
    private sealed class FavoriteCoursesException(string message) : Exception(message);
    private sealed class SessionExpiredException : Exception { }

    private static Favorites ParseFavorites(JArray rows)
    {
        var courses = new List<Course>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var invalid = 0;
        var duplicates = 0;
        foreach (var row in rows)
        {
            var course = new Course(row);
            if (course.CourseId.Length == 0 || string.IsNullOrWhiteSpace(course.SecretVal)) invalid++;
            else if (!seen.Add(course.CourseId)) duplicates++;
            else courses.Add(course);
        }
        return new Favorites(courses, invalid, duplicates);
    }

    private static async Task<Favorites> ReadFavoritesAsync(Http http, string batchId, CancellationToken token)
    {
        http.SetReferer("https://icourses.jlu.edu.cn/xsxk/elective/grablessons?batchId=" + batchId);
        string response;
        try
        {
            response = await http.HttpPostAsync("xsxk/sc/clazz/list", null, token);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new SessionExpiredException();
        }
        catch (HttpRequestException error)
        {
            throw new FavoriteCoursesException(error.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "请求受限，请稍后重试",
                HttpStatusCode.Forbidden => "访问被拒绝，请检查登录状态或权限",
                _ => "网络或服务异常，请稍后重试"
            });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FavoriteCoursesException("读取超时，请稍后重试");
        }

        token.ThrowIfCancellationRequested();
        if (response.TrimStart().StartsWith('<'))
        {
            if (IsLoginForm(response)) throw new SessionExpiredException();
            throw new FavoriteCoursesException("服务返回网页，可能正在维护，请稍后重试");
        }

        JObject json;
        try { json = JObject.Parse(response); }
        catch (Newtonsoft.Json.JsonException) { throw new FavoriteCoursesException("响应格式异常，请稍后重试"); }
        var code = json["code"]?.ToString();
        if (code != "200")
        {
            var message = json["msg"]?.ToString() ?? "服务器未返回原因";
            if (IsExpiredMessage(code, message)) throw new SessionExpiredException();
            throw new FavoriteCoursesException(message);
        }
        if (json["data"] is not JArray rows) throw new FavoriteCoursesException("收藏列表格式异常");
        return ParseFavorites(rows);
    }

    private void InvalidateFavorites()
    {
        lock (cacheGate)
        {
            cacheGeneration++;
            cache = null;
        }
    }

    private Favorites? TakeFavorites(string batchId)
    {
        lock (cacheGate)
        {
            var entry = cache;
            // Single use: an older poll still in flight must not refill this slot.
            InvalidateFavorites();
            return useFavoriteCache && entry != null && entry.BatchId == batchId &&
                Clock.GetElapsedTime(entry.Timestamp) < CacheLifetime ? entry.Value : null;
        }
    }

    private void ExpireSession()
    {
        lock (cacheGate)
        {
            if (sessionExpired) return;
            sessionExpired = true;
            InvalidateFavorites();
        }
        var wasSelecting = selecting;
        StopSelectClass();
        messenger.Send(new SessionExpiredMessage());
        if (!wasSelecting) ShowExpiredBanner();
    }

    private void ShowExpiredBanner() => messenger.Send(new SystemBannerMessage(
        "登录已失效，请重新登录", SystemBannerSeverity.Error));

    // One poll, also usable with an in-memory handler without starting a background loop.
    internal async Task<bool> RefreshFavoritesAsync(CancellationToken token)
    {
        if (sessionExpired) return false;
        long generation;
        lock (cacheGate) generation = cacheGeneration;
        var batchId = batch.batchId;
        var timestamp = Clock.GetTimestamp();
        try
        {
            var favorites = await ReadFavoritesAsync(client, batchId, token);
            token.ThrowIfCancellationRequested();
            pollWarningShown = false;
            lock (cacheGate)
            {
                if (generation == cacheGeneration && useFavoriteCache && pendingChanges == 0 && !selecting)
                {
                    cache = favorites.Courses.Count > 0 && favorites.Invalid == 0
                        ? new CachedFavorites(batchId, timestamp, favorites) : null;
                }
            }
            return !sessionExpired;
        }
        catch (SessionExpiredException)
        {
            token.ThrowIfCancellationRequested();
            ExpireSession();
            return false;
        }
        catch (FavoriteCoursesException error)
        {
            token.ThrowIfCancellationRequested();
            InvalidateFavorites();
            if (!pollWarningShown && !selecting)
            {
                pollWarningShown = true;
                messenger.Send(new SystemBannerMessage($"保活暂时失败：{error.Message}", SystemBannerSeverity.Warning));
            }
            return true;
        }
    }

    internal async Task StartKeepOnlineAsync()
    {
        await pollGate.WaitAsync();
        try
        {
            if (!pollTask.IsCompleted || sessionExpired) return;
            pollCancellation?.Dispose();
            pollCancellation = new CancellationTokenSource();
            var token = pollCancellation.Token;
            pollWarningShown = false;
            pollTask = Task.Run(() => PollAsync(token));
        }
        finally { pollGate.Release(); }
    }

    internal async Task StopKeepOnlineAsync()
    {
        await pollGate.WaitAsync();
        try
        {
            if (pollCancellation == null) return;
            pollCancellation.Cancel();
            await pollTask;
            pollCancellation.Dispose();
            pollCancellation = null;
        }
        finally { pollGate.Release(); }
    }

    private async Task PollAsync(CancellationToken token)
    {
        try
        {
            while (await RefreshFavoritesAsync(token))
            {
                await Task.Delay(1500, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            InvalidateFavorites();
            logger.WriteLine($"保活停止：{error.GetType().Name}");
        }
    }
}
