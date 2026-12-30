using iCourse.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace iCourse.Helpers;

internal sealed class SelectionGroupException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal enum SelectionPlanStatus
{
    Missing,
    Valid,
    Corrupt
}

internal sealed record SelectionGroupLoadResult(
    SelectionPlanStatus Status,
    SelectionPlan Plan,
    HashSet<string> SucceededCourseIds,
    string? Error = null);

internal sealed record SelectionGroupSchedule(
    List<Course> Courses,
    List<SelectionGroup> EffectiveGroups,
    int SatisfiedGroups,
    int UngroupedCount = 0);

internal sealed class SelectionGroupStore(string baseDirectory)
{
    private const int CurrentVersion = 1;
    private const string FolderName = "SelectionGroups";
    private readonly object gate = new();
    private readonly string directory = Path.Combine(baseDirectory, FolderName);

    internal static string ComputeScopeKey(string account, string batchId)
    {
        var normalizedAccount = account?.Trim() ?? string.Empty;
        var normalizedBatch = batchId?.Trim() ?? string.Empty;
        if (normalizedAccount.Length == 0)
        {
            throw new ArgumentException("登录账号不能为空", nameof(account));
        }
        if (normalizedBatch.Length == 0)
        {
            throw new ArgumentException("选课批次不能为空", nameof(batchId));
        }

        // Length-prefix both components so distinct (account, batchId) pairs cannot collide.
        var payload = $"jlu-icourse-groups-v1\n{normalizedAccount.Length}:{normalizedAccount}\n{normalizedBatch.Length}:{normalizedBatch}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal string GetFilePath(string account, string batchId) =>
        Path.Combine(directory, $"{ComputeScopeKey(account, batchId)}.json");

    internal static SelectionPlan NormalizeAndValidate(SelectionPlan plan)
    {
        if (plan is null)
        {
            throw new SelectionGroupException("分组方案不能为空");
        }
        if (plan.Groups is null)
        {
            throw new SelectionGroupException("分组列表不能为空");
        }
        if (plan.Enabled && plan.Groups.Length == 0)
        {
            throw new SelectionGroupException("启用分组选课时请至少添加一个选课组");
        }

        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCourses = new HashSet<string>(StringComparer.Ordinal);
        var normalizedGroups = new SelectionGroup[plan.Groups.Length];

        for (var i = 0; i < plan.Groups.Length; i++)
        {
            var group = plan.Groups[i];
            if (group is null)
            {
                throw new SelectionGroupException($"第 {i + 1} 个选课组配置为空");
            }

            var name = group.Name?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                throw new SelectionGroupException($"第 {i + 1} 个选课组名称不能为空");
            }
            if (!seenNames.Add(name))
            {
                throw new SelectionGroupException($"存在重复的组名称：「{name}」");
            }

            if (group.CourseIds is null || group.CourseIds.Length == 0)
            {
                throw new SelectionGroupException($"分组「{name}」至少需要包含一门课程");
            }

            var normalizedIds = new string[group.CourseIds.Length];
            for (var j = 0; j < group.CourseIds.Length; j++)
            {
                var courseId = group.CourseIds[j]?.Trim() ?? string.Empty;
                if (courseId.Length == 0)
                {
                    throw new SelectionGroupException($"分组「{name}」包含空的教学班编号");
                }
                if (!seenCourses.Add(courseId))
                {
                    throw new SelectionGroupException($"教学班重复：{courseId}");
                }

                normalizedIds[j] = courseId;
            }

            if (group.Limit < 1 || group.Limit > normalizedIds.Length)
            {
                throw new SelectionGroupException(
                    $"分组「{name}」的目标门数须为 1 至 {normalizedIds.Length} 的整数");
            }

            normalizedGroups[i] = new SelectionGroup(name, group.Limit, normalizedIds);
        }

        return new SelectionPlan(plan.Enabled, normalizedGroups);
    }

    internal static SelectionGroupSchedule ResolveSchedule(
        SelectionPlan plan,
        IReadOnlyList<Course> favorites,
        IReadOnlySet<string> succeededCourseIds,
        string? priorityCourseId = null)
    {
        ArgumentNullException.ThrowIfNull(favorites);
        ArgumentNullException.ThrowIfNull(succeededCourseIds);

        var validated = NormalizeAndValidate(plan);
        if (!validated.Enabled)
        {
            throw new SelectionGroupException("分组方案未启用");
        }

        var favoriteById = new Dictionary<string, Course>(StringComparer.Ordinal);
        foreach (var course in favorites)
        {
            if (course is null || string.IsNullOrWhiteSpace(course.CourseId))
            {
                continue;
            }

            favoriteById.TryAdd(course.CourseId.Trim(), course);
        }

        var allGroupedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in validated.Groups)
        {
            foreach (var courseId in group.CourseIds)
            {
                allGroupedIds.Add(courseId);
            }
        }

        var scheduledCourses = new List<Course>();
        var effectiveGroups = new List<SelectionGroup>();
        var satisfiedGroups = 0;

        foreach (var group in validated.Groups)
        {
            var used = 0;
            var candidates = new List<Course>();
            var missing = new List<string>();

            foreach (var courseId in group.CourseIds)
            {
                if (succeededCourseIds.Contains(courseId))
                {
                    used++;
                }
                else if (favoriteById.TryGetValue(courseId, out var course))
                {
                    candidates.Add(course);
                }
                else
                {
                    missing.Add(courseId);
                }
            }

            if (missing.Count > 0)
            {
                throw new SelectionGroupException(
                    $"分组「{group.Name}」包含不在收藏中的课程：{string.Join("、", missing)}");
            }

            var remainingLimit = group.Limit - used;
            if (remainingLimit <= 0)
            {
                satisfiedGroups++;
                continue;
            }

            if (candidates.Count < remainingLimit)
            {
                throw new SelectionGroupException(
                    $"分组「{group.Name}」可用课程数量不足（需再选 {remainingLimit} 门，可用 {candidates.Count} 门）");
            }

            effectiveGroups.Add(new SelectionGroup(
                group.Name,
                remainingLimit,
                candidates.Select(course => course.CourseId).ToArray()));
            scheduledCourses.AddRange(candidates);
        }

        // Exclude every member of every configured group (including satisfied or already-succeeded
        // members) so grouped courses can never leak out as independent ungrouped courses.
        var ungroupedCourses = new List<Course>();
        var seenUngrouped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var course in favorites)
        {
            if (course is null || string.IsNullOrWhiteSpace(course.CourseId))
            {
                continue;
            }

            var id = course.CourseId.Trim();
            if (allGroupedIds.Contains(id) || !seenUngrouped.Add(id))
            {
                continue;
            }

            ungroupedCourses.Add(course);
        }

        var priority = priorityCourseId?.Trim();
        if (!string.IsNullOrEmpty(priority) && ungroupedCourses.Count > 1)
        {
            ungroupedCourses = ungroupedCourses
                .OrderByDescending(course => string.Equals(course.CourseId.Trim(), priority, StringComparison.Ordinal))
                .ToList();
        }

        scheduledCourses.AddRange(ungroupedCourses);
        return new SelectionGroupSchedule(
            scheduledCourses,
            effectiveGroups,
            satisfiedGroups,
            ungroupedCourses.Count);
    }

    internal SelectionGroupLoadResult Load(string account, string batchId)
    {
        var path = GetFilePath(account, batchId);
        lock (gate)
        {
            return LoadLocked(path);
        }
    }

    internal void SavePlan(string account, string batchId, SelectionPlan plan)
    {
        var normalized = NormalizeAndValidate(plan);
        var path = GetFilePath(account, batchId);

        lock (gate)
        {
            var existing = LoadLocked(path);
            if (existing.Status == SelectionPlanStatus.Corrupt)
            {
                // Never silently drop a corrupted file because it may hold prior success records.
                throw new SelectionGroupException(
                    existing.Error ?? "现有分组记录已损坏，无法保留已选记录");
            }

            var succeeded = existing.Status == SelectionPlanStatus.Valid
                ? existing.SucceededCourseIds
                : new HashSet<string>(StringComparer.Ordinal);

            WriteAtomicLocked(path, normalized, succeeded);
        }
    }

    internal void RecordSucceeded(string account, string batchId, string courseId)
    {
        var id = courseId?.Trim() ?? string.Empty;
        if (id.Length == 0)
        {
            return;
        }

        var path = GetFilePath(account, batchId);
        lock (gate)
        {
            var existing = LoadLocked(path);
            if (existing.Status == SelectionPlanStatus.Missing)
            {
                return;
            }
            if (existing.Status == SelectionPlanStatus.Corrupt)
            {
                throw new SelectionGroupException(
                    existing.Error ?? "分组记录已损坏，无法更新已选记录");
            }

            if (existing.SucceededCourseIds.Add(id))
            {
                WriteAtomicLocked(path, existing.Plan, existing.SucceededCourseIds);
            }
        }
    }

    internal void ForgetSucceeded(string account, string batchId, string courseId)
    {
        var id = courseId?.Trim() ?? string.Empty;
        if (id.Length == 0)
        {
            return;
        }

        var path = GetFilePath(account, batchId);
        lock (gate)
        {
            var existing = LoadLocked(path);
            if (existing.Status == SelectionPlanStatus.Missing)
            {
                return;
            }
            if (existing.Status == SelectionPlanStatus.Corrupt)
            {
                throw new SelectionGroupException(
                    existing.Error ?? "分组记录已损坏，无法移除已选记录");
            }

            if (existing.SucceededCourseIds.Remove(id))
            {
                WriteAtomicLocked(path, existing.Plan, existing.SucceededCourseIds);
            }
        }
    }

    private static SelectionGroupLoadResult LoadLocked(string path)
    {
        if (!File.Exists(path))
        {
            return new SelectionGroupLoadResult(
                SelectionPlanStatus.Missing,
                new SelectionPlan(false, []),
                new HashSet<string>(StringComparer.Ordinal));
        }

        try
        {
            var raw = File.ReadAllText(path, Encoding.UTF8);
            var root = JObject.Parse(raw, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });

            if (root["version"] is not { Type: JTokenType.Integer } versionToken ||
                versionToken.Value<int>() != CurrentVersion)
            {
                return Corrupt("分组配置版本不受支持");
            }

            if (root["enabled"] is not { Type: JTokenType.Boolean } enabledToken)
            {
                return Corrupt("分组配置缺少有效的启用标志");
            }

            if (root["groups"] is not JArray groupsArray)
            {
                return Corrupt("分组配置缺少有效的分组列表");
            }

            var groups = new SelectionGroup[groupsArray.Count];
            for (var i = 0; i < groupsArray.Count; i++)
            {
                if (groupsArray[i] is not JObject groupObj)
                {
                    return Corrupt("分组配置项格式无效");
                }

                if (groupObj["name"] is not { Type: JTokenType.String } nameToken)
                {
                    return Corrupt("分组名称格式无效");
                }

                if (groupObj["limit"] is not { Type: JTokenType.Integer } limitToken)
                {
                    return Corrupt("分组目标门数格式无效");
                }

                var rawLimit = limitToken.Value<long>();
                if (rawLimit < int.MinValue || rawLimit > int.MaxValue)
                {
                    return Corrupt("分组目标门数超出范围");
                }

                if (groupObj["courseIds"] is not JArray courseArray)
                {
                    return Corrupt("分组课程列表格式无效");
                }

                var courseIds = new string[courseArray.Count];
                for (var j = 0; j < courseArray.Count; j++)
                {
                    if (courseArray[j] is not { Type: JTokenType.String } idToken)
                    {
                        return Corrupt("分组课程编号格式无效");
                    }

                    courseIds[j] = idToken.Value<string>() ?? string.Empty;
                }

                groups[i] = new SelectionGroup(
                    nameToken.Value<string>() ?? string.Empty,
                    (int)rawLimit,
                    courseIds);
            }

            var succeeded = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetValue("succeededCourseIds", out var succeededToken))
            {
                if (succeededToken is not JArray succeededArray)
                {
                    return Corrupt("分组已选记录格式无效");
                }

                foreach (var item in succeededArray)
                {
                    if (item is not { Type: JTokenType.String } idToken)
                    {
                        return Corrupt("分组已选记录包含无效课程编号");
                    }

                    var id = (idToken.Value<string>() ?? string.Empty).Trim();
                    if (id.Length > 0)
                    {
                        succeeded.Add(id);
                    }
                }
            }

            var validatedPlan = NormalizeAndValidate(
                new SelectionPlan(enabledToken.Value<bool>(), groups));
            return new SelectionGroupLoadResult(
                SelectionPlanStatus.Valid,
                validatedPlan,
                succeeded);
        }
        catch (SelectionGroupException error)
        {
            return Corrupt(error.Message);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or OverflowException or FormatException)
        {
            return Corrupt("分组配置文件已损坏或无法读取");
        }
    }

    private static SelectionGroupLoadResult Corrupt(string error) =>
        new(
            SelectionPlanStatus.Corrupt,
            new SelectionPlan(true, []),
            new HashSet<string>(StringComparer.Ordinal),
            error);

    private void WriteAtomicLocked(string path, SelectionPlan plan, HashSet<string> succeededCourseIds)
    {
        Directory.CreateDirectory(directory);

        var root = new JObject
        {
            ["version"] = CurrentVersion,
            ["enabled"] = plan.Enabled,
            ["groups"] = new JArray(plan.Groups.Select(group => new JObject
            {
                ["name"] = group.Name,
                ["limit"] = group.Limit,
                ["courseIds"] = new JArray(group.CourseIds)
            })),
            ["succeededCourseIds"] = new JArray(succeededCourseIds.OrderBy(id => id, StringComparer.Ordinal))
        };

        var json = root.ToString(Formatting.Indented);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
