using System;
using System.IO;
using System.Linq;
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
/// Intercepts the native "Items/{itemId}/Download" request and proxies the
/// remote content. Handles two cases:
/// 1. item.Path is the filesystem path of a .strm file — reads the file and
///    uses the URL it contains (original 1.0.3.x behavior).
/// 2. item.Path is an HTTP/HTTPS URL (Jellyfin cached it after probing the
///    .strm content) — looks up the .strm file in the item's parent folder
///    and reads the current URL from disk, so changes to .strm files are
///    picked up without a library rescan.
/// Non-URL items, missing items and unauthenticated requests fall through to
/// Jellyfin's own controller unchanged.
/// </summary>
public class StrmDownloadInterceptorMiddleware
{
    private static readonly Regex DownloadPathRegex = new(
        @"/Items/(?<id>[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12})/Download/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly RequestDelegate _next;
    private readonly ILogger<StrmDownloadInterceptorMiddleware> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrmDownloadInterceptorMiddleware"/> class.
    /// </summary>
    public StrmDownloadInterceptorMiddleware(RequestDelegate next, ILogger<StrmDownloadInterceptorMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>
    /// Invokes the middleware. Extra parameters are resolved per-request from DI.
    /// </summary>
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
                await _next(context).ConfigureAwait(false);
                return;
            }

            var item = libraryManager.GetItemById<BaseItem>(itemId, user);
            if (item is null || !IsStrmBacked(item))
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            if (!item.CanDownload(user))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await ProxyStrmDownloadAsync(item, libraryManager, context, httpClientFactory).ConfigureAwait(false);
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
    /// Returns true when the item is backed by a remote URL — either because
    /// item.Path is the filesystem path of a .strm file, or because Jellyfin
    /// cached the URL in item.Path after probing the remote content.
    /// </summary>
    private static bool IsStrmBacked(BaseItem item)
    {
        var path = item.Path;
        if (string.IsNullOrWhiteSpace(path)) return false;
        return string.Equals(Path.GetExtension(path), ".strm", StringComparison.OrdinalIgnoreCase)
               || IsHttpUri(path);
    }

    private async Task ProxyStrmDownloadAsync(
        BaseItem item,
        ILibraryManager libraryManager,
        HttpContext context,
        IHttpClientFactory httpClientFactory)
    {
        var cancellationToken = context.RequestAborted;
        Uri remoteUri;

        if (IsHttpUri(item.Path))
        {
            // item.Path is the URL Jellyfin cached after probing — it may differ from
            // what the .strm file on disk currently contains (e.g. CDN URL changed).
            // Try to find and read the .strm file for the current URL.
            _logger.LogInformation(
                "StrmDownload: item {ItemId} name={Name} — item.Path is URL: {ItemPath}", item.Id, item.Name, item.Path);
            var strmPath = FindStrmFilePath(item, libraryManager);
            string? url = null;
            if (strmPath != null)
            {
                url = (await File.ReadAllTextAsync(strmPath, cancellationToken).ConfigureAwait(false)).Trim();
                _logger.LogInformation(
                    "StrmDownload: item {ItemId} — .strm found at {StrmPath}, URL in file: {Url}", item.Id, strmPath, url);
            }
            else
            {
                _logger.LogWarning(
                    "StrmDownload: item {ItemId} — .strm not found on disk, falling back to cached item.Path: {ItemPath}", item.Id, item.Path);
            }

            if (!Uri.TryCreate(url ?? item.Path, UriKind.Absolute, out remoteUri!))
            {
                _logger.LogError("Could not parse remote URL for item {ItemId}", item.Id);
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }
        }
        else
        {
            // item.Path is the filesystem path of the .strm file — read it directly
            // (original 1.0.3.x behavior).
            var strmContent = await File.ReadAllTextAsync(item.Path, cancellationToken).ConfigureAwait(false);
            if (!Uri.TryCreate(strmContent.Trim(), UriKind.Absolute, out remoteUri!))
            {
                _logger.LogError("The .strm file {Path} does not contain a valid absolute URL", item.Path);
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }
        }

        _logger.LogInformation("StrmDownload: proxying item {ItemId} → {Url}", item.Id, remoteUri.AbsoluteUri);

        var httpClient = httpClientFactory.CreateClient();
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, remoteUri);
        if (context.Request.Headers.TryGetValue("Range", out var range))
        {
            requestMessage.Headers.TryAddWithoutValidation("Range", (string?)range);
        }

        var clientUserAgent = context.Request.Headers.UserAgent.ToString();
        requestMessage.Headers.TryAddWithoutValidation(
            "User-Agent",
            string.IsNullOrEmpty(clientUserAgent) ? "Mozilla/5.0 (compatible; Jellyfin)" : clientUserAgent);

        using var responseMessage = await httpClient
            .SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!responseMessage.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "Remote host {Host} answered {StatusCode} for item {ItemId}",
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

    private string? FindStrmFilePath(BaseItem item, ILibraryManager libraryManager)
    {
        if (item.ParentId == Guid.Empty)
        {
            _logger.LogWarning("StrmDownload: item {ItemId} has no parent", item.Id);
            return null;
        }

        var parent = libraryManager.GetItemById(item.ParentId);
        var folderPath = parent?.Path;
        if (string.IsNullOrEmpty(folderPath))
        {
            _logger.LogWarning("StrmDownload: parent {ParentId} of item {ItemId} has no path", item.ParentId, item.Id);
            return null;
        }
        if (!Directory.Exists(folderPath))
        {
            _logger.LogWarning("StrmDownload: folder {FolderPath} does not exist for item {ItemId}", folderPath, item.Id);
            return null;
        }

        // Exact name match
        var byName = Path.Combine(folderPath, item.Name + ".strm");
        if (File.Exists(byName)) return byName;

        // "Item Name (Year).strm" — common for movies
        if (item.ProductionYear.HasValue)
        {
            var byNameYear = Path.Combine(folderPath, $"{item.Name} ({item.ProductionYear.Value}).strm");
            if (File.Exists(byNameYear)) return byNameYear;
        }

        var strms = Directory.GetFiles(folderPath, "*.strm");
        _logger.LogInformation(
            "StrmDownload: {Count} .strm in {FolderPath}: [{Files}]",
            strms.Length,
            folderPath,
            string.Join(", ", strms.Select(Path.GetFileName)));

        if (strms.Length == 1) return strms[0];

        // TV series: match by S{season}E{episode} pattern
        if (item.ParentIndexNumber.HasValue && item.IndexNumber.HasValue)
        {
            var sePattern = $"S{item.ParentIndexNumber.Value:D2}E{item.IndexNumber.Value:D2}";
            var bySe = Array.Find(strms, f =>
                Path.GetFileNameWithoutExtension(f).Contains(sePattern, StringComparison.OrdinalIgnoreCase));
            if (bySe != null)
            {
                _logger.LogInformation("StrmDownload: matched {Pattern} → {File}", sePattern, Path.GetFileName(bySe));
                return bySe;
            }
        }

        // Partial name match (filename contains item.Name or vice versa)
        var byPartial = Array.Find(strms, f =>
            Path.GetFileNameWithoutExtension(f).Contains(item.Name, StringComparison.OrdinalIgnoreCase)
            || item.Name.Contains(Path.GetFileNameWithoutExtension(f), StringComparison.OrdinalIgnoreCase));
        if (byPartial != null)
        {
            _logger.LogInformation("StrmDownload: partial name match → {File}", Path.GetFileName(byPartial));
            return byPartial;
        }

        _logger.LogWarning(
            "StrmDownload: no .strm match for item {ItemId} name={Name} in {FolderPath}",
            item.Id, item.Name, folderPath);
        return null;
    }

    private static bool IsHttpUri(string value)
        => value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string BuildDownloadFilename(BaseItem item, Uri remoteUri)
    {
        var remoteExtension = Path.GetExtension(remoteUri.LocalPath);
        var extension = string.IsNullOrEmpty(remoteExtension) ? Path.GetExtension(item.Path) : remoteExtension;
        var baseName = string.IsNullOrWhiteSpace(item.Name) ? "download" : item.Name;
        return string.Concat(baseName, extension).Replace("\"", string.Empty, StringComparison.Ordinal);
    }
}
