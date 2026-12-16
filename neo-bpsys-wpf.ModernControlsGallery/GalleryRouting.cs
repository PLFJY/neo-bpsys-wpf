#nullable enable
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Controls.Modern.Scrolling;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Extensions.Registry;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Services.Registry;
using neo_bpsys_wpf.Services;

namespace neo_bpsys_wpf.ModernControlsGallery;

internal static class GalleryRouting
{
    internal static IBackendNavigationService Connect(ModernNavigationView navigation, ModernFrame frame)
    {
        var services = new ServiceCollection();
        services.AddBackendNavigation<GalleryBranchA>();
        services.AddBackendNavigation<GalleryInnerBranch>();
        services.AddBackendNavigation<GalleryBranchB>();
        services.AddBackendPage<GalleryDeepPage, object>();
        services.AddBackendPage<GalleryOtherPage, object>();
        services.AddSingleton<IBackendNavigationService>(provider => new NavigationService(provider, new GallerySettings(), NullLogger<NavigationService>.Instance));
        var provider = services.BuildServiceProvider();
        var router = provider.GetRequiredService<IBackendNavigationService>();
        foreach (var node in BackendPagesRegistryService.BuildTree().Children)
            navigation.MenuItems.Add(new ModernNavigationViewItem { Content = node.Name, TargetPageType = node.ContentType, TargetPageTag = node.Id });
        router.AttachNavigationHost(navigation, frame);
        return router;
    }

    private sealed class GallerySettings : ISettingsHostService
    {
        public Settings Settings { get; set; } = new() { IsClassicMode = false };
        public Task SaveConfigAsync() => throw new NotSupportedException("Gallery settings are not persisted.");
        public Task LoadConfig() => throw new NotSupportedException("Gallery settings are not persisted.");
        public Task ResetConfigAsync() => throw new NotSupportedException("Gallery settings are not persisted.");
        public Task ResetConfigAsync(FrontedWindowType windowType) => throw new NotSupportedException("Gallery settings are not persisted.");
        public event EventHandler<Settings>? SettingsChanged;
        public event EventHandler<LanguageChangedEventArgs>? LanguageSettingChanged;
    }
}

/// <summary>A lightweight nested host used only by the control gallery.</summary>
public class GalleryBranch : UserControl
{
    /// <summary>Creates a sample host and registers it for the duration of Loaded.</summary>
    /// <param name="router">The application router.</param>
    /// <param name="id">The registered node ID.</param>
    protected GalleryBranch(IBackendNavigationService router, string id)
    {
        var frame = new ModernFrame { ContentScrollHostMode = ModernFrameContentScrollHostMode.Auto };
        var navigation = new ModernNavigationView { Content = frame, IsSettingsVisible = false, PaneDisplayMode = ModernNavigationViewPaneDisplayMode.Top };
        ModernScroll.SetOwnership(this, ModernScrollOwnership.Self);
        Content = navigation;
        IDisposable? registration = null;
        Loaded += (_, _) => registration ??= router.RegisterNavigationHost(id, navigation, frame);
        Unloaded += (_, _) => { registration?.Dispose(); registration = null; };
    }
}

/// <summary>First sample branch.</summary>
[BackendNavigationInfo("gallery-a", "Branch A")]
public sealed class GalleryBranchA(IBackendNavigationService router) : GalleryBranch(router, "gallery-a");
/// <summary>Second level of the first sample branch.</summary>
[BackendNavigationInfo("gallery-inner", "Inner", ParentId = "gallery-a")]
public sealed class GalleryInnerBranch(IBackendNavigationService router) : GalleryBranch(router, "gallery-inner");
/// <summary>Second sample branch.</summary>
[BackendNavigationInfo("gallery-b", "Branch B")]
public sealed class GalleryBranchB(IBackendNavigationService router) : GalleryBranch(router, "gallery-b");
/// <summary>Deep leaf used to exercise a single cross-branch Navigate call.</summary>
[BackendPageInfo("gallery-deep", "Deep page", NavigationId = "gallery-inner")]
public sealed class GalleryDeepPage() : GalleryRoutePage("A / inner / deep");
/// <summary>Leaf of the second sample branch.</summary>
[BackendPageInfo("gallery-other", "Other page", NavigationId = "gallery-b")]
public sealed class GalleryOtherPage() : GalleryRoutePage("B / page");
