using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Helpers;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Binding;

namespace neo_bpsys_wpf.Core.Models;

/// <summary>
/// 队伍类, <see cref="ISharedDataService"/> 中主队和客队对应的对象全场始终不变，信息导入依靠 <see cref="ImportTeamInfo(Team)"/> 方法
/// </summary>
[FrontedBindingObject]
public partial class Team : ObservableObjectBase, IReadonlyTeam
{
    /// <summary>
    /// 创建队伍时生成的唯一 GUID
    /// </summary>
    public Guid TeamId { get; }

    /// <summary>
    /// 默认主队颜色
    /// </summary>
    public const string DefaultHomeColorHex = "#FF337FB9";

    /// <summary>
    /// 默认客队颜色
    /// </summary>
    public const string DefaultAwayColorHex = "#FFE34341";

    /// <summary>
    /// 队伍类型(主队/客队)
    /// </summary>
    [FrontedBindingIgnore]
    public TeamType TeamType { get; }

    private string _name = string.Empty;

    /// <summary>
    /// 队伍名称
    /// </summary>
    public string Name
    {
        get
        {
#if DEBUG
            return TeamType switch
            {
                TeamType.HomeTeam => string.IsNullOrEmpty(_name) ? "主队" : _name,
                TeamType.AwayTeam => string.IsNullOrEmpty(_name) ? "客队" : _name,
                _ => _name
            };
#endif
            return _name;
        }
        set => SetProperty(ref _name, value);
    }

    /// <summary>
    /// 队伍LOGO
    /// </summary>
    /// <remarks>HTTP/HTTPS 图片在后台下载和解码，未完成时返回 null，完成后通知绑定更新。</remarks>
    [JsonIgnore]
    public ImageSource? Logo
    {
        get
        {
            if (_logo is not null || string.IsNullOrWhiteSpace(ImageUri)) return _logo;
            if (_remoteImageLoader.TryLoad(ImageUri, image =>
                {
                    _logo = image;
                    OnPropertyChanged(nameof(Logo));
                })) return _logo;
            _logo = ImageHelper.TryLoadTrustedLocalImage(ImageUri, out var localLogo) ? localLogo : null;
            return _logo;
        }
        set
        {
            if (ReferenceEquals(_logo, value) && !_remoteImageLoader.HasStarted) return;
            _remoteImageLoader.Reset();
            var uriChanged = !string.IsNullOrEmpty(_imageUri);
            _imageUri = string.Empty;
            SetProperty(ref _logo, value);
            if (uriChanged) OnPropertyChanged(nameof(ImageUri));
        }
    }

    private ImageSource? _logo;
    private readonly RemoteImageLoader _remoteImageLoader = new();
    private string _imageUri = string.Empty;

    /// <summary>
    /// 队伍LOGO的Uri
    /// </summary>
    [FrontedBindingIgnore]
    public string ImageUri
    {
        get => _imageUri;
        set
        {
            value ??= string.Empty;
            if (!SetProperty(ref _imageUri, value)) return;
            _remoteImageLoader.Reset();
            _logo = null;
            OnPropertyChanged(nameof(Logo));
        }
    }

    private string _colorHex = DefaultHomeColorHex;

    /// <summary>
    /// 队伍展示颜色，统一保存为 #AARRGGBB。
    /// </summary>
    public string ColorHex
    {
        get => _colorHex;
        set
        {
            if (ColorHelper.TryNormalizeHex(value, out var normalized))
            {
                SetProperty(ref _colorHex, normalized);
            }
        }
    }


    private ObservableCollection<Member> _surMemberList = [];

    /// <summary>
    /// 求生者队员列表
    /// </summary>
    [FrontedBindingIgnore]
    public ObservableCollection<Member> SurMemberList
    {
        get => _surMemberList;
        private set => SetProperty(ref _surMemberList, value);
    }

    /// <inheritdoc/>
    IReadOnlyList<IReadonlyMember> IReadonlyTeam.SurMemberList => SurMemberList;

    private ObservableCollection<Member> _hunMemberList = [];

    /// <summary>
    /// 监管者队员列表
    /// </summary>
    [FrontedBindingIgnore]
    public ObservableCollection<Member> HunMemberList
    {
        get => _hunMemberList;
        private set => SetProperty(ref _hunMemberList, value);
    }

    /// <inheritdoc/>
    IReadOnlyList<IReadonlyMember> IReadonlyTeam.HunMemberList => HunMemberList;

    /// <summary>
    /// 构造函数
    /// </summary>
    public Team()
    {
        TeamId = Guid.NewGuid();
        ColorHex = GetRandomColorHex();

        _colorHex = GetRandomColorHex();
        SurMemberList = [.. Enumerable.Range(0, 4).Select(_ => new Member(Enums.Camp.Sur))];
        HunMemberList.Add(new Member(Enums.Camp.Hun));
    }

    /// <summary>
    /// Json的构造函数
    /// </summary>
    /// <param name="name">队伍名称</param>
    /// <param name="imageUri">队伍LOGO的Uri</param>
    /// <param name="surMemberList">求生者队员列表</param>
    /// <param name="hunMemberList">监管者队员列表</param>
    /// <param name="colorHex">队伍颜色Hex值</param>
    /// <param name="teamId">队伍ID</param>
    /// <param name="teamType">队伍类型</param>
    [JsonConstructor]
    internal Team(string name, string imageUri,
        ObservableCollection<Member>? surMemberList,
        ObservableCollection<Member>? hunMemberList,
        string? colorHex = null,
        Guid teamId = default,
        TeamType teamType = TeamType.HomeTeam)
    {
        TeamId = TeamId = teamId == Guid.Empty
            ? Guid.NewGuid()
            : teamId;
        TeamType = teamType;
        _colorHex = ColorHelper.NormalizeHexOrDefault(colorHex, GetRandomColorHex());
        Name = name;
        ImageUri = imageUri;
        SurMemberList = surMemberList ?? [.. Enumerable.Range(0, 4).Select(_ => new Member(Enums.Camp.Sur))];
        HunMemberList = hunMemberList ?? [new Member(Camp.Hun)];
    }

    private static readonly List<string> ColorCandidate =
    [
        "#FF278EA0",
        "#FFE2809C",
        "#FFC34E0A",
        "#FFAC3B31",
        "#FFDAB252",
        "#FF2B80BF",
        "#FF277DB8",
        "#FFEDBF5B",
        "#FF5F85C2",
        "#FFEC9E02",
        "#FF025A42"
    ]; //有个重复的我忘了是谁了，不管了

    /// <summary>
    /// 获取一个随机队伍主题色，颜色取自 2026 秋季赛各职业战队的主题色
    /// </summary>
    /// <returns></returns>
    private static string GetRandomColorHex() =>
        ColorCandidate[Random.Shared.Next(ColorCandidate.Count - 1)];
}