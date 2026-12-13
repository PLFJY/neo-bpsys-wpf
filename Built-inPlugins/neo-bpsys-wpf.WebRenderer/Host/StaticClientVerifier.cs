namespace neo_bpsys_wpf.WebRenderer.Host;

/// <summary>WebRenderer 静态资源验证入口，复用通用部署验证。</summary>
internal static class StaticClientVerifier
{
    /// <summary>验证最终静态页面与其本地引用。</summary>
    /// <param name="staticRoot">网页目录。</param>
    /// <returns>已验证的客户端。</returns>
    internal static neo_bpsys_wpf.WebHosting.VerifiedStaticClient Verify(string staticRoot) =>
        neo_bpsys_wpf.WebHosting.StaticClientVerifier.Verify(staticRoot);
}
