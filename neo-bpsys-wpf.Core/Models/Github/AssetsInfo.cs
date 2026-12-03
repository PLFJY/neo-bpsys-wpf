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
    /// <summary>
    /// 资源内容摘要，形如 <c>sha256:...</c>，由 GitHub Release API 提供。
    /// 独立于 release 附件（.sha256 文件），用于校验镜像下载到的安装包。
    /// </summary>
    [JsonPropertyName("digest")]
    public string? Digest { get; set; }
}