using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.StrmDownload.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the plugin should intercept
    /// the native "Items/{itemId}/Download" request and resolve .strm files
    /// to their remote target. Disable this to fall back to Jellyfin's
    /// default behavior for all downloads, without uninstalling the plugin.
    /// </summary>
    public bool EnableNativeDownloadHook { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the remote content should be
    /// streamed through the Jellyfin server (<c>true</c>) instead of redirecting
    /// the client to the URL stored in the .strm file (<c>false</c>, the default).
    /// A redirect uses no server bandwidth and no transcoding, but the client
    /// sees the remote URL, which may embed provider credentials.
    /// </summary>
    public bool ProxyRemoteContent { get; set; }
}
