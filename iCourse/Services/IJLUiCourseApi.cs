using iCourse.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace iCourse.Services;

public interface IJLUiCourseApi
{
    bool UseFavoriteCache { get; set; }
    string PriorityCourseId { get; set; }
    Task LoginAsync(string username, string password);
    Task StartSelectClassAsync();
    void StopSelectClass();
    Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize);
    Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key);
    Task AddToFavoritesAsync(Course course);
    Task SetBatchIdAsync(BatchInfo batch);
}
