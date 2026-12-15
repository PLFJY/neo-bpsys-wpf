extern alias host;

using neo_bpsys_wpf.Core.Services.Runtime;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using neo_bpsys_wpf.WebRenderer.Services;
using Xunit;
using AddressPolicy = host::neo_bpsys_wpf.WebRenderer.Host.RemoteAssetAddressPolicy;
using RemoteAssetException = host::neo_bpsys_wpf.WebRenderer.Host.RemoteAssetException;
using WebSocketOriginPolicy = host::WebSocketOriginPolicy;
using HostPolicy = host::SidecarRequestHostPolicy;

namespace neo_bpsys_wpf.Tests.Services;

/// <summary>
/// Web Renderer sidecar 安全策略测试：WebSocket Origin、运行时 feed 校验与 DNS 固定解析。
/// </summary>
public sealed class WebRendererSecurityPolicyTest
{
    /// <summary>非浏览器客户端（无 Origin）与同源页面允许连接；跨站页面与端口不符必须拒绝。</summary>
    [Theory]
    [InlineData(null, "127.0.0.1", 19527, true)]
    [InlineData("", "127.0.0.1", 19527, true)]
    [InlineData("http://127.0.0.1:19527", "127.0.0.1", 19527, true)]
    [InlineData("http://localhost:19527", "127.0.0.1", 19527, true)]
    [InlineData("http://[::1]:19527", "127.0.0.1", 19527, true)]
    [InlineData("http://evil.example:19527", "127.0.0.1", 19527, false)]
    [InlineData("http://127.0.0.1:1234", "127.0.0.1", 19527, false)]
    [InlineData("null", "127.0.0.1", 19527, false)]
    [InlineData("file:///C:/page.html", "127.0.0.1", 19527, false)]
    [InlineData("http://192.168.1.5:19527", "192.168.1.5", 19527, true)]
    [InlineData("http://192.168.1.6:19527", "192.168.1.5", 19527, false)]
    public void WebSocketOriginPolicyMatchesListenEndpoint(string? origin, string listenAddress, int port, bool expected)
    {
        Assert.Equal(expected, WebSocketOriginPolicy.IsAllowed(origin, IPAddress.Parse(listenAddress), port));
    }

    /// <summary>通配监听时只接受指向本机地址的 Origin，跨站主机仍被拒绝。</summary>
    [Fact]
    public void WebSocketOriginPolicyAcceptsLocalAddressWhenListeningOnWildcard()
    {
        var local = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(item => item.GetIPProperties().UnicastAddresses)
            .Select(item => item.Address)
            .FirstOrDefault(item => item.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(item));

        Assert.NotNull(local);
        Assert.True(WebSocketOriginPolicy.IsAllowed($"http://{local}:19527", System.Net.IPAddress.Any, 19527));
        Assert.False(WebSocketOriginPolicy.IsAllowed("http://192.0.2.1:19527", System.Net.IPAddress.Any, 19527));
    }

    /// <summary>远端版本号只能包含安全字符，且不得形成路径穿越。</summary>
    [Theory]
    [InlineData("10.0.10", true)]
    [InlineData("10.0.10-preview.1", true)]
    [InlineData("10.0.10+build.5", true)]
    [InlineData("", false)]
    [InlineData("..", false)]
    [InlineData("10.0.10..1", false)]
    [InlineData("10.0.10/../../x", false)]
    [InlineData("10.0.10\\x", false)]
    [InlineData("10.0.10 ", false)]
    [InlineData(".10.0.10", false)]
    public void RuntimeVersionMustBeSafeFileNameComponent(string version, bool expected)
    {
        Assert.Equal(expected, AspNetCoreRuntimeSetupService.IsSafeVersionComponent(version));
    }

    /// <summary>installer 只允许官方 HTTPS 主机，拒绝伪装域名与 http 地址。</summary>
    [Theory]
    [InlineData("https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.10/aspnetcore-runtime-10.0.10-win-x64.exe", true)]
    [InlineData("https://dotnetcli.azureedge.net/dotnet/aspnetcore/Runtime/10.0.10/x.exe", true)]
    [InlineData("http://builds.dotnet.microsoft.com/dotnet/x.exe", false)]
    [InlineData("https://builds.dotnet.microsoft.com.evil.example/x.exe", false)]
    [InlineData("https://evil.example/x.exe", false)]
    [InlineData("file:///C:/x.exe", false)]
    public void InstallerUriMustUseTrustedOfficialHost(string url, bool expected)
    {
        Assert.Equal(expected, AspNetCoreRuntimeSetupService.TryGetTrustedInstallerUri(url, out _));
    }

    /// <summary>installer 路径必须仍位于临时下载目录内。</summary>
    [Fact]
    public void InstallerPathContainmentDetectsTraversal()
    {
        var downloadDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "neo-bpsys-wpf_WebRenderer");

        Assert.True(AspNetCoreRuntimeSetupService.IsUnderDirectory(
            System.IO.Path.Combine(downloadDirectory, "aspnetcore-runtime-10.0.10-win-x64.exe"), downloadDirectory));
        Assert.False(AspNetCoreRuntimeSetupService.IsUnderDirectory(
            System.IO.Path.Combine(downloadDirectory, "..", "evil.exe"), downloadDirectory));
        Assert.False(AspNetCoreRuntimeSetupService.IsUnderDirectory(
            System.IO.Path.Combine(downloadDirectory, "sub", "..", "..", "evil.exe"), downloadDirectory));
    }

    /// <summary>离线 fallback 必须带官方 SHA-512，避免无校验的提权安装。</summary>
    [Fact]
    public void RuntimeFallbackProvidesOfficialSha512()
    {
        var release = new AspNetCoreRuntimeReleaseFeed(Microsoft.Extensions.Logging.Abstractions.NullLogger<AspNetCoreRuntimeReleaseFeed>.Instance).GetFallback();

        Assert.Equal(AspNetCoreRuntimeReleaseFeed.KnownFallbackVersion, release.Version);
        Assert.NotNull(release.Sha512);
        Assert.Equal(128, release.Sha512!.Length);
        Assert.True(release.Sha512.All(Uri.IsHexDigit));
    }

    /// <summary>连接级固定解析必须拒绝解析到回环地址的主机。</summary>
    [Fact]
    public async Task AddressPolicyRejectsLoopbackResolution()
    {
        await Assert.ThrowsAsync<RemoteAssetException>(() =>
            AddressPolicy.ResolvePublicAddressesAsync("localhost", CancellationToken.None));
    }

    /// <summary>带结尾点、IPv6 区域标识的写法不能绕过主机名基础校验。</summary>
    [Theory]
    [InlineData("http://localhost./asset.png")]
    [InlineData("http://[fe80::1%25eth0]/asset.png")]
    [InlineData("http://user:pass@example.test/asset.png")]
    [InlineData("ftp://example.test/asset.png")]
    public void AddressPolicyRejectsNonStandardUris(string value)
    {
        Assert.Throws<RemoteAssetException>(() =>
            AddressPolicy.ValidateUri(new Uri(value)));
    }

    /// <summary>
    /// VPN 或双网卡场景：通配监听时每个本机单播地址都应放行，否则 OBS 用新地址访问会被拒。
    /// </summary>
    [Fact]
    public void HostPolicyAcceptsEveryLocalAddressWhenListeningOnWildcard()
    {
        var localAddresses = EnumerateLocalUnicastAddresses();
        if (localAddresses.Count == 0)
        {
            Assert.Skip("当前环境没有可用网卡地址");
        }

        HostPolicy.InvalidateLocalAddressCache();
        foreach (var address in localAddresses)
        {
            var literal = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
            Assert.True(HostPolicy.IsAllowed(literal, IPAddress.Any), $"{address} 应被识别为本机地址");
            Assert.True(HostPolicy.IsAllowed(literal, IPAddress.IPv6Any), $"{address} 应被识别为本机地址（IPv6 通配）");
        }
    }

    /// <summary>TTL 未到期时命中缓存，到期后必须重新枚举网卡（覆盖 VPN/DHCP 变化）。</summary>
    [Fact]
    public void HostPolicyReloadsLocalAddressesAfterTtlExpires()
    {
        var originalClock = HostPolicy.Clock;
        try
        {
            var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
            HostPolicy.Clock = clock;
            HostPolicy.InvalidateLocalAddressCache();

            _ = HostPolicy.SnapshotLocalAddresses();
            var generation = HostPolicy.LocalAddressGeneration;
            _ = HostPolicy.SnapshotLocalAddresses();
            Assert.Equal(generation, HostPolicy.LocalAddressGeneration);

            clock.Advance(TimeSpan.FromSeconds(31));
            _ = HostPolicy.SnapshotLocalAddresses();
            Assert.True(HostPolicy.LocalAddressGeneration > generation);
        }
        finally
        {
            HostPolicy.Clock = originalClock;
            HostPolicy.InvalidateLocalAddressCache();
        }
    }

    /// <summary>本机地址缓存失效后会重新枚举，同一台机器仍应放行同一批地址。</summary>
    [Fact]
    public void HostPolicyRefreshesLocalAddressCacheAfterInvalidation()
    {
        HostPolicy.InvalidateLocalAddressCache();
        var before = HostPolicy.SnapshotLocalAddresses()
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (before.Length == 0)
        {
            Assert.Skip("当前环境没有可用网卡地址");
        }

        HostPolicy.InvalidateLocalAddressCache();
        var after = HostPolicy.SnapshotLocalAddresses()
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(before, after);
    }

    /// <summary>
    /// Host 头策略只区分“是否本机”，不区分子网卡：绑定具体地址时其它本机地址仍放行
    /// （请求实际到不了未绑定的地址，放行不会扩大攻击面）。
    /// </summary>
    [Fact]
    public void HostPolicyAcceptsLocalAddressesRegardlessOfBoundAddress()
    {
        var addresses = EnumerateLocalUnicastAddresses();
        var bound = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item));
        var other = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork && !item.Equals(bound));
        if (bound is null || other is null)
        {
            Assert.Skip("需要至少两个本机 IPv4 地址");
        }

        HostPolicy.InvalidateLocalAddressCache();
        Assert.True(HostPolicy.IsAllowed(bound!.ToString(), bound));
        Assert.True(HostPolicy.IsAllowed(other!.ToString(), bound));
        Assert.True(HostPolicy.IsAllowed("127.0.0.1", bound));
        Assert.False(HostPolicy.IsAllowed("198.51.100.7", bound));
    }

    /// <summary>文档保留地址与外部域名不应被识别为本机。</summary>
    [Theory]
    [InlineData("203.0.113.9")]
    [InlineData("198.51.100.7")]
    [InlineData("192.0.2.1")]
    [InlineData("example.com")]
    [InlineData("")]
    public void HostPolicyRejectsNonLocalHosts(string host)
    {
        Assert.False(HostPolicy.IsAllowed(host, IPAddress.Any));
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private static List<IPAddress> EnumerateLocalUnicastAddresses()
    {
        var result = new List<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    result.Add(address);
                }
                else if (address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast)
                {
                    result.Add(address);
                }
            }
        }

        return result.Distinct().ToList();
    }
}
