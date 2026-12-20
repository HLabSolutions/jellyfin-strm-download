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
/// points to instead of the .strm text file itself. The target URL is the one
/// Jellyfin shows as "Path" in the media info, whatever extension or container
/// it declares. By default the client is redirected to that URL; optionally the
/// content is proxied through the server. This fixes downloads for every client
/// (Jellyfin Web, mobile apps, etc.) since they all call the same native URL -
/// no client-side changes needed. Items that are not backed by a URL, missing
/// items and unauthenticated requests are left untouched and fall through to
/// Jellyfin's own controller, which handles them exactly as before.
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

            // Whatever the extension of the local file, if it only holds a URL
            // (or the item path already is a URL), that URL is the real download.
            var remoteUri = await ResolveRemoteUriAsync(item, context.RequestAborted).ConfigureAwait(false);
            if (remoteUri is null)
            {
                // A regular media file: let Jellyfin's own controller handle it.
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
    /// Returns the remote URL the item points to, or <c>null</c> if the item is
    /// a regular local media file. Mirrors what Jellyfin shows as "Path" in the
    /// media info: the item path itself when it is a URL, otherwise the URL held
    /// by a small local text file (a .strm file). The file extension is ignored.
    /// </summary>
    private static async Task<Uri?> ResolveRemoteUriAsync(BaseItem item, CancellationToken cancellationToken)
    {
        var path = item.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (TryParseHttpUri(path, out var directUri))
        {
            return directUri;
        }

        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0 || file.Length > MaxStrmFileLength)
        {
            return null;
        }

        var content = await System.IO.File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            // The first non-empty line is the URL, as for Jellyfin itself.
            return TryParseHttpUri(trimmed, out var fileUri) ? fileUri : null;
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
