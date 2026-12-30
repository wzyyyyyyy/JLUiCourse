using CommunityToolkit.Mvvm.ComponentModel;
using Newtonsoft.Json.Linq;

namespace iCourse.Models
{
    public enum ClassSelectType
    {
        Elective, RestrictedElective
    }

    public class Course : ObservableObject
    {
        public Course()
        {
        }

        public Course(JToken json)
        {
            string Field(string key) => json is JObject row &&
                row[key] is { Type: JTokenType.String or JTokenType.Integer } value
                ? value.ToString() : string.Empty;

            CourseId = Field("JXBID").Trim();
            SecretVal = Field("secretVal");
            TeachingClassType = Field("teachingClassType");
            Name = Field("KCM");
            if (string.IsNullOrWhiteSpace(Name)) Name = CourseId;
            var number = Field("KXH");
            if (number.Length > 0) Name += $" [{number}]";
            TeacherName = Field("SKJS");
            Campus = Field("XQ");
            ClassLocation = Field("YPSJDD");

            SelectType = Field("KCXZ") switch
            {
                "选修" => ClassSelectType.Elective,
                "限选" => ClassSelectType.RestrictedElective,
                _ => SelectType
            };
        }

        public string Name { get; set; } = string.Empty;
        public string CourseId { get; set; } = string.Empty;
        public string TeacherName { get; set; } = string.Empty;
        public string Campus { get; set; } = string.Empty;
        public ClassSelectType SelectType { get; set; }
        public string TeachingClassType { get; set; } = string.Empty;
        public string ClassLocation { get; set; } = string.Empty;
        public string SecretVal { get; set; } = string.Empty;
    }
}
