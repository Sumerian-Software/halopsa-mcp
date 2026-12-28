using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

internal sealed record EmbeddedImage(int Number, string? Alt, int? Width, int? Height, string Source) {
    internal bool IsDataUri => Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The images in a ticket's or action's HTML that this server can open: files HaloPSA stores and data URIs.
/// Images on other sites are left out, so ticket text can't make the server call an arbitrary address.
/// </summary>
internal static partial class EmbeddedImages {
    private const string HaloImagePath = "/api/attachment/image";
    private const int MaxAltChars = 200;

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 5000)]
    private static partial Regex Comment();

    [GeneratedRegex("""<img\s(?:[^>"']|"[^"]*"|'[^']*')*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ImageTag();

    [GeneratedRegex("""(?<name>[^\s=>"'/]+)\s*=\s*(?:"(?<double>[^"]*)"|'(?<single>[^']*)'|(?<bare>[^\s>"']+))""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 5000)]
    private static partial Regex Attribute();

    [GeneratedRegex("data:image/[a-z0-9.+-]+;base64,[a-z0-9+/=%]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ImageData();

    internal static string WithoutImageData(string text) => ImageData().Replace(text, "[image data]");

    internal static IReadOnlyList<EmbeddedImage> Find(string? html, string haloUrl) {
        if (string.IsNullOrEmpty(html) || !html.Contains("<img", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(haloUrl, UriKind.Absolute, out var halo)) {
            return [];
        }
        return [.. ImageTag().Matches(Comment().Replace(html, " "))
            .Select(tag => Attributes(tag.Value))
            .Select(attributes => (Attributes: attributes, Source: Source(attributes.GetValueOrDefault("src"), halo)))
            .Where(i => i.Source is not null)
            .DistinctBy(i => i.Source, StringComparer.Ordinal)
            .Select((i, index) => new EmbeddedImage(index + 1, Alt(i.Attributes.GetValueOrDefault("alt")),
                Pixels(i.Attributes.GetValueOrDefault("width")), Pixels(i.Attributes.GetValueOrDefault("height")), i.Source!))];
    }

    private static Dictionary<string, string> Attributes(string tag) =>
        Attribute().Matches(tag)
            .GroupBy(m => m.Groups["name"].Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => WebUtility.HtmlDecode(Value(g.First())), StringComparer.OrdinalIgnoreCase);

    private static string Value(Match match) =>
        match.Groups["double"].Success ? match.Groups["double"].Value
        : match.Groups["single"].Success ? match.Groups["single"].Value
        : match.Groups["bare"].Value;

    private static string? Source(string? src, Uri halo) {
        var value = src?.Trim() ?? "";
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) {
            return value;
        }
        return Uri.TryCreate(halo, value, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && string.Equals(uri.IdnHost, halo.IdnHost, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.AbsolutePath, HaloImagePath, StringComparison.OrdinalIgnoreCase)
                ? uri.AbsoluteUri
                : null;
    }

    private static string? Alt(string? alt) =>
        string.IsNullOrWhiteSpace(alt) ? null : alt.Length > MaxAltChars ? alt[..MaxAltChars] : alt;

    private static int? Pixels(string? value) {
        var digits = value?.Trim() ?? "";
        if (digits.EndsWith("px", StringComparison.OrdinalIgnoreCase)) {
            digits = digits[..^2];
        }
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var pixels) ? pixels : null;
    }
}
