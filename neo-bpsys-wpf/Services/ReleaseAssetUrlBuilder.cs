using System;

namespace neo_bpsys_wpf.Services;

/// <summary>集中构造当前仓库 GitHub 与 GitCode Release 附件 URL。</summary>
internal static class ReleaseAssetUrlBuilder
{
    private const string GitHubBase = "https://github.com/PLFJY/neo-bpsys-wpf";
    private const string GitCodeBase = "https://gitcode.com/PLFJY/neo-bpsys-wpf";

    internal static string GitHub(string tag, string fileName) =>
        $"{GitHubBase}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(fileName)}";

    internal static string GitCode(string tag, string fileName) =>
        $"{GitCodeBase}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(fileName)}";
}
