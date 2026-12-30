# 更新记录

## 0.10.85

### 简体中文

1. 在 RitsuLib 的模组设置中新增「启用 CoopSolver」开关，支持在战斗中随时开启或关闭。
2. 修复了部分回合效果结算顺序错误，以及多人战斗中对队友倒下和复活的判断错误。
3. 修复了自动打牌在回合切换时可能过早执行下一步的问题。
4. 修复了多人联机时部分选牌操作被误判为偏离路线，以及战斗记录同步不及时的问题。

### English

1. Added an Enable CoopSolver toggle in RitsuLib’s mod settings. You can turn it on or off at any time during combat.
2. Fixed the order of some turn effects and how teammate deaths and revivals are handled in multiplayer.
3. Fixed automatic play sometimes acting too early between turns.
4. Fixed some multiplayer card choices being mistaken for deviations and delays in syncing the battle log.

## 0.10.84

### 简体中文

1. 修复了多处战斗模拟及路线复核错误。
2. 修复了部分情况下实战最优战损异常升高的问题。
3. 修复了多人联机时，队友重新行动可能导致后续路线失效的问题。
4. 优化了偏离路线后的推荐恢复及提示。
5. 补全了创意工坊的语言标签。

### English

1. Fixed errors in combat simulation and route verification.
2. Fixed an issue that could cause the live route to show higher HP loss unexpectedly.
3. Fixed a multiplayer issue where a teammate resuming their turn could invalidate the remaining route.
4. Improved route recovery and notifications after a deviation.
5. Updated the Steam Workshop language tags to list all supported languages.

## 0.10.83

### 简体中文

1. 新增独立搜索进程支持，将战斗搜索与游戏进程分离，大幅减少搜索过程中因内存回收造成的游戏卡顿。需从 GitHub 另行下载补丁。
2. 修复了部分情况下搜索树回收内存后长时间停止计算的问题。

### English

1. An optional add-on runs combat searches in a separate process, greatly reducing stutters caused by garbage collection during searches. Download the add-on from GitHub.
2. Fixed an issue that could stall searches for a long time after the search tree released memory.

## 0.10.82

<div lang="zh-CN">

### 简体中文

现在可以为部分第三方玩法模组计算战斗路线。已订阅 CoopSolver 的玩家只需从 GitHub 另行下载玩法模组支持扩展，保留订阅即可继续自动获取更新。

</div>

<div lang="en">

### English

CoopSolver can now plan battles with some third-party gameplay mods. Workshop subscribers only need the optional Mod Support add-on from GitHub. Keep your subscription to receive automatic updates.

</div>

## 0.10.81

<div lang="zh-CN">

### 简体中文

1. 开局最优与实战最优共用搜索树，减少了重复计算和内存分配。
2. 联机时可选择“不区分各玩家的独立出牌顺序”，队友也可单独隐藏结果。
3. 修复了多人选牌、路线同步和搜索总量显示的部分问题。
4. 修复了部分战斗模拟错误。

</div>

<div lang="en">

### English

1. The best routes from the start of combat and from the current position now share a search tree, reducing repeated calculations and memory allocations.
2. Added a multiplayer option to show team actions in a single sequence. Guests can also hide results independently.
3. Fixed issues with multiplayer card selection, route synchronization, and displayed search totals.
4. Fixed several combat simulation errors.

</div>

## 0.10.62

<div lang="zh-CN">

### 简体中文

1. 优化了路线接续与复核机制，修复了按照推荐操作时实战最优战损异常升高的部分问题。
2. 优化了开局最优与实战最优之间的路线同步。
3. 优化了自动打牌的路线切换与偏离判断。
4. 修复了多人游戏中部分操作被误判为偏离路线的问题。
5. 修复了部分卡牌、药水及能力的模拟错误。

</div>

<div lang="en">

### English

1. Improved route continuation and verification. Fixed several cases where predicted HP loss increased despite following the recommended actions.
2. Improved synchronization between the best routes from the start of combat and from the current position.
3. Improved how autoplay switches routes and detects deviations.
4. Fixed false route deviation warnings for some actions in multiplayer.
5. Fixed simulation errors affecting some cards, potions, and powers.

</div>

## 0.10.61

<div lang="zh-CN">

### 简体中文

1. 修复了部分战斗环境的模拟错误。
2. 修复了多人战斗中按照推荐路线操作，实战最优战损仍可能异常升高的问题。
3. 修复了实战最优找到更优路线后，开局最优未能及时更新的问题。

</div>

<div lang="en">

### English

1. Fixed simulation errors in some combat situations.
2. Fixed an issue where predicted HP loss could unexpectedly increase in multiplayer even when following the recommended route.
3. Fixed a delay in updating the best route from the start of combat when a better route was found from the current position.

</div>

## 0.10.56

<div lang="zh-CN">

### 简体中文

1. 优化了实战最优的搜索结果复用机制，偏离路线后可更快获得新的推荐；
2. 修正了实战最优计算总量的统计方式；
3. 优化了用药路线的评估与推荐逻辑，减少不必要的药水消耗；
4. 优化了连续选牌时的动作列表与战斗记录显示；
5. 修复了部分战斗环境下的计算错误。

</div>

<div lang="en">

### English

1. Live search now reuses previous results to recommend a new route more quickly after you deviate from the plan.
2. Fixed the total search count shown for the current position.
3. Improved how routes are evaluated and recommended to reduce unnecessary potion use.
4. Improved the action list and combat log when making consecutive card selections.
5. Fixed calculation errors in some combat situations.

</div>

## 0.10.55

<div lang="zh-CN">

### 简体中文

1. 优化了搜索树的内存管理，提高了搜索效率，减少了长时间搜索时的卡顿；
2. 现在 SL 后可以保留不同用药方案的战斗路线；
3. 修复了部分战斗环境模拟错误，减少了路线复核差异及误报偏离路线的情况；
4. 修复了部分多人战斗记录及选牌操作的显示问题。

</div>

<div lang="en">

### English

1. Improved search tree memory management to speed up searches and reduce stuttering during long searches.
2. Combat routes with different potion choices are now preserved after reloading a save.
3. Fixed several combat simulation errors to reduce route verification mismatches and false route deviation warnings.
4. Fixed display issues with multiplayer combat logs and card selection.

</div>

## 0.10.54

<div lang="zh-CN">

### 简体中文

1. 优化了选牌时的操作体验和自动打牌功能。
2. 修复了部分实战最优的计算问题。
3. 修复了部分界面显示和战斗记录错误。

</div>

<div lang="en">

### English

1. Improved card selection and autoplay.
2. Fixed some issues with live route calculations.
3. Fixed several display and combat log errors.

</div>

## 0.10.53

<div lang="zh-CN">

### 简体中文

- 修复了在 public-beta 0.115.x 中同时启用 CoopSolver 和 BaseLib 可能导致游戏无法启动的问题。

</div>

<div lang="en">

### English

- Fixed an issue that could prevent the game from starting on public-beta 0.115.x when both CoopSolver and BaseLib were enabled.

</div>

## 0.10.52

<div lang="zh-CN">

### 简体中文

- 恢复对稳定版 0.111.1 的支持，与 public-beta 0.115.x 共用同一个安装包。

</div>

<div lang="en">

### English

- Restored support for stable 0.111.1. The same package also supports public-beta 0.115.x.

</div>

## 0.10.51

<div lang="zh-CN">

### 简体中文

- 改用游戏进程内的后台搜索，依赖 RitsuLib 0.6.19 或更高版本。
- 启用分块回收和搜索控速，减少单次搬动的盘面数据，减轻最严重的卡顿。

</div>

<div lang="en">

### English

- Run combat search on background threads in the game process. Requires RitsuLib 0.6.19 or later.
- Reclaim search buffers in small batches and pace search work to reduce the longest stalls.

</div>

## 0.10.50

<div lang="zh-CN">

### 简体中文

- 适配了最新 public beta 版 v0.115.0。
- 修复了部分环境错误。
- 为实战最优添加了记录回溯功能。

</div>

<div lang="en">

### English

- Added support for the latest public beta, v0.115.0.
- Fixed some combat simulation issues.
- Added combat history to the live route view.

</div>

## 0.10.49

<div lang="zh-CN">

### 简体中文

- 重做战斗搜索，接入并适配 CombatSolver 的搜索算法，大幅提高搜索效率。
- 将搜索移到独立进程，减轻搜索对游戏画面和操作流畅度的影响。
- 修复多项战斗模拟和路线复核的问题，减少搜索过程中出现的错误。
- 优化路线的显示和更新逻辑，出牌和切换回合时的推荐路线显示更稳定。
- 新增动作提示框，可高亮推荐的卡牌、药水、目标及选牌项，方便您按路线操作。

</div>

<div lang="en">

### English

- Reworked combat search and adapted CombatSolver’s search algorithm for CoopSolver, making searches much more efficient.
- Moved search to a separate process so gameplay stays smoother while the solver is running.
- Fixed numerous issues in combat simulation and route verification to reduce errors during search.
- Improved how recommended plans are displayed and refreshed so they stay more stable as you play cards and change turns.
- Added on-screen highlights for recommended cards, potions, targets, and card choices, making plans easier to follow.

</div>

## 0.10.48

<div lang="zh-CN">

### 简体中文

- 修复单人操作时路线图短暂消失的问题。

</div>

<div lang="en">

### English

- Fixed route diagrams briefly disappearing during solo play.

</div>

## 0.10.47

<div lang="zh-CN">

### 简体中文

- 修复联机操作时路线图短暂消失的问题。
- 改进联机路线同步，加入路线图计算和同步提示。

</div>

<div lang="en">

### English

- Fixed route diagrams briefly disappearing during multiplayer combat.
- Improved multiplayer route syncing and added indicators for when route diagrams are being calculated or synced.

</div>

## 0.10.46

<div lang="zh-CN">

### 简体中文

- 修复部分情况下误判路线偏离的问题。
- 修复某些情况下选牌时搜索进度不显示的问题。
- 修正部分敌人机制的模拟。

</div>

<div lang="en">

### English

- Fixed false route deviation alerts in some situations.
- Fixed cases where search progress was missing during card selection.
- Corrected the simulation of some enemy mechanics.

</div>

## 0.10.45

<div lang="zh-CN">

### 简体中文

- 修复知识恶魔的负面效果选牌错误。
- 修复实战和联机跟随在盘面变化后仍显示旧路线的问题。
- 优化界面和提示信息。

</div>

<div lang="en">

### English

- Fixed incorrect recommendations for the Knowledge Demon's debuff choices.
- Fixed stale plans after the combat state changed, both in live search and when following the host.
- Improved the interface and in-game messages.

</div>

## 0.10.44

<div lang="zh-CN">

### 简体中文

- CoopSolver 自带所需的组件，RitsuLib 现在为非必须。
- 优化偏离推荐路线后的处理行为。实战续算会保留已核实分支的搜索进度。
- 改进用药后的选牌指示和伤害显示，修复理论最小损失提示的误判。
- 修正部分卡牌、药水、遗物和敌人招式的错误战斗模拟。
- 修复分列图偶尔无法显示的问题，并减少多人路线中不必要的等待提示。
- 修复部分情况下搜索意外中断的问题。
- 修复自动打牌会卡在选牌界面的问题。

</div>

<div lang="en">

### English

- CoopSolver now bundles the components it needs, making RitsuLib optional.
- Improved how the solver handles departures from the recommended plan. Live search keeps its progress when resuming from a verified branch.
- Improved card selection prompts after potion use and damage display. Fixed incorrect confirmations of the theoretical minimum HP loss.
- Fixed combat simulation errors affecting some cards, potions, relics, and enemy moves.
- Fixed cases where the multiplayer action columns failed to appear and reduced unnecessary wait indicators.
- Fixed cases where search could stop unexpectedly.
- Fixed Auto Play getting stuck on card selection.

</div>

## 0.10.43

<div lang="zh-CN">

### 简体中文

- 界面支持 16 种语言。
- 修复单人自动打牌时路线停在旧回合，以及联机跟随时路线更新不及时的问题。
- 修补部分药水的选牌搜索。修复搜索树达到内存上限后，回收内存过于激进的问题。
- 简化面板操作，改进目标标签、玩家配色和图表显示。

</div>

<div lang="en">

### English

- The interface now supports 16 languages.
- Fixed plans lagging behind the current turn during solo Auto Play and staying out of date when following the host.
- Fixed card selection for some potions and excessive pruning when the search tree reached its memory limit.
- Streamlined the combat panel and improved target labels, player colors, and charts.

</div>

## 0.10.37

- 同一个安装包支持游戏 0.111.x 和 0.114.x，需要 RitsuLib 0.6.16。切换 Steam 分支后重启游戏即可。
- 支持公开测试版角色 The Fool，适配 v0.114.0 中改动的卡牌和敌人招式，修复部分遭遇进入战斗后无法搜索的问题。
- 正常换回合时保留实战最优的路线菜单和图表历史，及时移除已完成的动作。
- 单人列表和多人分列都支持两行动作。伤害计入实际打掉的格挡和生命，多个合法顺序下的伤害和余费用 `|` 列出。
- 修复打开下拉菜单时文字清晰度变化，以及等待分列图时面板高度闪动的问题。

安装要求见 [README](README.md)。
