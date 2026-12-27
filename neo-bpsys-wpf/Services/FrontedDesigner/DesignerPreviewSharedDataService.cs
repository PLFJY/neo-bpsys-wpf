
using Microsoft.Extensions.Logging.Abstractions;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
namespace neo_bpsys_wpf.Services.FrontedDesigner;
/// <summary>以独立比赛隔离设计器预览与直播状态。</summary>
public sealed class DesignerPreviewSharedDataService : SharedDataService
{
    /// <summary>创建独立预览比赛。</summary>
    public DesignerPreviewSharedDataService()
        : base(IAppHost.GetService<ISettingsHostService>(), NullLogger<SharedDataService>.Instance) { }
}
