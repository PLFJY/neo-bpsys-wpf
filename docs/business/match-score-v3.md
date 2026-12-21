# V4 比分模型

V4 的比分属于 [Match](../../neo-bpsys-wpf.Core/Models/Match.cs)。[Game](../../neo-bpsys-wpf.Core/Models/Game.cs) 保存每个半场的 `Result` 和 `HomeTeamCamp`，[MatchScoreV3](../../neo-bpsys-wpf.Core/Models/ScoreV3/MatchScoreV3.cs) 从这些值生成普通比分，[FreeScoreV3](../../neo-bpsys-wpf.Core/Models/ScoreV3/FreeScoreV3.cs) 保存独立的手动计分值。

## 物理半场与赛制

[GameProgress](../../neo-bpsys-wpf.Core/Enums/GameProgress.cs) 固定 `Free = -1`，普通半场为 0–11。偶数为上半场，奇数为下半场。BO3 第三局加赛与 BO5 第四局共用 6、7。枚举保留全部别名，字典按数值去重；JSON 使用字符串枚举转换器，别名表达同一数值，不能据序列化名称推断赛制。

[MatchFormat](../../neo-bpsys-wpf.Core/Enums/MatchFormat.cs) 有 Bo3、Bo5、FreeMatch。赛制决定业务规则、显示名称与可见性语义，切换赛制沿用相同 Game 和索引。当前 SharedDataService 的 IsBo3Mode 读写只映射 BO3/BO5；切换 MatchFormat 不改变 GameProgress，也不重建字典。各赛制的后台规则与比分显示接入仍待迁移。

## 普通比分

[ScoreSnapshot](../../neo-bpsys-wpf.Core/Models/ScoreV3/ScoreSnapshot.cs) 按物理索引为每个普通半场建立快照并连接上一个快照。所有快照均参与按索引顺序累计，当前实现未按 MatchFormat 过滤统计。

| 赛果 | 求生小分 | 监管小分 |
| --- | --- | --- |
| Escape4 | 5 | 0 |
| Escape3 | 3 | 1 |
| Tie | 2 | 2 |
| Out3 | 1 | 3 |
| Out4 | 0 | 5 |
| null | 0 | 0 |

- 用当前半场的主客阵营将赛果换算为主客半场小分。上半场的本局小分等于当半场，下半场加上对应上半场。总小分累加至该快照。
- 仅在下半场且两半都有赛果时比较本局小分，胜方大比分胜场 +1，相等时双方平场 +1。未结算时沿用前一快照的大比分。
- 求生与监管视角按该快照的主队阵营从主客字段映射。修改历史半场的赛果或主队阵营会更新其快照；派生值变化通过 StateChanged 依次通知后续快照。
- 读取 Match 时按 Game 数据重建快照。当前 `MatchScoreV3` 属性没有 JsonIgnore，默认序列化可能输出派生快照；Match 构造不会使用输出的快照恢复比分。整场持久化契约仍待确定。

## 自由比分

FreeScore 保存主客的小分、胜场和平场。求生与监管读数按 Match 当前半场阵营映射。`CalculateRoundScore()` 每次调用比较当前主客小分并累加胜场或平场，保留小分原值。普通及自由比分各自计算；当前模型没有模式联动及自动结算入口。

## 迁移参考

旧 ScoreV2 在 `Game.MatchScore.Games` 按明确的局键与上下半场记录赛果，以及记录时的阵营和主客归属。旧自由比分另存在 `Game.MatchScore.FreeScore`。更早的 `Team.Score.Win`、`Tie`、`GameScores` 只提供汇总值，无法据此还原半场赛果。旧布局也可能使用 `CurrentGame.MatchScore.*` 或 `Team.Score.*` 路径。以上用于识别旧输入；实际迁移须由专门任务确定。旧 MatchScoreService、MatchScoreState 及 ScoreV2 的分局数据结构已退役。

接入比分后优先验证历史赛果补录和清除、换边后主客归属、上下半场齐全时才结算、自由比分独立累计，以及切换 BO3/BO5 后索引 6、7 的数据复用和显示语义。
