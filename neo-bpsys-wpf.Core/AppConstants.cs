using neo_bpsys_wpf.Core.Enums;
using System.IO;
using System.Reflection;

namespace neo_bpsys_wpf.Core;

/// <summary>
/// 应用程序常量
/// </summary>
public static class AppConstants
{
    /// <summary>
    /// 应用程序名称
    /// </summary>
    public const string AppName = "neo-bpsys-wpf";

    /// <summary>
    /// 应用程序版本
    /// </summary>
    public static readonly string AppVersion = Assembly.GetEntryAssembly()?
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion ?? "unknown";

    /// <summary>GitHub 公开 Raw 公告文件的基础地址。</summary>
    public const string GitHubAnnouncementRawBaseUrl =
        "https://raw.githubusercontent.com/PLFJY/neo-bpsys-announce-source/main/";

    /// <summary>Gitee 镜像仓库公开 Raw 公告文件的基础地址。</summary>
    public const string GiteeAnnouncementRawBaseUrl =
        "https://gitee.com/PLFJY/neo-bpsys-announce-source/raw/main/";

    #region Paths

    /// <summary>
    /// 应用程序数据路径
    /// </summary>
    public static readonly string AppDataPath = Path.Combine(GetAppDataRoot(), AppName);

    /// <summary>
    /// 应用程序输出路径
    /// </summary>
    public static readonly string AppOutputPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), AppName);

    /// <summary>
    /// 配置文件路径
    /// </summary>
    public static readonly string ConfigFilePath = Path.Combine(AppDataPath, "Config.json");

    /// <summary>按源、语言与镜像隔离的插件市场目录缓存。</summary>
    public static readonly string PluginMarketCachePath = Path.Combine(AppDataPath, "Cache", "PluginMarket");

    /// <summary>远程公告运行数据目录。</summary>
    public static readonly string RemoteAnnouncementsPath = Path.Combine(AppDataPath, "RemoteAnnouncements");

    /// <summary>最近一次成功同步的公告清单路径。</summary>
    public static readonly string RemoteAnnouncementsManifestPath = Path.Combine(RemoteAnnouncementsPath, "manifest.json");

    /// <summary>公告已读状态路径。</summary>
    public static readonly string RemoteAnnouncementsStatePath = Path.Combine(RemoteAnnouncementsPath, "state.json");

    /// <summary>公告正文缓存目录。</summary>
    public static readonly string RemoteAnnouncementsCachePath = Path.Combine(RemoteAnnouncementsPath, "cache");

    /// <summary>
    /// 应用程序临时数据路径
    /// </summary>
    public static readonly string AppTempPath = Path.Combine(Path.GetTempPath(), AppName);

    /// <summary>
    /// v3 前台布局路径
    /// </summary>
    public static readonly string FrontedLayoutsPath = Path.Combine(AppDataPath, "FrontedLayouts");

    /// <summary>
    /// v3 前台布局包路径。
    /// </summary>
    public static readonly string FrontedLayoutPackagesPath = Path.Combine(AppDataPath, "FrontedLayoutPackages");

    /// <summary>
    /// v3 本地布局资源包路径。
    /// </summary>
    public static readonly string FrontedLayoutLocalPackagePath = Path.Combine(FrontedLayoutPackagesPath, "local");

    /// <summary>
    /// v3 本地布局图片资源路径。
    /// </summary>
    public static readonly string FrontedLayoutLocalImagesPath =
        Path.Combine(FrontedLayoutLocalPackagePath, "resources", "images");

    /// <summary>
    /// v3 本地布局字体资源路径。
    /// </summary>
    public static readonly string FrontedLayoutLocalFontsPath =
        Path.Combine(FrontedLayoutLocalPackagePath, "resources", "fonts");

    /// <summary>
    /// 日志路径
    /// </summary>
    public static readonly string LogPath = Path.Combine(AppDataPath, "Log");

    /// <summary>
    /// 资源文件路径
    /// </summary>
    public static readonly string ResourcesPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources");

    /// <summary>
    /// 插件加载路径
    /// </summary>
    public static readonly string PluginPath = Path.Combine(AppDataPath, "Plugins");

    /// <summary>
    /// 内置插件加载路径
    /// </summary>
    public static readonly string BuiltInPluginPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins");

    /// <summary>
    /// 
    /// </summary>
    public static readonly string PluginConfigsPath = Path.Combine(AppDataPath, "PluginConfigs");

    #endregion

    #region Counts

    /// <summary>
    /// 当局求生者Ban位数量
    /// </summary>
    public const int CurrentBanSurCount = 4;

    /// <summary>
    /// 当局监管者Ban位数量
    /// </summary>
    public const int CurrentBanHunCount = 2;

    /// <summary>
    /// 全局求生者Ban位数量
    /// </summary>
    public const int GlobalBanSurCount = 16;

    /// <summary>
    /// 全局监管者Ban位数量
    /// </summary>
    public const int GlobalBanHunCount = 4;

    #endregion

    private static string GetAppDataRoot()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("NEO_BPSYS_APPDATA_ROOT");
        return string.IsNullOrWhiteSpace(configuredRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : Path.GetFullPath(configuredRoot);
    }
}
