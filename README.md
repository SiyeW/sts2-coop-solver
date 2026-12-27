# CoopSolver

[中文](#中文) | [English](#english)

<div lang="zh-CN">

## 中文

**《杀戮尖塔 2》多人战斗求解器，支持单人模式。**

通过后台搜索，实时展示当前最优战斗路线。多人联机时，房主可将路线同步给队友。

<p align="center"><img src="docs/images/coopsolver-logo-zh.jpg" alt="CoopSolver 中文图标"></p>

### 多人协同求解

考虑全队玩家的手牌、能量、遗物、药水，以及它们之间的相互作用。
求解结果会显示各玩家之间的行动依赖关系：

- 互不影响的操作可以各自按顺序执行。
- 需要等待队友的操作会通过箭头连接。
- 支持［只看自己］，排除来自其他队友的无关项。

### 其他功能

- **自动打牌**：单人模式下可以自动执行当前战斗路线。
- **独立窗口**：可以将求解面板以独立窗口显示。
- **联机同步**：房主可以将求解结果同步给队友，队友也可以脱离主机独立搜索。

![CoopSolver 中文战斗界面](docs/images/coopsolver-combat-zh.jpg)

### 联机兼容性

**未安装本 Mod 的玩家均可以正常参与战斗。**

- 房主安装后，可以将求解结果同步给已安装的队友。
- 房主未安装时，队友仍可独立求解。

### 下载与安装

支持 Windows 版 0.111.1 和 public-beta 0.115.x。

**已订阅 [Steam 创意工坊版](https://steamcommunity.com/sharedfiles/filedetails/?id=3846346247)** 的玩家可保留订阅，CoopSolver 会随创意工坊自动更新。只有需要为第三方玩法模组计算战斗路线时，才需要另装下方的扩展。

**手动安装 CoopSolver**

1. 在 Steam 库中右键点击《杀戮尖塔 2》，选择［管理］→［浏览本地文件］，打开游戏安装目录。
2. 如果尚未安装 [RitsuLib 0.6.23 或更高版本](https://github.com/BAKAOLC/STS2-RitsuLib/releases)，请下载与游戏版本对应的安装包，解压到游戏目录下的 `mods/` 文件夹。
3. 从 [GitHub](https://github.com/SiyeW/sts2-coop-solver/releases/latest) 下载 `CoopSolver-<版本号>.zip`，解压到 `mods/`。此包与创意工坊版相同。
4. 启动游戏，在模组列表中启用 RitsuLib 和 CoopSolver。

**玩法模组支持扩展（可选）**

如果之前安装过 GitHub 玩法模组支持版（`CoopSolver-0.10.81-ModSupport.zip`），请先退出游戏，将旧的 `mods/CoopSolver` 文件夹移出游戏目录，保留 RitsuLib。然后订阅或手动安装新版 CoopSolver，再安装扩展。

确认 CoopSolver 已更新至 0.10.82 或更高版本。从 [GitHub](https://github.com/SiyeW/sts2-coop-solver/releases/latest) 下载 `CoopSolverModSupport-<版本号>.zip`，解压到游戏目录下的 `mods/`，启动游戏后启用「CoopSolver 玩法模组支持」。

扩展目前支持部分第三方玩法模组。使用第三方玩法模组时，如果高速内核无法模拟模组的机制，CoopSolver 会改用游戏原生的战斗环境进行搜索，速度会比原版战斗慢。此时仍会推荐已找到的最佳路线，但无法确认是否还有更优路线，因此不会显示绿色对勾。普通战斗仍使用高速内核。

### 使用方法

进入战斗后，将鼠标悬停在界面顶部的信息栏上，展开求解面板，点击左上角的 ▶ 开始搜索。
多人联机时，房主开启［同步到全队］，队友选择［跟随主机］即可查看同一条战斗路线。可以使用滚轮缩放界面大小。

### 更新与反馈

- [版本更新记录](CHANGELOG.md)
- [问题反馈与功能建议](https://github.com/SiyeW/sts2-coop-solver/issues)

### 致谢

本项目使用经修改的战斗模拟内核，源自 [Co-op Bots](https://github.com/imbalilang/STS2-Co-op_Bots) 和 [CombatSolver](https://github.com/Torch1230/CombatSolver)。

感谢 CombatSolver、Co-op Bots、Random Foreseer、RitsuLib、SpireAdvisor等开源项目及其开发者。

### 开源许可

本项目原创代码采用 [Apache License 2.0](LICENSE) 开源，第三方组件遵循各自的开源许可，详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

</div>

---

<div lang="en">

## English

**A multiplayer combat solver for Slay the Spire 2, with single-player support.**

Searches in the background, displaying the best combat plan found so far in real time. In multiplayer, the host can share the plan with teammates.

<p align="center"><img src="docs/images/coopsolver-logo-en.jpg" alt="CoopSolver logo"></p>

### Cooperative Combat Solving

Takes into account every player's hand, energy, relics, and potions, as well as their interactions.
The resulting plan shows action dependencies between players:

- Independent actions can be performed in each player's own order.
- Actions that require waiting for a teammate are connected by arrows.
- Use “My moves” to hide unrelated actions from other players.

### Additional Features

- **Auto play**: Automatically execute the current combat plan in single-player mode.
- **Separate window**: Display the solver panel in a separate window.
- **Multiplayer synchronization**: The host can share combat plans with teammates, who can also search independently on their own machines.

![CoopSolver combat interface](docs/images/coopsolver-combat-en.jpg)

### Multiplayer Compatibility

**Players without the mod installed can participate in combat as usual.**

- If the host has the mod installed, they can share combat plans with teammates who also have it.
- If the host does not have the mod installed, teammates can still search independently.

### Download & Installation

Supports Windows 0.111.1 and public-beta 0.115.x.

**Already subscribed on the [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3846346247)?** Keep your subscription for automatic updates. You only need the optional add-on below if you want CoopSolver to plan battles with third-party gameplay mods.

**Manual installation**

1. Right-click Slay the Spire 2 in your Steam library and select **Manage → Browse local files**.
2. If you don’t already have [RitsuLib 0.6.23 or later](https://github.com/BAKAOLC/STS2-RitsuLib/releases), download the package for your game version and extract it into the game’s `mods/` folder.
3. Download `CoopSolver-<version>.zip` from [GitHub](https://github.com/SiyeW/sts2-coop-solver/releases/latest) and extract it into `mods/`. This package matches the Workshop version.
4. Launch the game and enable RitsuLib and CoopSolver in the mod list.

**Optional Mod Support add-on**

If you installed the GitHub Mod Support edition (`CoopSolver-0.10.81-ModSupport.zip`), close the game and move the old `mods/CoopSolver` folder outside the game directory. Keep RitsuLib installed. Subscribe to CoopSolver or install the latest main mod manually, then install the add-on.

Make sure CoopSolver is at version 0.10.82 or later. Download `CoopSolverModSupport-<version>.zip` from [GitHub](https://github.com/SiyeW/sts2-coop-solver/releases/latest), extract it into the game’s `mods/` folder, then launch the game and enable CoopSolverModSupport.

The add-on currently supports some third-party gameplay mods. If the fast solver cannot simulate a gameplay mod’s mechanics, CoopSolver uses the game’s own combat system. Searches then take longer than in unmodded battles. You’ll still see the best plan found so far, but without the green check mark because the solver can’t confirm that no better plan exists. Regular battles still use the fast solver.

### How to Use

During combat, hover over the status bar at the top of the screen to expand the solver panel, then click ▶ in the upper-left corner to start searching.
In multiplayer, the host can select “Share with team” and teammates can select “Follow host” to view the same combat plan. Use the mouse wheel to adjust the interface scale.

### Updates & Feedback

- [Changelog](CHANGELOG.md)
- [Bug Reports & Feature Requests](https://github.com/SiyeW/sts2-coop-solver/issues)

### Acknowledgements

This project uses a modified combat simulation core derived from [Co-op Bots](https://github.com/imbalilang/STS2-Co-op_Bots) and [CombatSolver](https://github.com/Torch1230/CombatSolver).

Thanks to the developers of CombatSolver, Co-op Bots, Random Foreseer, RitsuLib, SpireAdvisor, and other open-source projects.

### License

Original code in this project is licensed under the [Apache License 2.0](LICENSE). Third-party components are subject to their respective licenses. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for details.

</div>
