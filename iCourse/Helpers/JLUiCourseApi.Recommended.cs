using iCourse.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace iCourse.Helpers;

public partial class JLUiCourseApi
{
    private const string RecommendedListEndpoint = "xsxk/elective/jlu/clazz/list";
    private const string RecommendedTeachingClassType = "TJKC";
    private const int MaxRecommendedJsonDepth = 32;

    // Duplicate non-critical row fields may be tolerated; conflicting values on any of these
    // fields must never be silently overwritten.
    private static readonly HashSet<string> CriticalRowFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "JXBID",
        "teachingClassType",
        "KCM",
        "KXH",
        "SKJS",
        "XQ",
        "YPSJDD",
        "KCXZ",
        "secretVal"
    };

    private static readonly HashSet<string> CriticalEnvelopeFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "code",
        "data",
        "rows",
        "total"
    };

    internal int RecommendedPageSize { get; set; } = 50;
    internal int RecommendedMaxPages { get; set; } = 20;
    internal TimeSpan RecommendedTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<Course>> GetRecommendedAsync()
    {
        if (sessionExpired)
        {
            throw new InvalidOperationException("登录已失效，请重新登录。");
        }

        var activeClient = client;
        var activeToken = token;
        var batchId = batch?.batchId?.Trim();
        if (activeClient is null || string.IsNullOrWhiteSpace(batchId))
        {
            throw new InvalidOperationException("请先确认选课批次。");
        }

        var pageSize = RecommendedPageSize > 0 ? RecommendedPageSize : 50;
        var maxPages = RecommendedMaxPages > 0 ? RecommendedMaxPages : 20;
        var timeout = RecommendedTimeout > TimeSpan.Zero ? RecommendedTimeout : TimeSpan.FromSeconds(10);

        using var timeoutCts = new CancellationTokenSource(timeout);
        var results = new List<Course>();
        var seenCourseIds = new HashSet<string>(StringComparer.Ordinal);
        var seenPageSignatures = new HashSet<string>(StringComparer.Ordinal);
        var totalParentRowsSeen = 0L;
        long? expectedTotal = null;

        try
        {
            for (var pageNumber = 1; pageNumber <= maxPages; pageNumber++)
            {
                EnsureSameRecommendedSession(activeClient, batchId, activeToken);

                var page = await FetchRecommendedPageAsync(
                    activeClient,
                    batchId,
                    pageNumber,
                    pageSize,
                    timeoutCts.Token);

                EnsureSameRecommendedSession(activeClient, batchId, activeToken);

                if (page.Total is { } pageTotal)
                {
                    if (expectedTotal is { } priorTotal && priorTotal != pageTotal)
                    {
                        throw new InvalidOperationException("推荐课程总数在分页过程中发生变化，结果可能不完整。");
                    }

                    expectedTotal = pageTotal;
                }

                if (page.Courses.Count == 0)
                {
                    if (pageNumber == 1 && expectedTotal is > 0)
                    {
                        throw new InvalidOperationException("推荐课程响应缺少预期数据行。");
                    }
                    if (pageNumber > 1 && expectedTotal is { } totalRemaining && totalParentRowsSeen < totalRemaining)
                    {
                        throw new InvalidOperationException("推荐课程分页提前结束，结果可能不完整。");
                    }

                    break;
                }

                var pageSignature = string.Join("\n", page.PageCourseIds);
                if (!seenPageSignatures.Add(pageSignature))
                {
                    throw new InvalidOperationException("推荐课程返回重复分页数据，已终止查询。");
                }

                var addedOnPage = 0;
                foreach (var course in page.Courses)
                {
                    if (seenCourseIds.Add(course.CourseId))
                    {
                        results.Add(course);
                        addedOnPage++;
                    }
                }

                if (addedOnPage == 0)
                {
                    throw new InvalidOperationException("推荐课程分页出现全部重复教学班，已终止查询。");
                }

                totalParentRowsSeen += page.RawRowCount;

                // Paginate by parent row count, never by expanded teaching-class count.
                if (expectedTotal is { } total && totalParentRowsSeen >= total)
                {
                    return results;
                }

                if (page.RawRowCount < pageSize)
                {
                    if (expectedTotal is { } shortTotal && totalParentRowsSeen < shortTotal)
                    {
                        throw new InvalidOperationException("推荐课程分页提前结束，结果可能不完整。");
                    }

                    return results;
                }

                if (pageNumber == maxPages)
                {
                    throw new InvalidOperationException($"推荐课程分页超过上限（{maxPages} 页），结果未完整获取。");
                }
            }

            return results;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (SessionExpiredException)
        {
            ExpireSession();
            throw new InvalidOperationException("登录已失效，请重新登录。");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            ExpireSession();
            throw new InvalidOperationException("登录已失效，请重新登录。");
        }
        catch (HttpRequestException error)
        {
            logger.WriteLine($"读取推荐课程失败：{error.GetType().Name}（{(int?)error.StatusCode ?? 0}）");
            throw new InvalidOperationException(error.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "请求受限，读取推荐课程失败，请稍后重试。",
                HttpStatusCode.Forbidden => "访问被拒绝，读取推荐课程失败，请检查登录状态。",
                _ => "网络或服务异常，读取推荐课程失败，请稍后重试。"
            });
        }
        catch (OperationCanceledException)
        {
            logger.WriteLine("读取推荐课程超时或已取消");
            throw new InvalidOperationException("读取推荐课程超时，请稍后重试。");
        }
        catch (Exception error)
        {
            logger.WriteLine($"读取推荐课程异常：{error.GetType().Name}");
            throw new InvalidOperationException("读取推荐课程失败，请稍后重试。");
        }
    }

    private sealed record RecommendedPage(
        List<Course> Courses,
        List<string> PageCourseIds,
        int RawRowCount,
        long? Total);

    private sealed record JsonPosition(int Line, int Column);

    private sealed record ParsedJson(JToken Token, JsonPosition Position, int SourceLength);

    private static async Task<RecommendedPage> FetchRecommendedPageAsync(
        Http activeClient,
        string batchId,
        int pageNumber,
        int pageSize,
        CancellationToken token)
    {
        activeClient.SetOrigin("https://icourses.jlu.edu.cn");
        activeClient.SetReferer("https://icourses.jlu.edu.cn/xsxk/elective/grablessons?batchId=" + batchId);

        // Build via JObject so teachingClassType appears exactly once with value TJKC.
        var payload = new JObject
        {
            ["teachingClassType"] = RecommendedTeachingClassType,
            ["pageNumber"] = pageNumber,
            ["pageSize"] = pageSize,
            ["orderBy"] = string.Empty
        }.ToString(Formatting.None);

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await activeClient.HttpPostOnceAsync(RecommendedListEndpoint, content, token);
        return ParseRecommendedResponse(response);
    }

    private static RecommendedPage ParseRecommendedResponse(string response)
    {
        if (string.IsNullOrEmpty(response))
        {
            throw new InvalidOperationException("推荐课程响应为空（类别：空响应，长度：0 字符，位置：第1行第1列）。");
        }

        var normalized = StripLeadingBom(response).Trim();
        if (normalized.Length == 0)
        {
            throw new InvalidOperationException(
                $"推荐课程响应为空（类别：空响应，长度：{response.Length} 字符，位置：第1行第1列）。");
        }

        if (normalized.StartsWith('<'))
        {
            if (IsLoginForm(normalized))
            {
                throw new SessionExpiredException();
            }

            throw new InvalidOperationException(
                $"推荐课程接口返回网页（类别：HTML，长度：{normalized.Length} 字符，位置：第1行第1列），可能正在维护或会话异常。");
        }

        var parsed = ParseJsonWithStrictRules(normalized, "外层响应");
        if (parsed.Token.Type == JTokenType.String)
        {
            // Support one layer of double-encoded JSON responses.
            var innerRaw = parsed.Token.Value<string>() ?? string.Empty;
            var inner = StripLeadingBom(innerRaw).Trim();
            if (inner.Length == 0)
            {
                throw new InvalidOperationException(
                    $"推荐课程内层响应为空（类别：JSON字符串，长度：{innerRaw.Length} 字符，位置：{FormatPos(parsed.Position)}）。");
            }

            if (inner.StartsWith('<'))
            {
                if (IsLoginForm(inner))
                {
                    throw new SessionExpiredException();
                }

                throw new InvalidOperationException(
                    $"推荐课程内层响应为网页（类别：HTML，长度：{inner.Length} 字符，位置：{FormatPos(parsed.Position)}）。");
            }

            parsed = ParseJsonWithStrictRules(inner, "内层响应");
            if (parsed.Token.Type == JTokenType.String)
            {
                throw FormatUnrecognizedResponse("JSON字符串", parsed.SourceLength, parsed.Position);
            }
        }

        if (parsed.Token is JArray directArray)
        {
            return ParseRecommendedRows(directArray, null, parsed.SourceLength, parsed.Position);
        }

        if (parsed.Token is not JObject root)
        {
            throw FormatUnrecognizedResponse(DescribeTokenCategory(parsed.Token), parsed.SourceLength, parsed.Position);
        }

        var code = ReadRecommendedCode(root);
        if (code is null)
        {
            throw new InvalidOperationException(
                $"推荐课程响应缺少有效状态码（类别：{DescribeTokenCategory(root)}，长度：{parsed.SourceLength} 字符，位置：{FormatPos(parsed.Position)}）。");
        }

        if (code != "200")
        {
            var message = root["msg"]?.Type == JTokenType.String
                ? root["msg"]!.Value<string>() ?? string.Empty
                : string.Empty;
            if (IsExpiredMessage(code, message))
            {
                throw new SessionExpiredException();
            }

            // Never echo arbitrary server text, paths, or private data.
            throw new InvalidOperationException(
                $"读取推荐课程失败（类别：非成功状态，长度：{parsed.SourceLength} 字符，位置：{FormatPos(parsed.Position)}）。");
        }

        if (!root.TryGetValue("data", out var dataToken))
        {
            throw new InvalidOperationException(
                $"推荐课程响应缺少 data 字段（类别：JSON对象，长度：{parsed.SourceLength} 字符，位置：{FormatPos(parsed.Position)}）。");
        }

        var dataLength = parsed.SourceLength;
        var dataPosition = parsed.Position;
        if (dataToken.Type == JTokenType.String)
        {
            var innerDataRaw = dataToken.Value<string>() ?? string.Empty;
            var innerData = StripLeadingBom(innerDataRaw).Trim();
            if (innerData.Length == 0 || (!innerData.StartsWith('{') && !innerData.StartsWith('[')))
            {
                throw FormatUnrecognizedResponse("JSON字符串", innerDataRaw.Length, dataPosition);
            }

            var unwrappedData = ParseJsonWithStrictRules(innerData, "data字段");
            dataToken = unwrappedData.Token;
            dataLength = unwrappedData.SourceLength;
            dataPosition = unwrappedData.Position;
        }

        if (dataToken is JArray dataArray)
        {
            return ParseRecommendedRows(dataArray, null, dataLength, dataPosition);
        }

        if (dataToken is not JObject dataObject)
        {
            throw FormatUnrecognizedResponse(DescribeTokenCategory(dataToken), dataLength, dataPosition);
        }

        if (!dataObject.TryGetValue("rows", out var rowsToken) || rowsToken is not JArray rows)
        {
            var rowsCategory = dataObject.TryGetValue("rows", out var actualRows)
                ? DescribeTokenCategory(actualRows)
                : "缺失rows字段";
            throw new InvalidOperationException(
                $"推荐课程响应缺少有效 rows 列表（类别：{rowsCategory}，长度：{dataLength} 字符，位置：{FormatPos(dataPosition)}）。");
        }

        long? total = null;
        if (dataObject.TryGetValue("total", out var totalToken) && totalToken.Type != JTokenType.Null)
        {
            total = ParseNonNegativeInteger(totalToken)
                ?? throw new InvalidOperationException(
                    $"推荐课程响应中的 total 字段无效（类别：{DescribeTokenCategory(totalToken)}，长度：{dataLength} 字符，位置：{FormatPos(dataPosition)}）。");
        }

        return ParseRecommendedRows(rows, total, dataLength, dataPosition);
    }

    private static RecommendedPage ParseRecommendedRows(
        JArray rows,
        long? total,
        int sourceLength,
        JsonPosition containerPosition)
    {
        var courses = new List<Course>(rows.Count);
        var pageCourseIds = new List<string>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var parentIndex = i + 1;
            if (rows[i] is not JObject row)
            {
                throw new InvalidOperationException(
                    $"推荐课程列表包含无效数据项（类别：{DescribeTokenCategory(rows[i])}，长度：{sourceLength} 字符，位置：第{parentIndex}父行，容器{FormatPos(containerPosition)}）。");
            }

            ValidateTeachingClassType(row, sourceLength, $"第{parentIndex}父行");

            var nestedArrays = FindNestedTeachingClassArrays(row);
            if (nestedArrays.Count > 1)
            {
                throw new InvalidOperationException(
                    $"推荐课程父课包含多个教学班列表（类别：嵌套结构歧义，长度：{sourceLength} 字符，位置：第{parentIndex}父行，结构：{DescribeObjectSchema(row)}）。");
            }

            if (nestedArrays.Count == 1)
            {
                var nestedArray = nestedArrays[0];
                for (var j = 0; j < nestedArray.Count; j++)
                {
                    var classLocation = $"第{parentIndex}父行第{j + 1}教学班";
                    if (nestedArray[j] is not JObject child)
                    {
                        throw new InvalidOperationException(
                            $"推荐课程教学班项格式无效（类别：{DescribeTokenCategory(nestedArray[j])}，长度：{sourceLength} 字符，位置：{classLocation}，结构：{DescribeObjectSchema(row)}）。");
                    }

                    ValidateTeachingClassType(child, sourceLength, classLocation);
                    var allowParentClassMetadataFallback = nestedArray.Count == 1;
                    var classCourse = BuildRecommendedCourse(
                        child,
                        row,
                        sourceLength,
                        classLocation,
                        allowParentClassMetadataFallback);
                    courses.Add(classCourse);
                    pageCourseIds.Add(classCourse.CourseId);
                }

                continue;
            }

            var directId = ReadTrimmedRecommendedField(row, "JXBID");
            if (directId.Length > 0)
            {
                var directCourse = BuildRecommendedCourse(
                    row,
                    null,
                    sourceLength,
                    $"第{parentIndex}父行",
                    allowParentClassMetadataFallback: false);
                courses.Add(directCourse);
                pageCourseIds.Add(directCourse.CourseId);
                continue;
            }

            // Parent row has neither a JXBID nor a recognizable teaching-class array: never drop silently.
            var hasEmptyArray = row.Properties().Any(p => p.Value is JArray { Count: 0 });
            var category = hasEmptyArray ? "空教学班列表" : "缺失JXBID且未识别教学班结构";
            throw new InvalidOperationException(
                $"推荐课程数据缺少教学班编号（类别：{category}，长度：{sourceLength} 字符，位置：第{parentIndex}父行，结构：{DescribeObjectSchema(row)}）。");
        }

        return new RecommendedPage(courses, pageCourseIds, rows.Count, total);
    }

    private static List<JArray> FindNestedTeachingClassArrays(JObject parent)
    {
        var matches = new List<JArray>();
        foreach (var prop in parent.Properties())
        {
            if (prop.Value is JArray array && LooksLikeTeachingClassArray(array))
            {
                matches.Add(array);
            }
        }

        return matches;
    }

    private static bool LooksLikeTeachingClassArray(JToken token)
    {
        if (token is not JArray { Count: > 0 } array)
        {
            return false;
        }

        foreach (var item in array)
        {
            if (item is JObject obj && ReadTrimmedRecommendedField(obj, "JXBID").Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string ReadTrimmedRecommendedField(JObject row, string key) =>
        ReadStringOrIntegerField(row, key).Trim();

    private static void ValidateTeachingClassType(JObject obj, int sourceLength, string location)
    {
        if (!obj.TryGetValue("teachingClassType", out var typeToken) || typeToken.Type == JTokenType.Null)
        {
            return;
        }

        if (typeToken.Type != JTokenType.String)
        {
            throw new InvalidOperationException(
                $"推荐课程教学班类型字段格式无效（类别：{DescribeTokenCategory(typeToken)}，长度：{sourceLength} 字符，位置：{location}，结构：{DescribeObjectSchema(obj)}）。");
        }

        var rowType = (typeToken.Value<string>() ?? string.Empty).Trim();
        if (rowType.Length > 0 && !string.Equals(rowType, RecommendedTeachingClassType, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"推荐课程返回了非 {RecommendedTeachingClassType} 教学班类型（类别：类型不匹配，长度：{sourceLength} 字符，位置：{location}，结构：{DescribeObjectSchema(obj)}）。");
        }
    }

    private static Course BuildRecommendedCourse(
        JObject row,
        JObject? parent,
        int sourceLength,
        string location,
        bool allowParentClassMetadataFallback)
    {
        var courseId = ReadTrimmedRecommendedField(row, "JXBID");
        if (courseId.Length == 0)
        {
            throw new InvalidOperationException(
                $"推荐课程数据缺少教学班编号（类别：字段缺失，长度：{sourceLength} 字符，位置：{location}，结构：{DescribeObjectSchema(row)}）。");
        }

        var course = new Course(row)
        {
            CourseId = courseId
        };

        var childName = ReadTrimmedRecommendedField(row, "KCM");
        var parentName = parent is null ? string.Empty : ReadTrimmedRecommendedField(parent, "KCM");
        var baseName = childName.Length > 0
            ? childName
            : parentName.Length > 0
                ? parentName
                : courseId;

        var classNumber = ReadTrimmedRecommendedField(row, "KXH");
        if (classNumber.Length == 0 && parent is not null && allowParentClassMetadataFallback)
        {
            classNumber = ReadTrimmedRecommendedField(parent, "KXH");
        }

        course.Name = classNumber.Length > 0 ? $"{baseName} [{classNumber}]" : baseName;

        if (parent is not null)
        {
            // Only fall back to parent schedule/teacher/campus for single-class parent rows;
            // multi-class summary fields must never be misattributed to a class that omits them.
            if (allowParentClassMetadataFallback)
            {
                if (string.IsNullOrWhiteSpace(course.TeacherName))
                {
                    course.TeacherName = ReadTrimmedRecommendedField(parent, "SKJS");
                }
                if (string.IsNullOrWhiteSpace(course.Campus))
                {
                    course.Campus = ReadTrimmedRecommendedField(parent, "XQ");
                }
                if (string.IsNullOrWhiteSpace(course.ClassLocation))
                {
                    course.ClassLocation = ReadTrimmedRecommendedField(parent, "YPSJDD");
                }
            }
            if (ReadTrimmedRecommendedField(row, "KCXZ").Length == 0)
            {
                course.SelectType = ReadTrimmedRecommendedField(parent, "KCXZ") switch
                {
                    "选修" => ClassSelectType.Elective,
                    "限选" => ClassSelectType.RestrictedElective,
                    _ => course.SelectType
                };
            }
        }

        if (string.IsNullOrWhiteSpace(course.TeachingClassType))
        {
            course.TeachingClassType = RecommendedTeachingClassType;
        }

        return course;
    }

    private static string DescribeObjectSchema(JObject obj, int depth = 0)
    {
        const int maxKeys = 12;
        const int maxLength = 240;
        var builder = new StringBuilder();
        builder.Append('{');
        var count = 0;
        var total = 0;

        // Prioritize arrays and nested objects so they are not truncated by leading scalar fields.
        var prioritizedProps = obj.Properties().OrderBy(prop => prop.Value.Type switch
        {
            JTokenType.Array => 0,
            JTokenType.Object => 1,
            _ => 2
        });

        foreach (var prop in prioritizedProps)
        {
            total++;
            if (count >= maxKeys || builder.Length >= maxLength)
            {
                continue;
            }

            if (count > 0)
            {
                builder.Append(',');
            }

            builder.Append(SanitizeSchemaKey(prop.Name));
            builder.Append(':');
            builder.Append(DescribeValueSchema(prop.Value, depth));
            count++;
        }

        if (total > count)
        {
            if (count > 0)
            {
                builder.Append(',');
            }

            builder.Append($"...+{total - count}");
        }

        builder.Append('}');
        return builder.ToString();
    }

    private static string DescribeValueSchema(JToken token, int depth) => token.Type switch
    {
        JTokenType.String => "str",
        JTokenType.Integer or JTokenType.Float => "num",
        JTokenType.Boolean => "bool",
        JTokenType.Null or JTokenType.Undefined => "null",
        JTokenType.Object => depth < 1 ? $"obj{DescribeObjectSchema((JObject)token, depth + 1)}" : "obj",
        JTokenType.Array => DescribeArraySchema((JArray)token, depth),
        _ => "other"
    };

    private static string DescribeArraySchema(JArray array, int depth)
    {
        if (array.Count == 0)
        {
            return "arr(0)";
        }

        var first = array[0];
        if (first is JObject obj && depth < 1)
        {
            return $"arr({array.Count}:obj{DescribeObjectSchema(obj, depth + 1)})";
        }

        return $"arr({array.Count}:{DescribeValueSchema(first, depth + 1)})";
    }

    private static string SanitizeSchemaKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 32)
        {
            return "<key>";
        }

        for (var i = 0; i < key.Length; i++)
        {
            var ch = key[i];
            var valid = (ch is >= 'A' and <= 'Z') ||
                        (ch is >= 'a' and <= 'z') ||
                        (ch == '_') ||
                        (i > 0 && ch is >= '0' and <= '9');
            if (!valid)
            {
                return "<key>";
            }
        }

        return key;
    }

    private static ParsedJson ParseJsonWithStrictRules(string text, string label)
    {
        try
        {
            using var stringReader = new StringReader(text);
            using var reader = new JsonTextReader(stringReader)
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Decimal,
                MaxDepth = MaxRecommendedJsonDepth
            };

            if (!reader.Read())
            {
                throw new InvalidOperationException(
                    $"推荐课程{label}为空（类别：空响应，长度：{text.Length} 字符，位置：第1行第1列）。");
            }

            var rootPos = CurrentPosition(reader);
            var token = ReadJsonToken(reader, text.Length, isRootObjectAllowed: true, inRowContext: false, depth: 0);

            while (reader.Read())
            {
                if (reader.TokenType == JsonToken.Comment)
                {
                    continue;
                }

                var extraPos = CurrentPosition(reader);
                throw new InvalidOperationException(
                    $"推荐课程{label}存在多余内容（类别：JSON格式错误，长度：{text.Length} 字符，位置：{FormatPos(extraPos)}）。");
            }

            return new ParsedJson(token, rootPos, text.Length);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (JsonReaderException error)
        {
            throw new InvalidOperationException(
                $"推荐课程{label}格式异常（类别：JSON格式错误，长度：{text.Length} 字符，位置：第{error.LineNumber}行第{error.LinePosition}列）。");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                $"推荐课程{label}格式异常（类别：JSON格式错误，长度：{text.Length} 字符，位置：未知位置）。");
        }
    }

    private static JToken ReadJsonToken(
        JsonTextReader reader,
        int sourceLength,
        bool isRootObjectAllowed,
        bool inRowContext,
        int depth)
    {
        if (depth > MaxRecommendedJsonDepth)
        {
            throw new InvalidOperationException(
                $"推荐课程响应嵌套过深（类别：JSON格式错误，长度：{sourceLength} 字符，位置：{FormatPos(CurrentPosition(reader))}）。");
        }

        return reader.TokenType switch
        {
            JsonToken.StartObject => ReadJsonObject(reader, sourceLength, isRootObjectAllowed, inRowContext, depth + 1),
            JsonToken.StartArray => ReadJsonArray(reader, sourceLength, depth + 1),
            JsonToken.String => new JValue(reader.Value?.ToString() ?? string.Empty),
            JsonToken.Integer => new JValue(reader.Value),
            JsonToken.Float => new JValue(reader.Value),
            JsonToken.Boolean => new JValue(reader.Value),
            JsonToken.Null => JValue.CreateNull(),
            JsonToken.Comment => ReadNextNonComment(reader, sourceLength, isRootObjectAllowed, inRowContext, depth),
            _ => throw new InvalidOperationException(
                $"推荐课程响应包含未识别内容（类别：JSON格式错误，长度：{sourceLength} 字符，位置：{FormatPos(CurrentPosition(reader))}）。")
        };
    }

    private static JToken ReadNextNonComment(
        JsonTextReader reader,
        int sourceLength,
        bool isRootObjectAllowed,
        bool inRowContext,
        int depth)
    {
        while (reader.Read())
        {
            if (reader.TokenType != JsonToken.Comment)
            {
                return ReadJsonToken(reader, sourceLength, isRootObjectAllowed, inRowContext, depth);
            }
        }

        throw new InvalidOperationException(
            $"推荐课程响应格式不完整（类别：JSON格式错误，长度：{sourceLength} 字符，位置：{FormatPos(CurrentPosition(reader))}）。");
    }

    private static JObject ReadJsonObject(
        JsonTextReader reader,
        int sourceLength,
        bool isRoot,
        bool inRowContext,
        int depth)
    {
        var obj = new JObject();
        var seenKeyCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.Comment)
            {
                continue;
            }

            if (reader.TokenType == JsonToken.EndObject)
            {
                return obj;
            }

            if (reader.TokenType != JsonToken.PropertyName)
            {
                throw new InvalidOperationException(
                    $"推荐课程响应对象格式异常（类别：JSON格式错误，长度：{sourceLength} 字符，位置：{FormatPos(CurrentPosition(reader))}）。");
            }

            var propName = reader.Value?.ToString() ?? string.Empty;
            var propPos = CurrentPosition(reader);

            if (!reader.Read())
            {
                throw new InvalidOperationException(
                    $"推荐课程响应字段值缺失（类别：JSON格式错误，长度：{sourceLength} 字符，位置：{FormatPos(propPos)}）。");
            }

            var childIsRow = !isRoot && string.Equals(propName, "rows", StringComparison.OrdinalIgnoreCase);
            var value = ReadJsonToken(reader, sourceLength, isRootObjectAllowed: false, inRowContext: inRowContext || childIsRow, depth);

            var count = seenKeyCounts.GetValueOrDefault(propName) + 1;
            seenKeyCounts[propName] = count;

            if (isRoot && string.Equals(propName, "code", StringComparison.OrdinalIgnoreCase) && count > 1)
            {
                throw new InvalidOperationException(
                    $"推荐课程响应包含重复的 code 字段（类别：重复code字段，长度：{sourceLength} 字符，位置：{FormatPos(propPos)}）。");
            }

            if (obj.TryGetValue(propName, StringComparison.OrdinalIgnoreCase, out var existing))
            {
                if (JToken.DeepEquals(existing, value))
                {
                    // Identical duplicate values are harmless; retain the original entry.
                    continue;
                }

                var isCritical = inRowContext
                    ? CriticalRowFields.Contains(propName) ||
                      LooksLikeTeachingClassArray(existing) ||
                      LooksLikeTeachingClassArray(value)
                    : CriticalEnvelopeFields.Contains(propName) || CriticalRowFields.Contains(propName);
                if (isCritical)
                {
                    throw new InvalidOperationException(
                        $"推荐课程响应存在冲突的关键字段（类别：重复字段冲突，长度：{sourceLength} 字符，位置：{FormatPos(propPos)}）。");
                }

                // Tolerate conflicting duplicates on non-critical row metadata without overwriting.
                continue;
            }

            obj[propName] = value;
        }

        throw new InvalidOperationException(
            $"推荐课程响应对象未闭合（类别：JSON格式错误，长度：{sourceLength} 字符，位置：{FormatPos(CurrentPosition(reader))}）。");
    }

    private static JArray ReadJsonArray(JsonTextReader reader, int sourceLength, int depth)
    {
        var array = new JArray();
        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.Comment)
            {
                continue;
            }

            if (reader.TokenType == JsonToken.EndArray)
            {
                return array;
            }

            // Items inside arrays are treated as row objects when checking duplicate critical fields.
            var item = ReadJsonToken(reader, sourceLength, isRootObjectAllowed: false, inRowContext: true, depth);
            array.Add(item);
        }

        throw new InvalidOperationException(
            $"推荐课程响应数组未闭合（类别：JSON格式错误，长度：{sourceLength} 字符，位置：{FormatPos(CurrentPosition(reader))}）。");
    }

    private static string StripLeadingBom(string text) => text.TrimStart('\uFEFF');

    private static JsonPosition CurrentPosition(JsonTextReader reader) =>
        new(Math.Max(1, reader.LineNumber), Math.Max(1, reader.LinePosition));

    private static string FormatPos(JsonPosition pos) => $"第{pos.Line}行第{pos.Column}列";

    private static string DescribeTokenCategory(JToken token) => token.Type switch
    {
        JTokenType.Object => "JSON对象",
        JTokenType.Array => "JSON数组",
        JTokenType.String => "JSON字符串",
        JTokenType.Integer or JTokenType.Float => "JSON数值",
        JTokenType.Boolean => "JSON布尔",
        JTokenType.Null or JTokenType.Undefined => "JSON空值",
        _ => "未识别JSON类型"
    };

    private static InvalidOperationException FormatUnrecognizedResponse(
        string category,
        int length,
        JsonPosition pos) =>
        new($"推荐课程响应格式无法识别（类别：{category}，长度：{length} 字符，位置：{FormatPos(pos)}）。");

    private static string? ReadRecommendedCode(JObject root)
    {
        if (!root.TryGetValue("code", out var token))
        {
            return null;
        }

        return token.Type switch
        {
            JTokenType.Integer => token.Value<long>().ToString(),
            JTokenType.String => string.IsNullOrWhiteSpace(token.Value<string>())
                ? null
                : token.Value<string>()!.Trim(),
            _ => null
        };
    }

    private static long? ParseNonNegativeInteger(JToken token)
    {
        switch (token.Type)
        {
            case JTokenType.Integer:
                var value = token.Value<long>();
                return value >= 0 ? value : null;
            case JTokenType.String:
                return long.TryParse(token.Value<string>()?.Trim(), out var parsed) && parsed >= 0
                    ? parsed
                    : null;
            default:
                return null;
        }
    }

    private void EnsureSameRecommendedSession(Http activeClient, string batchId, string activeToken)
    {
        if (sessionExpired)
        {
            throw new InvalidOperationException("登录已失效，请重新登录。");
        }

        if (!ReferenceEquals(client, activeClient) ||
            !string.Equals(token, activeToken, StringComparison.Ordinal) ||
            !string.Equals(batch?.batchId?.Trim(), batchId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("会话或选课批次已变更，推荐课程查询已取消。");
        }
    }
}
