using System;
using System.Collections.Generic;
using System.Threading;
using ToastFish.Model.SM2plus;
using ToastFish.Model.SqliteControl;
using ToastFish.View;

namespace ToastFish.Model.PushControl
{
    /// <summary>
    /// 惊喜复习管理器 —— 通过全局输入钩子监控用户操作，
    /// 每次键盘按键或鼠标点击时以极低概率弹出复习弹窗
    /// </summary>
    public static class SurpriseReviewManager
    {
        // ============ 可调配置 ============

        /// <summary>
        /// 每次输入事件的触发概率（0.005 = 0.5%）
        /// 按平均每秒 5 键计算，约每 40 秒触发一次
        /// </summary>
        private const double SURPRISE_PROBABILITY = 0.005;      // 0.5%

        /// <summary>弹窗超时（毫秒）</summary>
        public const int SURPRISE_TIMEOUT_MS = 60000;            // 1 分钟

        // ============ 状态 ============
        private static readonly Random _rng = new SafeRandom();
        private static readonly object _rngLock = new object();
        private static volatile bool _surpriseInProgress;
        private static IDisposable _currentSubscription;

        /// <summary>是否有惊喜弹窗正在显示（供外部互斥检查）</summary>
        public static bool IsSurpriseInProgress
        {
            get { return _surpriseInProgress; }
        }

        // ============ 启动 / 停止 ============

        /// <summary>
        /// 安装全局输入钩子并开始监控。应在程序初始化时调用一次。
        /// </summary>
        public static void Start()
        {
            InputMonitor.OnInputEvent += OnUserInput;
            InputMonitor.Start();
            GamepadMonitor.OnInputEvent += OnUserInput;
            GamepadMonitor.Start();
            System.Diagnostics.Debug.WriteLine(
                "SurpriseReview: 已启动 概率={0:F2}% (键盘/鼠标 + 手柄)",
                SURPRISE_PROBABILITY * 100);
        }

        /// <summary>
        /// 停止监控并关闭活跃弹窗。应在程序退出时调用。
        /// </summary>
        public static void Stop()
        {
            InputMonitor.OnInputEvent -= OnUserInput;
            InputMonitor.Stop();
            GamepadMonitor.OnInputEvent -= OnUserInput;
            GamepadMonitor.Stop();
            NotificationForm.CloseCurrent();
            System.Diagnostics.Debug.WriteLine("SurpriseReview: 已停止");
        }

        // ============ 输入事件回调（钩子线程，必须极快返回） ============

        private static void OnUserInput()
        {
            // 1. 学习会话互斥
            if (PushWords.IsLearningActive)
                return;

            // 1b. #148：屏幕上还有正在等用户输入的弹窗（短文练习 / 阅读 / 英译汉 / 跨书确认…）时不弹惊喜复习。
            // 惊喜弹窗会 _current?.Close()，把用户正在写译文的窗直接收掉 —— 表现就是「这次没有作答」。
            if (NotificationForm.HasAnyLivePopup)
                return;

            // 2. 防重入
            if (_surpriseInProgress)
                return;

            // 3. 概率 roll（_rng 非线程安全，钩子线程 + 手柄定时器线程并发访问）
            double roll;
            lock (_rngLock) { roll = _rng.NextDouble(); }
            if (roll >= SURPRISE_PROBABILITY)
                return;

            // 4. 从抽中这一刻就占住与同步/学习共用的写入门；后台生成、弹窗待答、回写全部在门内。
            // 外部输入回调必须新建作用域：模态消息泵也是同一 UI 线程，旧线程静态深度会错误重入。
            Model.Sync.LearningRecordSync.ExclusiveOperationToken operation = Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null)
                return;
            _surpriseInProgress = true;

            System.Diagnostics.Debug.WriteLine("SurpriseReview: 触发！");

            // 5. 切到 UI 线程执行；只移交这次取得的令牌，不在此处释放开门。
            var dispatcher = PushWords.UIDispatcher;
            if (dispatcher == null)
            {
                _surpriseInProgress = false;
                Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
                return;
            }
            bool reserved = false;
            try
            {
                Model.Sync.LearningRecordSync.SuspendOwnedOperation(operation);
                reserved = true;
                dispatcher.BeginInvoke(new Action(() => ExecuteSurpriseReview(operation)));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("SurpriseReview: 移交预约失败: " + ex);
                _surpriseInProgress = false;
                try
                {
                    if (reserved) Model.Sync.LearningRecordSync.AbandonSuspendedOperation(operation);
                    else Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
                }
                catch (Exception releaseEx) { System.Diagnostics.Debug.WriteLine("SurpriseReview: 取消失败预约异常: " + releaseEx); }
            }
        }

        // ============ 核心：执行惊喜复习（UI 线程） ============

        private static void ExecuteSurpriseReview(Model.Sync.LearningRecordSync.ExclusiveOperationToken operation)
        {
            // 触发器已挂起预约；到这里明确接管同一个令牌。接管失败属于所有权异常，不能吞。
            Model.Sync.LearningRecordSync.AdoptOwnedOperation(operation);
            bool ownsToken = true;
            bool handedOff = false;
            bool awaitingAnswer = false;
            Select select = null;
            try
            {
                // #148：UI 线程再判一次（钩子线程到这里的这段时间里可能刚弹出一张交互弹窗）
                if (PushWords.IsLearningActive || NotificationForm.HasAnyLivePopup)
                {
                    _surpriseInProgress = false;
                    return;
                }

                // 1. 打开数据库，加载词库
                select = new Select();
                select.SelectWordList();

                // 2. 加权随机选 1 张已复习卡片
                select.GetOverdueReviewedCardList(1, out List<Card> cards);
                if (cards.Count == 0)
                {
                    System.Diagnostics.Debug.WriteLine("SurpriseReview: 无已学卡片，跳过");
                    _surpriseInProgress = false;
                    return;
                }
                Card card = cards[0];

                // 3. 获取 2 个干扰词（优先同词性已学词 → 已学词 → 全库，排除目标词自身）
                // #107（3.4.4）：排除与目标词同义干扰词，否则两个选项都对
                List<Word> distractors = select.GetRandomReviewableWords(
                    2, card.word.wordRank, card.word.pos, card.word.tranCN);
                if (distractors.Count < 2)
                {
                    System.Diagnostics.Debug.WriteLine("SurpriseReview: 干扰词不足，跳过");
                    _surpriseInProgress = false;
                    return;
                }

                // 4. 随机选择题型
                bool wordToDef = _rng.Next(2) == 0;
                string question;
                string[] choices = new string[3];
                int correctIdx = _rng.Next(3);

                if (wordToDef)
                {
                    question = card.word.headWord;
                    choices[correctIdx] = card.word.tranCN;
                    int d = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        if (i == correctIdx) continue;
                        choices[i] = distractors[d].tranCN;
                        d++;
                    }
                }
                else
                {
                    question = card.word.tranCN;
                    choices[correctIdx] = card.word.headWord;
                    int d = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        if (i == correctIdx) continue;
                        choices[i] = distractors[d].headWord;
                        d++;
                    }
                }

                // 5. 选项前缀
                string[] prefixes = { "A", "B", "C" };
                string[] displayChoices = new string[3];
                for (int i = 0; i < 3; i++)
                    displayChoices[i] = prefixes[i] + ". " + choices[i];

                // 6. HotKey 订阅
                int capturedCorrectIdx = correctIdx;
                Card capturedCard = card;
                Select capturedSelect = select;
                bool answerHandled = false;
                object lockObj = new object();

                _currentSubscription = PushWords.HotKeytObservable.Subscribe(events =>
                {
                    // #161：全屏门卫可能尚未真正显示弹窗（或 Alt+H 已收起）。玩家在游戏里的按键
                    // 绝不能被记成惊喜题答案、写回 SM2；只有当前这道题真可见才允许作答。
                    if (!NotificationForm.IsCurrentPopupVisibleForInput) return;
                    int ansIdx = -1;
                    switch (events)
                    {
                        case "1": ansIdx = 0; break;
                        case "2": ansIdx = 1; break;
                        case "3": ansIdx = 2; break;
                        default: return;  // "4" / "S" 不参与惊喜答题
                    }

                    lock (lockObj)
                    {
                        if (answerHandled) return;
                        answerHandled = true;
                    }

                    try { _currentSubscription?.Dispose(); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine("SurpriseReview: 释放热键订阅异常: " + ex); }
                    _currentSubscription = null;
                    try { NotificationForm.CloseCurrent(); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine("SurpriseReview: 关闭惊喜弹窗异常: " + ex); }

                    handedOff = QueueAnswerWithToken(capturedCard, capturedSelect, ansIdx, capturedCorrectIdx, operation);
                    ownsToken = false;
                });

                // 7. 显示弹窗。显示成功后令牌仍由本作用域持有，等回调或超时经 QueueAnswer 移交。
                string title = wordToDef ? "惊喜复习 · 选释义" : "惊喜复习 · 选单词";
                NotificationForm.ShowSurpriseQuizPopup(
                    title, question, displayChoices,
                    answerIdx =>
                    {
                        lock (lockObj)
                        {
                            if (answerHandled) return;
                            answerHandled = true;
                        }

                        try { _currentSubscription?.Dispose(); }
                        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("SurpriseReview: 释放热键订阅异常: " + ex); }
                        _currentSubscription = null;

                        handedOff = QueueAnswerWithToken(capturedCard, capturedSelect, answerIdx, capturedCorrectIdx, operation);
                        ownsToken = false;
                    },
                    SURPRISE_TIMEOUT_MS);
                awaitingAnswer = true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("SurpriseReview: ExecuteSurpriseReview 异常: " + ex.Message);
                _surpriseInProgress = false;
                try { _currentSubscription?.Dispose(); } catch { }
                _currentSubscription = null;
            }
            finally
            {
                // 只有仍持有本次令牌且既未交给 worker、也尚未进入待作答状态时，才由本层清理。
                if (ownsToken && !handedOff && !awaitingAnswer)
                {
                    try { select?.Dispose(); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine("SurpriseReview: 释放 Select 异常: " + ex); }
                    _surpriseInProgress = false;
                    Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
                }
            }
        }

        // 门令牌从 UI 线程移交给唯一的答题/超时工作项；worker 在入口接管一次，并在同一层的 finally 释放。
        private static bool QueueAnswerWithToken(Card card, Select select, int answerIdx, int correctIdx, Model.Sync.LearningRecordSync.ExclusiveOperationToken operation)
        {
            // 契约：调用方持有已接管的唯一令牌；不能挂起时直接抛出，不假装已入队。
            Model.Sync.LearningRecordSync.RequireExclusiveOperationOwned(operation);
            Model.Sync.LearningRecordSync.SuspendOwnedOperation(operation);
            try
            {
                ThreadPool.QueueUserWorkItem(_ => RunOwnedAnswer(card, select, answerIdx, correctIdx, operation));
                return true;
            }
            catch (Exception ex)
            {
                // 工作项未入队：同一 UI 线程收回刚刚挂起的预约，再按原契约清理；接管/释放错误不吞。
                System.Diagnostics.Debug.WriteLine("SurpriseReview: QueueAnswer 异常: " + ex);
                Model.Sync.LearningRecordSync.AdoptOwnedOperation(operation);
                try
                {
                    try { select.Dispose(); } catch (Exception disposeEx) { System.Diagnostics.Debug.WriteLine("SurpriseReview: 释放 Select 异常: " + disposeEx); }
                    _surpriseInProgress = false;
                }
                finally
                {
                    Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
                }
                return false;
            }
        }

        // 兼容既有隔离测试的反射入口；生产回调全部传入 ExecuteSurpriseReview 捕获的同一个令牌。
        private static bool QueueAnswer(Card card, Select select, int answerIdx, int correctIdx)
        {
            var operation = Model.Sync.LearningRecordSync.OwnedExclusiveOperationTokenForCurrentThread();
            return QueueAnswerWithToken(card, select, answerIdx, correctIdx, operation);
        }

        // 唯一的答题/超时 worker：入口 Adopt 与 finally Exit 成对；业务异常只记日志，所有权异常不在吞错范围。
        private static void RunOwnedAnswer(Card card, Select select, int answerIdx, int correctIdx, Model.Sync.LearningRecordSync.ExclusiveOperationToken operation)
        {
            Model.Sync.LearningRecordSync.AdoptOwnedOperation(operation);
            try
            {
                if (answerIdx >= 0 && answerIdx <= 2)
                    ProcessAnswer(card, select, answerIdx, correctIdx);
                else
                    ProcessTimeout(card, select);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("SurpriseReview: 答题处理异常: " + ex);
            }
            finally
            {
                try { select.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine("SurpriseReview: 释放 Select 异常: " + ex); }
                _surpriseInProgress = false;
                Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
            }
        }

        // ============ 答案处理（线程池线程） ============

        // 调用约定：仅在队列 worker 已接管并持有唯一令牌时调用；此处不再接管/释放。
        private static void ProcessAnswer(Card card, Select select, int userChoice, int correctIdx)
        {
            bool correct = (userChoice == correctIdx);
            double score = correct ? Parameters.Good : Parameters.Again;

            System.Diagnostics.Debug.WriteLine("SurpriseReview: 用户选择={0} 正确={1} → score={2}",
                userChoice, correctIdx, score);

            card.updateCard(score);
            select.updateCardDateBase(new List<Card> { card });

            if (!correct)
                ShowFailedWordPreview(card.word);
        }

        private static void ProcessTimeout(Card card, Select select)
        {
            System.Diagnostics.Debug.WriteLine("SurpriseReview: 超时 → 视为 Again");
            card.updateCard(Parameters.Again);
            select.updateCardDateBase(new List<Card> { card });
            ShowFailedWordPreview(card.word);
        }

        /// <summary>
        /// 答错时弹出 3 秒单词预览弹窗 —— 与学习弹窗同布局，无互动按钮
        /// </summary>
        private static void ShowFailedWordPreview(Word w)
        {
            try
            {
                string phonemeStr = PushWords.PhonemeOf(w);   // #125：口音只认这一个入口
                string phoneme = string.IsNullOrEmpty(phonemeStr) ? "" : "  /" + phonemeStr + "/";
                string posTran = string.IsNullOrEmpty(w.pos) ? w.tranCN : w.pos + " " + w.tranCN;
                string sentence = (w.sentence != null && w.sentence.Length < 50) ? w.sentence : "";
                string sentenceCN = (w.sentence != null && w.sentence.Length < 50) ? w.sentenceCN : "";
                string phrase = (w.phrase != null) ? w.phrase : "";
                string phraseCN = (w.phraseCN != null) ? w.phraseCN : "";

                string displayText = w.headWord + "‖" + phoneme + "‖" + posTran + "‖" + sentence + "‖" + sentenceCN + "‖" + phrase + "‖" + phraseCN;
                NotificationForm.ShowWordPreviewPopup(displayText + "‖‖" + "惊喜复习 · 回答错误");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("SurpriseReview: ShowFailedWordPreview 异常: " + ex.Message);
            }
        }
    }
}
