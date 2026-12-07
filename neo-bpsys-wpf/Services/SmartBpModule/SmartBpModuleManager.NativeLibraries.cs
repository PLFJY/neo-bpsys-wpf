using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Models.Archives;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.ProductTour;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>
/// SmartBP 模块管理器的NativeLibraries逻辑。
/// </summary>
public sealed partial class SmartBpModuleManager
{
    /// <summary>
    /// 在 SmartBP 模块 native 探测目录中查找非托管库。
    /// </summary>
    /// <param name="moduleRoot">SmartBP 模块根目录。</param>
    /// <param name="libraryName">库文件名，可带或不带 .dll 扩展名。</param>
    /// <returns>匹配的库路径；未找到时返回 <see langword="null"/>。</returns>
    internal static string? FindModuleUnmanagedLibraryPath(string moduleRoot, string libraryName)
    {
        if (string.IsNullOrWhiteSpace(moduleRoot) || string.IsNullOrWhiteSpace(libraryName))
            return null;

        var safeLibraryName = Path.GetFileName(libraryName);
        if (!string.Equals(safeLibraryName, libraryName, StringComparison.Ordinal))
            return null;

        var fileName = Path.HasExtension(safeLibraryName) ? safeLibraryName : $"{safeLibraryName}.dll";
        var candidates = GetModuleNativeSearchDirectories(moduleRoot)
            .Select(directory => Path.Combine(directory, fileName));

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// 判断 native 库是否仅由 PaddleInference 用于探测可选计算后端。
    /// </summary>
    /// <param name="libraryName">P/Invoke 请求的库名。</param>
    /// <returns>该库缺失不代表当前已选 Paddle runtime 不可用时返回 <see langword="true"/>。</returns>
    private static bool IsOptionalPaddleBackendLibrary(string libraryName)
    {
        var fileName = Path.GetFileName(libraryName);
        return string.Equals(fileName, "openblas", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "openblas.dll", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 为 Windows DLL 解析注册 SmartBP native 目录。
    /// </summary>
    /// <param name="moduleRoot">SmartBP 模块根目录。</param>
    /// <param name="logger">可选的 native 探测诊断日志记录器。</param>
    internal static void RegisterModuleNativeSearchDirectories(
        string moduleRoot,
        ILogger? logger = null)
    {
        lock (NativeSearchPathSync)
        {
            foreach (var directory in GetModuleNativeSearchDirectories(moduleRoot).Where(Directory.Exists))
            {
                if (RegisteredNativeSearchDirectories.ContainsKey(directory)) continue;

                var cookie = AddDllDirectory(directory);
                if (cookie == IntPtr.Zero)
                {
                    logger?.LogDebug(
                        "Failed to add SmartBP module native search directory through AddDllDirectory. Directory={Directory}, Error={Error}",
                        directory,
                        Marshal.GetLastWin32Error());
                }
                else
                {
                    // Native DLLs are process-lifetime resources. Retain each cookie so
                    // registration remains active for the lifetime of native dependencies.
                    RegisteredNativeSearchDirectories[directory] = cookie;
                    logger?.LogDebug("Added SmartBP module native search directory: {Directory}", directory);
                }
            }
        }
    }

    /// <summary>从模块的完整路径加载原生库，并以该库所在目录解析其传递依赖。</summary>
    /// <param name="libraryPath">原生库的完整路径。</param>
    /// <returns>加载成功的原生库句柄，由调用方按进程生命周期保留。</returns>
    /// <exception cref="DllNotFoundException">目标库或其依赖不存在时抛出。</exception>
    /// <exception cref="BadImageFormatException">原生库与当前进程架构不兼容时抛出。</exception>
    internal static IntPtr LoadModuleNativeLibrary(string libraryPath) => NativeLibrary.Load(
        libraryPath,
        typeof(SmartBpModuleManager).Assembly,
        DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.UserDirectories | DllImportSearchPath.System32);

    /// <summary>
    /// 构建 SmartBP 模块加载所需 native 探测目录的有序集合。
    /// </summary>
    /// <param name="moduleRoot">SmartBP 模块根目录。</param>
    /// <returns>native 探测目录，包含 win-x64 RID、Tesseract x64 目录、模块自带 CPU Paddle runtime 和模块根目录。</returns>
    internal static IReadOnlyList<string> GetModuleNativeSearchDirectories(string moduleRoot)
    {
        if (string.IsNullOrWhiteSpace(moduleRoot)) return [];
        moduleRoot = Path.GetFullPath(moduleRoot);

        var directories = new List<string>
        {
            Path.Combine(moduleRoot, "runtimes", SmartBpModuleConstants.Rid, "native"),
            Path.Combine(moduleRoot, "x64")
        };

        var paddleCpuRoot = Path.Combine(moduleRoot, "Runtime", "Paddle", "cpu");
        if (Directory.Exists(paddleCpuRoot))
        {
            foreach (var versionDirectory in Directory.EnumerateDirectories(paddleCpuRoot))
            {
                var nativeDirectory = Path.Combine(versionDirectory, "native");
                if (!directories.Contains(nativeDirectory, StringComparer.OrdinalIgnoreCase))
                    directories.Add(nativeDirectory);
            }
        }

        directories.Add(moduleRoot);

        return directories;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr AddDllDirectory(string newDirectory);

}
