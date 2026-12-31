using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using HelixToolkit.Nex.Textures;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Extensions.Registry;
using neo_bpsys_wpf.Helix3D.Services;
using neo_bpsys_wpf.Helix3D.ViewModels;
using neo_bpsys_wpf.Helix3D.Views;

namespace neo_bpsys_wpf.Helix3D;

/// <summary>Helix3D 插件入口。</summary>
public sealed class Plugin : PluginBase
{
    /// <inheritdoc />
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        // Nex 1.5 no longer bundles the raster image codecs in the core Textures package;
        // register them before any glTF/texture loading so PNG/JPG/WebP/BMP/GIF/TIFF keep working.
        SkiaSharpCodec.Register();
        TiffCodec.Register();
        if (VulkanStartupGuard.TryRunProbe()) return;
        ArgumentNullException.ThrowIfNull(services);
        if (string.IsNullOrWhiteSpace(PluginConfigFolder))
            throw new InvalidOperationException("Helix3D 插件配置目录不可用。");
        services.AddSingleton(new Helix3DSettingsService(PluginConfigFolder));
        services.AddSingleton<AssetLibraryService>();
        services.AddSingleton<PackageService>();
        services.AddBackendPage<Helix3DPage, Helix3DPageViewModel>();
        services.AddFrontedWindow<Helix3DFrontWindow, Helix3DFrontWindowViewModel>();
        services.AddFrontedWindow<Helix3DEditorLauncherWindow, Helix3DEditorViewModel>();
    }
}
