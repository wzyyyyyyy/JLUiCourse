using iCourse.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace iCourse.Helpers;

public partial class JLUiCourseApi
{
    private const string EnrolledListEndpoint = "xsxk/elective/select";
    private const string WithdrawEndpoint = "xsxk/elective/clazz/del";
    private const string WithdrawSource = "yxkcyx";
    private const int MaxSafeMessageLength = 60;

    private readonly object withdrawalGate = new();
    private LoadedEnrolledSnapshot? loadedEnrolled;

    internal TimeSpan WithdrawalTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<Course>> GetEnrolledAsync()
    {
        if (sessionExpired)
        {
            throw new InvalidOperationException("登录已失效，请重新登录。");
        }

        var activeClient = client;
        var activeToken = token;
        var batchId = batch?.batchId;
        if (activeClient is null || string.IsNullOrWhiteSpace(batchId))
        {
            throw new InvalidOperationException("请先确认选课批次。");
        }

        using var timeoutCts = new CancellationTokenSource(WithdrawalTimeout);
        List<EnrolledRow> rows;
        try
        {
            rows = await FetchEnrolledRowsAsync(activeClient, batchId, timeoutCts.Token);
            EnsureSameWithdrawalSession(activeClient, batchId, activeToken);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (SessionExpiredException)
        {
            ExpireSession();
            throw new InvalidOperationException("登录已失效，请重新登录。");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            ExpireSession();
            throw new InvalidOperationException("登录已失效，请重新登录。");
        }
        catch (HttpRequestException error)
        {
            logger.WriteLine($"读取已选课程失败：{error.GetType().Name}（{(int?)error.StatusCode ?? 0}）");
            throw new InvalidOperationException(error.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "请求受限，读取已选课程失败，请在官网核对。",
                HttpStatusCode.Forbidden => "访问被拒绝，读取已选课程失败，请检查登录状态并在官网核对。",
                _ => "网络或服务异常，读取已选课程失败，请在官网核对。"
            });
        }
        catch (OperationCanceledException)
        {
            logger.WriteLine("读取已选课程超时或已取消");
            throw new InvalidOperationException("读取已选课程超时，请在官网核对。");
        }
        catch (Exception error)
        {
            logger.WriteLine($"读取已选课程异常：{error.GetType().Name}");
            throw new InvalidOperationException("读取已选课程失败，请在官网核对。");
        }

        var idCounts = rows
            .Where(row => row.CourseId.Length > 0)
            .GroupBy(row => row.CourseId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var records = new Dictionary<Course, LoadedEnrolledRecord>(ReferenceEqualityComparer.Instance);
        var courses = new List<Course>(rows.Count);
        foreach (var row in rows)
        {
            courses.Add(row.Course);
            string? invalidReason = !row.HasCourseName
                ? "该课程缺少课程名称（KCM），为安全起见已拒绝退课，请在官网核对。"
                : row.CourseId.Length == 0 || !row.IsValid
                    ? "该课程缺少退课所需信息，请在官网核对。"
                    : idCounts.GetValueOrDefault(row.CourseId) > 1
                        ? "已选列表中存在重复教学班记录，为安全起见已拒绝退课，请在官网核对。"
                        : null;
            records[row.Course] = new LoadedEnrolledRecord(
                row.CourseId,
                row.TeachingClassType,
                row.RawCourseName,
                row.Name,
                row.TeacherName,
                row.ClassLocation,
                invalidReason);
        }

        lock (withdrawalGate)
        {
            if (sessionExpired)
            {
                throw new InvalidOperationException("登录已失效，请重新登录。");
            }

            if (!ReferenceEquals(client, activeClient)
                || !string.Equals(batch?.batchId, batchId, StringComparison.Ordinal)
                || !string.Equals(token, activeToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("登录会话或选课批次已变化，请在官网核对后刷新已选列表。");
            }

            loadedEnrolled = new LoadedEnrolledSnapshot(activeClient, batchId, activeToken, records);
        }

        return courses;
    }

    public async Task<string> WithdrawAsync(Course course)
    {
        ArgumentNullException.ThrowIfNull(course);

        if (!runGuard.TryBegin(out var runToken))
        {
            throw new InvalidOperationException("当前有选课、批次切换或退课任务正在进行，请稍后再试。");
        }

        var submittedWithdraw = false;
        try
        {
            if (sessionExpired)
            {
                throw new InvalidOperationException("登录已失效，请重新登录。");
            }

            var activeClient = client;
            var activeToken = token;
            var batchId = batch?.batchId;
            if (activeClient is null || string.IsNullOrWhiteSpace(batchId))
            {
                throw new InvalidOperationException("请先确认选课批次。");
            }

            LoadedEnrolledRecord loadedRecord;
            lock (withdrawalGate)
            {
                if (loadedEnrolled is null
                    || !ReferenceEquals(loadedEnrolled.Client, activeClient)
                    || !string.Equals(loadedEnrolled.BatchId, batchId, StringComparison.Ordinal)
                    || !string.Equals(loadedEnrolled.Token, activeToken, StringComparison.Ordinal)
                    || !loadedEnrolled.Records.TryGetValue(course, out var found))
                {
                    throw new InvalidOperationException("该课程不是当前会话、当前批次已加载的课程，请刷新已选列表后再试。");
                }

                loadedRecord = found;
            }

            if (loadedRecord.InvalidReason is not null)
            {
                throw new InvalidOperationException(loadedRecord.InvalidReason);
            }

            if (!string.Equals(course.CourseId?.Trim(), loadedRecord.CourseId, StringComparison.Ordinal)
                || !string.Equals(course.TeachingClassType?.Trim(), loadedRecord.TeachingClassType, StringComparison.Ordinal)
                || !string.Equals(course.Name?.Trim(), loadedRecord.Name, StringComparison.Ordinal)
                || !string.Equals(course.TeacherName?.Trim(), loadedRecord.TeacherName, StringComparison.Ordinal)
                || !string.Equals(course.ClassLocation?.Trim(), loadedRecord.ClassLocation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("课程信息已变化，请刷新已选列表后再试。");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
            timeoutCts.CancelAfter(WithdrawalTimeout);
            var ct = timeoutCts.Token;

            List<EnrolledRow> freshRows;
            try
            {
                freshRows = await FetchEnrolledRowsAsync(activeClient, batchId, ct);
            }
            catch (InvalidOperationException error)
            {
                throw new InvalidOperationException($"退课前核对失败：{error.Message}");
            }

            EnsureSameWithdrawalSession(activeClient, batchId, activeToken);

            var matches = freshRows
                .Where(row => string.Equals(row.CourseId, loadedRecord.CourseId, StringComparison.Ordinal))
                .ToList();
            if (matches.Count == 0)
            {
                throw new InvalidOperationException("未在当前已选列表中找到该教学班，可能已退课或已变动，请在官网核对。");
            }

            if (matches.Count > 1)
            {
                throw new InvalidOperationException("已选列表中存在重复教学班记录，为安全起见已拒绝退课，请在官网核对。");
            }

            var verified = matches[0];
            if (!verified.HasCourseName)
            {
                throw new InvalidOperationException("最新已选记录缺少课程名称（KCM），为安全起见已拒绝退课，请在官网核对。");
            }

            if (!verified.IsValid)
            {
                throw new InvalidOperationException("最新已选记录缺少退课凭据或教学班类型，请在官网核对。");
            }

            if (!string.Equals(verified.TeachingClassType, loadedRecord.TeachingClassType, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("该教学班类型与已加载列表不一致，请在官网核对。");
            }

            if (!string.Equals(verified.RawCourseName, loadedRecord.RawCourseName, StringComparison.Ordinal)
                || !string.Equals(verified.Name, loadedRecord.Name, StringComparison.Ordinal)
                || !string.Equals(verified.TeacherName, loadedRecord.TeacherName, StringComparison.Ordinal)
                || !string.Equals(verified.ClassLocation, loadedRecord.ClassLocation, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("该教学班的课程名、教师或上课时间与已加载快照不一致，已拒绝退课，请刷新列表并在官网核对。");
            }

            EnsureSameWithdrawalSession(activeClient, batchId, activeToken);

            // Invalidate the loaded snapshot before sending the single irreversible request.
            lock (withdrawalGate)
            {
                loadedEnrolled = null;
            }

            submittedWithdraw = true;
            activeClient.SetOrigin("https://icourses.jlu.edu.cn");
            activeClient.SetReferer("https://icourses.jlu.edu.cn/xsxk/elective/grablessons?batchId=" + batchId);

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["clazzType"] = verified.TeachingClassType,
                ["clazzId"] = verified.CourseId,
                ["secretVal"] = verified.SecretVal,
                ["source"] = WithdrawSource
            });

            var response = await activeClient.HttpPostOnceAsync(WithdrawEndpoint, form, ct);
            EnsureSameWithdrawalSession(activeClient, batchId, activeToken);
            ValidateWithdrawalResponse(response, verified.SecretVal);

            ForgetGroupSuccess(verified.CourseId);
            InvalidateFavorites();
            logger.WriteLine($"退课成功：{verified.CourseId}");

            var displayName = string.IsNullOrWhiteSpace(verified.Name) ? verified.CourseId : verified.Name;
            return $"已退课：{displayName}（{verified.CourseId}）";
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (SessionExpiredException)
        {
            ExpireSession();
            throw new InvalidOperationException(submittedWithdraw
                ? "登录已失效，退课结果未确认，请重新登录并在官网核对，勿重试。"
                : "登录已失效，尚未提交退课，请重新登录。");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            ExpireSession();
            throw new InvalidOperationException(submittedWithdraw
                ? "登录已失效，退课结果未确认，请重新登录并在官网核对，勿重试。"
                : "登录已失效，尚未提交退课，请重新登录。");
        }
        catch (HttpRequestException error)
        {
            logger.WriteLine($"退课请求失败：{error.GetType().Name}（{(int?)error.StatusCode ?? 0}）");
            if (submittedWithdraw)
            {
                throw new InvalidOperationException(error.StatusCode == HttpStatusCode.TooManyRequests
                    ? "请求受限，退课结果未确认，请勿重试，请在官网核对。"
                    : "网络或服务异常，退课结果未确认，请勿重试，请在官网核对。");
            }

            throw new InvalidOperationException("退课前核对网络异常，尚未提交退课，请在官网核对。");
        }
        catch (OperationCanceledException)
        {
            logger.WriteLine(submittedWithdraw ? "退课请求超时或已取消" : "退课前核对超时或已取消");
            throw new InvalidOperationException(submittedWithdraw
                ? "退课请求超时或已取消，结果未确认，请勿重试，请在官网核对。"
                : "退课前核对超时或已取消，尚未提交退课，请在官网核对。");
        }
        catch (Exception error)
        {
            logger.WriteLine($"退课异常：{error.GetType().Name}");
            throw new InvalidOperationException(submittedWithdraw
                ? "退课过程中发生异常，结果未确认，请勿重试，请在官网核对。"
                : "退课前核对发生异常，尚未提交退课，请在官网核对。");
        }
        finally
        {
            runGuard.Complete();
        }
    }

    private async Task<List<EnrolledRow>> FetchEnrolledRowsAsync(Http activeClient, string batchId, CancellationToken ct)
    {
        activeClient.SetOrigin("https://icourses.jlu.edu.cn");
        activeClient.SetReferer("https://icourses.jlu.edu.cn/xsxk/elective/grablessons?batchId=" + batchId);
        var response = await activeClient.HttpPostOnceAsync(EnrolledListEndpoint, null, ct);
        return ParseEnrolledResponse(response);
    }

    private static List<EnrolledRow> ParseEnrolledResponse(string response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            throw new InvalidOperationException("已选课程响应为空，请在官网核对。");
        }

        if (response.TrimStart().StartsWith('<'))
        {
            if (IsLoginForm(response))
            {
                throw new SessionExpiredException();
            }

            throw new InvalidOperationException("已选课程服务返回网页，请在官网核对。");
        }

        JObject json;
        try
        {
            json = JObject.Parse(response);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new InvalidOperationException("已选课程响应格式异常，请在官网核对。");
        }

        var code = ReadCode(json);
        var message = json["msg"]?.ToString() ?? string.Empty;
        if (code != "200")
        {
            if (IsExpiredMessage(code, message))
            {
                throw new SessionExpiredException();
            }

            throw new InvalidOperationException("获取已选课程失败，请在官网核对。");
        }

        if (json["data"] is not JArray dataRows)
        {
            throw new InvalidOperationException("已选课程列表格式异常，请在官网核对。");
        }

        var rows = new List<EnrolledRow>(dataRows.Count);
        foreach (var item in dataRows)
        {
            if (item is not JObject rowObject)
            {
                throw new InvalidOperationException("已选课程记录格式异常，请在官网核对。");
            }

            var course = new Course(rowObject);
            var rawCourseName = ReadStringOrIntegerField(rowObject, "KCM").Trim();
            var hasCourseName = rawCourseName.Length > 0;
            var courseId = course.CourseId.Trim();
            var teachingClassType = course.TeachingClassType.Trim();
            var secretVal = course.SecretVal;
            var isValid = courseId.Length > 0
                && hasCourseName
                && !string.IsNullOrWhiteSpace(teachingClassType)
                && !string.IsNullOrWhiteSpace(secretVal);

            rows.Add(new EnrolledRow(
                course,
                courseId,
                teachingClassType,
                secretVal,
                rawCourseName,
                course.Name.Trim(),
                course.TeacherName.Trim(),
                course.ClassLocation.Trim(),
                hasCourseName,
                isValid));
        }

        return rows;
    }

    private void EnsureSameWithdrawalSession(Http activeClient, string batchId, string activeToken)
    {
        if (sessionExpired)
        {
            throw new SessionExpiredException();
        }

        if (!ReferenceEquals(client, activeClient)
            || !string.Equals(batch?.batchId, batchId, StringComparison.Ordinal)
            || !string.Equals(token, activeToken, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("登录会话或选课批次已变化，请在官网核对后刷新已选列表。");
        }
    }

    private static void ValidateWithdrawalResponse(string response, string secretVal)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            throw new InvalidOperationException("退课结果未确认（响应为空），请勿重试，请在官网核对。");
        }

        if (response.TrimStart().StartsWith('<'))
        {
            if (IsLoginForm(response))
            {
                throw new SessionExpiredException();
            }

            throw new InvalidOperationException("退课结果未确认（服务返回网页），请勿重试，请在官网核对。");
        }

        JObject json;
        try
        {
            json = JObject.Parse(response);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new InvalidOperationException("退课结果未确认（响应格式异常），请勿重试，请在官网核对。");
        }

        var code = ReadCode(json);
        var rawMessage = json["msg"]?.ToString() ?? string.Empty;
        if (code is null)
        {
            throw new InvalidOperationException("退课结果未确认（缺少状态码），请勿重试，请在官网核对。");
        }

        if (code != "200")
        {
            if (IsExpiredMessage(code, rawMessage))
            {
                throw new SessionExpiredException();
            }

            var safeReason = SanitizeWithdrawalMessage(rawMessage, secretVal);
            throw new InvalidOperationException(safeReason is null
                ? "退课未确认成功，请勿重试，请在官网核对。"
                : $"退课未成功（{safeReason}），请勿重试，请在官网核对。");
        }

        if (json["data"] is { Type: JTokenType.Boolean } dataFlag && !dataFlag.Value<bool>())
        {
            throw new InvalidOperationException("退课未确认成功，请勿重试，请在官网核对。");
        }

        if (rawMessage.Contains("未登录", StringComparison.Ordinal)
            || rawMessage.Contains("重新登录", StringComparison.Ordinal)
            || rawMessage.Contains("登录已失效", StringComparison.Ordinal)
            || rawMessage.Contains("登录过期", StringComparison.Ordinal)
            || rawMessage.Contains("登录已过期", StringComparison.Ordinal))
        {
            throw new SessionExpiredException();
        }

        if (rawMessage.Contains("失败", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("退课结果异常，请勿重试，请在官网核对。");
        }
    }

    private static string ReadStringOrIntegerField(JObject row, string key) =>
        row[key] is { Type: JTokenType.String or JTokenType.Integer } value
            ? value.ToString()
            : string.Empty;

    private static string? ReadCode(JObject json) =>
        json["code"] is { Type: JTokenType.Integer or JTokenType.String } codeToken
            ? codeToken.ToString().Trim()
            : null;

    private static string? SanitizeWithdrawalMessage(string? message, string secretVal)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var trimmed = message.Trim();
        if (trimmed.Length > MaxSafeMessageLength
            || trimmed.Contains('<', StringComparison.Ordinal)
            || trimmed.Contains('>', StringComparison.Ordinal)
            || trimmed.Contains('\r', StringComparison.Ordinal)
            || trimmed.Contains('\n', StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(secretVal) && trimmed.Contains(secretVal, StringComparison.Ordinal))
            || trimmed.Contains("secretVal", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("token", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("exception", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    private sealed record EnrolledRow(
        Course Course,
        string CourseId,
        string TeachingClassType,
        string SecretVal,
        string RawCourseName,
        string Name,
        string TeacherName,
        string ClassLocation,
        bool HasCourseName,
        bool IsValid);

    private sealed record LoadedEnrolledRecord(
        string CourseId,
        string TeachingClassType,
        string RawCourseName,
        string Name,
        string TeacherName,
        string ClassLocation,
        string? InvalidReason);

    private sealed class LoadedEnrolledSnapshot(
        Http client,
        string batchId,
        string token,
        Dictionary<Course, LoadedEnrolledRecord> records)
    {
        public Http Client { get; } = client;
        public string BatchId { get; } = batchId;
        public string Token { get; } = token;
        public Dictionary<Course, LoadedEnrolledRecord> Records { get; } = records;
    }
}
