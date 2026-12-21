using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Extensions;

namespace neo_bpsys_wpf.Core.Models.ScoreV3;

/// <summary>
/// 对局比分情况快照
/// </summary>
public partial class ScoreSnapshot : ObservableObjectBase
{
    private readonly ScoreSnapshot _previous;
    private readonly Game _game;
    private int _homeHalfMinorPoint;
    private int _awayHalfMinorPoint;
    private int _homeMinorPoint;
    private int _awayMinorPoint;
    private int _surHalfMinorPoint;
    private int _hunHalfMinorPoint;
    private int _surMinorPoint;
    private int _hunMinorPoint;
    private int _homeTotalMinorPoint;
    private int _awayTotalMinorPoint;
    private int _surTotalMinorPoint;
    private int _hunTotalMinorPoint;
    private int _homeMajorWin;
    private int _awayMajorWin;
    private int _homeMajorTie;
    private int _awayMajorTie;
    private int _surMajorWin;
    private int _hunMajorWin;
    private int _surMajorTie;
    private int _hunMajorTie;

    private static readonly ScoreSnapshot Empty = new();

    private bool _hasResult;

    /// <summary>
    /// 首次创建快照
    /// </summary>
    /// <param name="previous">上一个的快照</param>
    /// <param name="game"></param>
    public ScoreSnapshot(ScoreSnapshot? previous, Game game)
    {
        _previous = previous ?? Empty;
        _game = game;
        previous?.StateChanged += OnStateChanged;
        _game.PropertyChanged += OnGamePropertyChanged;
        Update();
    }

    private void OnGamePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(Game.Result) or
            nameof(Game.HomeTeamCamp))
        {
            Update();
        }
    }

    private ScoreSnapshot()
    {
        _previous = null!;
        _game = null!;
    }

    internal void Update()
    {
        List<string>? changedProperties = null;

        _hasResult = _game.Result.HasValue;

        var isSecondHalf = (int)_game.GameProgress % 2 == 1;

        var canSettle = isSecondHalf
                        && _previous._hasResult
                        && _hasResult;


        Set(ref _homeHalfMinorPoint, GetHalfMinorPoint(_game.HomeTeamCamp), nameof(HomeHalfMinorPoint));
        Set(ref _awayHalfMinorPoint, GetHalfMinorPoint(_game.AwayTeamCamp), nameof(AwayHalfMinorPoint));

        Set(ref _homeMinorPoint,
            isSecondHalf
                ? _previous.HomeMinorPoint + _homeHalfMinorPoint
                : _homeHalfMinorPoint,
            nameof(HomeMinorPoint));
        Set(ref _awayMinorPoint,
            isSecondHalf
                ? _previous.AwayMinorPoint + _awayHalfMinorPoint
                : _awayHalfMinorPoint,
            nameof(AwayMinorPoint));

        Set(ref _homeTotalMinorPoint, _previous.HomeTotalMinorPoint + _homeHalfMinorPoint, nameof(HomeTotalMinorPoint));
        Set(ref _awayTotalMinorPoint, _previous.AwayTotalMinorPoint + _awayHalfMinorPoint, nameof(AwayTotalMinorPoint));

        Set(ref _surHalfMinorPoint, _game.HomeTeamCamp == Camp.Sur ? _homeHalfMinorPoint : _awayHalfMinorPoint,
            nameof(SurHalfMinorPoint));
        Set(ref _hunHalfMinorPoint, _game.HomeTeamCamp == Camp.Sur ? _awayHalfMinorPoint : _homeHalfMinorPoint,
            nameof(HunHalfMinorPoint));

        Set(ref _surMinorPoint, _game.HomeTeamCamp == Camp.Sur ? _homeMinorPoint : _awayMinorPoint,
            nameof(SurMinorPoint));
        Set(ref _hunMinorPoint, _game.HomeTeamCamp == Camp.Sur ? _awayMinorPoint : _homeMinorPoint,
            nameof(HunMinorPoint));

        Set(ref _surTotalMinorPoint, _game.HomeTeamCamp == Camp.Sur ? _homeTotalMinorPoint : _awayTotalMinorPoint,
            nameof(SurTotalMinorPoint));
        Set(ref _hunTotalMinorPoint, _game.HomeTeamCamp == Camp.Sur ? _awayTotalMinorPoint : _homeTotalMinorPoint,
            nameof(HunTotalMinorPoint));

        Set(ref _homeMajorWin,
            isSecondHalf
                ? _previous._homeMajorWin + (canSettle && _homeMinorPoint > _awayMinorPoint).AsInt
                : _previous._homeMajorWin,
            nameof(HomeMajorWin));
        Set(ref _awayMajorWin,
            isSecondHalf
                ? _previous._awayMajorWin + (canSettle && _awayMinorPoint > _homeMinorPoint).AsInt
                : _previous._awayMajorWin,
            nameof(AwayMajorWin));

        Set(ref _homeMajorTie,
            isSecondHalf
                ? _previous._homeMajorTie + (canSettle && _homeMinorPoint == _awayMinorPoint).AsInt
                : _previous._homeMajorTie,
            nameof(HomeMajorTie));
        Set(ref _awayMajorTie,
            isSecondHalf
                ? _previous._awayMajorTie + (canSettle && _awayMinorPoint == _homeMinorPoint).AsInt
                : _previous._awayMajorTie,
            nameof(AwayMajorTie));

        Set(ref _surMajorWin, _game.HomeTeamCamp == Camp.Sur ? _homeMajorWin : _awayMajorWin, nameof(SurMajorWin));
        Set(ref _hunMajorWin, _game.HomeTeamCamp == Camp.Sur ? _awayMajorWin : _homeMajorWin, nameof(HunMajorWin));

        Set(ref _surMajorTie, _game.HomeTeamCamp == Camp.Sur ? _homeMajorTie : _awayMajorTie, nameof(SurMajorTie));
        Set(ref _hunMajorTie, _game.HomeTeamCamp == Camp.Sur ? _awayMajorTie : _homeMajorTie, nameof(HunMajorTie));

        if (changedProperties == null) return;
        
        var oldHasResult = _hasResult;
        _hasResult = _game.Result.HasValue;

        if (changedProperties != null || oldHasResult != _hasResult)
            StateChanged?.Invoke(this, EventArgs.Empty);

        if (changedProperties != null)
        {
            foreach (var propertyName in changedProperties)
                OnPropertyChanged(propertyName);
        }
        
        return;

        void Set(ref int field, int value, string propertyName)
        {
            if (field == value)
                return;

            field = value;

            (changedProperties ??= []).Add(propertyName);
        }
    }

    #region 小比分

    /// <summary>
    /// 当前半场主队小比分
    /// </summary>
    public int HomeHalfMinorPoint => _homeHalfMinorPoint;

    /// <summary>
    /// 当前半场客队小比分
    /// </summary>
    public int AwayHalfMinorPoint => _awayHalfMinorPoint;

    /// <summary>
    /// 当前回合主队小比分
    /// </summary>
    public int HomeMinorPoint => _homeMinorPoint;

    /// <summary>
    /// 当前回合客队小比分
    /// </summary>
    public int AwayMinorPoint => _awayMinorPoint;

    /// <summary>
    /// 当前半场求生者小比分
    /// </summary>
    public int SurHalfMinorPoint => _surHalfMinorPoint;

    /// <summary>
    /// 当前半场监管者小比分
    /// </summary>
    public int HunHalfMinorPoint => _hunHalfMinorPoint;

    /// <summary>
    /// 当前回合求生者小比分
    /// </summary>
    public int SurMinorPoint => _surMinorPoint;

    /// <summary>
    /// 当前回合监管者小比分
    /// </summary>
    public int HunMinorPoint => _hunMinorPoint;

    /// <summary>
    /// 当前半场主队总小比分
    /// </summary>
    public int HomeTotalMinorPoint => _homeTotalMinorPoint;

    /// <summary>
    /// 当前半场客队总小比分
    /// </summary>
    public int AwayTotalMinorPoint => _awayTotalMinorPoint;

    /// <summary>
    /// 当前半场求生者总小比分
    /// </summary>
    public int SurTotalMinorPoint => _surTotalMinorPoint;

    /// <summary>
    /// 当前半场监管者总小比分
    /// </summary>
    public int HunTotalMinorPoint => _hunTotalMinorPoint;

    /// <summary>
    /// 根据当前阵营获取半场小比分
    /// </summary>
    /// <param name="currentCamp"></param>
    /// <returns>比分结果</returns>
    private int GetHalfMinorPoint(Camp currentCamp)
    {
        var isCurrentCampSur = currentCamp == Camp.Sur;
        int result = 0;
        switch (_game.Result)
        {
            case GameResult.Escape4:
                result = isCurrentCampSur ? 5 : 0;
                break;
            case GameResult.Escape3:
                result = isCurrentCampSur ? 3 : 1;
                break;
            case GameResult.Tie:
                result = 2;
                break;
            case GameResult.Out3:
                result = isCurrentCampSur ? 1 : 3;
                break;
            case GameResult.Out4:
                result = isCurrentCampSur ? 0 : 5;
                break;
            case null:
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }

        return result;
    }

    #endregion

    #region 大比分

    /// <summary>
    /// 当前回合状态下主队胜利数
    /// </summary>
    public int HomeMajorWin => _homeMajorWin;

    /// <summary>
    /// 当前回合状态下客队胜利数
    /// </summary>
    public int AwayMajorWin => _awayMajorWin;

    /// <summary>
    /// 当前回合状态下主队平局数
    /// </summary>
    public int HomeMajorTie => _homeMajorTie;

    /// <summary>
    /// 当前回合状态下客队平局数
    /// </summary>
    public int AwayMajorTie => _awayMajorTie;

    /// <summary>
    /// 当前回合状态下求生者队伍胜利数
    /// </summary>
    public int SurMajorWin => _surMajorWin;

    /// <summary>
    /// 当前回合状态下监管者队伍胜利数
    /// </summary>
    public int HunMajorWin => _hunMajorWin;

    /// <summary>
    /// 当前回合状态下求生者队伍平局数
    /// </summary>
    public int SurMajorTie => _surMajorTie;

    /// <summary>
    /// 当前回合状态下监管者队伍平局数
    /// </summary>
    public int HunMajorTie => _hunMajorTie;

    #endregion

    internal event EventHandler? StateChanged;

    protected virtual void OnStateChanged(object? sender, EventArgs args) => Update();
}