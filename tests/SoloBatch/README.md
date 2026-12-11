# 单人整局回归

批测用 Steam 安装中的游戏、SpireAdvisor 和本地权重启动隔离实例。每个角色使用固定可重复的种子。SpireAdvisor 负责开局事件、走图、奖励、商店和其它局外选择。进入战斗后，由 CoopSolver 搜索、处理开场选牌并自动打牌。测试驱动核对屏幕上的实际选项后才执行开场选择。

默认每场战斗在 100 万到 300 万次搜索之间选取开打门槛。搜索已穷尽、触及内存上限或明显停滞时，有已验证路线便照常打牌，报告里会记下实际使用的搜索量。没有可自动执行的路线、自动打牌中断、局外执行停止或整个测试超时，均会留下可查的错误。正常战败也是一局有效结果。

```powershell
python -B scripts/solo-batch.py --game "D:/SteamLibrary/steamapps/common/Slay the Spire 2" --package "<CoopSolver 测试包>"
```

默认依次用进阶 10 测试六个有权重的角色。少量补充测试可用 `--ascension 5` 等其他进阶。局外有多个合法选项时，按 SpireAdvisor 给出的概率抽样，每局的 `advisor-choices.jsonl` 记录种子、首选和实际抽中的选项。`--no-sample-advisor` 用来复测过去始终用首选的局面。一台内存有限的机器适合串行执行。可用 `--characters DEFECT SILENT` 缩小角色范围，用 `--runs-per-character 3` 增加样本。默认使用 SpireAdvisor 已安装的 Python 环境，模型默认从其本地模型目录读取。若要快速检查交接，可用 `--max-battles 2`；正式批次保持默认值 0。用 `--no-instant` 还可以覆盖正常动画时序。

先看批次目录的 `errors.jsonl`。每个角色的 `result.json` 记录终局、战斗数量和实际搜索量。有报错时，`evidence.zip` 保存相关动作、当场开局存档以及游戏和推理服务日志尾部。从证据包取出开局存档后，可用 `--resume <存档> --characters <角色> --combat-only` 单独重放该战斗，此时无需启动局外推理服务。复测时可用 `--min-search` 和 `--max-search` 将开打门槛固定在原报告中的数值。

事件触发的战斗有时会先载入事件界面。重放这类存档时，用 `--max-battles 1` 保留局外推理服务，让 SpireAdvisor 先完成事件选择，再核对报告里的首场战斗是否与原记录一致。

角色结束后先关闭隔离的游戏、搜索和推理进程，再回收游戏目录、临时配置和运行日志。大型游戏资源共用 Steam 安装文件，模型直接从原位置只读加载。批次只持久保存必要的运行参数、摘要、错误和压缩证据。
