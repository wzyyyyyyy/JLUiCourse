using iCourse.Models;
using System.Text;
using System.Text.RegularExpressions;

namespace iCourse.Services;

public static class ScheduleAdvisor
{
    private const int MinWeek = 1;
    private const int MaxWeek = 52;
    private const int MinPeriod = 1;
    private const int MaxPeriod = 20;

    private static readonly char[] SegmentSeparators = [';', '；', '\r', '\n', '|'];
    private static readonly string[] WeekdayNames = ["", "周一", "周二", "周三", "周四", "周五", "周六", "周日"];

    private static readonly Regex BrTagPattern = new(
        @"<\s*br\s*/?\s*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TokenPattern = new(
        @"(?<week>(?:第\s*)?(?<weekBody>\d+(?:\s*-\s*\d+)?(?:\s*,\s*\d+(?:\s*-\s*\d+)?)*)\s*(?:[\(\[]?\s*(?<weekParityBefore>单|双)\s*[\)\]]?\s*)?周(?:\s*[\(\[]?\s*(?<weekParityAfter>单周?|双周?)\s*[\)\]]?)?)" +
        @"|(?<day>星期(?<dayVal1>[一二三四五六日天1-7])|周(?<dayVal2>[一二三四五六日天]))" +
        @"|(?<period>第?\s*(?<periodStart>\d+)\s*节\s*-\s*第?\s*(?<periodEnd>\d+)\s*节|第?\s*(?<periodBody>\d+(?:\s*-\s*\d+)?(?:\s*,\s*\d+(?:\s*-\s*\d+)?)*)\s*节)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UnparsedHintPattern = new(
        @"星期|单周|双周|大节|节|\d{1,2}:\d{2}|未排|待定|待排|另行通知|不固定|自主|周[一二三四五六日天\d]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Describe(
        IReadOnlyList<Course>? favorites,
        IReadOnlyList<Course>? enrolled,
        IReadOnlyList<Course>? recommended,
        bool includeHeader = true)
    {
        var favItems = ParseList(favorites ?? [], CourseSource.Favorite);
        var enrItems = ParseList(enrolled ?? [], CourseSource.Enrolled);
        var recItems = ParseList(recommended ?? [], CourseSource.Recommended);

        var rawFavEnr = FindCrossConflicts(favItems, enrItems);
        var rawFavRec = FindCrossConflicts(favItems, recItems);
        var rawFavFav = FindSelfConflicts(favItems);
        var rawEnrRec = FindCrossConflicts(enrItems, recItems);

        var fallbackIds = new Dictionary<Course, string>(ReferenceEqualityComparer.Instance);
        var seenGlobal = new HashSet<GlobalConflictKey>();

        // Global deduplication in strict priority order:
        // 1. 收藏与已选  2. 收藏与推荐  3. 收藏之间  4. 已选与推荐
        var favEnrConflicts = DedupeGlobal(rawFavEnr, seenGlobal, fallbackIds);
        var favRecConflicts = DedupeGlobal(rawFavRec, seenGlobal, fallbackIds);
        var favFavConflicts = DedupeGlobal(rawFavFav, seenGlobal, fallbackIds);
        var enrRecConflicts = DedupeGlobal(rawEnrRec, seenGlobal, fallbackIds);

        var allConflictedPairs = BuildConflictedAdjacency(
            rawFavEnr.Concat(rawFavRec).Concat(rawFavFav).Concat(rawEnrRec),
            fallbackIds);

        var totalConflicts =
            favEnrConflicts.Count +
            favRecConflicts.Count +
            favFavConflicts.Count +
            enrRecConflicts.Count;

        var incomplete = favItems
            .Concat(enrItems)
            .Concat(recItems)
            .Where(item => item.Status != ParseStatus.Complete)
            .ToList();

        var checkedPairs = new List<string>();
        var uncheckedPairs = new List<string>();

        if (favItems.Count > 0 && enrItems.Count > 0)
        {
            checkedPairs.Add("收藏与已选");
        }
        else
        {
            uncheckedPairs.Add("收藏与已选");
        }

        var recUncovered = recommended is null || recItems.Count == 0;
        if (favItems.Count > 0 && recItems.Count > 0)
        {
            checkedPairs.Add("收藏与推荐（非已选）");
        }

        if (favItems.Count >= 2)
        {
            checkedPairs.Add("收藏之间");
        }
        else
        {
            uncheckedPairs.Add("收藏之间");
        }

        if (enrItems.Count > 0 && recItems.Count > 0)
        {
            checkedPairs.Add("已选与推荐（非已选）");
        }

        uncheckedPairs.Add("已选课程内部");
        if (recommended is null)
        {
            uncheckedPairs.Add("推荐相关组合（推荐未读取，未覆盖）");
        }
        else if (recItems.Count == 0)
        {
            uncheckedPairs.Add("推荐相关组合（推荐为空，未覆盖）");
        }
        else
        {
            uncheckedPairs.Add("推荐课程内部");
        }

        var sb = new StringBuilder();
        if (includeHeader)
        {
        sb.AppendLine($"时间冲突检查（收藏 {FormatCount(favorites, favItems.Count)}，已选 {FormatCount(enrolled, enrItems.Count)}，推荐 {FormatCount(recommended, recItems.Count)}）");
        sb.AppendLine($"已检查组合：{(checkedPairs.Count > 0 ? string.Join("、", checkedPairs) : "无")}");
        sb.AppendLine($"未检查组合：{string.Join("、", uncheckedPairs)}");

        if (recItems.Count > 0)
        {
            sb.AppendLine("说明：推荐课程非已选，仅供选课参考。");
        }
        else if (recommended is null)
        {
            sb.AppendLine("提示：推荐课程未读取，推荐相关组合未覆盖。");
        }
        else
        {
            sb.AppendLine("提示：推荐课程为空，推荐相关组合未覆盖。");
        }

        if (favorites is null)
        {
            sb.AppendLine("提示：收藏课程未读取，无法完成收藏冲突检查。");
        }
        else if (favItems.Count == 0)
        {
            sb.AppendLine("提示：未提供收藏课程或收藏为空，无法完成收藏冲突检查。");
        }

        if (enrolled is null)
        {
            sb.AppendLine("提示：已选课程未读取，无法判定与已选课程是否冲突。");
        }
        else if (enrItems.Count == 0)
        {
            sb.AppendLine("提示：未提供已选课程或已选为空，无法判定与已选课程是否冲突。");
        }
        }

        AppendConflictSection(sb, "【收藏与已选冲突（优先·按教学班）】", favEnrConflicts, favItems, enrItems, allConflictedPairs, fallbackIds, includeNonEnrolledTag: false, showSiblingHints: false);
        AppendConflictSection(sb, "【收藏与推荐冲突（优先·推荐非已选·按教学班）】", favRecConflicts, favItems, recItems, allConflictedPairs, fallbackIds, includeNonEnrolledTag: true, showSiblingHints: true);
        AppendConflictSection(sb, "【次要：收藏之间冲突（按教学班）】", favFavConflicts, favItems, favItems, allConflictedPairs, fallbackIds, includeNonEnrolledTag: false, showSiblingHints: false);
        AppendConflictSection(sb, "【次要：已选与推荐冲突（推荐非已选·按教学班）】", enrRecConflicts, enrItems, recItems, allConflictedPairs, fallbackIds, includeNonEnrolledTag: true, showSiblingHints: false);

        if (incomplete.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【数据缺失或解析不全（不能据此判定无冲突）】");
            foreach (var item in incomplete)
            {
                var raw = string.IsNullOrWhiteSpace(item.RawLocation) ? "（空）" : Truncate(item.RawLocation, 80);
                sb.AppendLine($"- [{SourceLabel(item.Source)}] {FormatCourse(item.Course)}：{item.Issue}｜原文：{raw}");
            }
        }

        sb.AppendLine();
        var checkedSummary = checkedPairs.Count > 0 ? string.Join("、", checkedPairs) : "无";
        var uncheckedSummary = string.Join("、", uncheckedPairs);
        var hasDataGap = incomplete.Count > 0 || favorites is null || enrolled is null || favItems.Count == 0 || enrItems.Count == 0;

        if (checkedPairs.Count == 0)
        {
            sb.Append($"结论：暂无可比较的课程组合；未检查：{uncheckedSummary}，不能误报无冲突，请以官网课表为准。");
        }
        else if (totalConflicts > 0 && (hasDataGap || recommended is null))
        {
            var detailParts = new List<string>();
            if (incomplete.Count > 0)
            {
                detailParts.Add($"另有 {incomplete.Count} 门课程时间缺失或解析不全");
            }

            if (favorites is null || enrolled is null)
            {
                detailParts.Add("部分课程来源未读取");
            }

            var detailText = detailParts.Count > 0 ? $"；{string.Join("，", detailParts)}，不能判定其余课程无冲突" : string.Empty;
            sb.Append($"结论：仅在已检查的{checkedSummary}中共发现 {totalConflicts} 处重叠；未检查：{uncheckedSummary}{detailText}，请以官网课表为准。");
        }
        else if (totalConflicts > 0)
        {
            sb.Append($"结论：仅在已检查的{checkedSummary}中共发现 {totalConflicts} 处重叠；未检查：{uncheckedSummary}，请以官网课表为准。");
        }
        else if (hasDataGap)
        {
            sb.Append($"结论：仅在已检查的{checkedSummary}已解析时段内暂未发现重叠；未检查：{uncheckedSummary}；存在数据缺失或解析不全，不能误报无冲突，请以官网课表为准。");
        }
        else
        {
            sb.Append($"结论：仅在已检查的{checkedSummary}中未发现重叠；未检查：{uncheckedSummary}，请以官网课表为准。");
        }

        return sb.ToString();
    }

    private static string FormatCount(IReadOnlyList<Course>? source, int parsedCount) =>
        source is null ? "未读取" : $"{parsedCount} 个教学班";

    private static List<ParsedCourse> ParseList(IReadOnlyList<Course> courses, CourseSource source)
    {
        var result = new List<ParsedCourse>(courses.Count);
        foreach (var course in courses)
        {
            if (course is null)
            {
                continue;
            }

            result.Add(ParseCourse(course, source));
        }

        return result;
    }

    private static ParsedCourse ParseCourse(Course course, CourseSource source)
    {
        var raw = course.ClassLocation?.Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            return new ParsedCourse(course, source, raw, [], ParseStatus.Missing, "缺少上课时间");
        }

        var normalized = NormalizeText(BrTagPattern.Replace(raw, "\n"));
        var chunks = normalized.Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var slots = new List<ScheduleSlot>();
        var issues = new List<string>();

        foreach (var chunk in chunks)
        {
            if (chunk.Length == 0)
            {
                continue;
            }

            ParseChunk(chunk, slots, issues);
        }

        if (slots.Count == 0)
        {
            var reason = issues.Count > 0
                ? string.Join("；", issues.Distinct(StringComparer.Ordinal))
                : "无法解析上课时间";
            return new ParsedCourse(course, source, raw, [], ParseStatus.Unparsed, reason);
        }

        if (issues.Count > 0)
        {
            return new ParsedCourse(
                course,
                source,
                raw,
                slots,
                ParseStatus.Partial,
                string.Join("；", issues.Distinct(StringComparer.Ordinal)));
        }

        return new ParsedCourse(course, source, raw, slots, ParseStatus.Complete, string.Empty);
    }

    private static void ParseChunk(string chunk, List<ScheduleSlot> slots, List<string> issues)
    {
        var matches = TokenPattern.Matches(chunk);
        if (matches.Count == 0)
        {
            issues.Add("含无法识别的时间段");
            return;
        }

        var consumed = new bool[chunk.Length];
        var currentWeeks = new SortedSet<int>();
        var hasExplicitWeeks = false;
        var currentWeekdays = new List<int>();
        var clauseCompleted = false;
        var chunkEmitted = false;
        var sawUnmatchedWeek = false;
        var sawUnmatchedDay = false;
        var sawInvalidToken = false;

        foreach (Match match in matches)
        {
            for (var i = match.Index; i < match.Index + match.Length; i++)
            {
                consumed[i] = true;
            }

            if (match.Groups["week"].Success)
            {
                var parityToken = match.Groups["weekParityBefore"].Success
                    ? match.Groups["weekParityBefore"].Value
                    : match.Groups["weekParityAfter"].Value;
                var parity = ParseParity(parityToken);
                var weeks = ParseNumberSet(match.Groups["weekBody"].Value, MinWeek, MaxWeek, parity);
                if (weeks.Count == 0)
                {
                    sawInvalidToken = true;
                    issues.Add("周次范围无效");
                    continue;
                }

                if (clauseCompleted)
                {
                    currentWeeks.Clear();
                    currentWeekdays.Clear();
                    clauseCompleted = false;
                }

                currentWeeks.UnionWith(weeks);
                hasExplicitWeeks = true;
                sawUnmatchedWeek = true;
            }
            else if (match.Groups["day"].Success)
            {
                var dayText = match.Groups["dayVal1"].Success
                    ? match.Groups["dayVal1"].Value
                    : match.Groups["dayVal2"].Value;
                var day = ParseWeekday(dayText);
                if (day == 0)
                {
                    sawInvalidToken = true;
                    issues.Add("星期无法识别");
                    continue;
                }

                if (clauseCompleted)
                {
                    currentWeekdays.Clear();
                    clauseCompleted = false;
                }

                if (!currentWeekdays.Contains(day))
                {
                    currentWeekdays.Add(day);
                }

                sawUnmatchedDay = true;
            }
            else if (match.Groups["period"].Success)
            {
                var periods = match.Groups["periodStart"].Success
                    ? ParseNumberSet(
                        $"{match.Groups["periodStart"].Value}-{match.Groups["periodEnd"].Value}",
                        MinPeriod,
                        MaxPeriod,
                        WeekParity.All)
                    : ParseNumberSet(match.Groups["periodBody"].Value, MinPeriod, MaxPeriod, WeekParity.All);
                if (periods.Count == 0)
                {
                    sawInvalidToken = true;
                    issues.Add("节次范围无效");
                    continue;
                }

                if (currentWeekdays.Count == 0)
                {
                    issues.Add("缺少星期");
                    continue;
                }

                if (!hasExplicitWeeks)
                {
                    issues.Add("缺少周次");
                }

                var weekSnapshot = hasExplicitWeeks ? new SortedSet<int>(currentWeeks) : new SortedSet<int>();
                foreach (var day in currentWeekdays)
                {
                    slots.Add(new ScheduleSlot(weekSnapshot, hasExplicitWeeks, day, new SortedSet<int>(periods)));
                }

                chunkEmitted = true;
                clauseCompleted = true;
                sawUnmatchedWeek = false;
                sawUnmatchedDay = false;
            }
        }

        if (!chunkEmitted)
        {
            if (sawUnmatchedDay)
            {
                issues.Add("缺少节次");
            }
            else if (sawUnmatchedWeek && !sawInvalidToken)
            {
                issues.Add("缺少星期或节次");
            }
            else if (!sawInvalidToken)
            {
                issues.Add("含未完整识别的时间段");
            }
        }
        else if (sawUnmatchedWeek || sawUnmatchedDay)
        {
            issues.Add("含未完整识别的时间段");
        }

        var remainderBuilder = new StringBuilder(chunk.Length);
        for (var i = 0; i < chunk.Length; i++)
        {
            remainderBuilder.Append(consumed[i] ? ' ' : chunk[i]);
        }

        if (UnparsedHintPattern.IsMatch(remainderBuilder.ToString()))
        {
            issues.Add("含未识别的时间描述");
        }
    }

    private static List<ConflictEntry> FindSelfConflicts(IReadOnlyList<ParsedCourse> items)
    {
        var conflicts = new List<ConflictEntry>();
        for (var i = 0; i < items.Count; i++)
        {
            for (var j = i + 1; j < items.Count; j++)
            {
                if (IsSameCourse(items[i].Course, items[j].Course))
                {
                    continue;
                }

                CollectPairConflicts(items[i], items[j], conflicts);
            }
        }

        return conflicts;
    }

    private static List<ConflictEntry> FindCrossConflicts(
        IReadOnlyList<ParsedCourse> left,
        IReadOnlyList<ParsedCourse> right)
    {
        var conflicts = new List<ConflictEntry>();
        foreach (var a in left)
        {
            foreach (var b in right)
            {
                if (IsSameCourse(a.Course, b.Course))
                {
                    continue;
                }

                CollectPairConflicts(a, b, conflicts);
            }
        }

        return conflicts;
    }

    private static bool IsSameCourse(Course a, Course b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        var idA = a.CourseId?.Trim() ?? string.Empty;
        var idB = b.CourseId?.Trim() ?? string.Empty;
        return idA.Length > 0 && idB.Length > 0 && string.Equals(idA, idB, StringComparison.Ordinal);
    }

    private static void CollectPairConflicts(ParsedCourse a, ParsedCourse b, List<ConflictEntry> output)
    {
        if (a.Slots.Count == 0 || b.Slots.Count == 0)
        {
            return;
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slotA in a.Slots)
        {
            foreach (var slotB in b.Slots)
            {
                if (slotA.Weekday != slotB.Weekday)
                {
                    continue;
                }

                var commonPeriods = new SortedSet<int>(slotA.Periods);
                commonPeriods.IntersectWith(slotB.Periods);
                if (commonPeriods.Count == 0)
                {
                    continue;
                }

                string weekText;
                if (slotA.HasExplicitWeeks && slotB.HasExplicitWeeks)
                {
                    var commonWeeks = new SortedSet<int>(slotA.Weeks);
                    commonWeeks.IntersectWith(slotB.Weeks);
                    if (commonWeeks.Count == 0)
                    {
                        continue;
                    }

                    weekText = FormatWeeks(commonWeeks);
                }
                else
                {
                    weekText = "周次未注明（保守按可能重合提示）";
                }

                var periodText = FormatPeriods(commonPeriods);
                var dayText = WeekdayNames[slotA.Weekday];
                var dedupeKey = $"{dayText}|{periodText}|{weekText}";
                if (seenKeys.Add(dedupeKey))
                {
                    output.Add(new ConflictEntry(a, b, dayText, periodText, weekText));
                }
            }
        }
    }

    private static List<ConflictEntry> DedupeGlobal(
        IReadOnlyList<ConflictEntry> entries,
        HashSet<GlobalConflictKey> seenGlobal,
        Dictionary<Course, string> fallbackIds)
    {
        var result = new List<ConflictEntry>(entries.Count);
        foreach (var entry in entries)
        {
            var keyA = ResolveCourseKey(entry.Left.Course, fallbackIds);
            var keyB = ResolveCourseKey(entry.Right.Course, fallbackIds);
            var (first, second) = string.CompareOrdinal(keyA, keyB) <= 0 ? (keyA, keyB) : (keyB, keyA);
            var globalKey = new GlobalConflictKey(first, second, entry.DayText, entry.PeriodText, entry.WeekText);
            if (seenGlobal.Add(globalKey))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private static Dictionary<string, HashSet<string>> BuildConflictedAdjacency(
        IEnumerable<ConflictEntry> conflicts,
        Dictionary<Course, string> fallbackIds)
    {
        var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void AddEdge(string from, string to)
        {
            if (!adjacency.TryGetValue(from, out var neighbors))
            {
                neighbors = new HashSet<string>(StringComparer.Ordinal);
                adjacency[from] = neighbors;
            }

            neighbors.Add(to);
        }

        foreach (var conflict in conflicts)
        {
            var keyA = ResolveCourseKey(conflict.Left.Course, fallbackIds);
            var keyB = ResolveCourseKey(conflict.Right.Course, fallbackIds);
            AddEdge(keyA, keyB);
            AddEdge(keyB, keyA);
        }

        return adjacency;
    }

    private static string ResolveCourseKey(Course course, Dictionary<Course, string> fallbackIds)
    {
        var id = course.CourseId?.Trim() ?? string.Empty;
        if (id.Length > 0)
        {
            return "id:" + id;
        }

        if (!fallbackIds.TryGetValue(course, out var fallback))
        {
            fallback = "obj:" + fallbackIds.Count;
            fallbackIds[course] = fallback;
        }

        return fallback;
    }

    private static void AppendConflictSection(
        StringBuilder sb,
        string header,
        IReadOnlyList<ConflictEntry> conflicts,
        IReadOnlyList<ParsedCourse> leftPool,
        IReadOnlyList<ParsedCourse> rightPool,
        Dictionary<string, HashSet<string>> allConflictedPairs,
        Dictionary<Course, string> fallbackIds,
        bool includeNonEnrolledTag,
        bool showSiblingHints)
    {
        if (conflicts.Count == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine(header);
        sb.AppendLine("注：以下仅表示具体教学班时间重叠，不代表整门课程均冲突。");

        foreach (var conflict in conflicts)
        {
            var rightLabel = FormatWithSourceTag(conflict.Right, includeNonEnrolledTag);
            sb.AppendLine($"- {FormatCourse(conflict.Left.Course)} ↔ {rightLabel}：{conflict.DayText} {conflict.PeriodText}，重合周次：{conflict.WeekText}");
        }

        // Only emit sibling teaching-class hints for cross-source favorite vs recommended comparisons.
        if (showSiblingHints && !ReferenceEquals(leftPool, rightPool))
        {
            AppendSiblingHints(sb, conflicts, c => c.Left, c => c.Right, rightPool, allConflictedPairs, fallbackIds, includeNonEnrolledTag);
            AppendSiblingHints(sb, conflicts, c => c.Right, c => c.Left, leftPool, allConflictedPairs, fallbackIds, includeNonEnrolledTag);
        }
    }

    private static void AppendSiblingHints(
        StringBuilder sb,
        IReadOnlyList<ConflictEntry> conflicts,
        Func<ConflictEntry, ParsedCourse> opponentSelector,
        Func<ConflictEntry, ParsedCourse> targetSelector,
        IReadOnlyList<ParsedCourse> targetPool,
        Dictionary<string, HashSet<string>> allConflictedPairs,
        Dictionary<Course, string> fallbackIds,
        bool includeNonEnrolledTag)
    {
        var emittedByOpponent = new Dictionary<Course, HashSet<string>>(ReferenceEqualityComparer.Instance);
        foreach (var conflict in conflicts)
        {
            var opponent = opponentSelector(conflict);
            var target = targetSelector(conflict);
            var targetId = target.Course.CourseId?.Trim() ?? string.Empty;
            var baseName = GetBaseCourseName(target.Course);
            if (targetId.Length == 0 || baseName.Length == 0)
            {
                continue;
            }

            if (!emittedByOpponent.TryGetValue(opponent.Course, out var seenBaseNames))
            {
                seenBaseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                emittedByOpponent[opponent.Course] = seenBaseNames;
            }

            if (!seenBaseNames.Add(baseName))
            {
                continue;
            }

            var opponentKey = ResolveCourseKey(opponent.Course, fallbackIds);
            var conflictedNeighborKeys = allConflictedPairs.GetValueOrDefault(opponentKey);
            var siblings = targetPool
                .Where(candidate =>
                {
                    var candidateId = candidate.Course.CourseId?.Trim() ?? string.Empty;
                    if (candidateId.Length == 0
                        || string.Equals(candidateId, targetId, StringComparison.Ordinal)
                        || IsSameCourse(candidate.Course, opponent.Course)
                        || !string.Equals(GetBaseCourseName(candidate.Course), baseName, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    var candidateKey = ResolveCourseKey(candidate.Course, fallbackIds);
                    return conflictedNeighborKeys is null || !conflictedNeighborKeys.Contains(candidateKey);
                })
                .DistinctBy(candidate => candidate.Course.CourseId?.Trim(), StringComparer.Ordinal)
                .ToList();

            if (siblings.Count == 0)
            {
                continue;
            }

            var opponentLabel = FormatWithSourceTag(opponent, includeNonEnrolledTag);
            var opponentComplete = opponent.Status == ParseStatus.Complete;

            var nonOverlapping = opponentComplete
                ? siblings.Where(s => s.Status == ParseStatus.Complete).ToList()
                : [];
            var unverified = opponentComplete
                ? siblings.Where(s => s.Status != ParseStatus.Complete).ToList()
                : siblings;

            if (nonOverlapping.Count > 0)
            {
                var names = string.Join("；", nonOverlapping.Select(s => FormatWithSourceTag(s, includeNonEnrolledTag)));
                sb.AppendLine($"  ↳ 同名课程中与 {opponentLabel} 无重叠的其他教学班：{names}");
            }

            if (unverified.Count > 0)
            {
                var names = string.Join("；", unverified.Select(s => FormatWithSourceTag(s, includeNonEnrolledTag)));
                sb.AppendLine($"  ↳ 同名课程中时间待核对的其他教学班（不能判定与 {opponentLabel} 无冲突）：{names}");
            }
        }
    }

    private static string FormatWithSourceTag(ParsedCourse item, bool includeNonEnrolledTag) =>
        includeNonEnrolledTag && item.Source == CourseSource.Recommended
            ? $"[推荐（非已选）] {FormatCourse(item.Course)}"
            : FormatCourse(item.Course);

    private static string GetBaseCourseName(Course course)
    {
        var name = course.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return string.Empty;
        }

        // Course(JToken) appends " [KXH]" when a class number is present.
        var bracketIndex = name.LastIndexOf(" [", StringComparison.Ordinal);
        if (bracketIndex > 0 && name.EndsWith(']'))
        {
            return name[..bracketIndex].Trim();
        }

        return name;
    }

    private static SortedSet<int> ParseNumberSet(string body, int min, int max, WeekParity parity)
    {
        var result = new SortedSet<int>();
        var parts = body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var dashIndex = part.IndexOf('-');
            if (dashIndex < 0)
            {
                if (!int.TryParse(part, out var single) || single < min || single > max)
                {
                    return [];
                }

                if (MatchesParity(single, parity))
                {
                    result.Add(single);
                }
            }
            else
            {
                var left = part[..dashIndex].Trim();
                var right = part[(dashIndex + 1)..].Trim();
                if (!int.TryParse(left, out var start)
                    || !int.TryParse(right, out var end)
                    || start > end
                    || start < min
                    || end > max)
                {
                    return [];
                }

                for (var n = start; n <= end; n++)
                {
                    if (MatchesParity(n, parity))
                    {
                        result.Add(n);
                    }
                }
            }
        }

        return result;
    }

    private static WeekParity ParseParity(string token) => token switch
    {
        "单" or "单周" => WeekParity.Odd,
        "双" or "双周" => WeekParity.Even,
        _ => WeekParity.All
    };

    private static bool MatchesParity(int week, WeekParity parity) => parity switch
    {
        WeekParity.Odd => week % 2 == 1,
        WeekParity.Even => week % 2 == 0,
        _ => true
    };

    private static int ParseWeekday(string value) => value switch
    {
        "一" or "1" => 1,
        "二" or "2" => 2,
        "三" or "3" => 3,
        "四" or "4" => 4,
        "五" or "5" => 5,
        "六" or "6" => 6,
        "日" or "天" or "7" => 7,
        _ => 0
    };

    private static string NormalizeText(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            sb.Append(ch switch
            {
                >= '０' and <= '９' => (char)(ch - '０' + '0'),
                '（' => '(',
                '）' => ')',
                '【' => '[',
                '】' => ']',
                '，' => ',',
                '～' or '~' or '—' or '–' or '－' => '-',
                '　' => ' ',
                _ => ch
            });
        }

        return sb.ToString();
    }

    private static string FormatWeeks(SortedSet<int> weeks)
    {
        if (weeks.Count >= 3 && weeks.All(w => w % 2 == 1) && IsStepSequence(weeks, 2))
        {
            return $"第{weeks.Min}-{weeks.Max}周(单)";
        }

        if (weeks.Count >= 3 && weeks.All(w => w % 2 == 0) && IsStepSequence(weeks, 2))
        {
            return $"第{weeks.Min}-{weeks.Max}周(双)";
        }

        return $"第{CompressRanges(weeks)}周";
    }

    private static string FormatPeriods(SortedSet<int> periods) =>
        $"第{CompressRanges(periods)}节";

    private static bool IsStepSequence(SortedSet<int> values, int step)
    {
        var prev = -1;
        foreach (var value in values)
        {
            if (prev >= 0 && value - prev != step)
            {
                return false;
            }

            prev = value;
        }

        return true;
    }

    private static string CompressRanges(SortedSet<int> values)
    {
        var ranges = new List<string>();
        var start = -1;
        var prev = -1;
        foreach (var value in values)
        {
            if (start < 0)
            {
                start = prev = value;
            }
            else if (value == prev + 1)
            {
                prev = value;
            }
            else
            {
                ranges.Add(start == prev ? $"{start}" : $"{start}-{prev}");
                start = prev = value;
            }
        }

        if (start >= 0)
        {
            ranges.Add(start == prev ? $"{start}" : $"{start}-{prev}");
        }

        return string.Join(",", ranges);
    }

    private static string FormatCourse(Course course)
    {
        var id = course.CourseId?.Trim() ?? string.Empty;
        var name = string.IsNullOrWhiteSpace(course.Name) ? id : course.Name.Trim();
        var teacher = string.IsNullOrWhiteSpace(course.TeacherName) ? "未提供" : course.TeacherName.Trim();

        if (id.Length == 0)
        {
            return $"{(name.Length > 0 ? name : "未命名课程")}（班号：未提供，教师：{teacher}）";
        }

        return string.Equals(name, id, StringComparison.Ordinal)
            ? $"班号：{id}（教师：{teacher}）"
            : $"{name}（班号：{id}，教师：{teacher}）";
    }

    private static string SourceLabel(CourseSource source) => source switch
    {
        CourseSource.Favorite => "收藏",
        CourseSource.Enrolled => "已选",
        CourseSource.Recommended => "推荐（非已选）",
        _ => "未知"
    };

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private enum WeekParity
    {
        All,
        Odd,
        Even
    }

    private enum CourseSource
    {
        Favorite,
        Enrolled,
        Recommended
    }

    private enum ParseStatus
    {
        Complete,
        Partial,
        Unparsed,
        Missing
    }

    private sealed record ScheduleSlot(
        SortedSet<int> Weeks,
        bool HasExplicitWeeks,
        int Weekday,
        SortedSet<int> Periods);

    private sealed record ParsedCourse(
        Course Course,
        CourseSource Source,
        string RawLocation,
        List<ScheduleSlot> Slots,
        ParseStatus Status,
        string Issue);

    private readonly record struct GlobalConflictKey(
        string FirstKey,
        string SecondKey,
        string DayText,
        string PeriodText,
        string WeekText);

    private sealed record ConflictEntry(
        ParsedCourse Left,
        ParsedCourse Right,
        string DayText,
        string PeriodText,
        string WeekText);
}
