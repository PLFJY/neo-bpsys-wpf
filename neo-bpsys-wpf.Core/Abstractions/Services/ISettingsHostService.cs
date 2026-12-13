using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Models;

namespace neo_bpsys_wpf.Core.Abstractions.Services;

/// <summary>
/// 应用设置服务接口
/// </summary>
public interface ISettingsHostService
{
    /// <summary>
    /// 设置项
    /// </summary>
    Settings Settings { get; set; }
    /// <summary>
    /// 保存配置
    /// </summary>
    Task SaveConfigAsync();

    /// <summary>完整保存主配置；写入失败时抛出异常，供需要提交确认的资源操作使用。</summary>
    /// <returns>配置原子替换完成的任务。</returns>
    /// <exception cref="NotSupportedException">当前配置提供方未实现可确认的保存。</exception>
    /// <exception cref="System.IO.IOException">配置写入或替换失败。</exception>
    /// <exception cref="UnauthorizedAccessException">配置文件不可写或被独占锁定。</exception>
    Task SaveConfigCheckedAsync() => throw new NotSupportedException("Checked configuration saving is not supported.");
    /// <summary>
    /// 读取配置
    /// </summary>
    Task LoadConfig();
    /// <summary>
    /// 重置配置
    /// </summary>
    Task ResetConfigAsync();
    /// <summary>
    /// 重置指定窗口的配置
    /// </summary>
    /// <param name="windowType">窗口类型</param>
    /// <returns>已完成的任务；此入口不再重置窗口布局。</returns>
    [Obsolete("Window configuration reset is retired. Reset layouts through the Designer.")]
    Task ResetConfigAsync(FrontedWindowType windowType);
    /// <summary>
    /// 配置项改变事件
    /// </summary>
    event EventHandler<Settings> SettingsChanged;

    /// <summary>
    /// 语言改变事件
    /// </summary>
    event EventHandler<LanguageChangedEventArgs> LanguageSettingChanged;
}
