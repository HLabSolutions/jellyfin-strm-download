using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StrmDownload.Web;

/// <summary>
/// Intercepts the native "Items/{itemId}/Download" request, before it reaches
/// Jellyfin's own controller, and serves the remote content a .strm file
/// points to instead of the .strm text file itself. The .strm file is read
/// from disk on every request so the URL is always current, even if the file
/// was updated since the last library scan. By default the client is redirected
/// to the URL; optionally the content is proxied through the server. This fixes
/// downloads for every client (Jellyfin Web, mobile apps, etc.) since they all
/// call the same native URL - no client-side changes needed. Items not backed by
/// a URL, missing items and unauthenticated requests fall through to Jellyfin's
/// own controller, which handles them exactly as before.
/// </summary>
public class StrmDownloadInterceptorMiddleware
{
    /// <summary>
    /// A .strm file only holds a URL, so anything bigger than this is a real
    /// media file and is never read.
    /// </summary>
    private const long MaxStrmFileLength = 8 * 1024;

    private static readonly Regex DownloadPathRegex = new(
        @"/Items/(?<id>[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12})/Download/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly RequestDelegate _next;
    private readonly ILogger<StrmDownloadInterceptorMiddleware> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrmDownloadInterceptorMiddleware"/> class.
    /// </summary>
    /// <param name="next">The next middleware in the pipeline.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{StrmDownloadInterceptorMiddleware}"/> interface.</param>
    public StrmDownloadInterceptorMiddleware(RequestDelegate next, ILogger<StrmDownloadInterceptorMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>
    /// Invokes the middleware. Extra parameters are resolved per-request from
    /// the DI container, as is standard for ASP.NET Core middleware.
    /// </summary>
    /// <param name="context">The current HTTP context.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="authContext">Instance of the <see cref="IAuthorizationContext"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task InvokeAsync(
        HttpContext context,
        ILibraryManager libraryManager,
        IAuthorizationContext authContext,
        IHttpClientFactory httpClientFactory)
    {
        if (Plugin.Instance is null
            || !Plugin.Instance.Configuration.EnableNativeDownloadHook
            || !HttpMethods.IsGet(context.Request.Method))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var match = DownloadPathRegex.Match(context.Request.Path.Value ?? string.Empty);
        if (!match.Success || !Guid.TryParse(match.Groups["id"].Value, out var itemId))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        try
        {
            var authInfo = await authContext.GetAuthorizationInfo(context).ConfigureAwait(false);
            var user = authInfo.User;
            if (user is null)
            {
                // Not a signed-in user: this middleware runs before Jellyfin's
                // own authentication, so never hand out the remote URL (it may
                // embed credentials) here. Jellyfin's controller answers as usual.
                await _next(context).ConfigureAwait(false);
                return;
            }

            var item = libraryManager.GetItemById<BaseItem>(itemId, user);
            if (item is null)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            var remoteUri = await ResolveRemoteUriAsync(item, libraryManager, context.RequestAborted).ConfigureAwait(false);
            if (remoteUri is null)
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (!item.CanDownload(user))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (Plugin.Instance.Configuration.ProxyRemoteContent)
            {
                await ProxyRemoteDownloadAsync(item, remoteUri, context, httpClientFactory).ConfigureAwait(false);
            }
            else
            {
                _logger.LogInformation("Redirecting download of item {ItemId} to remote host {Host}", itemId, remoteUri.Host);
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = remoteUri.AbsoluteUri;
                context.Response.Headers.CacheControl = "no-store";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException)
        {
            _logger.LogError(ex, "Failed to serve .strm download for item {ItemId}", itemId);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }

    /// <summary>
    /// Resolves the remote URL for the given item. Reads the .strm file from
    /// disk on every call so the URL is always current (not Jellyfin's cached
    /// copy from the last library scan). Falls back to <c>item.Path</c> when
    /// the .strm file cannot be located on disk.
    /// </summary>
    private static async Task<Uri?> ResolveRemoteUriAsync(
        BaseItem item, ILibraryManager libraryManager, CancellationToken cancellationToken)
    {
        // Always read the .strm file from disk so we use the current URL, not
        // whatever Jellyfin cached in item.Path at the last library scan.
        var strmPath = FindStrmFilePath(item, libraryManager);
        if (strmPath != null)
            return await ReadFirstHttpUriAsync(strmPath, cancellationToken).ConfigureAwait(false);

        // .strm file not found on disk — fall back to item.Path.
        var path = item.Path;
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (TryParseHttpUri(path, out var directUri))
            return directUri;

        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0 || file.Length > MaxStrmFileLength)
            return null;

        return await ReadFirstHttpUriAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the .strm file on disk that backs the given library item by
    /// looking in the item's parent folder. Returns null when the file cannot
    /// be located unambiguously (multiple .strm files with no name match).
    /// </summary>
    private static string? FindStrmFilePath(BaseItem item, ILibraryManager libraryManager)
    {
        if (item.ParentId == Guid.Empty) return null;
        var parent = libraryManager.GetItemById(item.ParentId);
        var folderPath = parent?.Path;
        if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
            return null;

        // Exact match: "Item Name.strm"
        var byName = Path.Combine(folderPath, item.Name + ".strm");
        if (File.Exists(byName)) return byName;

        // "Item Name (Year).strm" — common for movies
        if (item.ProductionYear.HasValue)
        {
            var byNameYear = Path.Combine(folderPath, $"{item.Name} ({item.ProductionYear.Value}).strm");
            if (File.Exists(byNameYear)) return byNameYear;
        }

        // Single .strm file in the folder: unambiguous (movie-per-folder layout)
        var strms = Directory.GetFiles(folderPath, "*.strm");
        return strms.Length == 1 ? strms[0] : null;
    }

    /// <summary>
    /// Reads the first non-empty line of a file and parses it as an HTTP/HTTPS
    /// URI. Returns null if no valid URL is found.
    /// </summary>
    private static async Task<Uri?> ReadFirstHttpUriAsync(string filePath, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            return TryParseHttpUri(trimmed, out var uri) ? uri : null;
        }

        return null;
    }

    private static bool TryParseHttpUri(string value, out Uri uri)
    {
        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    private async Task ProxyRemoteDownloadAsync(BaseItem item, Uri remoteUri, HttpContext context, IHttpClientFactory httpClientFactory)
    {
        var cancellationToken = context.RequestAborted;
        var httpClient = httpClientFactory.CreateClient();
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, remoteUri);
        if (context.Request.Headers.TryGetValue("Range", out var range))
        {
            requestMessage.Headers.TryAddWithoutValidation("Range", (string?)range);
        }

        using var responseMessage = await httpClient
            .SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!responseMessage.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Remote host {Host} answered {StatusCode} for the download of item {ItemId}",
                remoteUri.Host,
                (int)responseMessage.StatusCode,
                item.Id);
            context.Response.StatusCode = (int)responseMessage.StatusCode;
            return;
        }

        var response = context.Response;
        response.StatusCode = (int)responseMessage.StatusCode;
        response.ContentType = responseMessage.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        if (responseMessage.Content.Headers.ContentLength.HasValue)
        {
            response.ContentLength = responseMessage.Content.Headers.ContentLength;
        }

        if (responseMessage.Headers.AcceptRanges.Count > 0)
        {
            response.Headers.AcceptRanges = "bytes";
        }

        var filename = BuildDownloadFilename(item, remoteUri);
        response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileNameStar = filename
        }.ToString();

        await using var remoteStream = await responseMessage.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await remoteStream.CopyToAsync(response.Body, cancellationToken).ConfigureAwait(false);
    }

    private static string BuildDownloadFilename(BaseItem item, Uri remoteUri)
    {
        var remoteExtension = Path.GetExtension(remoteUri.LocalPath);
        var extension = string.IsNullOrEmpty(remoteExtension) ? Path.GetExtension(item.Path) : remoteExtension;
        var baseName = string.IsNullOrWhiteSpace(item.Name) ? "download" : item.Name;
        return string.Concat(baseName, extension).Replace("\"", string.Empty, StringComparison.Ordinal);
    }
}
