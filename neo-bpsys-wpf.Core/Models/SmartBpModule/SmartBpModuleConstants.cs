namespace neo_bpsys_wpf.Core.Models.SmartBpModule;

/// <summary>
/// SmartBP 宿主外壳与运行时模块共享的常量。
/// </summary>
public static partial class SmartBpModuleConstants
{
    /// <summary>
    /// SmartBP 模块组件标识符。
    /// </summary>
    public const string ComponentId = "SmartBpModule";

    /// <summary>
    /// 当前模块包支持的 Windows x64 RID。
    /// </summary>
    public const string Rid = "win-x64";

    /// <summary>
    /// 模块入口程序集文件名。
    /// </summary>
    public const string EntryAssemblyName = "neo-bpsys-wpf.SmartBp.Module.dll";

    /// <summary>模块所有权清单文件名，用于识别可安全修复和清理的模块文件。</summary>
    public const string OwnershipManifestFileName = "SmartBpModuleOwnership.txt";

    /// <summary>模块所有权清单格式版本。</summary>
    public const int OwnershipManifestVersion = 1;

    /// <summary>本地和远程模块 JSON 清单的最大 UTF-8 字节数（8 MiB）。</summary>
    public const int MaxManifestBytes = 8 * 1024 * 1024;

    /// <summary>
    /// SmartBP 赛后数据自动回填功能命令标识符。
    /// </summary>
    public const string AutoFillGameDataCommandId = "SmartBp.AutoFillGameData";
}
