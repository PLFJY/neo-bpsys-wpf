# 共享数据与状态流

## V4 核心模型

| 类型 | 当前职责 |
| --- | --- |
| [Match](../../neo-bpsys-wpf.Core/Models/Match.cs) | 一整场比赛。持有主客两支 GameTeam、进度、赛制、对局字典、比分和地图 V2 字典。CurrentGame 从 GameDictionary 按 GameProgress 取得。 |
| [Game](../../neo-bpsys-wpf.Core/Models/Game.cs) | 一个物理半场。持有赛果、当前 Ban、BP 槽位提交状态、四个求生 Player 和一个监管 Player。共享该场 Match 的两支 GameTeam；SurTeam/HunTeam 根据 HomeTeamCamp 投影。 |
| [Team](../../neo-bpsys-wpf.Core/Models/Team.cs) | 队伍资料，包括 ID、名称、标志、主题色及分阵营名册。 |
| [GameTeam](../../neo-bpsys-wpf.Core/Models/GameTeam.cs) | 包装 Team 并固定主客身份，保存比赛的上场阵容与全局 Ban 生效列表、暂存记录。当前实现可以将非空记录覆盖到生效列表；清空记录只清暂存。 |
| [Member](../../neo-bpsys-wpf.Core/Models/Member.cs) / [Player](../../neo-bpsys-wpf.Core/Models/Player.cs) | Member 持有选手资料及 GUID。Player 组合 Member，保存此半场的角色、天赋、特质和统计；换 Member 时保留 Player 本身的半场数据。 |

`GameTeam.TeamInfo` 暴露 [IReadonlyTeam](../../neo-bpsys-wpf.Core/Abstractions/IReadonlyTeam.cs)，其中名册以只读列表和只读成员接口暴露。`Player.Member` 暴露 [IReadonlyMember](../../neo-bpsys-wpf.Core/Abstractions/IReadonlyMember.cs)。接口都提供属性变更通知；这些视图仍指向可变资料对象。Player 更换 Member 或角色时重新绑定订阅。Game 构造时从对应阵营的上场成员初始化 Player；`Swap()` 翻转 HomeTeamCamp 并发出 TeamSwapped，当前实现保留原 Player 槽位和成员。物理半场、换边计分和赛制见[比分模型](../business/match-score-v3.md)。

## JSON 与引用恢复

- `Team` 使用 `SurMemberList`、`HunMemberList` 持久化具体名册。图像以 URI 存储。`GameTeam` 用 JSON 字段 `TeamInfo` 写入具体 Team，并按上场成员 GUID 在对应阵营名册中恢复阵容。
- `Player` 用 JSON 字段 `Member` 保存具体 Member。Game 的 JSON 构造先使用临时队伍并恢复 `SurPlayersData`、`HunPlayerData`、Ban、提交状态和赛果等值。公开的 SurTeam/HunTeam 与选手视图用 JsonIgnore 避免重复输出。
- Match 的 JSON 构造按物理进度补齐缺少的 Game，对已有 Game 调用 AttachTeams，将队伍接回同一个 Match。AttachTeams 在对应阵营队伍的两份名册中以 GUID 匹配 Member，找到时重接引用；未找到时保留 Game 载入时的成员。随后按 Game 字典重建普通比分快照，把 FreeScore 接回 Match。
- `Game.ExportGame()` 创建携带求生队、监管队和 Game 的 DTO。整场文件读写、旧记录导入和业务级版本迁移仍待确定。当前 Match 构造只负责恢复模型和引用。

## 共享服务开发基线

[SharedDataService](../../neo-bpsys-wpf/Services/SharedDataService.cs) 持有一个 `CurrentMatch`，由它提供 HomeTeam、AwayTeam 和 CurrentGame。[ISharedDataService](../../neo-bpsys-wpf.Core/Abstractions/Services/ISharedDataService.cs) 仍暴露角色字典、Ban 位开关、倒计时、地图状态和 UI 事件。进度变更发布 CurrentGame 与 GameProgress 事件，赛制变更发布 IsBo3Mode 事件；服务订阅各半场换边及 Match 的地图通知。修改 WPF 绑定对象和集合遵守 [Dispatcher 约束](threading-dispatcher-and-async.md)。

旧的 CurrentGame 替换、比赛记录导入、Swap 命令编排、SmartBP 与 Guidance 写入链存于待迁移源码。队伍库、比赛库、比赛生命周期和全局 BP 服务边界由维护者确定。成熟模块的业务入口见[模块地图](module-overview.md)。
