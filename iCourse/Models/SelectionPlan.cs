namespace iCourse.Models;

public sealed record SelectionGroup(string Name, int Limit, string[] CourseIds);

public sealed record SelectionPlan(bool Enabled, SelectionGroup[] Groups);
