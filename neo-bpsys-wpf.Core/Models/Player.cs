using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Binding;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.ComponentModel;

namespace neo_bpsys_wpf.Core.Models;

/// <summary>
/// 选手类, 注意与 <see cref="Models.Member"/> 类做区分，这是表示队伍内的成员，本类是表示上场的选手, <see cref="Player"/> 类包含操纵它的 <see cref="Models.Member"/>
/// </summary>
[FrontedBindingObject]
public partial class Player : ObservableObjectBase
{
    /// <summary>
    /// 构造函数
    /// </summary>
    /// <param name="memberData">选手</param>
    public Player(Member memberData)
    {
        _member = memberData;
        SubscribeMember(_member);
    }

    private Member _member;

    /// <summary>
    /// 操控的选手
    /// </summary>
    [JsonIgnore] public IReadonlyMember Member => _member;

    [JsonInclude]
    [JsonPropertyName(nameof(Member))]
    internal Member MemberData => _member;

    /// <summary>
    /// 更换选手
    /// </summary>
    /// <param name="member"></param>
    public void ChangeMember(Member member)
    {
        if (ReferenceEquals(_member, member))
            return;
        
        UnsubscribeMember(MemberData);
        _member = member;
        SubscribeMember(MemberData);
        OnPropertyChanged(nameof(Member));
        OnPropertyChanged(nameof(PictureShown));
        OnPropertyChanged(nameof(PictureShownWithFullCharacter));
        OnPropertyChanged(nameof(PictureShownHeader));
    }

    /// <summary>
    /// 选手所选的角色
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PictureShown))]
    [NotifyPropertyChangedFor(nameof(PictureShownWithFullCharacter))]
    [NotifyPropertyChangedFor(nameof(PictureShownHeader))]
    public partial Character? Character { get; set; }

    /// <summary>
    /// 天赋
    /// </summary>
    [ObservableProperty]
    public partial Talent Talent { get; set; } = new();

    /// <summary>
    /// 辅助特质
    /// </summary>
    [ObservableProperty]
    public partial Trait Trait { get; set; } = new(null);

    /// <summary>
    /// 选手的数据
    /// </summary>
    [ObservableProperty]
    public partial PlayerData Statistics { get; set; } = new();

    /// <summary>
    /// 显示的图片
    /// </summary>
    [JsonIgnore]
    public ImageSource? PictureShown => Character == null ? Member.Image : Character?.HalfImage;

    /// <summary>
    /// 显示的图片，角色存在时使用全身立绘。
    /// </summary>
    [JsonIgnore]
    public ImageSource? PictureShownWithFullCharacter => Character == null ? Member.Image : Character?.BigImage;

    /// <summary>
    /// 显示的图片，角色存在时使用头像。
    /// </summary>
    [JsonIgnore]
    public ImageSource? PictureShownHeader => Character == null ? Member.Image : Character?.HeaderImage;

    partial void OnCharacterChanging(Character? value)
    {
        if (Character is { } oldCharacter)
        {
            oldCharacter.PropertyChanged -= OnCharacterPropertyChanged;
        }
    }

    partial void OnCharacterChanged(Character? value)
    {
        if (value is not null)
        {
            value.PropertyChanged += OnCharacterPropertyChanged;
        }
    }

    private void OnCharacterPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName)
            || args.PropertyName is nameof(Character.HalfImage) or nameof(Character.BigImage)
                or nameof(Character.HeaderImage))
        {
            // 立绘在后台解码完成后通过 Character 通知刷新 Player.PictureShown 系列绑定。
            OnPropertyChanged(nameof(PictureShown));
            OnPropertyChanged(nameof(PictureShownWithFullCharacter));
            OnPropertyChanged(nameof(PictureShownHeader));
        }
    }

    private void SubscribeMember(Member? member)
    {
        if (member is not null)
        {
            member.PropertyChanged += OnMemberPropertyChanged;
        }
    }

    private void UnsubscribeMember(Member? member)
    {
        if (member is not null)
        {
            member.PropertyChanged -= OnMemberPropertyChanged;
        }
    }

    private void OnMemberPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (string.IsNullOrEmpty(args.PropertyName)
            || args.PropertyName is nameof(Member.Image) or nameof(Member.ImageUri))
        {
            OnPropertyChanged(nameof(PictureShown));
            OnPropertyChanged(nameof(PictureShownWithFullCharacter));
            OnPropertyChanged(nameof(PictureShownHeader));
        }
    }
}