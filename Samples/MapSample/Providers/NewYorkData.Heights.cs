using System;
using System.Globalization;

namespace MapSample.Providers;

internal static partial class NewYorkData
{
    internal static string ExtractBuildingHeight(string tags)
    {
        var height = Tag(tags, "\"height\"=>\"");
        bool feet = height.EndsWith("ft", StringComparison.OrdinalIgnoreCase) || height.EndsWith("'");
        if (height.EndsWith("ft", StringComparison.OrdinalIgnoreCase))
            height = height[..^2];
        else if (feet || height.EndsWith("m", StringComparison.OrdinalIgnoreCase))
            height = height[..^1];

        if (PositiveNumber(height, out double meters))
            return (feet ? meters * 0.3048 : meters).ToString(CultureInfo.InvariantCulture);
        if (PositiveNumber(Tag(tags, "\"building:levels\"=>\""), out double levels))
            return (levels * 3).ToString(CultureInfo.InvariantCulture);
        return "9";

        static bool PositiveNumber(ReadOnlySpan<char> text, out double value) =>
            double.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
            && value > 0 && double.IsFinite(value);

        // BBBike stores extra tags as comma-separated hstore pairs. Match the full quoted
        // key so that min_height, roof:height and escaped quotes in other values don't match.
        static ReadOnlySpan<char> Tag(ReadOnlySpan<char> text, ReadOnlySpan<char> prefix)
        {
            int start = text.IndexOf(prefix, StringComparison.Ordinal);
            if (start < 0)
                return [];
            var remaining = text[(start + prefix.Length)..];
            int end = remaining.IndexOf('"');
            return end < 0 ? [] : remaining[..end].Trim();
        }
    }
}
