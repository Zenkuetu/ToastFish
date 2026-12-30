# ToastFish 弹窗与学习流程层渐进重构设计（t2）

> 状态：设计基线，t2 产物。依据 t1 只读审计与现有源码（C# 7.3 / .NET Framework 4.7.2）。本文不是实现记录；t2 未改生产代码。
> 核心策略：保留外部静态入口与场景化布局，先从‘生命周期’和‘每轮上下文’切开，再做小步机械搬迁。不做通用像素布局引擎，不一次性重写学习算法或 AI 生成。

## 1. 范围、所有权与硬约束
- popup：只改 `Source/ToastFish-main/View/` 下弹窗代码；flow：只改 `Source/ToastFish-main/Model/` 下学习流程代码。architect：`ToastFish.csproj`、`View/ToastFish.xaml.cs`、`Model/PushControl/ToastBridge.cs` 等跨层接缝、整合与文档。两边不得互改对方范围，也不得改 csproj。
- 冻结：`Card.cs`/`Parameters.cs`（SM2 公式）、`Select.cs`（SQL/调度/PenalizeWrongWords/StudyLog 写入）、`StudyLogManager.cs`、`EssayGenerator.cs`/prompts、`WordFormMatcher.cs`。只调用，不改行为。`PushJpWords/PushGoinWords/PushCustomizeWords`、`SurpriseReviewManager`、`PassagePractice`、`WordFormMatcher` 不在第一阶段改造，保持其入口/事件/写库行为。
- 禁止 git commit、发 Release、部署运行目录、覆盖运行 exe；禁止运行真实 ALT+Q/真实学习库或真实 AI API。验证只用 Release 构建产物 + 无数据库/无网络的反射或纯函数探针；最终部署必须另等用户明确确认。
- 现有源码基线：`NotificationForm.cs` 约 5489 行，`PushWords.cs` 约 2878 行；`ToastFish.xaml.cs` 约 1632 行。所有公开/内部方法名、参数、常量、嵌套类型名与既有调用点先保持。

## 2. 目标文件地图

### 2.1 View：NotificationForm 保持 static partial 外形，按族拆文件
| 文件（均 `Source/ToastFish-main/View/`） | 归属 | 内容 / 边界 |
| --- | --- | --- |
| `NotificationForm.cs` | popup | 最终只留 `public static partial class NotificationForm` 兼容外层/说明；方法签名与常量不搬家期间对外不变。逐批把内容迁出直到成为薄壳。 |
| `Popup/PopupContracts.cs` | popup | 纯生命周期契约：`PopupRole {Primary,Overlay,Preview}`、`PopupOrder {BeforeClose,AfterClose}`、`PopupCompletion`、`PopupTicket`、`PopupOpenOptions` 小值对象；无控件布局代码。 |
| `Popup/PopupRuntime.cs` | popup | 仍是 `NotificationForm` 的 partial：现 static 字段 `_current/_isHidden/_overlayForms/_previewForms/_lastMsg*/PopupState/EssayPopupActive` 的唯一所有者；实现 `OpenPrimary/OpenOverlay/OpenPreview`, `CloseCurrent`, `CloseMessageOverlays`, `PlaceOverlay`, `RepositionOverlays`, `ToggleVisibility`, `ResumeCurrentPopup`, 消息去重。原调用语法不变。 |
| `Popup/PopupControls.cs` | popup | 机械搬出 `NoActivateForm`, `PopupForm`（缩放、A+、LogPopup、PlaceBottomRight），以及 `SpellSlots`, `MarkupRichTextBox`, `ClozeState`, `ClozeUi`。尽量原样复制，只把值行为收进 ticket；不做样式重写。 |
| `Popup/PopupLayout.cs` | popup | 跨族共享的测量/小工具（`MeasureH`, `HasCjk`, `SplitItems`, `PhraseRows`, `MeasurePhraseRows`, `ClampPhraseRows`, `CapH`, `RealRtbHeight`, `NewFixedLabel`, `SuppressSpaceEnterKeys`, 查词 helper）。只提供服务函数，不抽通用布局引擎。 |
| `Popup/DialogPopups.cs` | popup | `ShowMessage`, `ShowWithButtons`, `ShowWithButtonsAsync`(保持废弃), `ProgressPopup`, `ShowProgressPopup`, 消息去重数据仍归 Runtime。 |
| `Popup/WordPopups.cs` | popup | `ShowWordPopup`, `ShowWordPreviewPopup`, `ShowWordPreviewAbove`, `ShowWordPreviewCore`；预览的非阻断 overlay 规则留在这里，由 ticket 提供角色/登记。 |
| `Popup/QuizPopups.cs` | popup | `ShowQuizPopup`, `ShowSpellPopup`+SpellSession/filter/handle/FinishSpell, `ShowSurpriseQuizPopup`。 |
| `Popup/ReadingPopups.cs` | popup | `ShowReadingPopup` 与 AttachWordLookup/查词实现。 |
| `Popup/EssayPopups.cs` | popup | `ShowEssayPopup`, `ShowEssayInfoPage`, `ShowEssayContent`（含精读阶段/内嵌测验）、`ShowQuizInPanel`, `ShowQuizSummary`, `BuildChoiceAnswersJson`, `BuildWriteAnswersJson`。短文 Phase1/2 是一个 ticket 的连续阶段，不能变成两个互相等的回调。 |
| `Popup/ClozePopups.cs` | popup | `ShowClozePopup`, `ShowCloze4ChoicePopup`, `ShuffleCloze4Options`；共用 ClozeState/ClozeUi 但各自布局时序保留。 |
| `Popup/TransPassagePopup.cs` | popup | `ShowTransPassagePopup` 及整段翻译布局/后台评分 UI；`_transLastScore` 收进局部/每窗状态，不再跨窗静态（迁移时在行为保持批次之后单独验证）。 |
| `View/ToastFish.xaml.cs` | architect | 目标默认不改。保持 `PushWords.UIDispatcher/HotKeytObservable/IsLearningActive/RoundAbort/RequestAbortRound` 与 `NotificationForm.HasAnyLivePopup/ResumeCurrentPopup/EssayPopupActive` 名称；只有跨层签名确需机械更新时由 architect 做，仍禁止在热键 UI 回调内 Sleep。 |

拆分注意：同文件族用 `partial class NotificationForm` 才可直接共享 private static 成员；`PopupControls` 中独立类型保持顶层 internal。partial 的各部分必须在同一 namespace/assembly。`PopupLayout` 的 helper 也可仍是 NotificationForm partial 私有方法，避免跨类型改可见性造成无谓 diff。最终是否把 helper 设 internal 由 popup 自定，但不得改布局公式。

### 2.2 Model：PushWords 保持 partial 外形，Round 显式传上下文
| 文件（均 `Source/ToastFish-main/Model/PushControl/`） | 归属 | 内容 / 边界 |
| --- | --- | --- |
| `PushWords.cs` | flow | 兼容门面：`internal partial class PushWords`；保留 `HotKeytObservable`, `UIDispatcher`, `IsLearningActive`, `RoundAbort`, `RequestAbortRound`, `ABORT_SENTINEL`, `TestMode`, 公共入口 `RecitationSM2/Recitation/UnorderWord/PushMessage/...` 及子类依赖的静态方法。逐步只剩转调。 |
| `Round/RoundContracts.cs` | flow | 无 UI/无 DB 的契约与纯函数：答案常量、`RoundAbortToken`、`PackedQuizResult`、分数映射/展示用 status 计算等。 |
| `Round/LearningRound.cs` | flow | 每轮唯一实例的状态包（见 3.2）：列表、轮次计数、pending peek、flags、abort token、PrefetchCoordinator、testTx、开始时的 table snapshot；不持有 Form/不直接碰 WinForms Timer。 |
| `Round/RoundRunner.cs` | flow | `RecitationSM2` 的实例编排：新词、到期 Learning 补学、新词后预取门控、Reviewed、剩余 Learning、调用 PushCard/Quiz/Reading。保持原顺序、提前 return 与 finally 语义。 |
| `Round/RoundSettlement.cs` | flow | 只承载正常完成路径的收尾：FlushPendingWordPeek→写 Finished/Learning/Leftover→SyncCount→StudyLog flush→测验/阅读调用顺序保持由 Runner 调；把‘卡落库/统计 flush’与界面流程分开。 |
| `Round/PushCardFlow.cs` | flow | `pushCard` 两段式记忆、WordPeek，pending peek 的捕获/清空/flush、音频调用与 `ProcessToastNotificationRecitationSM2`；显式接收 `LearningRound`。 |
| `Round/QuizFlow.cs` | flow | `PushWaitAllQuestions`, `PushWait*Question`, `ProcessToastNotificationQuestion/Reading`, `AskContinueOrAbort`, Clone 等纯测验循环；不写 SM2。 |
| `Round/PrefetchCoordinator.cs` | flow | 把四个 prefetch 槽/错误/words/epoch/isCloze/isTrans 合为一个协调器；每轮一个。保持 lock 外 Wait、epoch 晚到丢弃、成功才清 pending、失败保留。 |
| `Round/EssayFeedback.cs` | flow | `ApplyEssaySM2Feedback`, `ApplyClozeSM2Feedback`, `CollectClozeAnswers`, `EssayGoodScore`：保持 fresh Select/Card、WordMatch 归因、TestMode guard、独立连接。 |
| `Round/EssayLogs.cs` | flow | `SaveEssayLog/SaveClozeLog/SaveCloze4Log/SaveTransLog`, `AskGenerateEssay`, `PrepareEssayWordPool` 或把 pool 放 PrefetchCoordinator；写 EssayLog 与待生成词池归这里，不放 RoundSettlement。 |
| 现有子类/旁路：`PushJpWords.cs`, `PushGoinWords.cs`, `PushCustomizeWords.cs`, `SurpriseReviewManager.cs`, `PassagePractice.cs`, `ToastBridge.cs` | flow/architect | 默认不改逻辑；Model 内 flow 可机械适配内部 helper 签名，但公共入口保持；ToastBridge 由 architect。旁路不并入 RoundRunner，不共享 RoundAbortToken（仍读静态 RoundAbort）。 |

### 2.3 csproj 登记协议（architect 独占）
- 旧式 csproj 是显式 `<Compile Include>`，无默认 glob。实施阶段由 architect 在 csproj 增加明确的 `View\Popup\*.cs`、`Model\PushControl\Round\*.cs` 条目（建议先一项精确目录通配，减少并发追加冲突；若构建环境对通配不可靠则列精确文件名）。popup/flow 不改 csproj。
- 在文件尚未登记前，新文件不参与编译；因此实施 owner 新建文件后应尽快通知 captain/architect 做‘登记+该批编译’，不能等到 t5 才第一次编译。登记属于机械接线，不改实现。t2 不提前改 csproj。
- 所有新文件保持 C# 7.3 可编译：不用 record/init/文件作用域 namespace/可空引用新语法；命名空间与现有相同：View 用 `ToastFish.View`，Model 用 `ToastFish.Model.PushControl`。

## 3. 关键接口与职责（示意签名）

### 3.1 PopupTicket / PopupCompletion：把一次性完成与关闭顺序统一
```csharp
internal enum PopupRole { Primary, Overlay, Preview }
internal enum PopupOrder { BeforeClose, AfterClose }

internal sealed class PopupCompletion {
    // 内部 atomic reserve + deliver；result 是原始 int，不解释 0/-1/-2/packed。
    public bool IsReserved { get; }
    public bool TryComplete(int result);   // 保留结果并仅首次调用 callback
}

internal sealed class PopupTicket {
    public long Id { get; }
    public Form Form { get; }
    public PopupRole Role { get; }
    public PopupState State { get; }       // 沿用现有字段供 ToggleVisibility/反射探针
    public bool TryComplete(int result);   // 仅完成；不关闭
    public bool CompleteThenClose(int result); // 等待型弹窗：先完成回调再关闭
    public bool CloseThenComplete(int result); // Word/Quiz 旧跟答器：原子预留，Close 后发回调
    public void Close();                   // 所有者取消/关闭；FormClosed 兜底只完成一次 -1
    public void ArmTimeout(int timeoutMs, Action<PopupTicket> onTimeout);
    public void HideWithoutCompleting();   // Word/Quiz 超时：停 Timer、Hide、宿主置 hidden
    public void MarkAnswered();            // 仅旧有 MarkAnswered 语义处调用
}
```
- 初始化：`PopupRuntime.CreateTicket(form, role, order, callback, interactive, zoomable?)` 建立 Completion/Timer 清理；在 `form.Show()` 之前挂唯一 FormClosed 管线并登记。迁移后的 Show* 不再手写 Timer/FormClosed 清理。ID 仅作诊断/所有权校验，不参与自动重排。
- `CompleteThenClose`：先原子预留并交付结果，再幂等 Close；callback 内同步调用 CloseCurrent/下一个 Show 不再触发 -1 或二次回调。`CloseThenComplete`：在一个原子操作里预留结果 → Close（FormClosed 看到已预留不覆盖）→ 最后交付，保留 Word/Quiz ‘先关窗再 raiseEvent’ 的时序（避免后台线程在本轮事件尚未消费时抢弹下一窗）。仅用于仍有该时序依赖的旧 Word/Quiz，不滥用。
- FormClosed 管线顺序：先取消自动 timeout/延时计时器 → 清 KeyFilter/订阅等家族资源 → `if (!completion.IsReserved) TryComplete(-1)` → 仅当 `ReferenceEquals(_current, this.Form)` 清 `_current`，且仅 Primary 清 `_isHidden`/EssayPopupActive → 移除 overlay/preview 登记 → Dispose。Broadcast 给等待者必须先于 Dispose；正常路径不得依赖 FormClosed 才发真结果。
- `PopupCompletion` 只管调用次数；错误的 callback 仍由原调用方法负责（每个 Show 内保留旧的捕获变量与 finish 逻辑改成委托给 ticket）。不吞异常、不改 callback 内业务。

### 3.2 PopupRuntime / PopupState：唯一宿主所有权
```csharp
internal static partial class NotificationForm {
    internal static PopupTicket OpenPrimary(Form form, Action<int> callback,
        PopupOrder order, bool interactive, bool closeExisting,
        bool suppressSpaceEnter, int timeoutMs);
    internal static PopupTicket OpenOverlay(Form form, PopupRole role, bool zoomable = false);
    internal static void CloseMessageOverlays(); // 仍跳过 Preview
    internal static void RepositionOverlays(Form host); // 仍仅 host == _current
    // 兼容现有 public/internal 表面：HasAnyLivePopup/ToggleVisibility/ResumeCurrentPopup/CloseCurrent
    // Current/Hidden 属性继续映射同一宿主，不新增第二套可写状态。
}
```
- `PopupState` 字段名/类型保留（Timer,TotalMs,StartedAt,PausedRemainingMs,Interactive,Answered）；新增行为由 Ticket 方法操作同一对象，不再额外存一套 bool/timeout。当前旧弹窗未迁移前仍直接操作这些字段；已迁移弹窗统一走 ticket，不得同一窗体双登记。
- `ToggleVisibility` 保持 #155：隐藏时算 remaining≥1000，恢复时 TotalMs=PausedRemainingMs 且 Interval=剩余时间。到点自动隐藏的 Word/Quiz 仍按旧行为只隐藏并停 Timer（不借机更改成重置剩余/重新计时）。无 Timer 的弹窗（0 无时限、WithButtons 常驻）也可 Hide/Show，Timer 判空。
- overlay/preview：Message overlay 不接管 `_current`；普通 Message/新交互开场只清 `_overlayForms` 中非 `_previewForms` 项；Preview 只登记 overlay/preview，关闭不碰宿主 `_isHidden`；ShowProgress 只 overlay 且保留同步 Invoke 创建（仅更新路径，不搬到学习路径）。`PopupRole` 三种角色即所有权；考虑把 `_previewForms` 改为 role 判断时须保留测试语义，可先用现有集合加 role。
- `CloseExisting` 参数记录各 Show 旧前置动作：Word/Quiz/Message(非overlay)/WithButtons/Reading/Essay/Preview(非Above) 是 close existing；Cloze15/Cloze4 现实现不主动关 _current（依赖上一窗已关），ShownAsync等保持；不借机添加新的强制关闭。新交互开场是否 CloseMessageOverlays 亦保留各族现行为。
- 异步开场代际令牌（额外防串窗，单独小批）：`long issue = PopupRuntime.NextPrimaryIssue();` 在公共 Show* 的调用线程/进入 dispatcher 前取得；BeginInvoke 真正执行时若已被更新的 primary issue 取代，则只完成 -1 并返回，不再动 `_current`。先只对会 BeginInvoke 的 primary 使用；Message overlay/preview/progress 不增加/比较该令牌。此步必须单独立探针，不与机械搬迁混在一起。

### 3.3 超时与场景化行为映射（不得统一成一种结果）
| 族 | 到点动作（保持） | 完成值 / 清理 |
| --- | --- | --- |
| Word, Quiz | `HideWithoutCompleting()`：停 Timer、Hide、宿主 hidden；不回调、不 Dispose、不取消 observer/TCS | 之后 Alt+Q 恢复或 Alt+H 切换；答案由全局热键与 AwaitAnswer 处理 |
| Reading | timeoutMs>0 才 ArmTimer；到点 complete(-1)+Close | 默认 0 不建 Timer |
| Surprise | 60s：complete(-1)+Close；owner 后台 ProcessTimeout→Again+预览 | 与答对/点击通道竞争由 completion 一次性决定 |
| Cloze15 / Cloze4 | 到点：从 st.FilledCount/CountCorrect 计算 packed；(可选)写 answers JSON；complete(packed)+Close | 默认0无时限；第二次提交/超时都先预留结果；关闭后在途 Timer 不得二次触发（Dispose/Stop） |
| TransPassage | timeoutMs>0 到点 complete(-1)+Close；默认0 | 未评分关窗 FormClosed -1；已评分 Close 采用 (1<<16)|(score>=6?1:0)；答题 JSON 只在提交时写 |
| Essay Phase1/2 | Phase1 进 Phase2 不发回调；Phase2 到点先 answersSink(packed snapshot) 再 complete(packed)→Close；默认0 | 被关兜底 -1；旧阶段 Timer/sub 随 Close 释放，不误杀新阶段 |
| Message | 自己的 autoDismiss Timer 到点只 Close（无业务回调） | 不标 Answered；浮层/primary 的角色不同 |
| Preview | Timer 到点 Close；无回调 | Above 不算 primary；非 Above 是 primary |
| WithButtons | timeout<=0 无 Timer 常驻；>0 到点 TCS(-1)+Close | 热键1..4 选择；FormClosed TrySetResult(-1) 幂等，不使用 int callback 语义 |
| Progress | 无超时；Close 幂等移除 overlay | 永不接管理 current |

Word/Quiz、Reading/Cloze/Essay/Trans 等场景内部布局、字体、按钮文案、MeasureText 预量、Shown arranged、ResetZoomForLayout 调用点、`del/normal feedback delay` 原样留在族文件；`ArmTimer` 只替换计时器生命周期，不替场景算法。

### 3.4 Zoom 生命周期
- `PopupForm` 机械原样搬入 `PopupControls.cs`：ctor 创建 80ms zoom Timer、A+总开关、`ZoomEnabled` static；Disposed 时停/Dispose per-form timer。ticket 清理不额外重复 Stop 别的窗体。
- 保持基准捕获和 `ResetZoomForLayout()` 在阅读→测验/精读切换、clear panel、准备新 controls 前调用；overlays `Zoomable=false` 且不参与宿主重排；RepositionOverlays 只在宿主当前且对象仍是 _current。
- 本阶段不重写缩放算法，不改 `ZoomScale/ZoomHoldMs/ZoomPollMs`、不改程序 DPI manifest；只由探针确认隐藏恢复/窗关闭后 Timer 释放，不把 zoom timer 混入超时 PopupState.Timer。

### 3.5 LearningRound / 答案与取消 / 预取
```csharp
internal sealed class RoundAbortToken {
    public bool IsAborted { get; }
    public void Request();
}
internal static class AnswerSignals {
    public const int Abort = -2;
    public const int StrandedQuizSkip = -1;
    public const int Replay = 0;
    public static double ScoreOfRating(int rating); // 1..4 -> Again..Easy; 其它 -1
}
internal static class PackedQuizResult {
    public static int Pack(int attempted, int correct);
    public static bool TryDecode(int raw, out int attempted, out int correct); // raw<0 -> false,0,0
}
internal sealed class LearningRound {
    public string TableName;                    // 轮初快照，归因/校验用
    public WordType WordType;
    public List<Card> NewCards;                 // 会 RemoveAt
    public List<Card> NewCardSnapshot;          // 必须在移除前拷贝，供 PrepareEssayWordPool
    public List<Card> ReviewedCards;
    public List<Card> LearningCards;
    public List<Card> FinishedCards;
    public List<Card> LeftoverCards;
    public Dictionary<int,int> RoundShows;      // TryEnterRoundShow
    public RoundAbortToken Abort;
    public PrefetchCoordinator Prefetch;
    public PendingPeekState PendingPeek;        // flag/text/rect 三轮一组，随轮结束清空
    public bool EssayGateSkipped;
    public bool EssayConfirmedThisRound;
    public SQLiteTransaction TestTransaction;   // 仅 !TestMode 时为 null；rollback/dispose 在 Runner finally
    public bool IsTestMode;
}
```
- 入口 `RecitationSM2(object wordtype)` 签名不变。开始时创建 `round`，设置兼容静态 `IsLearningActive=true/RoundAbort=false`、Reset 预取等；终身逻辑都读写 `round` 字段。`PushWords.IsLearningActive/RoundAbort` 仍是 xaml/子类可见的兼容字段：`RequestAbortRound()` 同时置静态 `RoundAbort=true` 和当前 round.Abort.Request()；主流程内部检查 `round.Abort.IsAborted` 而不是共享静态，防止自愈强启新轮把旧线程的取消清掉。新轮 Begin 时只清静态标志与新 token，不复活旧 token。
- `AwaitAnswer(tcs, stranded, round?)` 保留旧重载给子类；RecitationSM2/pushCard/quiz 用 round 显式重载。轮询语义不变：60ms Wait；完成返回 TCS；round.Abort→-2；seenPopup 后 HasAnyLivePopup 变 false→stranded。0 仍是重播/stranded，-1 仍是跳过；不能把取消混入业务值。后台线程等待，不新增 UI Sleep。
- 主路径 `score==-2` 静默收尾、`-1` 仍只对 pushCard 卡题错误弹提示并提前返回；旧 `Recitation/Unorder*` 的 -2 规则保持。Packed 解析统一走 `TryDecode`（-1→0/0），写日志/反馈不得直接移位。
- `PrefetchCoordinator` 每轮持有四类槽（essay/cloze15/cloze4/trans）及 `_epoch`：`NextEpoch()/Reset()` 换新 epoch；Task 启动前捕获 epoch；发布结果、写 Error、ClearPendingEssayWords 前在锁内/外按原规则校验 `IsCurrent(epoch)`，过期静默丢；成功清 pending，失败/中断保留；等待在 lock 外（#23），等待时 UI 状态读取原字段改为该 round 槽。后台 Task 完成只尝试写回旧 epoch 槽，不可碰新轮。
- `PendingPeekState` 从 static 移到 round。pushCard 接收 round；`FlushPendingWordPeek(round)` 在收尾调用一次，3/4 的下一张展示/轮末补弹规则不变；预览展示数据仍走原 `NotificationForm.ShowWordPreviewAbove`。

### 3.6 收尾与结果回写边界
- `RoundRunner` 正常路径保持原序列（不可调换）：A 新词→到期 Learning 补学；B 新词阶段后 PrepareEssayWordPool/选题型/后台预取；C Reviewed→补学到期；D 剩余 Learning；随后调用 `RoundSettlement`：`FlushPendingWordPeek` → `updateCardDateBase(Finished)` → `updateCardDateBase(Learning)` → `Leftover>0` 时 `updateCardDateBase(Leftover)` → `SyncCountTable` → first FlushPendingStudyLog（仅非 TestMode）→ 排序已 Finished、排除 Easy 的 RandomList→`PushWaitAllQuestions`（不改 SM2）→`PushMiniReading`（结束后二次 FlushPendingStudyLog）→结束提示→Task.Run(RefreshDashboard)→AUTO_LOG 导出。
- `LearningRound.Abort`/早退：保持既有 `-2` 提前 return 不调用正常 settle 的行为，不借重构‘修复’成自动落库；如需修复必须另立需求与回归。finally 永远 Rollback/Dispose 本轮 testTx 并 IsLearningActive=false。
- 回写分工：`RoundSettlement` 只负责普通词卡/Count/StudyLog；`pushCard` 保留第一段 1/2 立即 `card.updateCard`（第二段 -2 仍留第一分）、调用方对返回值再 updateCard；Essay/Cloze 反馈继续在 `PushMiniReading` 完成后由 `EssayFeedback` 用 fresh `Select().SelectWordList()`+fresh Card 独立连接写回，不塞入 RoundSettlement，也不重算旧快照。Trans 无 SM2 反馈。
- 日志/词池：`EssayLogs` 保持 SaveEssay done 后总存、SaveCloze/SaveCloze4 仅 attempted>0、SaveTrans done 后总存、TestMode early return；`InsertEssayLog`(PassagePractice) 及旁路行为不动。`answersSink` 只在 finish 路径写；FormClosed -1 不伪造 JSON。StudyLog/PostLearnApply/PenalizeWrongWords 公式与幂等语义全部留在原 Select/StudyLogManager。
- 边界可选增强（不在本次必做）：定义 `ICardStore` 包装这些调用便于注入观测。只有不改变 SQL、事务连接、调用次序和挖错归因时才引入；否则先保留静态调用，以 `LearningRound`+`RoundSettlement` 的方法边界足够。

## 4. 兼容策略
1. 不重命名现有 public/internal 入口、常量、嵌套 PopupState；新增类型全 internal，不给外部加 API。`NotificationForm`/`PushWords` 保持 partial，原文件物理拆分对调用方透明（反射类型名相同）。
2. 不改变线程模型：所有镜头仍通过 `PushWords.UIDispatcher.BeginInvoke` 回 UI；dispatcher null 的同步 callback(-1) 保留；ShowMessage 去重仍早于 dispatch；ShowProgressPopup 的 Invoke 保留但仅更新。不放宽 UI 线程禁 Sleep。
3. 不改文案、字号、窗口宽高/边距/量高公式/排序/延迟毫秒；不把 ShowMessage 变 overlay-only 或把 Word/Quiz 超时改成关闭。现有回调顺序按族区分：等待型先完成再 Close；旧 Word/Quiz 先预留→Close→发全局事件（唤醒后台继续），不要图统一反过来。
4. `Button.Tag`、`Form.Tag`、`PopupState` 字段、`_current` 可见性、`HasAnyLivePopup`、`EssayPopupActive` 供探针/调用方仍有效；迁移后不再手写一份平行的 Timer/hidden。旧未迁移代码在过渡期可继续用 raw field，但同一 Form 不混用。
5. Model 对外静态入口/继承关系不动；子类 `new Recitation` 的隐藏不是虚分派，不尝试改继承层级。随机测试、Surprise、PassagePractice 的静态预期/写边界保留；不借机修 TestMode guard、Trans 静态分数或 Essay 内嵌延时 Timer 未取消等审计观察，另立任务。

## 5. 迁移顺序、验证与回滚点
每个批次是一个可独立回滚的源级小步；不改 git 历史。开始每批前保留该批文件 diff/patch 作为反向回滚依据（或手工记录改动文件），验证失败只撤销当前批，不回滚已验证的上一批。不得用运行开关长期保留双实现。

### 5.1 popup 批次（owner: popup；登记/构建配合：architect）
| 批 | 内容 | 验证（不跑真实学习） | 回滚点 |
| P0 | 基线：记录现有方法/常量/探针结果；仅新增空壳契约文件不接入（可与 P1 合并） | Release 编译 exit0（登记后）；基线探针可重跑 | 删新文件/csproj 条目 |
| P1 | 纯机械搬迁：PopupControls/Layout/各族文件从 NotificationForm.cs 原样移出，类型改 partial；不改行为、不改签名、不改 csproj 以外逻辑 | 编译；diff 审查仅移动/命名空间；旧 #140/#155 探针结果一致 | 反向 patch 当前批，恢复单文件 |
| P2 | 新增 PopupCompletion/Ticket/Runtime 核心，先迁 `ShowReadingPopup`（已 BeforeClose）到 ticket；保持 timeout0 无 Timer/Shown 重排 | 编译；Reading：点按钮恰一次0、ESC/ShowMessage不关、被外部Close恰一次-1、重复关不二次、实例 Dispose；无 callback leak | 回到 Reading 原 finished/Timer 代码；保留 P1 拆分 |
| P3 | 迁 Cloze15/Cloze4 → Surprise → Trans（各自同一小批或拆两批）；用 ticket 托管回调/timer，仍保留各自 snapshot 时机、Esc/超时/第二次提交规则；Trans `_transLastScore` 如需局部化单列小步 | 探针：最终提交/超时/外部关闭恰一次、packed 正确、-1 不会65535、弹窗被 ShowMessage 不关、Surprise 回调一次；无 API/网络/DB | 每族按 patch 回滚，旧手动清理恢复 |
| P4 | 迁 Dialog 族：Message/Preview 的 overlay/primary role、WithButtons TCS、Progress 只 overlay；随后 Essay Phase1+Phase2 用一个 ticket（阶段切换不触发结果） | Message 不关 Interactive；Preview Above 保留、不重置 hidden；WithButtons timeout0 常驻/热键选择/关窗 -1；Essay 关闭回 -1、全对 packed 非 65535、answers JSON 不丢 | 按族回滚；Essay 回旧 finished 两阶段代码 |
| P5 | 迁 Spell 与最后 Word/Quiz（AfterClose + MarkAnswered）；所有 Show* 不再手写并行生命周期；清理 runtime 中不再用字段/旧分支 | 全套反射 UI 探针：回调次数/值/顺序、回答后立即关闭且无重复事件、隐藏恢复剩余、键盘过滤、zoom timer Dispose；#140/#155 表逐条 | 旧 Word/Quiz 代码保留补丁可直接恢复；新类型最小用不到可保留 |
| P6（可选、独立） | 对会 BeginInvoke 的 primary 加 issue 令牌防旧开场关新窗；`_transLastScore` 局部化；统一一下 `EssayPopupActive` 是否由 ticket role 派生 | 交错快速两次 Show/关闭→最旧请求不关最新窗；Trans 同分串窗不再；未发 UI 行为退化 | 单独 revert P6，P1-P5 独立可用 |

### 5.2 flow 批次（owner: flow）
| 批 | 内容 | 验证 | 回滚点 |
| F0 | 基线纯函数/现有探针；编译基线 | 编译 exit0；记录当前方法清单/静态字段消费点 | 无源变 |
| F1 | 机械 partial 拆分：把 PushWords.cs 的各族移到 Round/PushCardFlow 等仍是 partial PushWords 的文件；先不改签名/逻辑 | 编译；diff 纯移动；子类编译通过 | 反 patch 恢复单文件 |
| F2 | 纯契约：AnswerSignals/PackedQuizResult/ScoreOfRating/RoundAbortToken 引大布尔字面量与位运算替换为 helper；不改返回值 | 纯函数探针：1..4→Again..Easy/其它-1；-2/-1/0/packed；Token 独立请求/不复活；Release 编译 | 仅 revert F2 |
| F3 | 引入 LearningRound；把 peek(3字段)、gate flags、roundShows/Leftover/列表归入；`PrefetchCoordinator` 替代四套静态槽 + epoch；先让 Runner 持有 round，方法仍可静态转调 | 纯状态/并发探针：旧 round 迟到发布不污染新 epoch；成功清 pending规则；peek 捕获/清空/末卡 flush；无 DB 写入测试 | revert F3 回静态字段（保留 F2） |
| F4 | `RoundRunner.Run(round)` 抽 RecitationSM2 三阶段；`RoundSettlement` 抽正常收尾；`PushCardFlow`/`QuizFlow` 显式带 round；Abort 检查用 round.Abort；保留静态兼容字段由 facade 同步 | 编译；流程状态机/mock 端口（若未上接口则用反射/委托测重要纯段）；静态 globals 语义 review；不真实 ALT+Q；与基线调用顺序 diff | revert F4 回 RecitationSM2 内联；P3/F3 可留 |
| F5 | 拆 EssayFeedback/EssayLogs；清掉已迁静态 prefetch/peek/flag；给 RoundSettlement 增加顺序文档/可选观测事件（默认无副作用） | 编译；分数公式/归因（WordMatch）纯测；TestMode guard/独立连接静态审查；所有 old 字段引用清零（grep） | revert F5 只回最后一批 |

### 5.3 架构整合与独立验证（t5/t6，非本任务）
- architect t5：csproj 登记、接线必要更新（目标零 xaml.cs 改动）、构建故障仅做机械修复；审阅 popup/flow 边界无越界；确认运行目录 exe 未覆盖、无 commit。
- reviewer t6：独立审查 diff；跑纯函数/反射 UI 探针及 Release 编译。建议覆盖：(a) 每个交互窗正常/超时/外部关：callback 恰一次且值正确、FormClosed 后 Timer 释放、后续 ShowMessage 不顶掉；(b) 旧 Word/Quiz 隐藏不取消+事件时序；(c) two-stage 1/2/-2/pending peek/最后卡；(d) RoundShows 三路/Leftover落库、early return 现状；(e) StudyLog/TestMode/idempotent、EssayLog guard；(f) zoom/隐藏恢复；(g) stale prefetch/token。没有真实 DB/API 的验证证据不得声称端到端正确。
- 完成实施后的最终测试/部署仍以用户明确确认为准；本设计不授权 commit/Release/deploy。

## 6. 两步最小落地建议（若实施资源有限）
1. 先做‘无行为变化的文件拆分’（P1/F1）+ csproj 登记，让 reviewer 可读、后续 diff 聚焦。
2. 再做两个最高价值横切小步：popup 的 PopupTicket 先覆盖 Reading/Cloze/Surprise/Trans 这些已有等待者；flow 的 LearningRound+PrefetchCoordinator+显式 token 先覆盖主 RecitationSM2。Word/Quiz、Essay 巨函数、子类与静态值域留到后面批次，不追求一次性推倒。
