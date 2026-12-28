using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const int MaxInlineTextChars = 100_000;

    private static readonly string[] AttachmentFields = [
        "id", "filename", "desc", "filesize", "datecreated", "ticket_id", "action_id", "showforusers", "isimage", "type", "content_type"
    ];

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List a ticket's attachments: id, file name (desc holds the original name), size, date and whether the end user can see it. " +
                 "Rows HaloPSA returns for other tickets are dropped. Pictures pasted into the ticket's text aren't attachments: " +
                 "embedded_images in halopsa_get_ticket and halopsa_list_actions lists those.")]
    public static Task<string> HalopsaListAttachments(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Ticket ID")] int ticket_id,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Attachment",
                new Dictionary<string, string> { ["ticket_id"] = ticket_id.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                [HaloPsaCacheTags.Ticket(ticket_id)], cancellationToken).ConfigureAwait(false);
            var page = new PagedRows(HaloPsaJson.Rows(data), false, null, 1)
                .Recheck(row => (HaloPsaJson.Int(row, "ticket_id") ?? HaloPsaJson.Int(row, "faultid")) == ticket_id);
            return RenderRows("attachments", new HaloPsa.Queries.PagedListResult(page.Rows, false, page.DroppedByRecheck), AttachmentFields);
        }, cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Attach a file to a ticket. data is base64 or a data URI; plain base64 is converted, because HaloPSA silently drops it. " +
                 "Hidden from the end user unless visible_to_user=true. Sends no email.")]
    public static Task<string> HalopsaUploadAttachment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        AttachmentOptions attachmentOptions,
        [Description("Ticket ID")] int ticket_id,
        [Description("File name, e.g. screenshot.png")] string filename,
        [Description("File content: base64, or a data URI (data:<type>;base64,...)")] string data,
        [Description("Media type, e.g. image/png; by default taken from the data URI or the file name")] string? content_type = null,
        [Description("Let the end user see the file")] bool visible_to_user = false,
        CancellationToken cancellationToken = default) {
        var upload = AttachmentData.ToUpload(new AttachmentInput(filename, data, content_type), attachmentOptions.MaxBytes, ticket_id, visible_to_user);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            JsonElement result;
            try {
                result = await client.PostAsync<JsonElement>("/api/Attachment", new[] { upload }, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            } finally {
                await client.InvalidateCacheAsync(
                    [HaloPsaCacheTags.Attachments, HaloPsaCacheTags.Ticket(ticket_id), HaloPsaCacheTags.Tickets], cancellationToken)
                    .ConfigureAwait(false);
            }
            var id = HaloPsaJson.First(result) is { } saved ? HaloPsaJson.Int(saved, "id") : null;
            return ToJson(new {
                success = id is > 0,
                ticket_id,
                attachment_id = id,
                filename = upload.FileName,
                visible_to_user,
                message = id is > 0
                    ? $"{upload.FileName} attached to ticket #{ticket_id}."
                    : "HaloPSA didn't confirm the upload. Check with halopsa_list_attachments before trying again."
            });
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Download an attachment's content. HaloPSA hands out a short-lived link, fetched without credentials over HTTPS " +
                 "from the HaloPSA host or an allowed storage host, with no redirects and a size limit. Images come back as images, " +
                 "text as text and other files as an embedded resource. Images over the server's inline limit are scaled down; " +
                 "other files over theirs return only their name, type and size.")]
    public static async Task<CallToolResult> HalopsaDownloadAttachment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        AttachmentDownloader downloader,
        [Description("Attachment ID (halopsa_list_attachments)")] int attachment_id,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client is null) {
            return new CallToolResult { Content = [new TextContentBlock { Text = HaloPsaMcpConstants.AuthRequiredMessage(appConfig) }] };
        }
        var meta = await client.GetAsync<JsonElement>($"/api/Attachment/{attachment_id}", cancellationToken: cancellationToken).ConfigureAwait(false);
        var link = HaloPsaJson.String(meta, "link");
        var file = await downloader.DownloadAsync(link, appConfig.HaloPsa.Url, cancellationToken).ConfigureAwait(false);
        var name = AttachmentName(meta)
            ?? AttachmentName(await AttachmentRowAsync(client, attachment_id, cancellationToken).ConfigureAwait(false))
            ?? (file.FileName is { Length: > 0 } served ? Path.GetFileName(served) : null)
            ?? $"attachment-{attachment_id}";
        var type = file.ContentType is { Length: > 0 } t && t != "application/octet-stream" ? t : AttachmentData.MediaType(name);

        var info = new JsonObject {
            ["attachment_id"] = attachment_id,
            ["filename"] = name,
            ["content_type"] = type,
            ["size"] = file.Content.Length
        };
        return await FileResultAsync(
            info, file.Content, type, $"halopsa://attachment/{attachment_id}/{Uri.EscapeDataString(name)}", downloader.Options, cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Open a picture embedded in a ticket's text, such as a screenshot pasted into an email. embedded_images in " +
                 "halopsa_get_ticket (the ticket's details) and halopsa_list_actions (an action's note) lists them. " +
                 "Large images are scaled down.")]
    public static async Task<CallToolResult> HalopsaGetEmbeddedImage(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        AttachmentDownloader downloader,
        [Description("Ticket ID")] int ticket_id,
        [Description("The image number from embedded_images")] int image = 1,
        [Description("Action ID, for a picture in that action's note; omit for the ticket's details")] int? action_id = null,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client is null) {
            return new CallToolResult { Content = [new TextContentBlock { Text = HaloPsaMcpConstants.AuthRequiredMessage(appConfig) }] };
        }
        var place = action_id is null ? $"ticket #{ticket_id}'s details" : $"the note of action {action_id} on ticket #{ticket_id}";
        var images = EmbeddedImages.Find(
            await TicketHtmlAsync(client, ticket_id, action_id, cancellationToken).ConfigureAwait(false), appConfig.HaloPsa.Url);
        var found = images.FirstOrDefault(i => i.Number == image) ?? throw new ToolInputException(images.Count == 0
            ? $"There are no embedded images in {place}."
            : $"There is no image {image} in {place}; it has {images.Count}.");

        var file = found.IsDataUri
            ? AttachmentData.FromDataUri(found.Source, downloader.Options.MaxBytes)
            : await downloader.DownloadAsync(found.Source, appConfig.HaloPsa.Url, cancellationToken, followOneRedirect: true).ConfigureAwait(false);
        var type = file.ContentType is { Length: > 0 } t ? t : "application/octet-stream";
        var info = new JsonObject { ["ticket_id"] = ticket_id };
        if (action_id is not null) {
            info["action_id"] = action_id;
        }
        info["image"] = image;
        info["alt"] = found.Alt;
        info["content_type"] = type;
        info["size"] = file.Content.Length;
        return await FileResultAsync(
            info, file.Content, type, $"halopsa://ticket/{ticket_id}/action/{action_id ?? 0}/image/{image}", downloader.Options, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<string?> TicketHtmlAsync(HaloPsaClient client, int ticketId, int? actionId, CancellationToken cancellationToken) {
        if (actionId is null) {
            var ticket = await client.GetCachedAsync<JsonElement>(
                HaloPsaCacheTier.Entity, $"/api/Tickets/{ticketId}", null, [HaloPsaCacheTags.Ticket(ticketId)], cancellationToken).ConfigureAwait(false);
            return HaloPsaJson.String(ticket, "details_html");
        }
        var action = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Actions/{actionId}",
            new Dictionary<string, string> {
                ["ticket_id"] = ticketId.ToString(CultureInfo.InvariantCulture),
                ["includehtmlnote"] = "true"
            },
            [HaloPsaCacheTags.Ticket(ticketId)], cancellationToken).ConfigureAwait(false);
        return HaloPsaJson.Int(action, "ticket_id") == ticketId && HaloPsaJson.Int(action, "id") == actionId
            ? HaloPsaJson.String(action, "note_html")
            : throw new ToolInputException($"Ticket #{ticketId} has no action {actionId}.");
    }

    internal static JsonElement WithEmbeddedImages(JsonElement row, string textField, string htmlField, AppConfig appConfig) {
        var images = EmbeddedImages.Find(HaloPsaJson.String(row, htmlField), appConfig.HaloPsa.Url);
        if (images.Count == 0) {
            return row;
        }
        var copy = JsonObject.Create(row)!;
        if (HaloPsaJson.String(row, textField) is { } text) {
            copy[textField] = EmbeddedImages.WithoutImageData(text);
        }
        copy["embedded_images"] = new JsonArray([.. images.Select(i => new JsonObject {
            ["image"] = i.Number, ["alt"] = i.Alt, ["width"] = i.Width, ["height"] = i.Height
        })]);
        return JsonSerializer.SerializeToElement(copy);
    }

    private static async Task<CallToolResult> FileResultAsync(
        JsonObject info, byte[] content, string type, string uri, AttachmentOptions options, CancellationToken cancellationToken) {
        ContentBlock? block = null;
        if (type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && type != "image/svg+xml") {
            var shown = await InlineImage.PrepareAsync(content, type, options.InlineImageBytes, cancellationToken).ConfigureAwait(false);
            if (shown is null) {
                info["inline"] = false;
                info["message"] = content.Length > options.InlineImageBytes
                    ? TooLargeInline(content.Length, "images", options.InlineImageBytes, AttachmentOptions.InlineImageBytesEnv, " and it couldn't be scaled down")
                    : "This image format can't be shown. Open it in HaloPSA instead.";
            } else {
                if (shown.ConvertedFrom is { } original) {
                    info["converted"] = $"Shown as {shown.ContentType}, {shown.Width}x{shown.Height}, {shown.Content.Length} bytes; the original is {original}.";
                }
                block = ImageContentBlock.FromBytes(shown.Content, shown.ContentType);
            }
        } else if (IsText(type) && TryUtf8(content) is { } text) {
            info["truncated"] = text.Length > MaxInlineTextChars;
            info["text"] = text.Length > MaxInlineTextChars ? text[..MaxInlineTextChars] : text;
        } else if (content.Length > options.InlineBytes) {
            info["inline"] = false;
            info["message"] = TooLargeInline(content.Length, "files", options.InlineBytes, AttachmentOptions.InlineBytesEnv);
        } else {
            block = new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(content, uri, type) };
        }
        var result = new CallToolResult { Content = [new TextContentBlock { Text = info.ToJsonString(IndentedJsonOptions) }] };
        if (block is not null) {
            result.Content.Add(block);
        }
        return result;
    }

    private static string TooLargeInline(int size, string kind, long limit, string limitEnv, string detail = "") =>
        string.Create(CultureInfo.InvariantCulture,
            $"The file is {size} bytes, too large to return inline (this server returns {kind} up to {limit} bytes, {limitEnv}){detail}. Open it in HaloPSA instead.");

    private static string? AttachmentName(JsonElement row) =>
        HaloPsaJson.String(row, "desc") is { Length: > 0 } original ? original
        : HaloPsaJson.String(row, "filename") is { Length: > 0 } stored ? stored
        : null;

    private static async Task<JsonElement> AttachmentRowAsync(HaloPsaClient client, int attachmentId, CancellationToken cancellationToken) {
        try {
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Attachment",
                new Dictionary<string, string> { ["one_attachment_id"] = attachmentId.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                [HaloPsaCacheTags.Entity(HaloPsaCacheTags.AttachmentArea, attachmentId)], cancellationToken).ConfigureAwait(false);
            return HaloPsaJson.Rows(data).FirstOrDefault(r => HaloPsaJson.Int(r, "id") == attachmentId);
        } catch (HaloPsaApiException) {
            return default;
        }
    }

    private static bool IsText(string type) =>
        type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || type is "application/json" or "application/xml" or "application/csv" or "image/svg+xml";

    private static string? TryUtf8(byte[] content) {
        try {
            return new UTF8Encoding(false, true).GetString(content);
        } catch (DecoderFallbackException) {
            return null;
        }
    }
}
