using System;
using System.IO;

namespace neo_bpsys_wpf.Core.Services.FrontedLayout;

/// <summary>
/// 前台布局包（bpui / 旧版 bpui）解压时的条目路径校验。
/// 集中维护可移植性与穿越判定，避免两个解压器实现漂移。
/// </summary>
internal static class FrontedLayoutPackageEntryPathGuard
{
    /// <summary>
    /// 校验条目名是否可安全落到 Windows 文件系统。
    /// </summary>
    /// <param name="entryName">已统一使用 <c>/</c> 分隔的 ZIP 条目名。</param>
    /// <exception cref="InvalidDataException">条目名为空、为绝对路径、含 <c>.</c>/<c>..</c> 段或 Windows 歧义段时抛出。</exception>
    internal static void ThrowIfUnsafe(string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName)
            || Path.IsPathRooted(entryName)
            || entryName.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or ".."))
        {
            throw new InvalidDataException($"Unsafe zip entry: {entryName}");
        }

        // Windows 会忽略文件名结尾的点和空格，并保留冒号后的数据流语义；
        // 含这些段的条目名可能让扩展名/目录黑名单被绕过（如 "evil.dll " 实际落成 "evil.dll"），
        // 也可能因 Win32 归一化实际写到解压根目录之外（如 ".. " 段）。
        if (HasAmbiguousWindowsPathSegment(entryName))
        {
            throw new InvalidDataException($"Zip entry name is not portable to Windows: {entryName}");
        }
    }

    /// <summary>
    /// 判断条目名是否包含 Windows 会额外归一化的路径段（结尾点/空格或冒号）。
    /// </summary>
    /// <param name="entryName">ZIP 条目名（已统一使用 <c>/</c> 分隔）。</param>
    /// <returns>包含歧义路径段时返回 <see langword="true"/>。</returns>
    internal static bool HasAmbiguousWindowsPathSegment(string entryName)
    {
        foreach (var segment in entryName.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Contains(':') || segment.EndsWith('.') || segment.EndsWith(' '))
                return true;
        }

        return false;
    }
}
