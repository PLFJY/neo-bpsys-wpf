using System.Globalization;
using neo_bpsys_wpf.Helpers;
using WPFLocalizeExtension.Engine;

namespace neo_bpsys_wpf.Services.Spout2;

/// <summary>
/// 读取 Spout2 桥接资源族的本地化文本。
/// </summary>
internal static class Spout2Localization
{
    /// <summary>
    /// 按当前 UI 区域读取资源文本。
    /// </summary>
    /// <param name="key">资源键。</param>
    /// <returns>资源文本；资源缺失时返回键名。</returns>
    public static string Get(string key)
    {
        try
        {
            return I18nHelper.GetLocalizedString(
                AppI18nDictionaries.Spout2,
                key,
                LocalizeDictionary.CurrentCulture);
        }
        catch
        {
            return key;
        }
    }

    /// <summary>
    /// 读取包含占位符的资源文本并格式化。
    /// </summary>
    /// <param name="key">资源键。</param>
    /// <param name="args">格式化参数。</param>
    /// <returns>格式化后的资源文本。</returns>
    public static string Format(string key, params object?[] args)
    {
        try
        {
            return string.Format(LocalizeDictionary.CurrentCulture, Get(key), args);
        }
        catch
        {
            return Get(key);
        }
    }
}
