using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Lexarbor.Learning.Service;

/// <summary>The query-string reads more than one learning endpoint shares.</summary>
internal static class LearningInput
{
    /// <summary>
    /// True when the query names no such key, so <paramref name="value"/> keeps its default, or
    /// names it exactly once with an invariant integer.
    /// </summary>
    internal static bool TryReadInt(HttpRequest request, string key, int defaultValue, out int value)
    {
        value = defaultValue;
        return !request.Query.TryGetValue(key, out var values) ||
            (values.Count == 1 && int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out value));
    }

    /// <summary>
    /// True when the query omits <c>tzOffsetMinutes</c> (so <paramref name="offset"/> is 0) or
    /// names it exactly once with an invariant integer between -720 and 840.
    /// </summary>
    internal static bool TryReadTimeZoneOffset(HttpRequest request, out int offset)
    {
        offset = 0;
        return !request.Query.TryGetValue("tzOffsetMinutes", out var values) ||
            (values.Count == 1 && int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out offset)
             && offset is >= -720 and <= 840);
    }
}
