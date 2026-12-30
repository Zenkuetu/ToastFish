# ToastFish 弹窗与学习流程重构 — 交付报告

> 日期：2026-12-28　状态：实现、集成与独立验证完成；**未 commit、未发 Release、未部署到运行目录**。
> 变更记录：[CHANGELOG #158](../ToastFish/CHANGELOG.md)；当前规则：[ToastFish/CLAUDE.md](../ToastFish/CLAUDE.md)；设计基线：[重构设计](toastfish-popup-flow-refactor-design.md)。

## 1. 交付结论

- 弹窗层从单体 `NotificationForm.cs` 拆为 `View/Popup/*.cs` 的 11 个文件；学习流程从 `PushWords.cs` 拆为 `Model/PushControl/Round/*.cs` 的 10 个文件。原类名、公开入口、文案、布局算法、热键映射、SM2+ 公式、学习统计口径与数据库结构均保留。
- `NotificationForm` 与 `PushWords` 仍是原签名的 `partial` 兼容门面；其它调用方无需重写。日语/自定义/五十音、惊喜复习、短文练习等旁路仍走原入口，并显式兼容旧 `RoundAbort`。
- 独立验证最终结论为 **PASS**：弹窗隔离探针 212/212、学习流程 102/102、去焦点抢占的原生探针 29/29，`git diff --check` 退出码 0；最终 Release 构建产物哈希与独立验证副本一致。
- 本轮没有部署运行目录，没有启动真实学习流程，没有写真实学习数据库，没有调用真实 AI。真实桌面上的物理鼠标、物理键盘与完整 WPF 启动冒烟仍待用户确认部署后人工验收。

## 2. 改动边界与不变契约

| 范围 | 保持不变的契约 |
|------|----------------|
| 外观与布局 | WinForms 自绘、右下角定位、原字体/颜色/文案/按钮；旧弹窗 85%、阅读家族 75% 高度上界；固定网格、行高实测、真实高度校正、Alt 放大与划线/作答交互均沿用原实现。没有引入通用像素布局引擎。 |
| 热键与线程 | ALT+Q、ALT+1~4、ALT+H、Alt+R/P 等注册入口与回调不变；热键回调仍在 UI 线程，`BeginInvoke` 排队，不在 Alt+Q 链路上同步睡眠。学习轮次与弹窗所有权分离。 |
| 弹窗交互 | 不抢焦点但可点击；答题窗继续屏蔽空格/回车并保持 `TabStop=false`（拼写/英译汉文本输入所需焦点仍可用）；Word/Quiz 超时只隐藏不完成；ALT+Q 可恢复；确认型关闭先交付结果，防止 `FormClosed` 抢先把答案改成 -1。 |
| 两段式记忆 | `Select.RECALL_MODE` 的两段评分、3/4 直接通过、下一张卡前上方预览 3 秒、最后一个词按 3/4 的收尾补弹均保留。预览内容只是从静态字段迁至本轮 `LearningRound.PendingPeek`。 |
| 答案与中止 | 评分仍由 `Card.updateCard` / `Parameters` 决定；题数 `MAX_ROUND_SHOWS=1`；每轮一次的出现约束、`AnswerSignals.Replay=0`、`StrandedQuizSkip=-1`、`Abort=-2` 的语义保留；显式中止 token 替代主流程的静态 `RoundAbort`，旧旁路仍可用静态标志。 |
| 落库与统计 | `Select` 的 SM2+、`updateCardDateBase`、`SyncCountTable`、`StudyLogManager.FlushPendingStudyLog`、`PostLearnApply` 与 `EssayLog` 写入算法不改；只调整调用编排。测试轮仍用 `Query.DataBase` 事务回滚；独立连接写入仍受 `TestMode` 守卫。 |

明确不做：不修正 SM2+ 算法或评分参数、不改数据库结构/学习数据、不改 AI 提示词/模型/端点、不调整超时值、不改变早退路径的历史行为。

## 3. 文件地图与职责

### 3.1 修改的既有文件

| 文件 | 改动 |
|------|------|
| `Source/ToastFish-main/View/NotificationForm.cs` | 保留 `public static partial class NotificationForm`，正文迁入 `View/Popup`；所有 `Show*`/`CloseCurrent`/`ToggleVisibility`/`ResumeCurrentPopup` 等兼容入口保留。 |
| `Source/ToastFish-main/Model/PushControl/PushWords.cs` | 保留 `internal partial class PushWords`；主学习编排移入 `Round`，原入口、字段兼容访问与子类继承链仍在。 |
| `Source/ToastFish-main/Model/PushControl/PassagePractice.cs` | 仅将手写题目结果位拆包改为 `PackedQuizResult.TryDecode`，避免负数哨兵被按位误解包；业务不变。 |
| `Source/ToastFish-main/ToastFish.csproj` | 注册 `View\Popup\*.cs`、`Model\PushControl\Round\*.cs` 两个目录通配及既有文件；新文件随目录纳入编译。 |

`ToastFish.xaml.cs`、`SurpriseReviewManager.cs`、`WordFormMatcher.cs`、`ToastBridge.cs` 不在重构改动中；`Select.cs`、`Card.cs`、`Parameters.cs`、`StudyLogManager.cs`、`EssayGenerator.cs` 等算法/持久化核心未改。工作区原有的文档、安装器、仪表盘等其它改动不属于本次交付。

### 3.2 弹窗层 `Source/ToastFish-main/View/Popup`（11 个文件）

| 文件 | 职责 |
|------|------|
| `PopupContracts.cs` | `PopupRole`（Primary/Overlay/Preview）、`PopupOrder`（BeforeClose/AfterClose）、`PopupCompletion` 一次性交付、`PopupTicket` 的计时器、清理、隐藏、阶段 handoff 与关闭顺序。 |
| `PopupRuntime.cs` | `_current`、隐藏标志、浮层/预览集合、`CreateTicket`、`FormClosed` 统一兜底、`ToggleVisibility`、`ResumeCurrentPopup`、`CloseCurrent`。 |
| `PopupControls.cs` | `NoActivateForm`/`PopupForm`、原生不激活置顶与受保护聚焦、`PopupState`、按钮/输入控件、Cloze 控件、富文本划线控件、Alt 缩放与线程安全日志。 |
| `PopupLayout.cs` | 原超时常量（WORD 180000、QUIZ 300000、MSG 5000、DIALOG 180000、SURPRISE 60000、PREVIEW 3000、READING 0）、尺寸上界、`Measure*`/`CapH`/`SuppressSpaceEnterKeys`。 |
| `WordPopups.cs` | `ShowWordPopup`、`ShowWordPreviewPopup`、`ShowWordPreviewAbove`（含按锚点矩形补弹）。 |
| `QuizPopups.cs` | 常规复盘测验、拼写题键入弹窗、惊喜复习弹窗及对应关闭/超时行为。 |
| `DialogPopups.cs` | `ShowMessage`、浮层定位协作、更新进度弹窗、`ShowWithButtons`（返回 `Task<int>` 的等待型）及兼容壳。 |
| `ReadingPopups.cs` | 例句串读、真实高度重排、读后题嵌入与阅读面板。 |
| `EssayPopups.cs` | AI 短文信息页→内容页（同一 ticket handoff）、显示翻译/重排、测验/精读/汇总关闭。 |
| `ClozePopups.cs` | 15选10 与 20空四选一完形弹窗、候选交互/撤销/判分反馈、固定网格重排。 |
| `TransPassagePopup.cs` | 英译汉整段输入/评分/结果面板、输入焦点与返回热键。 |

### 3.3 学习流程层 `Source/ToastFish-main/Model/PushControl/Round`（10 个文件）

| 文件 | 职责 |
|------|------|
| `LearningRound.cs` | 每轮显式上下文：表名/词种、新词与原快照、复习/学习中/完成/剩余列表、每轮出现次数、Abort token、PrefetchCoordinator、PendingPeek、短文门控标志、测试事务/模式。不持有窗体或计时器。 |
| `RoundContracts.cs` | `RoundAbortToken`、`AnswerSignals`、评分映射、`PackedQuizResult`、`PendingPeekState`、`EssayPreFetchResult`。 |
| `RoundRunner.cs` | ALT+Q 主入口编排：构造/激活轮次，既有新词→预取→复习→学习中流程，回写调用点，异常/中止清理；兼容旧词库/旁路入口。 |
| `PushCardFlow.cs` | 每张卡的展示、答案等待、第一次/第二次记忆评分与预览投递；调用 AwaitAnswer 时传本轮 token。 |
| `QuizFlow.cs` | 预读复盘题、小测验、拼写等等待与计分；保留公开旧签名，并增加接收显式 `LearningRound` 的内部重载。 |
| `MiniReadingFlow.cs` | 学后微阅读分支、预生成结果取用/等待、短文/完形/英译汉流程与收尾异常隔离。 |
| `PrefetchCoordinator.cs` | 预取槽位与纪元；静态 active generation 防旧轮 AI 完成回写/清掉新轮待用词池。 |
| `EssayFeedback.cs` | 短文/完形/英译汉的反馈与 SM2+ 回写适配；保留原条件、Sigmoid 与错词归因规则。 |
| `EssayLogs.cs` | 短文/完形/英译汉的 EssayLog 持久化封装及生成前的词池门控。 |
| `RoundSettlement.cs` | 正常结束后的卡片落库、Count 同步、StudyLog flush、测验/微阅读入口、结束提示、仪表盘刷新、Excel 导出与 TestMode 回滚。 |

设计基线（迁移顺序、接缝、风险矩阵）保留在 `docs/toastfish-popup-flow-refactor-design.md`；它是最初设计，不是完成证明；实际交付以本报告和源码为准。

## 4. 弹窗生命周期与静态状态所有权

### 4.1 一次性结果

`PopupCompletion` 用锁与 `_reserved/_delivered/_callback/_result` 保证：

1. `Reserve(result)` 只接受第一次占位，不调用回调；
2. `TryComplete(result)` 未占位则先占位，只有首次交付在锁外调用回调；回调异常不被吞掉，也不会二次执行；
3. `DeliverReserved()` 只交付已占位结果。重复关闭、超时、`FormClosed` 都不可覆盖已经确定的答案。

`PopupTicket` 统一持有 Form、Role、Order、Interactive、State 与 Completion。清理动作 LIFO、幂等：先停/释 Timer，再执行注册的清理；`FormClosed` 清理后仅当结果未占位且不在阶段切换中才补交 -1。

### 4.2 两族关闭顺序

- **等待型 / 文本确认型（`BeforeClose` → `CompleteThenClose`）**：先 try 交付结果，finally 关窗；用于 `ShowWithButtons`、阅读、惊喜复习、短文/Cloze/Trans 等。保留历史「先回调再 Close」的可观察顺序。
- **Word / Quiz（`AfterClose` → `CloseThenComplete`）**：先 `Reserve` 答案，再关窗，最后 `DeliverReserved`。即使关闭触发同步 `FormClosed`，兜底 -1 也无法抢位；热键事件仍只按原规则发出。Word 的 Alt+1~4 映射、Quiz 的选项结果与定位/奖励语义未变。
- 文档/测试中称 `CompleteThenClose` 与 `CloseThenComplete` 指的是上述已存在的行为族，不是新业务分支。

### 4.3 超时、隐藏、阶段切换

| 场景 | 约定 |
|------|------|
| Word / Quiz（含拼写） | `ArmTimeout` 到点只 `HideWithoutCompleting`：停 Timer、`Form.Hide`、记隐藏态；**不占位、不回调、不关闭**，等 ALT+H/ALT+Q 或后续作答。 |
| 阅读 / 短文 / 完形 / 英译汉默认 | `timeoutMs<=0` 不创建 Timer，不自动关闭；显式带正超时的入口到点走 `CompleteThenClose(-1)`，保持原调用约定。 |
| `ShowWithButtons(...,0)` | 常驻选择框，无 Timer；由 ticket 的交互状态和关闭兜底维持 `TaskCompletionSource` 结果。 |
| Message / Preview | 短时展示后关闭；Preview 属于纯展示资源，不参与交互答案；到点路径不借用等待型的业务回调。 |
| ALT+H / ToggleVisibility | 暂停计时并记录剩余时间；恢复只续剩余时间，不重置。隐藏期间不触发 FormClosed，不丢弃弹窗。 |
| ALT+Q / ResumeCurrentPopup | 主学习活跃且弹窗隐藏时恢复同一 ticket，不另建轮次；没有可恢复窗体时仍走原自愈路径。隐藏期间全局答题热键有效的设计不变。 |
| 短文信息页→内容页 | 同一 ticket 与回调跨 Phase 1/2，`BeginHandoff` / `ConsumeHandoffPending` / `ContinueWith` 阻止中间窗关闭或切换期间交付 -1，计时/清理针对新窗体续接。 |
| 浮层 / 预览 | 仅 `PopupRuntime` 维护 `_current`、overlay 列表、preview 集合；`RepositionOverlays` 只以当前主宿主为准；ShowMessage 不关闭未答交互弹窗，也不夺 `_current`。 |

兼容性：`NotificationForm.PopupState` 仍有 Timer、StartedAt、Interactive、Answered、Ticket；`Form.Tag` 与控件列表继续提供既有字段语义，供 #94 等检查复用。新代码不应再手写第二套 finish。

### 4.4 不抢焦点修复（本次实测发现并纳入）

**根因**：`PopupForm` 构造函数原先给窗体赋托管 `TopMost = true`。WinForms 实现托管 TopMost 时会调用带激活作用的 `SetWindowPos`/`SetFocus`，绕过 `ShowWithoutActivation=true`。因此仅重写 `ShowWithoutActivation` 不够，新建弹窗仍可能抢走外部程序前台。

**最终实现**（`PopupControls.cs`）：

- 移除构造函数的托管 `TopMost` 赋值；不在窗体上再使用托管 `BringToFront` / 无条件 `Control.Focus()`。
- `NoActivateForm.SetVisibleCore(bool)` 在 `base` 前后用 `SetWindowPos(HWND_TOPMOST, …, SWP_NOSIZE|SWP_NOMOVE|SWP_NOACTIVATE|SWP_NOOWNERZORDER)` 重申置顶；真实 `WS_EX_TOPMOST` 置位，但不激活窗体。
- `FocusIfOwnProcessIsForeground(Control)` 只在当前 foreground 已是同一个窗体或另一个 `NoActivateForm` 时才聚焦；外部应用和 WPF 设置窗在前台时直接返回，不抢其焦点。这样前一个 WinForms 弹窗仍能交接控件焦点/输入。
- **没有**给窗体设置永久 `WS_EX_NOACTIVATE`：探针确认最终扩展样式为 `0x10008`（仅 TOPMOST），保留文本输入、Enter/Esc/Tab 与显式激活能力。

此修复只改弹窗基类的窗口呈现与聚焦辅助，不改变计时器、一次性回调、热键、输入过滤或布局。

## 5. 学习轮次、并发与回写点

### 5.1 从静态串轮到显式上下文

`RoundRunner.Run` 是主学习编排入口：捕获表名/词种并构建 `LearningRound`，置 `IsLearningActive`，`ActivateRound` 重置轮次相关标志、绑定新的 Abort token、重置预取；`Select.SelectWordList` 后使用快照 `NewCardSnapshot`，在原有阶段调用带 `round` 的 `pushCard`、测验、预取/取用与结算。`finally` 总是回滚测试事务、清 `IsLearningActive`、解除当前轮 token/预取绑定。

新词/复习/学习中队列、`FinishedCards`、`LeftoverCards`、每轮 `RoundShows` 都归属该对象；两段式待预览由 `PendingPeek` 管理，并在结算前 `FlushPendingWordPeek`。这修复的是「可测试的隐式状态接缝」：对象隔离本身不声称修复旧业务 bug，所有分数与落库条件仍照原逻辑。

**保留的有意共享**：`PrefetchCoordinator` 的静态 `_activeGeneration` 是全局单调代际，实例 `_epoch` 必须与它相等才有效。旧轮后台 AI 任务即使在新轮开始后才成功返回，也只能看到过期的 epoch，不能发布结果或清空新轮的 pending 词池。旁路入口（如日语/五十音/自定义、短文练习）仍走旧入口和旧静态 `RoundAbort`，`RequestAbortRound` 在主轮进行时同时请求活动 token；旧 token 不会被新轮激活。

### 5.2 中止与早退

- `AwaitAnswer` 接收本轮 token，以 120ms 轮询、已见弹窗消失检测和中止检查替代裸 `await Tcs.Task`；正常重播 0、跳过 -1、中止 -2 保持区分。
- 主循环收到 -1/-2 或其他早退路径时仍立即返回，不执行正常结算/落库。这里不修成「自动保存已答题目」，以免改变既有行为；要改需单独需求与测试。
- UI 线程热键、后台学习线程、UI Timer、AI 后台任务间不新增阻塞式 `Invoke`；弹窗仍由 `UIDispatcher.BeginInvoke` 上岸，Timer/清理仍随 ticket 生命周期。

### 5.3 评分、学习统计与日志的调用点

| 触发点 | 原有回写/副作用 | 重构后的归属 |
|--------|------------------|--------------|
| 每张卡作答（包括两段式第 1/2 下、3/4） | `Card.updateCard(Score)` 在内存中推进难度/状态/间隔；最后一张完成后的分数由结算写库 | `PushCardFlow` / `RoundRunner`，仅在结束时移交 `Finished/Learning/Leftover`，不提前改 SQL |
| 正常结算的 SQL | `FlushPendingWordPeek` → `updateCardDateBase(Finished/Learning/Leftover)` → `SyncCountTable()` → 非测试轮 `FlushPendingStudyLog()`（`PostLearnApply` + 日累计 `LogStudySession`，幂等） | `RoundSettlement.WriteWordCards` / `FlushStudyLogOnce`；`Select`/`StudyLogManager` 原文未改 |
| 正常结算后体验 | 按既有顺序进入复盘题、再 `PushMiniReading`，最后结束提示、后台刷新仪表盘、可选导出 Excel；各收尾仍有原异常隔离与二次幂等 flush | `RoundSettlement.PresentAfterLearning`、`MiniReadingFlow` |
| 阅读理解题 / 带选项填空等的反馈 | 原 Sigmoid 组反馈仍经 `Card.updateCard` 与 `updateCardDateBase` 回写；已答完的 fresh card 与参数未改 | `EssayFeedback.ApplyEssaySM2Feedback` 等 |
| 15选10 / 20空四选一等错词回流 | 仅按既有目标词归因；答对走同一反馈，错词经 `Select.PenalizeWrongWords` 惩罚、再 `SyncCountTable`；绝不新增对 `dateLastReviewed` 的写 | `EssayFeedback`；适配方法搬入 Round，算法仍在 `Select` |
| AI 短文 / 15选10 / 20空 / 英译汉历史 | 各流程决定作答结果后调用原 `Select.InsertEssayLog`，JSON、字段与贡献词不变；`TestMode` 时入口直接跳过 | `EssayLogs.SaveEssayLog/SaveClozeLog/SaveCloze4Log/SaveTransLog`，由 `MiniReadingFlow` 调用 |
| `TestMode` | 主轮在 `Query.DataBase` 的 `BeginTransaction` 上操作；独立连接无法看到未提交写入；`Save*Log`/AI 反馈继续守卫；`finally` 回滚并释放 | `RoundRunner` + `RoundSettlement.RollbackTestTransaction` |

`Card`、`Parameters`、`Select` 的公式与阈值未动；`StudyLog` 同日 UPDATE 累加、`dateLastReviewed_bak` 判定与幂等 flush 均沿用。没有对真实 `inami.db` 做迁移、修复或测试写入。

## 6. 验证证据与边界

| 阶段 | 验证内容 | 结果 |
|------|----------|------|
| 弹窗实现（t3） | 临时隔离探针覆盖入口/回调一次性、关闭/超时/隐藏、浮层/预览、阅读与完形布局等 | 440 pass / 0 fail；独立布局 49 pass / 0 fail |
| 流程实现（t4） | 隔离反射/逻辑探针覆盖上下文边界、令牌、预取代际、打包结果解码与回写适配 | 49/49 pass |
| 集成（t5） | 审阅实际 diff；发现 `QuizFlow.PushWaitTransQuestion(..., LearningRound)` 仍调用无参 `ProcessToastNotificationQuestion()`，已改为传显式 round，避免读题/小测验回落到静态中止标志 | 修复后 VS Build Tools Release / Any CPU 构建 exit 0 |
| 独立验证（t6） | 只读审查 + 隔离副本/合成 DB/mock AI；弹窗、流程、焦点原生探针、diff 校验 | **PASS，无阻塞发现**：弹窗 212/212、流程 102/102、焦点 29/29、`git diff --check` exit 0 |
| 文档收口（t7/t8） | CLAUDE 当前规则、CHANGELOG #158、本交付报告；t7 记录的 65,497 B 仍被实际注入截断至 65,224 B，t8 进一步压缩重复表述并复核 | **64,980 B ≤ 65,000 B 上限**，UTF-8 无 BOM、630 处 CRLF、无孤立换行；SHA-256 `7ef847f69956af5ef56711144c3d47a09ccabbd51b93fcdaaaf321392fa9264e`；GitHub 一键更新章与 t7 基线逐字节一致（2,069 B），末尾编译登记完整；不改变二进制 |

**最终构建产物（验证对应版本）**

- 路径：`E:\ToastFish.v3.0\Source\ToastFish-main\bin\Release\ToastFish.exe`
- 大小：`27,840,512` 字节；修改时间：`2026-12-28 20:43:17 +08:00`
- SHA-256：`AAAE109840A535DB360036ABE80F98DCB3190F1011ABD3F63B168DAE11D581DB`
- 独立验证确认测试副本哈希与最终 Release 产物一致。

**运行目录未变**

- `E:\ToastFish.v3.0\ToastFish\ToastFish.exe`：`27,835,904` 字节，`2026-12-15 21:36:44 +08:00`，SHA-256 `7BDFA7163D3BFB4A282497B61EC7C688DF5D6C7F9BF82C863DF927EA3A8B7948`。仍是旧的已发布二进制；本次未覆盖。
- 版本号/安装器/发布物未改；`#158` 与 #157 一样标为「未发版」。

### 验证没有覆盖到的内容（须如实保留）

- 所有自动化验证在隔离目录/副本、临时合成数据库和 mock AI 下进行；没有启动真实的完整 WPF 托盘宿主跑一轮学习，也没有验证真实 Alt+Q/H 注册消息链、实际物理鼠标点击、真实键盘输入、IME 或真实桌面 Alt+Tab 竞争。
- 焦点修复的原生探针证明：外部 foreground 不被新显示/重申置顶夺走；`WS_EX_TOPMOST` 已设置且无永久 `WS_EX_NOACTIVATE`；显式激活后受保护聚焦仍可用。它不等价于最终人工鼠标/键盘验收。
- 真实 SQLite 落库/重载、学习统计、AI 刷新只在隔离合成库或代码等价性上验证；没有修改或调用真实 AI API，不能把隔离探针视为真实用户数据迁移测试。
- t6 的 `git diff --check` 仅有 LF/CRLF 提示（退出码 0）；仓库存在非本次任务的其他未提交改动，未清理或覆盖它们。

## 7. 推荐回归矩阵（部署确认后执行）

| 场景 | 必要观察 | 当前证据级别 |
|------|----------|--------------|
| 在浏览器/编辑器/设置窗前台时 ALT+Q 新弹窗 | foreground 仍属外部应用；弹窗置顶可见；随后 Alt+1~4 可作答 | 原生自动化探针通过；真实桌面人工待测 |
| 从 Word 问答切到 Quiz、出现 Message 浮层、预览 | 前一个 WinForms 弹窗仍可交接输入；overlay 不抢 `_current`；预览 3 秒消失且不改答案 | 隔离逻辑探针 + 原生焦点探针；人工视觉/鼠标待测 |
| Word/Quiz 等超时后 Alt+H、Alt+Q；手动隐藏/恢复 | 超时仅隐藏不结算；Alt+Q 恢复剩余时间；关闭后重复操作无回调 | 自动化生命周期探针通过；真实全局热键人工待测 |
| 拼写/英译汉文本框、Enter/Esc/Tab、划重点与 Alt 放大 | 文本可输入，Enter/Esc/Tab 不被永久禁活破坏，Alt 热键不误触按钮，提交结果只记一次 | 基础状态/原生焦点探针通过；完整键盘交互人工待测 |
| 短文信息页→内容页→测题→关闭；Alt+Q 中途触发 | 单个 ticket 跨阶段，不提前 -1；等待者释放；无锁死/重复回调 | 隔离探针通过；真实轮次人工待测 |
| 新词两段式 1/2/3/4；最后一个词按 3/4；一轮只出现一次 | 两次评分顺序、上方预览、最后预览补弹与 `MAX_ROUND_SHOWS=1` 行为不变 | 流程逻辑探针通过；完整人工轮次待测 |
| 测试模式完整一轮与早退 -1/-2 | 回滚、不写 StudyLog/EssayLog；早退不落正常结算；无重复回调 | 代码审查 + 隔离探针；建议在临时 DB/副本人工烟测 |
| 真实落库（仅临时副本，不碰运行 DB） | 完成后 Finished/Learning/Leftover 落库、Count 与 StudyLog 仅一次、仪表盘/Excel 可选收尾；非测试轮也没有重复 | 原算法未改 + 隔离验证；真实副本端到端待确认后执行 |

## 8. 剩余风险与部署建议

1. **尚未部署**：当前源码/构建产物就绪不等于运行目录已更新。必须先取得用户明确确认，才可停止程序、备份并替换运行目录二进制；不得借文档/重构任务默认发版。
2. **人工冒烟前保护数据**：优先使用隔离目录 + 合成/拷贝数据库，或在确认测试模式生效的临时环境。不要对真实 `inami.db` 跑新词、完成后落库或 AI 日志写入；不要调用真实 AI Key。
3. **建议验收顺序**：先外部应用前台焦点与进入/离开核验；再 Word/Quiz 超时、隐藏/恢复；再阅读/AI/完形/英译汉信息页与最小输入；此后在临时库做短轮 TestMode 与非测试副本（若获准）统计验证。始终保留旧运行 exe 与可恢复快照，任何数据异常先停止测试而非改真实库。
4. **回滚**：本次未改运行目录，因此目前无需回滚。未来获准部署后若发现回归，可停止程序并恢复已备份的旧 `ToastFish.exe`（本次记录的旧哈希见上）；数据库不应被未经确认地用测试快照回写，除非查明污染并获用户同意。
5. **维护注意**：不要重新给窗体赋托管 `TopMost`/`BringToFront` 或永久 `WS_EX_NOACTIVATE`；不要绕过 `PopupTicket` 再手写 finish；新流程保持每轮 `LearningRound` 显式传参、预取先检查 epoch/generation；不要为「统一」把 Word/Quiz 的超时改成关闭，或把早退改成自动落库；继续从 `View\Popup\*.cs`、`Round\*.cs` 目录通配编译，新增目录需登记 `.csproj`。

---

本报告只记录交付事实与待人工验收边界；未执行部署命令，未生成安装包，未提交 Git。
