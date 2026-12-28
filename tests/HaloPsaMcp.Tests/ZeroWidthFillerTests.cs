using System.Text.Encodings.Web;
using System.Text.Json;
using HaloPsaMcp.Modules.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HaloPsaMcp.Tests;

public class ZeroWidthFillerTests {
    private static readonly JsonSerializerOptions Raw = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static TheoryData<string, string> Texts => new() {
        { "here:\u200B\u200B\u200B\u200B\u200BFollow us", "here:Follow us" },
        { "act now\r\n\u200C \u200C \u200C \r\nFree", "act now\r\n   \r\nFree" },
        { "a\u200Db\u2060c\uFEFFd", "abcd" },
        { "\u200Cstart and end\u200D", "start and end" },
        { "\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645", "\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645" },
        { "\u0915\u094D\u200D\u0937", "\u0915\u094D\u200D\u0937" },
        { "\U0001F468\u200D\U0001F469\u200D\U0001F467", "\U0001F468\u200D\U0001F469\u200D\U0001F467" },
        { "\u2764\uFE0F\u200D\U0001F525", "\u2764\uFE0F\u200D\U0001F525" },
        { "\u0645\u200C\u200D\u200C\u062E", "\u0645\u062E" },
        { "tag\U000E0041 bidi\u202E dash\u2011", "tag\U000E0041 bidi\u202E dash\u2011" },
        { @"C:\u200B\path \\u200B", @"C:\u200B\path \\u200B" },
        { "", "" }
    };

    [Theory]
    [MemberData(nameof(Texts))]
    public void Json_results_lose_filler_only_whether_escaped_or_not(string text, string expected) {
        string[] results = [JsonSerializer.Serialize(new { note = text }), JsonSerializer.Serialize(new { note = text }, Raw)];

        Assert.All(results, json =>
            Assert.Equal(expected, JsonElement.Parse(ZeroWidthFiller.Remove(json)).GetProperty("note").GetString()));
    }

    [Theory]
    [InlineData("plain \u200Btext", "plain text")]
    [InlineData("ends with \\", "ends with \\")]
    [InlineData("\u200B ends with \\u20", " ends with \\u20")]
    public void Plain_text_is_cleaned_too(string text, string expected) => Assert.Equal(expected, ZeroWidthFiller.Remove(text));

    [Fact]
    public void Tool_and_resource_results_are_cleaned() {
        var tool = new CallToolResult { Content = [new TextContentBlock { Text = "a\u200Bb" }, ImageContentBlock.FromBytes(new byte[] { 1 }, "image/png")] };
        var resource = new ReadResourceResult { Contents = [new TextResourceContents { Uri = "halopsa://tickets/1", Text = "a\u200Bb" }] };

        ZeroWidthFiller.Remove(tool);
        ZeroWidthFiller.Remove(resource);

        Assert.Equal("ab", Assert.IsType<TextContentBlock>(tool.Content[0]).Text);
        Assert.Equal("ab", Assert.IsType<TextResourceContents>(resource.Contents[0]).Text);
    }
}
