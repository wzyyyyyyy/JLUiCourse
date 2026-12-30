using iCourse.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace iCourse.Services;

public interface IJLUiCourseApi
{
    bool UseFavoriteCache { get; set; }
    string PriorityCourseId { get; set; }
    bool GroupsEnabled => false;
    Task LoginAsync(string username, string password);
    Task StartSelectClassAsync();
    void StopSelectClass();
    Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize);
    Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key);
    Task AddToFavoritesAsync(Course course);
    Task SetBatchIdAsync(BatchInfo batch);
    Task<(IReadOnlyList<Course> Courses, SelectionPlan Plan)> GetGroupsAsync() =>
        throw new NotSupportedException("当前环境不支持分组选课");
    void SaveGroups(SelectionPlan plan) =>
        throw new NotSupportedException("当前环境不支持分组选课");
    Task<IReadOnlyList<Course>> GetEnrolledAsync() =>
        throw new NotSupportedException("当前环境不支持查询已选课程");
    Task<IReadOnlyList<Course>> GetRecommendedAsync() =>
        throw new NotSupportedException("当前环境不支持查询推荐课程");
    Task<string> WithdrawAsync(Course course) =>
        throw new NotSupportedException("当前环境不支持退课");
}
