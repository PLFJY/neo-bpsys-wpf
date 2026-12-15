using System.Text.Json.Serialization;

namespace neo_bpsys_wpf.Core.Models;

/// <summary>
/// Github Release 的资源信息
/// </summary>
public record AssetsInfo
{
    /// <summary>
    /// 资源名称
    /// </summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
    /// <summary>
    /// 资源下载地址
    /// </summary>
    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; set; } = string.Empty;

    /// <summary>Release asset size in bytes, used to identify a compatible resumable download.</summary>
    [JsonPropertyName("size")]
    public long Size { get; set; }

    /// <summary>GitHub 提供的资源摘要（形如 <c>sha256:...</c>），用于校验安装包完整性。</summary>
    [JsonPropertyName("digest")]
    public string? Digest { get; set; }
}
