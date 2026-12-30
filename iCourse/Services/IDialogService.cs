using iCourse.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace iCourse.Services;

public interface IDialogService
{
    Task<bool> ConfirmReuseAsync(IReadOnlyList<Course> courses, TimeSpan age, CancellationToken token) =>
        Task.FromResult(false);
    Task<SelectionPlan?> EditGroupsAsync(IReadOnlyList<Course> courses, SelectionPlan plan) =>
        Task.FromResult<SelectionPlan?>(null);
    Task ShowEnrolledAsync(IJLUiCourseApi api) => Task.CompletedTask;
    Task ShowScheduleReportAsync(string title, string report) => Task.CompletedTask;
    Task ShowMessageAsync(string title, string message);
    Task<string?> ShowCaptchaAsync(string base64Image);
    Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches);
    Task ShowQueryCoursesAsync();
}
