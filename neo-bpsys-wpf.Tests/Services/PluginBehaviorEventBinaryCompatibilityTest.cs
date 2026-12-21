using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using System;
using System.Collections.Generic;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

/// <summary>
/// 验证插件行为事件功能没有移除 3.0/3.1 已发布的 CLR 构造函数签名。
/// </summary>
public sealed class PluginBehaviorEventBinaryCompatibilityTest
{
    /// <summary>
    /// 验证事件目录同时保留无参构造函数和支持注册集合的新构造函数。
    /// </summary>
    [Fact]
    public void FrontedBehaviorEventCatalogRetainsOldAndNewConstructorSignatures()
    {
        Assert.NotNull(typeof(FrontedBehaviorEventCatalog).GetConstructor(Type.EmptyTypes));
        Assert.NotNull(typeof(FrontedBehaviorEventCatalog).GetConstructor(
            [typeof(IEnumerable<FrontedBehaviorEventRegistration>)]));
    }

    /// <summary>
    /// 验证布局包导入器保留两个旧构造函数，并继续公开带事件目录的新构造函数。
    /// </summary>
    [Fact]
    public void FrontedLayoutPackageImporterRetainsOldAndNewConstructorSignatures()
    {
        var oldDefaultPathTypes = new[]
        {
            typeof(IFrontedLayoutPackageManager),
            typeof(ILogger<FrontedLayoutPackageImporter>),
            typeof(IFrontedV3ControlRegistry),
            typeof(IFrontedPluginMetadataProvider)
        };
        var oldCustomPathTypes = new[]
        {
            typeof(string),
            typeof(string),
            typeof(IFrontedLayoutPackageManager),
            typeof(ILogger<FrontedLayoutPackageImporter>),
            typeof(IFrontedV3ControlRegistry),
            typeof(IFrontedPluginMetadataProvider)
        };

        Assert.NotNull(typeof(FrontedLayoutPackageImporter).GetConstructor(oldDefaultPathTypes));
        Assert.NotNull(typeof(FrontedLayoutPackageImporter).GetConstructor(oldCustomPathTypes));
        Assert.NotNull(typeof(FrontedLayoutPackageImporter).GetConstructor(
            [.. oldDefaultPathTypes, typeof(FrontedBehaviorEventCatalog)]));
        Assert.NotNull(typeof(FrontedLayoutPackageImporter).GetConstructor(
            [.. oldCustomPathTypes, typeof(FrontedBehaviorEventCatalog)]));
    }
}
