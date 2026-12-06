using System;
using System.Linq;
using neo_bpsys_wpf.Services;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

/// <summary>验证应用更新附件来源顺序与当前 Release tag URL 构造。</summary>
public sealed class AppUpdateAssetSourceRouterTest
{
    /// <summary>验证简体中文应用更新优先 GitCode，之后使用既有镜像和 GitHub。</summary>
    [Fact]
    public void BuildCandidates_SimplifiedChineseUsesGitCodeThenMirrorThenGitHub()
    {
        var sources = AppUpdateAssetSourceRouter.BuildCandidates(
            "v3.2.6+a1cf8a7",
            "https://mirror.example/",
            "zh-CN");

        Assert.Equal(new[] { "GitCode", "user GitHub proxy", "GitHub" }, sources.Select(source => source.Label));
        Assert.Equal(
            "https://gitcode.com/PLFJY/neo-bpsys-wpf/releases/download/v3.2.6%2Ba1cf8a7/neo-bpsys-wpf_Installer.exe",
            sources[0].InstallerUrl);
        Assert.Equal(
            "https://gitcode.com/PLFJY/neo-bpsys-wpf/releases/download/v3.2.6%2Ba1cf8a7/neo-bpsys-wpf_Installer.exe.sha256",
            sources[0].Sha256Url);
        Assert.Equal(
            "https://gitcode.com/PLFJY/neo-bpsys-wpf/releases/download/v3.2.6%2Ba1cf8a7/ReleaseAssets.json",
            sources[0].SignedManifestUrl);
        Assert.Equal(
            "https://gitcode.com/PLFJY/neo-bpsys-wpf/releases/download/v3.2.6%2Ba1cf8a7/ReleaseAssets.json.sig",
            sources[0].SignatureUrl);
        Assert.StartsWith("https://mirror.example/https://github.com/", sources[1].InstallerUrl, StringComparison.Ordinal);
        Assert.EndsWith("/v3.2.6%2Ba1cf8a7/neo-bpsys-wpf_Installer.exe", sources[2].InstallerUrl, StringComparison.Ordinal);
    }

    /// <summary>验证繁体中文继续优先用户已配置的镜像，并有 GitHub、GitCode 兜底。</summary>
    [Fact]
    public void BuildCandidates_TraditionalChinesePreservesConfiguredMirrorPreference()
    {
        var sources = AppUpdateAssetSourceRouter.BuildCandidates(
            "v3.2.6+a1cf8a7",
            "https://mirror.example/",
            "zh-TW");

        Assert.Equal(new[] { "user GitHub proxy", "GitHub", "GitCode" }, sources.Select(source => source.Label));
        Assert.Contains("github.com/PLFJY/neo-bpsys-wpf/releases/download/", sources[0].InstallerUrl, StringComparison.Ordinal);
    }

    /// <summary>验证未选择镜像时英语环境从 GitHub 开始，并仍保留 GitCode 降级。</summary>
    [Fact]
    public void BuildCandidates_EnglishUsesGitHubThenGitCode()
    {
        var sources = AppUpdateAssetSourceRouter.BuildCandidates("v3.2.6+a1cf8a7", null, "en-US");

        Assert.Equal(new[] { "GitHub", "GitCode" }, sources.Select(source => source.Label));
        Assert.All(sources, source => Assert.Equal("v3.2.6%2Ba1cf8a7", GetTagSegment(source.InstallerUrl)));
    }

    private static string GetTagSegment(string url)
    {
        var segments = new System.Uri(url).AbsolutePath.Split('/');
        return segments[segments.Length - 2];
    }
}
