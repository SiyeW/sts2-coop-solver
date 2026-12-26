# 多人整局回归

在 Windows 上使用 Steam 版游戏、已安装的 SpireAdvisor 及本地权重。每个座位各自启动一个无界面的游戏进程和本地推理服务。房主通过本机回环地址联机，负责整队战斗搜索。账号、配置和存档均放在临时目录中，游戏目录只提供运行文件和模组副本。

在项目根目录运行，替换测试包路径即可。

```powershell
python -B scripts/multi-batch.py --game "D:/SteamLibrary/steamapps/common/Slay the Spire 2" --package "<CoopSolver 测试包>" --characters DEFECT NECROBINDER
```

第一个角色是房主。可指定 2 到 4 名角色，可重复。角色名为 `IRONCLAD`、`SILENT`、`DEFECT`、`REGENT`、`NECROBINDER` 和 `FOOL`。

- `--pairs` 依次运行 21 种双人组合，包含同角色组合。`--ordered-pairs` 区分房主和队员，共 36 种。
- `--runs 3` 重复整份名单三轮。`--seed MPTEST` 指定种子前缀，后面追加局序号。默认进阶 10，每第七局轮换使用进阶 0 到 9。`--ascension 10` 可将所有新局固定为进阶 10。
- `--cores 4 --memory 1000` 设置房主搜索核数和搜索树上限，内存单位为 MB。机器需要同时容纳多个游戏客户端和各自的模型。
- 每战从 100 万到 300 万次搜索中抽取开打门槛。搜索穷尽或触及内存上限时可以提前执行。短测可用 `--max-battles 1 --min-search 10000 --max-search 15000`。默认继续到通关、战败或明确的阻塞点。
- `--stall-seconds 100` 设置无进展超时，`--run-seconds 7200` 设置单局总时限。异常局结束后继续后面的组合。

启动前检查测试包里的模组清单和内核。整局测试和声明了 RitsuLib 依赖的测试包默认在本地和创意工坊中选择版本较新的 RitsuLib。用 `--ritsu "<RitsuLib 目录>"` 可固定依赖版本，便于对照新旧包。每场检查各端的求解面板是否在可视区域内、具有非零尺寸，并将发出的战斗动作与各端实际收到的动作逐一核对。同一动作下，各端记录的选牌内容、顺序和次数也必须一致。出现 `action-pick-desync` 时可按战斗编号和动作编号查看各端记录。无界面运行时检查的是游戏控件状态，无法验证最终渲染像素。

## 局外决策

各客户端只将自己的角色投影到单人观测中的第一个座位。事件、抓牌、营火、商店、宝箱和地图决策各自抽样，投票分歧由游戏结算。每个座位使用独立的随机种子和推理历史。根据游戏目录中的 SpireAdvisor 卡牌目录识别多人专属牌。抓牌、商店中的这类牌及未识别的卡牌或事件选项合计分配 10% 到 40% 的概率，其余按模型概率重新归一化。只有特殊选项时均匀抽样。保留被模型屏蔽的选项的禁用状态。没有有效权重时，从剩余合法选项中均匀抽样。

## 战斗模式

房主与队员核对当前回合和盘面后，每个客户端只提交自己的游戏动作。出牌时核对卡牌状态、重复序号和目标。选牌时核对完整候选项、数量限制及选牌所属玩家。普通提示暂时不可用时，允许使用房主已复核且与当前盘面一致的第一步，记入 `verifiedOrderSteps`。路线图本身的错误单独记录。

| 参数 | 执行方式 |
|---|---|
| `--mode serial` | 默认。按当前可执行动作的步骤顺序逐步提交。 |
| `--mode parallel` | 对已解除依赖的多个座位同时发出指令。包含选牌的动作单独执行。 |
| `--mode delay` | 从当前可执行动作中随机选人，延迟 70 到 450 毫秒再提交通知。 |
| `--mode undo` | 在有可打牌且队友仍未结束时提前结束一次，撤销后检查能否接回路线。 |
| `--mode deviate` | 主动提前结束一次，接着执行重新计算的路线。 |
| `--mode choice` | 将开局选牌延迟 4 秒，检查此时其他玩家能否按推荐出牌。适合带有开局选牌效果的存档。 |

## 报告与重放

每个批次的 `summary.json` 汇总结果。`errors.jsonl` 在出现错误时生成，按局号、战斗和座位定位。单局 `result.json` 记录各场的实际搜索量、出牌和选牌次数，`advisor-N.jsonl` 记录 AI 首选、抽中项及抽样概率。异常局会保留 `actions.zip`、`evidence.zip` 和可取得的房主存档。使用 `--keep-trace` 可同时保留正常局的压缩动作日志。

从异常局的 `evidence.zip` 取出对应的 `battle-N.save`，在原命令后加 `--resume "<存档路径>" --combat-only` 可重放该战斗。对于事件引发的战斗，使用 `--resume "<存档路径>" --max-battles 1` 让 AI 先处理事件。重放使用本地联机账号的存档、原始种子及原始进阶。用相同的 `--min-search` 和 `--max-search` 可固定搜索门槛。并发搜索的到达顺序和重新进入事件后的模型历史可能改变路线。


## 重放实战操作和检查算力分配

`pwsh -NoProfile -File tests/MultiBatch/test-wave-handoff.ps1` 从项目源码加载调度器和核心分配代码，验证单核下双方释放后的唤醒、取消等待、重复申请、多核并行和持续运行时的时间占比。测试只使用模拟工作负载。

`tests/MultiBatch/replay-inputs.py` 用隔离联机客户端重放一段已记录的实战操作。第一个参数是操作文件，后面的参数沿用 `multi-batch.py`。必须给出同一战斗开始时的本地联机存档。脚本自动启用单场重放及压缩日志。

```powershell
python -B tests/MultiBatch/replay-inputs.py inputs.json --game "<游戏目录>" --package "<测试包>" --resume "<战斗存档>" --cores 1 --memory 1000
```

操作文件的 `actions` 数组按原始顺序保存每个 action 事件的 `actual`、`picks` 和 `actionRound`。用 `round` 指定结束观察的回合，可选 `board` 指定要核对的现场盘面，`warmup` 指定开打前的搜索量，`observe_seconds` 指定重放后观察多久。脚本提交实际记录的动作，逐端核对动作、目标、卡牌状态和选牌。选项中存在多张同名候选牌而记录无法区分时，重放会停止。动作与本次重新生成的推荐不一致不计为出牌错误。检查盘面不一致、搜索和复核报错的逻辑仍然生效。

`recorded.json` 中的样本按观察秒数、实战搜索量、开局搜索量、等待状态排列。未提供 `board` 时只能验证操作序列和两端一致性。按搜索量预热不能还原历史搜索树及线程调度。

## 渲染性能对照

用同一份本地联机存档运行 `--resume "<战斗存档>" --combat-only --render-host --benchmark-seconds 100 --cores 4 --memory 2500 --keep-trace`。房主以固定分辨率渲染，队员无界面运行。测试在首个盘面维持搜索，期间不出牌。加上 `--benchmark-idle` 可在同一盘面测量关闭搜索时的帧耗时。压缩日志里的 `frame-samples` 每五秒记录逐帧耗时、垃圾回收停顿、搜索量和搜索树占用。依次运行各包，避免它们抢占同一台电脑的资源。

发布版不编译每秒转换次数限速逻辑。已完成动作的缓存计入用户配置的搜索树总上限，开局与实战搜索仍每 30 毫秒检查一次算力分配。仅在定义了 `COOP_BENCHMARK` 的专用对照构建中，可同时设置 `COOP_BATCH_EVENTS` 和 `COOP_BATCH_TRANSITIONS_PER_SECOND=6500` 复现旧版限速。

`pwsh -NoProfile -File tests/MultiBatch/test-packed-compaction.ps1 -KernelSource "<已生成的内核源码目录>"` 核对单块回收、未搬动的句柄、哈希冲突判重和取消路径。批次间回收默认开启，从 128 KiB 的盘面数据起检查是否有可回收的已停止写入数据块。实机批测可用 `COOP_BATCH_PACKED_COMPACTION_KIB=262144` 对照 256 MiB 的检查阈值，通过 `search_packed_compaction` 日志核对每次处理的数据块和搬动的字节数。原有的回合结束及退出时的回收照常运行。

## 联机记录与原生重放

给 scripts/multi-batch.py 加上 --native-trace 才会在每场测试的输出目录写入战前存档和各端的逐步盘面。采集仅限隔离测试客户端。每场使用同一个数字前缀，第二个数字从 0 开始表示客户端。测试记录包含完整牌局信息，按需保留。

在源码根目录使用与采集版本完全相同的游戏数据执行以下命令。

    dotnet run -c Release --project tests/NativePartyChecks -- --replay <游戏数据目录> 1.save 1.0.native.jsonl 1.1.native.jsonl --search

程序先核对人数、各端逐条记录和结束标记，再从存档还原战斗。省略 --search 时只执行记录中的实际操作。指定 --search 时，在每一步先让原生引擎提供一条复核过的候选路线，再执行记录里的实际操作，检查每步行动前的盘面和终局血量。任一差异都会令测试失败。此模式用于原版战斗规则，不加载第三方玩法补丁。它检验的是搜索后能否继续还原实战，不能据此断定推荐最优或已能向队友同步原生推荐。
