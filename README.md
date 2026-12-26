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

可从 [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3846346247)订阅，或通过 GitHub 手动安装。工坊更新需经过 Steam 审核。

- **标准版** `CoopSolver-<版本号>.zip`，与创意工坊版相同。
- **玩法模组支持版** `CoopSolver-<版本号>-ModSupport.zip`，仅在 GitHub 提供。包含标准版功能，另为部分第三方玩法模组提供实验性支持。启用该功能时搜索较慢，不提供最优证明。

**两个版本只装一个。** 手动安装前请退出游戏，取消订阅创意工坊里的 CoopSolver，并将已有的 `mods/CoopSolver` 文件夹移出游戏目录。保留 RitsuLib。

当前支持的游戏版本：**Windows 0.111.1 / public-beta 0.115.x**

1. 在 Steam 库中右键点击《杀戮尖塔 2》，选择［管理］→［浏览本地文件］，打开游戏安装目录。
2. **先安装 [RitsuLib 0.6.23 或更高版本](https://github.com/BAKAOLC/STS2-RitsuLib/releases)**。选择与当前游戏版本对应的安装包，解压到游戏目录下的 `mods/` 文件夹。
3. 下载 [CoopSolver](https://github.com/SiyeW/sts2-coop-solver/releases/latest)，同样解压到 `mods/` 文件夹。
4. 启动游戏，确认模组列表中的 RitsuLib 已启用，再启用 CoopSolver。

安装完成后，模组清单位于 `mods/CoopSolver/CoopSolver.json`。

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

Subscribe on the [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3846346247) or install manually from GitHub. Workshop updates are subject to Steam review.

- **Standard** `CoopSolver-<version>.zip` matches the Workshop edition.
- **Mod Support** `CoopSolver-<version>-ModSupport.zip` is available only on GitHub. It includes the standard features and experimental support for some gameplay mods. When this fallback is active, search is slower and optimality proofs are unavailable.

**Install only one edition.** Before installing manually, close the game, unsubscribe from CoopSolver on the Workshop and move any existing `mods/CoopSolver` folder outside the game directory. Keep RitsuLib installed.

Currently supported game versions: **Windows 0.111.1 / public-beta 0.115.x**

1. Right-click Slay the Spire 2 in your Steam library and select **Manage → Browse local files** to open the game installation directory.
2. **Install [RitsuLib 0.6.23 or later](https://github.com/BAKAOLC/STS2-RitsuLib/releases) first.** Choose a package for your game version and extract it into the game's `mods/` folder.
3. Download [CoopSolver](https://github.com/SiyeW/sts2-coop-solver/releases/latest) and extract it into the same `mods/` folder.
4. Launch the game. Make sure RitsuLib is enabled in the mod list before enabling CoopSolver.

After installation, the mod manifest should be at `mods/CoopSolver/CoopSolver.json`.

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
