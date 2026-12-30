using iCourse.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace iCourse.Services;

public interface IDialogService
{
    Task<bool> ConfirmReuseAsync(IReadOnlyList<Course> courses, TimeSpan age, CancellationToken token) =>
        Task.FromResult(false);
    Task ShowMessageAsync(string title, string message);
    Task<string?> ShowCaptchaAsync(string base64Image);
    Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches);
    Task ShowQueryCoursesAsync();
}
