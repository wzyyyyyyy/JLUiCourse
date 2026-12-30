using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Helpers;
using iCourse.Models;
using iCourse.Services;
using iCourse.Tests.Fakes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace iCourse.Tests.Helpers;

public sealed class RecommendedCoursesSlice2Tests
{
    [Fact]
    public async Task InterfaceDefault_GetRecommendedAsyncThrowsNotSupported()
    {
        IJLUiCourseApi api = new MinimalRecommendedApi();
        await Assert.ThrowsAsync<NotSupportedException>(() => api.GetRecommendedAsync());
    }

    [Fact]
    public async Task GetRecommendedAsync_SendsSingleTjkcKeyAndPaginatesCleanly()
    {
        var handler = new ScriptedHandler((req, body, call) =>
        {
            Assert.Equal("/xsxk/elective/jlu/clazz/list", req.RequestUri?.AbsolutePath);
            // teachingClassType must appear exactly once and equal TJKC.
            Assert.Single(Regex.Matches(body, "\"teachingClassType\""));
            var json = JObject.Parse(body);
            Assert.Equal("TJKC", json["teachingClassType"]?.Value<string>());
            Assert.Equal(2, json["pageSize"]?.Value<int>());
            Assert.Equal(call, json["pageNumber"]?.Value<int>());

            return call == 1
                ? Ok("""{"code":200,"data":{"total":3,"rows":[{"JXBID":"R1","KCM":"高数","teachingClassType":"TJKC","YPSJDD":"1-16周 星期一 1-2节"},{"JXBID":"R2","KCM":"大英","teachingClassType":"TJKC","YPSJDD":"1-16周 星期二 3-4节"}]}}""")
                : Ok("""{"code":200,"data":{"total":3,"rows":[{"JXBID":"R3","KCM":"线代","YPSJDD":"1-16周 星期三 5-6节"}]}}""");
        });

        using var fixture = CreateFixture(handler);
        fixture.Api.RecommendedPageSize = 2;
        fixture.Api.RecommendedMaxPages = 5;

        var courses = await fixture.Api.GetRecommendedAsync();
        Assert.Equal(["R1", "R2", "R3"], courses.Select(c => c.CourseId).ToArray());
        Assert.All(courses, c => Assert.Equal("TJKC", c.TeachingClassType));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task GetRecommendedAsync_SupportsBomDoubleEncodedDirectArrayAndDataArray()
    {
        // Leading BOM + double-encoded JSON envelope.
        var innerEnvelope = """{"code":200,"data":{"total":1,"rows":[{"JXBID":"R1","KCM":"高数","teachingClassType":"TJKC"}]}}""";
        var bomDoubleEncoded = "\uFEFF" + JsonConvert.SerializeObject(innerEnvelope);
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(bomDoubleEncoded))))
        {
            var courses = await fixture.Api.GetRecommendedAsync();
            Assert.Equal(["R1"], courses.Select(c => c.CourseId).ToArray());
        }

        // Direct JSON array with BOM.
        var directArray = "\uFEFF[{\"JXBID\":\"R2\",\"KCM\":\"大英\",\"teachingClassType\":\"TJKC\"}]";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(directArray))))
        {
            var courses = await fixture.Api.GetRecommendedAsync();
            Assert.Equal(["R2"], courses.Select(c => c.CourseId).ToArray());
        }

        // Outer object with data as array (outer code must still be validated).
        var dataArray = """{"code":200,"data":[{"JXBID":"R3","KCM":"线代"}]}""";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(dataArray))))
        {
            var courses = await fixture.Api.GetRecommendedAsync();
            Assert.Equal(["R3"], courses.Select(c => c.CourseId).ToArray());
        }

        // Outer object with data as double-encoded JSON string.
        var innerData = """[{"JXBID":"R4","KCM":"体育"}]""";
        var wrappedData = new JObject { ["code"] = 200, ["data"] = innerData }.ToString(Formatting.None);
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(wrappedData))))
        {
            var courses = await fixture.Api.GetRecommendedAsync();
            Assert.Equal(["R4"], courses.Select(c => c.CourseId).ToArray());
        }

        // Outer object with data array but non-200 code MUST still fail.
        var badDataArray = """{"code":500,"data":[{"JXBID":"R5"}]}""";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(badDataArray))))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
        }
    }

    [Fact]
    public async Task GetRecommendedAsync_DuplicateFieldHandling_ToleratesBenignAndRejectsConflictsOrDuplicateCode()
    {
        // Conflicting duplicate on non-critical row field is tolerated (first value retained).
        var nonCriticalConflict = """{"code":200,"data":[{"JXBID":"R1","KCM":"高数","remark":"a","remark":"b"}]}""";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(nonCriticalConflict))))
        {
            var courses = await fixture.Api.GetRecommendedAsync();
            Assert.Equal(["R1"], courses.Select(c => c.CourseId).ToArray());
        }

        // Identical duplicate on critical row field is tolerated.
        var sameCriticalValue = """{"code":200,"data":[{"JXBID":"R1","KCM":"高数","KCM":"高数","YPSJDD":"1-16周 星期一 1-2节","YPSJDD":"1-16周 星期一 1-2节"}]}""";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(sameCriticalValue))))
        {
            var courses = await fixture.Api.GetRecommendedAsync();
            Assert.Equal(["R1"], courses.Select(c => c.CourseId).ToArray());
        }

        // Conflicting critical row fields MUST be rejected without echoing raw values.
        var conflictingSchedule = """{"code":200,"data":[{"JXBID":"R1","YPSJDD":"PRIVATE_A","YPSJDD":"PRIVATE_B"}]}""";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(conflictingSchedule))))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
            Assert.Contains("类别：", ex.Message);
            Assert.Contains("长度：", ex.Message);
            Assert.Contains("位置：", ex.Message);
            Assert.DoesNotContain("PRIVATE_A", ex.Message);
            Assert.DoesNotContain("PRIVATE_B", ex.Message);
        }

        // Duplicate root code (even with identical values) MUST still be rejected.
        var duplicateSameCode = """{"code":200,"code":200,"data":[]}""";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(duplicateSameCode))))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
            Assert.Contains("code", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("位置：", ex.Message);
        }

        // Case-variant duplicate root code MUST also be rejected.
        var duplicateCaseCode = """{"code":200,"Code":200,"data":[]}""";
        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(duplicateCaseCode))))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
        }
    }

    [Fact]
    public async Task GetRecommendedAsync_UnrecognizedResponseReportsCategoryLengthPositionWithoutLeakingRawData()
    {
        const string secret = "SECRET_USER_PATH_C:\\Users\\Alice\\token123";
        string[] payloads =
        [
            $"<html><body>{secret}</body></html>",
            $"not-json-{secret}",
            JsonConvert.SerializeObject(secret),
            "12345",
            "null"
        ];

        foreach (var body in payloads)
        {
            using var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(body)));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
            Assert.Contains("类别：", ex.Message);
            Assert.Contains("长度：", ex.Message);
            Assert.Contains("位置：", ex.Message);
            Assert.DoesNotContain(secret, ex.Message);
            Assert.DoesNotContain("Alice", ex.Message);
            Assert.DoesNotContain("token123", ex.Message);
        }
    }

    [Fact]
    public async Task GetRecommendedAsync_ExpandsNestedTeachingClasses_InheritsParentName_AndPaginatesByParentRow()
    {
        var handler = new ScriptedHandler((_, _, call) =>
        {
            if (call == 1)
            {
                // One parent row containing 3 teaching classes; total=2 means 2 parent rows (must NOT stop after page 1!).
                return Ok("""
                    {
                      "code": 200,
                      "data": {
                        "total": 2,
                        "rows": [
                          {
                            "KCH": "MATH101",
                            "KCM": "高等数学",
                            "KCXZ": "选修",
                            "tcList": [
                              { "JXBID": "CLS-01", "KXH": "01", "SKJS": "张老师", "YPSJDD": "1-16周 星期一 1-2节", "XQ": "中心校区", "teachingClassType": "TJKC" },
                              { "JXBID": "CLS-02", "KXH": "02", "SKJS": "李老师", "YPSJDD": "1-16周 星期三 3-4节", "XQ": "南岭校区" },
                              { "JXBID": "CLS-01", "KXH": "01", "SKJS": "张老师", "YPSJDD": "1-16周 星期一 1-2节" }
                            ]
                          }
                        ]
                      }
                    }
                    """);
            }

            // Second parent row uses an alternate array key name to verify structural detection.
            return Ok("""
                {
                  "code": 200,
                  "data": {
                    "total": 2,
                    "rows": [
                      {
                        "KCH": "ENG101",
                        "KCM": "大学英语",
                        "customClasses": [
                          { "JXBID": "CLS-03", "KXH": "01", "SKJS": "王老师", "YPSJDD": "1-16周 星期二 5-6节" }
                        ]
                      }
                    ]
                  }
                }
                """);
        });

        using var fixture = CreateFixture(handler);
        fixture.Api.RecommendedPageSize = 1;
        fixture.Api.RecommendedMaxPages = 5;

        var courses = await fixture.Api.GetRecommendedAsync();
        Assert.Equal(2, handler.Calls);
        // Deduplicated by teaching class JXBID (CLS-01 appears twice in parent 1).
        Assert.Equal(["CLS-01", "CLS-02", "CLS-03"], courses.Select(c => c.CourseId).ToArray());

        Assert.Equal("高等数学 [01]", courses[0].Name);
        Assert.Equal("张老师", courses[0].TeacherName);
        Assert.Equal("1-16周 星期一 1-2节", courses[0].ClassLocation);
        Assert.Equal("中心校区", courses[0].Campus);
        Assert.Equal(ClassSelectType.Elective, courses[0].SelectType);
        Assert.Equal("TJKC", courses[0].TeachingClassType);

        Assert.Equal("高等数学 [02]", courses[1].Name);
        Assert.Equal("李老师", courses[1].TeacherName);
        Assert.Equal("1-16周 星期三 3-4节", courses[1].ClassLocation);
        Assert.Equal("南岭校区", courses[1].Campus);

        Assert.Equal("大学英语 [01]", courses[2].Name);
        Assert.Equal("王老师", courses[2].TeacherName);
        Assert.Equal("1-16周 星期二 5-6节", courses[2].ClassLocation);
    }

    [Fact]
    public async Task GetRecommendedAsync_MultiClassDoesNotInheritParentSummary_SingleClassMayFallback_AndSchemaPrioritizesContainers()
    {
        // Multi-class parent row has summary KXH/SKJS/YPSJDD/XQ; class 2 omits them and must NOT inherit them.
        var multiAndSingle = new JObject
        {
            ["code"] = 200,
            ["data"] = new JObject
            {
                ["total"] = 2,
                ["rows"] = new JArray(
                    new JObject
                    {
                        ["KCM"] = "高等数学",
                        ["KXH"] = "99",
                        ["SKJS"] = "汇总教师",
                        ["YPSJDD"] = "1-16周 星期五 9-10节",
                        ["XQ"] = "汇总校区",
                        ["tcList"] = new JArray(
                            new JObject
                            {
                                ["JXBID"] = "M1",
                                ["KXH"] = "01",
                                ["SKJS"] = "张老师",
                                ["YPSJDD"] = "1-16周 星期一 1-2节",
                                ["XQ"] = "中心校区"
                            },
                            new JObject
                            {
                                ["JXBID"] = "M2"
                            })
                    },
                    new JObject
                    {
                        ["KCM"] = "线性代数",
                        ["KXH"] = "01",
                        ["SKJS"] = "李老师",
                        ["YPSJDD"] = "1-16周 星期二 3-4节",
                        ["XQ"] = "南岭校区",
                        ["tcList"] = new JArray(
                            new JObject
                            {
                                ["JXBID"] = "S1"
                            })
                    })
            }
        }.ToString(Formatting.None);

        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(multiAndSingle))))
        {
            var courses = await fixture.Api.GetRecommendedAsync();
            Assert.Equal(["M1", "M2", "S1"], courses.Select(c => c.CourseId).ToArray());

            // Multi-class item with own metadata keeps its own values.
            Assert.Equal("高等数学 [01]", courses[0].Name);
            Assert.Equal("张老师", courses[0].TeacherName);
            Assert.Equal("1-16周 星期一 1-2节", courses[0].ClassLocation);
            Assert.Equal("中心校区", courses[0].Campus);

            // Multi-class item missing metadata inherits ONLY parent course name, never summary KXH/SKJS/YPSJDD/XQ.
            Assert.Equal("高等数学", courses[1].Name);
            Assert.Equal(string.Empty, courses[1].TeacherName);
            Assert.Equal(string.Empty, courses[1].ClassLocation);
            Assert.Equal(string.Empty, courses[1].Campus);

            // Single-class parent row MAY fall back to parent KXH/SKJS/YPSJDD/XQ.
            Assert.Equal("线性代数 [01]", courses[2].Name);
            Assert.Equal("李老师", courses[2].TeacherName);
            Assert.Equal("1-16周 星期二 3-4节", courses[2].ClassLocation);
            Assert.Equal("南岭校区", courses[2].Campus);
        }

        // Schema diagnostics must prioritize array/object fields over >12 leading scalar fields.
        var unknownRow = new JObject();
        for (var i = 1; i <= 14; i++)
        {
            unknownRow[$"f{i}"] = $"VAL_{i}";
        }
        unknownRow["metaObj"] = new JObject { ["k"] = "SECRET_OBJ" };
        unknownRow["childArr"] = new JArray(new JObject { ["x"] = "SECRET_ARR" });

        var schemaPayload = new JObject
        {
            ["code"] = 200,
            ["data"] = new JObject
            {
                ["rows"] = new JArray(unknownRow)
            }
        }.ToString(Formatting.None);

        using (var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(schemaPayload))))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
            Assert.Contains("childArr:arr(1:obj", ex.Message);
            Assert.Contains("metaObj:obj", ex.Message);
            Assert.DoesNotContain("SECRET_OBJ", ex.Message);
            Assert.DoesNotContain("SECRET_ARR", ex.Message);
            Assert.DoesNotContain("VAL_1", ex.Message);
        }
    }

    [Fact]
    public async Task GetRecommendedAsync_NestedMissingEmptyAmbiguousOrUnknown_FailsWithDesensitizedSchema()
    {
        const string secretCourse = "SECRET_COURSE_NAME_DO_NOT_LEAK";
        const string secretTeacher = "SECRET_TEACHER_NAME";
        string WrapRow(JObject row) => new JObject
        {
            ["code"] = 200,
            ["data"] = new JObject
            {
                ["rows"] = new JArray(row)
            }
        }.ToString(Formatting.None);

        string[] invalidBodies =
        [
            // Empty nested array with no JXBID must not be silently dropped.
            WrapRow(new JObject
            {
                ["KCM"] = secretCourse,
                ["tcList"] = new JArray()
            }),
            // Nested array item missing JXBID must fail closed.
            WrapRow(new JObject
            {
                ["KCM"] = secretCourse,
                ["tcList"] = new JArray(
                    new JObject { ["JXBID"] = "OK1", ["KXH"] = "01" },
                    new JObject { ["KXH"] = "02", ["SKJS"] = secretTeacher })
            }),
            // Two distinct nested teaching-class arrays on one parent row is ambiguous.
            WrapRow(new JObject
            {
                ["KCM"] = secretCourse,
                ["listA"] = new JArray(new JObject { ["JXBID"] = "A1" }),
                ["listB"] = new JArray(new JObject { ["JXBID"] = "B1" })
            }),
            // Non-TJKC child teachingClassType must be rejected.
            WrapRow(new JObject
            {
                ["KCM"] = secretCourse,
                ["tcList"] = new JArray(new JObject { ["JXBID"] = "X1", ["teachingClassType"] = "XGKC" })
            }),
            // Unknown parent schema without JXBID reports desensitized keys/types without raw values.
            WrapRow(new JObject
            {
                ["KCM"] = secretCourse,
                ["nested"] = new JObject { ["secret"] = secretTeacher }
            })
        ];

        foreach (var body in invalidBodies)
        {
            using var fixture = CreateFixture(new ScriptedHandler((_, _, _) => Ok(body)));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
            Assert.Contains("类别：", ex.Message);
            Assert.Contains("长度：", ex.Message);
            Assert.Contains("位置：", ex.Message);
            Assert.Contains("结构：", ex.Message);
            Assert.DoesNotContain(secretCourse, ex.Message);
            Assert.DoesNotContain(secretTeacher, ex.Message);
        }
    }

    [Fact]
    public async Task GetRecommendedAsync_EmptySuccessIsAllowed()
    {
        var handler = new ScriptedHandler((_, _, _) =>
            Ok("""{"code":200,"data":{"total":0,"rows":[]}}"""));

        using var fixture = CreateFixture(handler);
        var courses = await fixture.Api.GetRecommendedAsync();
        Assert.Empty(courses);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("<html>maintenance</html>")]
    [InlineData("""{"code":500,"msg":"SECRET_SERVER_MSG"}""")]
    [InlineData("""{"code":200,"data":{}}""")]
    [InlineData("""{"code":200,"data":{"rows":"bad"}}""")]
    [InlineData("""{"code":200,"data":{"total":"bad","rows":[]}}""")]
    [InlineData("""{"code":200,"data":{"total":2,"rows":[]}}""")]
    [InlineData("""{"code":200,"data":{"rows":[{"JXBID":"R1","teachingClassType":"XGKC"}]}}""")]
    [InlineData("""{"code":200,"data":{"rows":[{"JXBID":"R1","teachingClassType":123}]}}""")]
    [InlineData("""{"code":200,"data":{"rows":[{"KCM":"无编号"}]}}""")]
    [InlineData("""{"code":200,"code":500,"data":{"rows":[]}}""")]
    [InlineData("""{"data":[]}""")]
    public async Task GetRecommendedAsync_InvalidOrErrorResponsesThrowInsteadOfReturningEmpty(string body)
    {
        var handler = new ScriptedHandler((_, _, _) => Ok(body));
        using var fixture = CreateFixture(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetRecommendedAsync());
        Assert.DoesNotContain("SECRET_SERVER_MSG", ex.Message);
    }

    [Fact]
    public async Task GetRecommendedAsync_DetectsDuplicatePageAndPageLimitOverflow()
    {
        // Duplicate page detection.
        var dupHandler = new ScriptedHandler((_, _, _) =>
            Ok("""{"code":200,"data":{"total":4,"rows":[{"JXBID":"R1"},{"JXBID":"R2"}]}}"""));
        using (var dupFixture = CreateFixture(dupHandler))
        {
            dupFixture.Api.RecommendedPageSize = 2;
            dupFixture.Api.RecommendedMaxPages = 5;
            await Assert.ThrowsAsync<InvalidOperationException>(() => dupFixture.Api.GetRecommendedAsync());
            Assert.Equal(2, dupHandler.Calls);
        }

        // Finite page cap must fail when more pages remain.
        var capHandler = new ScriptedHandler((_, _, call) =>
            Ok(new JObject
            {
                ["code"] = 200,
                ["data"] = new JObject
                {
                    ["total"] = 10,
                    ["rows"] = new JArray(
                        new JObject { ["JXBID"] = $"R{call}A" },
                        new JObject { ["JXBID"] = $"R{call}B" })
                }
            }.ToString()));
        using (var capFixture = CreateFixture(capHandler))
        {
            capFixture.Api.RecommendedPageSize = 2;
            capFixture.Api.RecommendedMaxPages = 2;
            await Assert.ThrowsAsync<InvalidOperationException>(() => capFixture.Api.GetRecommendedAsync());
            Assert.Equal(2, capHandler.Calls);
        }
    }

    [Fact]
    public async Task GetRecommendedAsync_EnforcesTimeoutAndSessionOrBatchChecks()
    {
        // Timeout must throw instead of hanging or returning empty.
        var slowHandler = new AsyncHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return Ok("""{"code":200,"data":{"total":0,"rows":[]}}""");
        });
        using (var slowFixture = CreateFixture(slowHandler))
        {
            slowFixture.Api.RecommendedTimeout = TimeSpan.FromMilliseconds(80);
            await Assert.ThrowsAsync<InvalidOperationException>(() => slowFixture.Api.GetRecommendedAsync());
        }

        // Missing batch rejects before sending any HTTP call.
        var unusedHandler = new ScriptedHandler((_, _, _) => Ok("""{"code":200,"data":{"rows":[]}}"""));
        using (var noBatch = CreateFixture(unusedHandler))
        {
            SetPrivateField<BatchInfo?>(noBatch.Api, "batch", null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => noBatch.Api.GetRecommendedAsync());
            Assert.Equal(0, unusedHandler.Calls);
        }

        // Batch changed mid-flight rejects the stale response.
        Fixture? switchedFixture = null;
        var switchHandler = new ScriptedHandler((_, _, _) =>
        {
            SetPrivateField(switchedFixture!.Api, "batch", new BatchInfo { batchId = "batch-2" });
            return Ok("""{"code":200,"data":{"total":0,"rows":[]}}""");
        });
        switchedFixture = CreateFixture(switchHandler);
        using (switchedFixture)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => switchedFixture.Api.GetRecommendedAsync());
        }

        // 401 expires session and throws.
        var unauthHandler = new ScriptedHandler((_, _, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using (var unauthFixture = CreateFixture(unauthHandler))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => unauthFixture.Api.GetRecommendedAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => unauthFixture.Api.GetRecommendedAsync());
            Assert.Equal(1, unauthHandler.Calls);
        }
    }

    private static Fixture CreateFixture(HttpMessageHandler handler)
    {
        var root = Path.Combine(Path.GetTempPath(), "jluicourse-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Logs"));
        var paths = new FakeAppPaths(root);
        var logger = new Logger(paths);
        logger.Initialize();
        var messenger = new StrongReferenceMessenger();
        var api = new JLUiCourseApi(
            logger,
            new UserCredentials(paths),
            new FakeDialogService(),
            new FakeAppLifetime(),
            new CourseSelectionEngine(
                new CourseSelectionResponseClassifier(),
                new AggressiveCourseSelectionDelay(),
                new CourseSelectionOptions()),
            messenger,
            paths);
        var http = new Http(TimeSpan.FromSeconds(5), logger, handler);
        SetPrivateField(api, "client", http);
        SetPrivateField(api, "token", "rec-token");
        SetPrivateField(api, "batch", new BatchInfo { batchId = "batch-1" });
        return new Fixture(api, http, logger, root);
    }

    private static void SetPrivateField<T>(JLUiCourseApi api, string name, T value)
    {
        var field = typeof(JLUiCourseApi).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {name}.");
        field.SetValue(api, value);
    }

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Fixture(JLUiCourseApi api, Http http, Logger logger, string root) : IDisposable
    {
        public JLUiCourseApi Api { get; } = api;

        public void Dispose()
        {
            http.Dispose();
            logger.Dispose();
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, string, int, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref calls);
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request, body, call);
        }
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => respond(request, cancellationToken);
    }

    private sealed class MinimalRecommendedApi : IJLUiCourseApi
    {
        public bool UseFavoriteCache { get; set; }
        public string PriorityCourseId { get; set; } = string.Empty;
        public Task LoginAsync(string username, string password) => Task.CompletedTask;
        public Task StartSelectClassAsync() => Task.CompletedTask;
        public void StopSelectClass() { }
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize) => Task.FromResult(new List<Course>());
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key) => Task.FromResult(new List<Course>());
        public Task AddToFavoritesAsync(Course course) => Task.CompletedTask;
        public Task SetBatchIdAsync(BatchInfo batch) => Task.CompletedTask;
    }

    private sealed class FakeDialogService : IDialogService
    {
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> ShowCaptchaAsync(string base64Image) => Task.FromResult<string?>(null);
        public Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches) => Task.FromResult<BatchInfo?>(null);
        public Task ShowQueryCoursesAsync() => Task.CompletedTask;
    }

    private sealed class FakeAppLifetime : IAppLifetime
    {
        public void Shutdown() { }
        public void Restart() { }
    }
}
