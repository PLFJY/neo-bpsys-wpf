namespace neo_bpsys_wpf.Core.Models.ScoreV3;

/// <summary>
/// 对局比分情况快照
/// </summary>
public record ScoreSnapshot
{
    
    // ====小比分====
    
    /// <summary>
    /// 当前回合主队小比分
    /// </summary>
    public int HomeMinorPoint { get; set; }
    
    /// <summary>
    /// 当前回合客队小比分
    /// </summary>
    public int AwayMinorPoint { get; set; }
    
    /// <summary>
    /// 当前半场主队小比分
    /// </summary>
    public int HomeHalfMinorPoint { get; set; }
    
    /// <summary>
    /// 当前半场客队小比分
    /// </summary>
    public int AwayHalfMinorPoint { get; set; }
    
    /// <summary>
    /// 当前回合求生者小比分
    /// </summary>
    public int SurMinorPoint { get; set; }
    
    /// <summary>
    /// 当前回合监管者小比分
    /// </summary>
    public int HunMinorPoint { get; set; }
    
    /// <summary>
    /// 当前半场求生者小比分
    /// </summary>
    public int SurHalfMinorPoint { get; set; }
    
    /// <summary>
    /// 当前半场监管者小比分
    /// </summary>
    public int HunHalfMinorPoint { get; set; }
    
    
    
}