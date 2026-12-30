using System.Net;
using iCourse.Models;
using Newtonsoft.Json.Linq;

namespace iCourse.Services;

internal enum GroupedOutcome
{
    Succeeded,
    Full,
    SkipCourse,
    RateLimited,
    RetrySame,
    StopGroupDefinitive,
    StopGroupAmbiguous
}

internal enum GroupStep
{
    ContinueNext,
    WaitFullRound,
    Stopped
}

internal sealed record NormalizedGroup(string Name, int Limit, string[] CourseIds);

internal sealed record NormalizedGroupPlan(
    List<NormalizedGroup> ActiveGroups,
    List<string> SatisfiedCourseIds);

internal static class GroupedCourseSelectionScheduler
{
    internal const string CapacityFullReason = "课容量已满";
    internal const string BatchEndedFragment = "批次已结束";
    internal const string ProcessingFragment = "处理中";
    internal const string SystemErrorFragment = "系统异常";
    internal const string GroupLimitReachedReason = "所在组已达到目标门数";

    internal static GroupedOutcome ClassifyOutcome(
        CourseSelectionAttempt attempt,
        CourseSelectionClassification classification)
    {
        if (!string.IsNullOrWhiteSpace(attempt.Error))
        {
            return GroupedOutcome.StopGroupAmbiguous;
        }

        if (attempt.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return GroupedOutcome.RateLimited;
        }

        if (attempt.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return GroupedOutcome.StopGroupDefinitive;
        }

        if (attempt.StatusCode == HttpStatusCode.RequestTimeout
            || (attempt.StatusCode is { } statusCode && (int)statusCode is >= 500 and <= 599))
        {
            return GroupedOutcome.StopGroupAmbiguous;
        }

        if (!TryParseJsonObject(attempt.Body, out var message))
        {
            return GroupedOutcome.StopGroupAmbiguous;
        }

        if (message.Contains(ProcessingFragment, StringComparison.Ordinal)
            || message.Contains(SystemErrorFragment, StringComparison.Ordinal)
            || classification.IsUnknown)
        {
            return GroupedOutcome.StopGroupAmbiguous;
        }

        if (classification.Decision == CourseSelectionDecision.RateLimited)
        {
            return GroupedOutcome.RateLimited;
        }

        if (classification.Decision == CourseSelectionDecision.Success)
        {
            return GroupedOutcome.Succeeded;
        }

        if (string.Equals(classification.Reason, CapacityFullReason, StringComparison.Ordinal))
        {
            return GroupedOutcome.Full;
        }

        if (classification.Decision == CourseSelectionDecision.TerminalFailure)
        {
            return classification.Reason.Contains(BatchEndedFragment, StringComparison.Ordinal)
                ? GroupedOutcome.StopGroupDefinitive
                : GroupedOutcome.SkipCourse;
        }

        return GroupedOutcome.RetrySame;
    }

    internal static NormalizedGroupPlan NormalizeGroups(
        IReadOnlyList<SelectionGroup> groups,
        IReadOnlySet<string> knownCourseIds)
    {
        var active = new List<NormalizedGroup>();
        var satisfiedCourseIds = new List<string>();
        var assigned = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (group is null || group.CourseIds is null)
            {
                throw new ArgumentException("选课组定义及其课程列表不能为空。", nameof(groups));
            }

            var name = string.IsNullOrWhiteSpace(group.Name) ? $"选课组 {i + 1}" : group.Name.Trim();
            var seenInGroup = new HashSet<string>(StringComparer.Ordinal);
            var resolved = new List<string>();

            foreach (var rawId in group.CourseIds)
            {
                if (string.IsNullOrWhiteSpace(rawId) || !seenInGroup.Add(rawId))
                {
                    continue;
                }

                if (!assigned.Add(rawId))
                {
                    throw new ArgumentException($"课程 {rawId} 不能同时属于多个选课组。", nameof(groups));
                }

                if (knownCourseIds.Contains(rawId))
                {
                    resolved.Add(rawId);
                }
            }

            if (resolved.Count == 0)
            {
                continue;
            }

            if (group.Limit <= 0)
            {
                satisfiedCourseIds.AddRange(resolved);
                continue;
            }

            active.Add(new NormalizedGroup(name, group.Limit, [.. resolved]));
        }

        return new NormalizedGroupPlan(active, satisfiedCourseIds);
    }

    internal static string ResolveAmbiguousReason(
        CourseSelectionAttempt attempt,
        CourseSelectionClassification classification)
    {
        if (!string.IsNullOrWhiteSpace(attempt.Error))
        {
            return attempt.Error;
        }

        if (attempt.StatusCode == HttpStatusCode.RequestTimeout)
        {
            return "请求超时";
        }

        if (attempt.StatusCode is { } statusCode && (int)statusCode is >= 500 and <= 599)
        {
            return $"服务器暂时不可用 ({(int)statusCode})";
        }

        if (!TryParseJsonObject(attempt.Body, out var message))
        {
            return string.IsNullOrWhiteSpace(attempt.Body)
                ? "空响应"
                : "非 JSON 响应（可能是维护或错误页）";
        }

        if (message.Contains(ProcessingFragment, StringComparison.Ordinal)
            || message.Contains(SystemErrorFragment, StringComparison.Ordinal))
        {
            return message;
        }

        return string.IsNullOrWhiteSpace(classification.Reason) ? "未知响应" : classification.Reason;
    }

    private static bool TryParseJsonObject(string? body, out string message)
    {
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        var trimmed = body.TrimStart();
        if (!trimmed.StartsWith('{'))
        {
            return false;
        }

        try
        {
            if (JToken.Parse(trimmed) is not JObject json)
            {
                return false;
            }

            message = json["msg"]?.ToString() ?? string.Empty;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string FormatAmbiguousStopMessage(string groupName, string reason) =>
        $"结果不明（{reason}），已停止「{groupName}」，请到官网核对选课结果";

    internal static string FormatAmbiguousSiblingMessage(string groupName, string reason) =>
        $"所在组「{groupName}」结果不明（{reason}），已停止，请到官网核对选课结果";

    internal static string FormatGroupStoppedMessage(string groupName, string reason) =>
        $"所在组「{groupName}」已停止：{reason}";
}
