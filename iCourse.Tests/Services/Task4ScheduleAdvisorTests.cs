using iCourse.Models;
using iCourse.Services;

namespace iCourse.Tests.Services;

public sealed class Task4ScheduleAdvisorTests
{
    private static Course MakeCourse(string id, string name, string classLocation, string teacher = "") => new()
    {
        CourseId = id,
        Name = name,
        TeacherName = teacher,
        ClassLocation = classLocation
    };

    [Fact]
    public void Describe_OddAndEvenWeeksDoNotConflict_AllParsedReportsNoConflict()
    {
        var fav = MakeCourse("F1", "高等数学", "1-16周(单) 星期一 1-2节 逸夫楼101", "张老师");
        var enr = MakeCourse("E1", "大学物理", "2-16周(双) 星期一 1-2节 逸夫楼102", "李老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], []);

        Assert.Contains("仅在已检查的收藏与已选中未发现重叠", report, StringComparison.Ordinal);
        Assert.Contains("未检查：收藏之间、已选课程内部、推荐相关组合（推荐为空，未覆盖）", report, StringComparison.Ordinal);
        Assert.DoesNotContain("2 门课程之间未发现时间冲突", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【收藏与已选冲突", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【数据缺失或解析不全", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_DetectsFavoriteVsEnrolledConflictAcrossOverlappingWeeksAndPeriods()
    {
        var fav = MakeCourse("F1", "线性代数", "1-16周(单) 星期一 第1-3节 三教101", "张老师");
        var enr = MakeCourse("E1", "大学英语", "1-10周 星期一 第2-4节 三教201", "李老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], []);

        Assert.Contains("【收藏与已选冲突（优先·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("线性代数（班号：F1，教师：张老师）", report, StringComparison.Ordinal);
        Assert.Contains("大学英语（班号：E1，教师：李老师）", report, StringComparison.Ordinal);
        Assert.Contains("周一 第2-3节", report, StringComparison.Ordinal);
        Assert.Contains("第1-9周(单)", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_SupportsMultiSegmentWeeksAndFullWidthChineseFormats()
    {
        var fav = MakeCourse("F1", "数据结构", "１－８周（单）,９－１６周（双） 星期三 第５－６节 经信C101; 3-5周 周五 7-8节 逸夫201", "王老师");
        var enrA = MakeCourse("E1", "操作系统", "10-12周(双) 周三 5-6节 经信A101", "赵老师");
        var enrB = MakeCourse("E2", "计算机网络", "4周 星期五 第8-9节 逸夫202", "孙老师");

        var report = ScheduleAdvisor.Describe([fav], [enrA, enrB], []);

        Assert.Contains("【收藏与已选冲突（优先·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("数据结构（班号：F1，教师：王老师） ↔ 操作系统（班号：E1，教师：赵老师）：周三 第5-6节，重合周次：第10,12周", report, StringComparison.Ordinal);
        Assert.Contains("数据结构（班号：F1，教师：王老师） ↔ 计算机网络（班号：E2，教师：孙老师）：周五 第8节，重合周次：第4周", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_SupportsInheritedWeeksAndMultipleWeekdaysInOneClause()
    {
        var fav = MakeCourse("F1", "离散数学", "1-16周 周一、周三 1-2节 教室A", "陈老师");
        var otherFav = MakeCourse("F2", "概率论", "1-8周 周三 2-3节 教室B", "周老师");

        var report = ScheduleAdvisor.Describe([fav, otherFav], [MakeCourse("E1", "体育", "1-16周 周五 9-10节 操场", "吴老师")], []);

        Assert.Contains("【次要：收藏之间冲突（按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("离散数学（班号：F1，教师：陈老师） ↔ 概率论（班号：F2，教师：周老师）：周三 第2节，重合周次：第1-8周", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_WeekGapAvoidsFalseConflict()
    {
        var fav = MakeCourse("F1", "软件工程", "1-8周,10-16周 星期二 3-4节 教室A", "甲老师");
        var enr = MakeCourse("E1", "数据库", "9周 星期二 3-4节 教室B", "乙老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], []);

        Assert.Contains("仅在已检查的收藏与已选中未发现重叠", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【收藏与已选冲突", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_ExcludesSelfByReferenceAndByCourseId()
    {
        var sharedFav = MakeCourse("SAME-1", "高等数学", "1-16周 星期一 1-2节 教室A", "张老师");
        var sameRefCopy = sharedFav;
        var sameIdEnrolled = MakeCourse("SAME-1", "高等数学", "1-16周 星期一 1-2节 教室A", "张老师");
        var sameIdRecommended = MakeCourse("SAME-1", "高等数学", "1-16周 星期一 1-2节 教室A", "张老师");

        var report = ScheduleAdvisor.Describe([sharedFav, sameRefCopy], [sameIdEnrolled], [sameIdRecommended]);

        Assert.DoesNotContain("【次要：收藏之间冲突", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【收藏与已选冲突", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【收藏与推荐冲突", report, StringComparison.Ordinal);
        Assert.Contains("仅在已检查的收藏与已选、收藏与推荐（非已选）、收藏之间、已选与推荐（非已选）中未发现重叠", report, StringComparison.Ordinal);
        Assert.Contains("未检查：已选课程内部、推荐课程内部", report, StringComparison.Ordinal);
        Assert.DoesNotContain("课程之间未发现时间冲突", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_RecommendedConflictsAreMarkedNonEnrolled()
    {
        var fav = MakeCourse("F1", "人工智能", "1-16周 星期四 5-6节 教室A", "张老师");
        var enr = MakeCourse("E1", "编译原理", "1-16周 星期五 1-2节 教室B", "李老师");
        var rec = MakeCourse("R1", "机器学习", "2-8周(双) 星期四 5-6节 教室C", "赵老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], [rec]);

        Assert.Contains("【收藏与推荐冲突（优先·推荐非已选·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("[推荐（非已选）] 机器学习（班号：R1，教师：赵老师）", report, StringComparison.Ordinal);
        Assert.Contains("非已选", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_PrioritizesFavoriteVsEnrolledAndRecommendedOverOtherCombinations()
    {
        var favA = MakeCourse("F1", "收藏课A", "1-16周 星期一 1-2节 教室A", "张老师");
        var favB = MakeCourse("F2", "收藏课B", "1-16周 星期一 1-2节 教室B", "李老师");
        var enr = MakeCourse("E1", "已选课", "1-16周 星期一 1-2节 教室C", "王老师");
        var rec = MakeCourse("R1", "推荐课", "1-16周 星期一 1-2节 教室D", "赵老师");

        var report = ScheduleAdvisor.Describe([favA, favB], [enr], [rec]);

        var favEnrIndex = report.IndexOf("【收藏与已选冲突（优先·按教学班）】", StringComparison.Ordinal);
        var favRecIndex = report.IndexOf("【收藏与推荐冲突（优先·推荐非已选·按教学班）】", StringComparison.Ordinal);
        var favFavIndex = report.IndexOf("【次要：收藏之间冲突（按教学班）】", StringComparison.Ordinal);
        var enrRecIndex = report.IndexOf("【次要：已选与推荐冲突（推荐非已选·按教学班）】", StringComparison.Ordinal);

        Assert.True(favEnrIndex >= 0);
        Assert.True(favRecIndex > favEnrIndex);
        Assert.True(favFavIndex > favRecIndex);
        Assert.True(enrRecIndex > favFavIndex);
    }

    [Fact]
    public void Describe_DistinguishesMultipleTeachingClassesOfSameCourseWithoutCondemningWholeCourse()
    {
        var fav = MakeCourse("F1", "高等数学", "1-16周 星期一 1-2节 教室A", "张老师");
        var enr = MakeCourse("E1", "大学物理", "1-16周 星期五 9-10节 教室B", "李老师");
        var recConflict = MakeCourse("JXB-R1", "机器学习 [01]", "1-16周 星期一 1-2节 教室C", "赵老师");
        var recClear = MakeCourse("JXB-R2", "机器学习 [02]", "1-16周 星期三 3-4节 教室D", "钱老师");
        var recUnparsed = MakeCourse("JXB-R3", "机器学习 [03]", "待定", "孙老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], [recConflict, recClear, recUnparsed]);

        Assert.Contains("不代表整门课程均冲突", report, StringComparison.Ordinal);
        Assert.Contains("机器学习 [01]（班号：JXB-R1，教师：赵老师）：周一 第1-2节", report, StringComparison.Ordinal);
        Assert.Contains("同名课程中与 高等数学（班号：F1，教师：张老师） 无重叠的其他教学班：[推荐（非已选）] 机器学习 [02]（班号：JXB-R2，教师：钱老师）", report, StringComparison.Ordinal);
        Assert.Contains("同名课程中时间待核对的其他教学班（不能判定与 高等数学（班号：F1，教师：张老师） 无冲突）：[推荐（非已选）] 机器学习 [03]（班号：JXB-R3，教师：孙老师）", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_SiblingHints_PartialOpponentNeverMarksOtherSideSiblingsAsNonOverlapping()
    {
        var partialFav = MakeCourse("F-PART", "高等数学 [01]", "1-16周 星期一 1-2节; 待排", "张老师");
        var recConflict = MakeCourse("R-1", "机器学习 [01]", "1-16周 星期一 1-2节 教室A", "赵老师");
        var recOtherComplete = MakeCourse("R-2", "机器学习 [02]", "1-16周 星期三 3-4节 教室B", "钱老师");

        var leftPartialReport = ScheduleAdvisor.Describe([partialFav], [], [recConflict, recOtherComplete]);
        Assert.DoesNotContain("无重叠的其他教学班", leftPartialReport, StringComparison.Ordinal);
        Assert.Contains("时间待核对的其他教学班（不能判定与 高等数学 [01]（班号：F-PART，教师：张老师） 无冲突）：[推荐（非已选）] 机器学习 [02]（班号：R-2，教师：钱老师）", leftPartialReport, StringComparison.Ordinal);

        var partialRec = MakeCourse("R-PART", "机器学习 [01]", "1-16周 星期一 1-2节; 待定", "赵老师");
        var favConflict = MakeCourse("F-1", "高等数学 [01]", "1-16周 星期一 1-2节 教室A", "张老师");
        var favOtherComplete = MakeCourse("F-2", "高等数学 [02]", "1-16周 星期三 3-4节 教室B", "李老师");

        var rightPartialReport = ScheduleAdvisor.Describe([favConflict, favOtherComplete], [], [partialRec]);
        Assert.DoesNotContain("无重叠的其他教学班", rightPartialReport, StringComparison.Ordinal);
        Assert.Contains("时间待核对的其他教学班（不能判定与 [推荐（非已选）] 机器学习 [01]（班号：R-PART，教师：赵老师） 无冲突）：高等数学 [02]（班号：F-2，教师：李老师）", rightPartialReport, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_SiblingHints_OnlyEmittedForFavoriteVsRecommended_NotInsideFavoritesOrOtherPairs()
    {
        var fav1 = MakeCourse("F-1", "线性代数 [01]", "1-16周 星期一 1-2节 教室A", "张老师");
        var fav2 = MakeCourse("F-2", "线性代数 [02]", "1-16周 星期三 3-4节 教室B", "李老师");
        var favOther = MakeCourse("F-3", "概率论", "1-16周 星期一 1-2节 教室C", "王老师");
        var enr1 = MakeCourse("E-1", "物理 [01]", "1-16周 星期一 1-2节 教室D", "甲老师");
        var enr2 = MakeCourse("E-2", "物理 [02]", "1-16周 星期五 5-6节 教室E", "乙老师");
        var recOverlapEnr = MakeCourse("R-1", "化学 [01]", "1-16周 星期二 1-2节 教室F", "丙老师");
        var rec2 = MakeCourse("R-2", "化学 [02]", "1-16周 星期四 7-8节 教室G", "丁老师");
        var enrOverlapRec = MakeCourse("E-3", "生物", "1-16周 星期二 1-2节 教室H", "戊老师");

        var report = ScheduleAdvisor.Describe(
            [fav1, fav2, favOther],
            [enr1, enr2, enrOverlapRec],
            [recOverlapEnr, rec2]);

        Assert.Contains("【收藏与已选冲突（优先·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("【次要：收藏之间冲突（按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("【次要：已选与推荐冲突（推荐非已选·按教学班）】", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【收藏与推荐冲突", report, StringComparison.Ordinal);
        Assert.DoesNotContain("同名课程中", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_MissingWeeksStillChecksConflictConservativelyAndNeverClaimsNoConflict()
    {
        var fav = MakeCourse("F1", "课程甲", "周一 1-2节 逸夫楼101", "甲老师");
        var enr = MakeCourse("E1", "课程乙", "1-8周(单) 星期一 1-2节 逸夫楼102", "乙老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], []);

        Assert.Contains("【收藏与已选冲突（优先·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("周次未注明", report, StringComparison.Ordinal);
        Assert.Contains("【数据缺失或解析不全", report, StringComparison.Ordinal);
        Assert.Contains("缺少周次", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("待定")]
    [InlineData("1-16周 星期一 1-2大节")]
    [InlineData("1-16周(单) 星期一 1-2节; 待排")]
    [InlineData("08:00-09:35 星期一")]
    public void Describe_MissingUnparsedOrPartialScheduleNeverFalselyReportsNoConflict(string badLocation)
    {
        var fav = MakeCourse("F1", "待核对课程", badLocation, "张老师");
        var enr = MakeCourse("E1", "正常课程", "1-16周 星期五 9-10节 教室A", "李老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], []);

        Assert.Contains("【数据缺失或解析不全", report, StringComparison.Ordinal);
        Assert.Contains("不能误报无冲突", report, StringComparison.Ordinal);
        Assert.Contains("待核对课程（班号：F1，教师：张老师）", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_EmptyFavoritesOrEnrolledNeverClaimsNoConflict()
    {
        var course = MakeCourse("C1", "正常课程", "1-16周 星期一 1-2节 教室A");

        var noEnrolled = ScheduleAdvisor.Describe([course], [], []);
        Assert.Contains("不能误报无冲突", noEnrolled, StringComparison.Ordinal);
        Assert.Contains("未提供已选课程", noEnrolled, StringComparison.Ordinal);

        var noFavorites = ScheduleAdvisor.Describe([], [course], []);
        Assert.Contains("不能误报无冲突", noFavorites, StringComparison.Ordinal);
        Assert.Contains("未提供收藏课程", noFavorites, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_MultipleSegmentsSeparatedByCommaWithNewWeekRange()
    {
        var fav = MakeCourse("F1", "电路原理", "1-8周 星期一 1-2节 教室A, 9-16周 星期三 3-4节 教室B", "甲老师");
        var enr = MakeCourse("E1", "模拟电子", "10-14周 星期三 3-4节 教室C", "乙老师");

        var report = ScheduleAdvisor.Describe([fav], [enr], []);

        Assert.Contains("【收藏与已选冲突（优先·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("电路原理（班号：F1，教师：甲老师） ↔ 模拟电子（班号：E1，教师：乙老师）：周三 第3-4节，重合周次：第10-14周", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_JluRealFormat_WeekGap7To11DoesNotFalseConflict()
    {
        var fav = MakeCourse("F1", "工程力学", "4-6周,12-19周 星期五 第5节-第6节 南岭-(一)-124", "张老师");
        var enrGap = MakeCourse("E1", "材料实验", "7-11周 星期五 第5节-第6节 中心-三教-201", "李老师");
        var enrOverlap = MakeCourse("E2", "机械设计", "12-14周 星期五 第5节-第6节 中心-三教-202", "王老师");

        var gapReport = ScheduleAdvisor.Describe([fav], [enrGap], []);
        Assert.Contains("仅在已检查的收藏与已选中未发现重叠", gapReport, StringComparison.Ordinal);
        Assert.DoesNotContain("【收藏与已选冲突", gapReport, StringComparison.Ordinal);
        Assert.DoesNotContain("【数据缺失或解析不全", gapReport, StringComparison.Ordinal);

        var overlapReport = ScheduleAdvisor.Describe([fav], [enrOverlap], []);
        Assert.Contains("【收藏与已选冲突（优先·按教学班）】", overlapReport, StringComparison.Ordinal);
        Assert.Contains("工程力学（班号：F1，教师：张老师） ↔ 机械设计（班号：E2，教师：王老师）：周五 第5-6节，重合周次：第12-14周", overlapReport, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_MultiSegmentWithBrTagsAndNewlines()
    {
        var fav = MakeCourse(
            "F1",
            "综合课程",
            "4-6周,12-19周 星期五 第5节-第6节 南岭-(一)-124<br>1-3周 星期一 第1节-第2节 逸夫楼101<BR/>2-4周 星期三 第3节-第4节 三教102\n5-6周 星期四 第7节-第8节 经信201",
            "陈老师");
        var enrGap = MakeCourse("E1", "空窗课", "7-11周 星期五 第5节-第6节 教室A", "甲老师");
        var enrMon = MakeCourse("E2", "周一课", "2周 星期一 1-2节 教室B", "乙老师");
        var enrWed = MakeCourse("E3", "周三课", "3-4周 星期三 第3节-第4节 教室C", "丙老师");
        var enrThu = MakeCourse("E4", "周四课", "6周 星期四 第8节 教室D", "丁老师");

        var report = ScheduleAdvisor.Describe([fav], [enrGap, enrMon, enrWed, enrThu], []);

        Assert.DoesNotContain("空窗课", report, StringComparison.Ordinal);
        Assert.Contains("综合课程（班号：F1，教师：陈老师） ↔ 周一课（班号：E2，教师：乙老师）：周一 第1-2节，重合周次：第2周", report, StringComparison.Ordinal);
        Assert.Contains("综合课程（班号：F1，教师：陈老师） ↔ 周三课（班号：E3，教师：丙老师）：周三 第3-4节，重合周次：第3-4周", report, StringComparison.Ordinal);
        Assert.Contains("综合课程（班号：F1，教师：陈老师） ↔ 周四课（班号：E4，教师：丁老师）：周四 第8节，重合周次：第6周", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【数据缺失或解析不全", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_FifteenEnrolledFourFavoritesRecommendedReadFailed_DoesNotClaimAllNineteenClearOrZeroRecommended()
    {
        var favorites = Enumerable.Range(1, 4)
            .Select(i => MakeCourse($"F{i}", $"收藏{i}", $"{i * 2 - 1}-{i * 2}周 星期一 1-2节 教室A", $"教师F{i}"))
            .ToArray();
        var enrolled = Enumerable.Range(1, 15)
            .Select(i => MakeCourse($"E{i}", $"已选{i}", "1-16周 星期二 3-4节 教室B", $"教师E{i}"))
            .ToArray();

        // Real-world case: enrolled items intentionally overlap with each other, which is NOT checked.
        var report = ScheduleAdvisor.Describe(favorites, enrolled, recommended: null);

        Assert.Contains("收藏 4 个教学班，已选 15 个教学班，推荐 未读取", report, StringComparison.Ordinal);
        Assert.DoesNotContain("推荐 0", report, StringComparison.Ordinal);
        Assert.DoesNotContain("19 门", report, StringComparison.Ordinal);
        Assert.Contains("已检查组合：收藏与已选、收藏之间", report, StringComparison.Ordinal);
        Assert.Contains("未检查组合：已选课程内部、推荐相关组合（推荐未读取，未覆盖）", report, StringComparison.Ordinal);
        Assert.Contains("仅在已检查的收藏与已选、收藏之间中未发现重叠", report, StringComparison.Ordinal);
        Assert.Contains("推荐未读取，未覆盖", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_NullFavoritesOrEnrolledShowsUnreadInsteadOfZero()
    {
        var sample = MakeCourse("C1", "课程", "1-16周 星期一 1-2节 教室A");

        var report = ScheduleAdvisor.Describe(null, null, [sample]);

        Assert.Contains("收藏 未读取，已选 未读取，推荐 1 个教学班", report, StringComparison.Ordinal);
        Assert.DoesNotContain("收藏 0", report, StringComparison.Ordinal);
        Assert.DoesNotContain("已选 0", report, StringComparison.Ordinal);
        Assert.Contains("不能误报无冲突", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_SameClassInFavoritesAndEnrolledMatchingThreeRecommended_DeduplicatesGloballyToThree()
    {
        var sharedFav = MakeCourse("SAME-A", "高等数学", "1-16周 星期一 1-2节 教室A", "张老师");
        var sharedEnr = MakeCourse("SAME-A", "高等数学", "1-16周 星期一 1-2节 教室A", "张老师");
        var rec1 = MakeCourse("R-1", "机器学习 [01]", "1-16周 星期一 1-2节 教室B", "赵老师");
        var rec2 = MakeCourse("R-2", "机器学习 [02]", "1-16周 星期一 1-2节 教室C", "钱老师");
        var rec3 = MakeCourse("R-3", "机器学习 [03]", "1-16周 星期一 1-2节 教室D", "孙老师");

        var report = ScheduleAdvisor.Describe([sharedFav], [sharedEnr], [rec1, rec2, rec3]);

        Assert.Contains("【收藏与推荐冲突（优先·推荐非已选·按教学班）】", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【次要：已选与推荐冲突", report, StringComparison.Ordinal);
        Assert.Contains("共发现 3 处重叠", report, StringComparison.Ordinal);
        Assert.DoesNotContain("共发现 6 处重叠", report, StringComparison.Ordinal);
        Assert.DoesNotContain("无重叠的其他教学班", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_GlobalDedupe_RespectsPriorityForReversePairsAndDoesNotSuggestConflictedAlternative()
    {
        // F-A and F-B overlap: F-B is also in enrolled, so fav-vs-enr (priority 1) wins over fav-vs-fav (priority 3).
        var favA = MakeCourse("A", "高等数学 [01]", "1-16周 星期一 1-2节 教室A", "张老师");
        var favB = MakeCourse("B", "大学物理", "1-16周 星期一 1-2节 教室B", "李老师");
        var enrB = MakeCourse("B", "大学物理", "1-16周 星期一 1-2节 教室B", "李老师");

        // R-1 is in both enrolled and recommended and overlaps F-A -> reported in fav-vs-enr (priority 1),
        // never duplicated in fav-vs-rec or enr-vs-rec, and never suggested as a non-overlapping sibling of R-2.
        var rec1 = MakeCourse("R-1", "机器学习 [01]", "1-16周 星期一 1-2节 教室C", "赵老师");
        var enrR1 = MakeCourse("R-1", "机器学习 [01]", "1-16周 星期一 1-2节 教室C", "赵老师");
        var rec2 = MakeCourse("R-2", "机器学习 [02]", "1-16周 星期一 1-2节 教室D", "钱老师");

        var report = ScheduleAdvisor.Describe([favA, favB], [enrB, enrR1], [rec1, rec2]);

        Assert.Contains("【收藏与已选冲突（优先·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("【收藏与推荐冲突（优先·推荐非已选·按教学班）】", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【次要：收藏之间冲突", report, StringComparison.Ordinal);
        Assert.Contains("【次要：已选与推荐冲突（推荐非已选·按教学班）】", report, StringComparison.Ordinal);
        Assert.Contains("共发现 6 处重叠", report, StringComparison.Ordinal);
        Assert.DoesNotContain("无重叠的其他教学班", report, StringComparison.Ordinal);
        var conflictLines = report.Split('\n').Count(line => line.StartsWith("- ", StringComparison.Ordinal));
        Assert.Equal(6, conflictLines);

        // Reverse ordering of favorites/enrolled/recommended still yields exact same deduplicated count of 6.
        var reverseReport = ScheduleAdvisor.Describe([favB, favA], [enrR1, enrB], [rec2, rec1]);
        Assert.Contains("共发现 6 处重叠", reverseReport, StringComparison.Ordinal);
        Assert.Equal(6, reverseReport.Split('\n').Count(line => line.StartsWith("- ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Describe_GlobalDedupe_PreservesDistinctTimeSlotsForSameUnorderedPair()
    {
        var sharedFav = MakeCourse("SAME-A", "高等数学", "1-16周 星期一 1-2节 教室A; 1-8周 星期三 3-4节 教室A", "张老师");
        var sharedEnr = MakeCourse("SAME-A", "高等数学", "1-16周 星期一 1-2节 教室A; 1-8周 星期三 3-4节 教室A", "张老师");
        var rec = MakeCourse("R-1", "线性代数", "1-16周 星期一 1-2节 教室B; 1-8周 星期三 3-4节 教室B", "李老师");

        var report = ScheduleAdvisor.Describe([sharedFav], [sharedEnr], [rec]);

        Assert.Contains("【收藏与推荐冲突（优先·推荐非已选·按教学班）】", report, StringComparison.Ordinal);
        Assert.DoesNotContain("【次要：已选与推荐冲突", report, StringComparison.Ordinal);
        Assert.Contains("周一 第1-2节，重合周次：第1-16周", report, StringComparison.Ordinal);
        Assert.Contains("周三 第3-4节，重合周次：第1-8周", report, StringComparison.Ordinal);
        Assert.Contains("共发现 2 处重叠", report, StringComparison.Ordinal);
    }
}
