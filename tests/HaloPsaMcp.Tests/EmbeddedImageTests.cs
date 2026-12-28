using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using ModelContextProtocol.Protocol;
using SkiaSharp;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class EmbeddedImageTests {
    private const string HaloUrl = "https://test.halopsa.com";
    private const string Link = "https://test.halopsa.com/api/attachment/image?token=abc.def&x=1";
    private const string Cdn = "https://cdn.haloservicedesk.com/files/a.png?sig=1";

    private static readonly byte[] Png = InlineImageTests.Picture(20, 10, SKEncodedImageFormat.Png);

    private static readonly AppConfig Config = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = HaloUrl, ClientId = "test-client" }
    };

    private static string Tag(string src) => $"""<img alt="Error &amp; code" width="737" height="423px" src="{WebUtility.HtmlEncode(src)}">""";

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static AttachmentDownloader Downloader(StubHttpHandler files) =>
        new(new SingleHttpClientFactory(new HttpClient(files)), AttachmentOptions.Default);

    private static StubHttpHandler RedirectingTo(string target, List<string> fetched) => new() {
        Responder = req => {
            fetched.Add(req.RequestUri!.AbsoluteUri);
            return req.RequestUri.Host == "test.halopsa.com"
                ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(target) } }
                : new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new ByteArrayContent(Png) { Headers = { ContentType = new("image/png") } }
                };
        }
    };

    [Fact]
    public void Finds_halopsa_and_data_images_and_leaves_out_the_rest() {
        var html = $"""
            <p>Hi</p>{Tag(Link)}
            <IMG data-src="https://x.example/a.png" originalsrc='{Link}' src='/api/Attachment/image?token=two'>
            <img src="data:image/png;base64,AAAA" alt="a > b">
            <!-- <img src="/api/attachment/image?token=hidden"> -->
            <img src="https://logo.example/pixel.png"><img src="cid:image001.png"><img alt="none">
            <img src="http://test.halopsa.com/api/attachment/image?token=plain">
            <img src="https://test.halopsa.com.evil.example/api/attachment/image?token=x">
            <img src="https://test.halopsa.com/api/Tickets/1">
            {Tag(Link)}
            """;

        var images = EmbeddedImages.Find(html, HaloUrl);

        Assert.Equal([
            new EmbeddedImage(1, "Error & code", 737, 423, Link),
            new EmbeddedImage(2, null, null, null, "https://test.halopsa.com/api/Attachment/image?token=two"),
            new EmbeddedImage(3, "a > b", null, null, "data:image/png;base64,AAAA")
        ], images);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<p>no pictures</p>")]
    [InlineData("<img src=\"unclosed")]
    public void Text_without_images_has_none(string? html) => Assert.Empty(EmbeddedImages.Find(html, HaloUrl));

    [Fact]
    public void Rows_list_their_images_without_links() {
        var row = HaloPsaMcpTools.WithEmbeddedImages(
            JsonSerializer.SerializeToElement(new { id = 3, note = "See", note_html = Tag(Link) }), "note", "note_html", Config);

        var trimmed = HaloPsaMcpTools.TrimFields(row, HaloPsaMcpConstants.ActionSummaryFields);

        Assert.Equal("""{"id":3,"note":"See","embedded_images":[{"image":1,"alt":"Error \u0026 code","width":737,"height":423}]}""", trimmed.GetRawText());
    }

    [Fact]
    public void Image_data_in_the_plain_text_is_left_out() {
        const string html = """<p>See</p><img alt="shot" src="data:image/png;base64,iVBORw0KGgo=">""";

        var row = HaloPsaMcpTools.WithEmbeddedImages(
            JsonSerializer.SerializeToElement(new { details = html, details_html = html }), "details", "details_html", Config);

        Assert.Equal("""<p>See</p><img alt="shot" src="[image data]">""", row.GetProperty("details").GetString());
        Assert.Equal(1, row.GetProperty("embedded_images").GetArrayLength());
    }

    [Fact]
    public async Task Listing_actions_asks_for_the_html_note() {
        var halo = new StubHttpHandler { Responder = _ => Json(new { actions = Array.Empty<object>() }) };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo);

        await ListActionsQueryHandler.Handle(new ListActionsQuery(11, 5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        Assert.Contains("includehtmlnote=true", halo.LastRequest!.RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Opens_an_image_in_the_ticket_details_through_halopsas_redirect() {
        var halo = new StubHttpHandler { Responder = _ => Json(new { id = 11, details_html = Tag(Link) }) };
        var fetched = new List<string>();
        var files = RedirectingTo(Cdn, fetched);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo);

        var result = await HaloPsaMcpTools.HalopsaGetEmbeddedImage(fixture.Factory, fixture.ContextAccessor, Config, Downloader(files), 11);

        Assert.Equal("/api/Tickets/11", halo.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Equal([Link, Cdn], fetched);
        Assert.Null(files.LastRequest!.Headers.Authorization);
        Assert.DoesNotContain("token", Assert.IsType<TextContentBlock>(result.Content[0]).Text, StringComparison.Ordinal);
        Assert.Equal("image/png", Assert.IsType<ImageContentBlock>(result.Content[1]).MimeType);
    }

    [Fact]
    public async Task Opens_a_data_image_in_an_action_note_without_fetching() {
        var html = Tag(Link) + $"""<img src="data:image/png;base64,{Convert.ToBase64String(Png)}">""";
        var halo = new StubHttpHandler { Responder = _ => Json(new { id = 4, ticket_id = 11, note_html = html }) };
        var files = new StubHttpHandler();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo);

        var result = await HaloPsaMcpTools.HalopsaGetEmbeddedImage(
            fixture.Factory, fixture.ContextAccessor, Config, Downloader(files), 11, image: 2, action_id: 4);

        Assert.Equal("/api/Actions/4", halo.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Contains("ticket_id=11", halo.LastRequest.RequestUri.Query, StringComparison.Ordinal);
        Assert.IsType<ImageContentBlock>(result.Content[1]);
        Assert.Null(files.LastRequest);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("https://internal.example/a.png")]
    [InlineData("http://cdn.haloservicedesk.com/a.png")]
    public async Task A_redirect_off_the_allowed_hosts_is_not_followed(string target) {
        var fetched = new List<string>();

        await Assert.ThrowsAsync<ToolInputException>(() => Downloader(RedirectingTo(target, fetched))
            .DownloadAsync(Link, HaloUrl, CancellationToken.None, followOneRedirect: true));

        Assert.Equal([Link], fetched);
    }

    [Fact]
    public async Task Only_one_redirect_is_followed() {
        var fetched = new List<string>();

        await Assert.ThrowsAsync<ToolInputException>(() => Downloader(RedirectingTo(Link, fetched))
            .DownloadAsync(Link, HaloUrl, CancellationToken.None, followOneRedirect: true));

        Assert.Equal(2, fetched.Count);
    }

    [Fact]
    public async Task A_missing_image_or_an_action_of_another_ticket_is_refused() {
        var halo = new StubHttpHandler { Responder = _ => Json(new { id = 4, ticket_id = 12, note_html = Tag(Link), details_html = Tag(Link) }) };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo);

        var missing = await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaGetEmbeddedImage(
            fixture.Factory, fixture.ContextAccessor, Config, Downloader(new StubHttpHandler()), 11, image: 2));
        var foreign = await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaGetEmbeddedImage(
            fixture.Factory, fixture.ContextAccessor, Config, Downloader(new StubHttpHandler()), 11, action_id: 4));

        Assert.Contains("it has 1", missing.Message, StringComparison.Ordinal);
        Assert.Contains("no action 4", foreign.Message, StringComparison.Ordinal);
    }
}
