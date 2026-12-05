using System;
using System.Collections.Generic;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.SmartBpModule;

namespace neo_bpsys_wpf.SmartBp.Module;

/// <summary>提供模块加载测试使用的宿主兼容入口类型。</summary>
public sealed class SmartBpModuleEntryPoint : ISmartBpModuleEntryPoint
{
    /// <inheritdoc />
    public object CreateSmartBpContent(IServiceProvider hostServices) => new object();

    /// <inheritdoc />
    public IReadOnlyList<SmartBpFeatureCommand> GetFeatureCommands() => [];

    /// <inheritdoc />
    public ISmartBpPostGameRecognitionProgressSource? GetPostGameRecognitionProgressSource() => null;
}
