using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace iCourse.Helpers;

internal sealed class Http : HttpClient
{
    private const int MaxAttempts = 3;
    private readonly object cooldownGate = new();
    private DateTimeOffset cooldownUntil;
    private readonly Logger logger;
    private readonly object dynamicHeadersGate = new();
    private string? origin;
    private Uri? referrer;

    public Http(TimeSpan timeout, Logger logger)
        : this(timeout, logger, CreateHandler())
    {
    }

    internal Http(TimeSpan timeout, Logger logger, HttpMessageHandler handler)
        : base(handler)
    {
        this.logger = logger;
        Timeout = timeout;
        BaseAddress = new Uri("https://icourses.jlu.edu.cn");

        DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.9");
        DefaultRequestHeaders.Add("Host", "icourses.jlu.edu.cn");
        DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/103.0.5060.114 Safari/537.36 Edg/103.0.1264.62");
    }

    private static HttpMessageHandler CreateHandler() =>
        new HttpClientHandler { UseCookies = true };

    internal async Task WaitForCooldownAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            TimeSpan remaining;
            lock (cooldownGate)
            {
                remaining = cooldownUntil - DateTimeOffset.UtcNow;
            }

            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            // Another in-flight response can extend the deadline while we wait.
            var milliseconds = (int)Math.Ceiling(Math.Min(remaining.TotalMilliseconds, 60_000));
            await Task.Delay(milliseconds, token).ConfigureAwait(false);
        }
    }

    internal void ObserveRateLimit(TimeSpan? retryAfter)
    {
        var delay = retryAfter is { } value && value > TimeSpan.Zero
            ? value : TimeSpan.FromSeconds(1);
        var now = DateTimeOffset.UtcNow;
        var deadline = delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
        lock (cooldownGate)
        {
            if (deadline > cooldownUntil)
            {
                cooldownUntil = deadline;
            }
        }
    }

    internal static TimeSpan? GetRetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);

    public void SetOrigin(string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        lock (dynamicHeadersGate)
        {
            this.origin = origin;
        }
    }

    public void SetReferer(string referer)
    {
        ArgumentNullException.ThrowIfNull(referer);
        var uri = new Uri(referer);
        lock (dynamicHeadersGate)
        {
            referrer = uri;
        }
    }

    public void AddHeader(string key, string value)
    {
        DefaultRequestHeaders.Remove(key);
        DefaultRequestHeaders.Add(key, value);
    }

    public Task<string> HttpGetAsync(string url, CancellationToken token = default) =>
        SendWithRetryAsync(HttpMethod.Get, url, null, token);

    public Task<string> HttpPostAsync(string url, HttpContent? content, CancellationToken token = default) =>
        SendWithRetryAsync(HttpMethod.Post, url, content, token);

    internal Task<string> HttpPostOnceAsync(string url, HttpContent? content, CancellationToken token = default) =>
        SendWithRetryAsync(HttpMethod.Post, url, content, token, 1);

    private async Task<string> SendWithRetryAsync(
        HttpMethod method,
        string url,
        HttpContent? content,
        CancellationToken token,
        int maxAttempts = MaxAttempts)
    {
        for (var attempt = 1; ; attempt++)
        {
            await WaitForCooldownAsync(token).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, url) { Content = content };
            ApplyDynamicHeaders(request);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(Timeout);
                using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    ObserveRateLimit(GetRetryAfter(response));
                }

                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && !token.IsCancellationRequested && IsTransient(ex))
            {
                logger.WriteLine($"请求暂时失败 ({ex.GetType().Name})，准备第 {attempt} 次重试。");
            }
            finally
            {
                // The caller owns the content; disposing one attempt must not dispose the next one's form.
                request.Content = null;
            }

            await Task.Delay(250 * attempt, token).ConfigureAwait(false);
        }
    }

    private static bool IsTransient(Exception exception) => exception is TaskCanceledException
        or HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout }
        || (exception is HttpRequestException { StatusCode: { } status } && (int)status is >= 500 and <= 599);

    private void ApplyDynamicHeaders(HttpRequestMessage request)
    {
        string? originSnapshot;
        Uri? referrerSnapshot;
        lock (dynamicHeadersGate)
        {
            originSnapshot = origin;
            referrerSnapshot = referrer;
        }

        if (originSnapshot is not null)
        {
            request.Headers.Add("Origin", originSnapshot);
        }

        request.Headers.Referrer = referrerSnapshot;
    }
}
