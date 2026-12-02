using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace neo_bpsys_wpf.Core.Helpers;

/// <summary>
/// 对模型数据驱动的远程图片/下载地址做基础 SSRF 防护。
/// </summary>
internal static class RemoteUriSafety
{
    /// <summary>
    /// 校验 URI 为无用户信息的绝对 HTTP/HTTPS 地址，且不直接指向本机/内网字面量。
    /// </summary>
    /// <param name="uri">待校验 URI。</param>
    /// <returns>通过基础校验时返回 <see langword="true"/>。</returns>
    internal static bool IsSafeRemoteHttpUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri
            || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo)
            || string.IsNullOrWhiteSpace(uri.Host)
            || string.Equals(uri.Host.TrimEnd('.'), "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IPAddress.TryParse(uri.DnsSafeHost, out var address))
        {
            return true;
        }

        return IsPublicAddress(address);
    }

    /// <summary>
    /// 解析远程主机并拒绝任一解析结果落在本机/内网地址的情况。
    /// </summary>
    /// <param name="uri">远程 URI。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>所有解析地址均为公网地址时返回 <see langword="true"/>。</returns>
    internal static async Task<bool> IsPublicHostAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (!IsSafeRemoteHttpUri(uri))
        {
            return false;
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken)
                .ConfigureAwait(false);
            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 连接级地址固定：真正建立 TCP 连接前重新解析并校验地址，随后只连接本次校验通过的 IP，
    /// 避免「解析校验」与「实际连接」之间发生 DNS 重绑定（CWE-918 TOCTOU）。
    /// </summary>
    /// <param name="context">HTTP 连接上下文，提供目标主机与端口。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>已建立的网络流。</returns>
    internal static async ValueTask<Stream> ConnectPinnedAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
        {
            throw new InvalidOperationException("Remote host is not a public address.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 检测系统是否配置了代理。代理模式下连接目标是代理而不是源主机，DNS 由代理完成，
    /// 客户端无法固定源站 IP，此时只能在请求前做地址校验。
    /// </summary>
    /// <returns>系统代理对 HTTPS 生效时返回 <see langword="true"/>。</returns>
    internal static bool IsSystemProxyConfigured()
    {
        try
        {
            return HttpClient.DefaultProxy.GetProxy(new Uri("https://remote-image.invalid/")) is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断 IP 是否属于公网地址范围。
    /// </summary>
    /// <param name="address">IP 地址。</param>
    /// <returns>不是本机、回环、链路本地、私网、组播或保留地址时返回 <see langword="true"/>。</returns>
    internal static bool IsPublicAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv6LinkLocal
            || address.IsIPv6Multicast
            || address.IsIPv6SiteLocal)
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            // 拒绝唯一本地地址 fc00::/7 与 IPv4 映射之外的保留范围。
            return (bytes[0] & 0xfe) != 0xfc;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var value = address.GetAddressBytes();
        // Clash TUN 常把公网域名映射到 RFC 2544 基准测试网段；该地址最终仍由系统路由/代理处理。
        if (value[0] == 198 && value[1] is 18 or 19)
        {
            return true;
        }

        return value[0] != 0
               && value[0] != 10
               && value[0] != 127
               && !(value[0] == 100 && value[1] is >= 64 and <= 127)
               && !(value[0] == 169 && value[1] == 254)
               && !(value[0] == 172 && value[1] is >= 16 and <= 31)
               && !(value[0] == 192 && value[1] == 168)
               && !(value[0] == 192 && value[1] == 0)
               && !(value[0] == 198 && value[1] == 51 && value[2] == 100)
               && !(value[0] == 203 && value[1] == 0 && value[2] == 113)
               && value[0] < 224;
    }
}
