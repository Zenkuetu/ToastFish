using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Threading.Tasks;
using Microsoft.Toolkit.Uwp.Notifications;
using ToastFish.Model.SqliteControl;
using System.Threading;
using System.Speech.Synthesis;
using ToastFish.Model.Log;
using System.Diagnostics;
using System.Reactive.Subjects;
using ToastFish.Model.SM2plus;
using ToastFish.Model.StudyLog;
using System.Windows.Forms;
using Microsoft.VisualBasic;
using ToastFish.View;


namespace ToastFish.Model.PushControl
{
    partial class PushWords
    {
        /// <summary>保留原公开入口；主学习流程使用显式 Memory 轮次重载。</summary>
        public void PushMiniReading(List<Word> roundWords, List<Word> AllWordList, List<Card> finishedCards)
        {
            PushMiniReading(roundWords, AllWordList, finishedCards, null);
        }

        internal void PushMiniReading(List<Word> roundWords, List<Word> AllWordList, List<Card> finishedCards, LearningRound round)
        {
            // 直接调用旧公开入口时无预取上下文：纯例句模式照常工作；AI 模式沿用默认门控静默跳过。
            if (round == null) round = new LearningRound();
            // === 模式 1：AI 后阅读（预生成版，2026-07-22） ===
            Model.Ai.AiConfig.Load();
            if (Model.Ai.AiConfig.ReadingMode == 1 && roundWords.Count >= 3)
            {
                // 累积新词未达门控 → 本轮不生成短文，静默跳过整个微阅读环节（2026-09-16）
                // 必须在此返回：否则下方「预取超时/失败」分支会误报「AI 生成失败」
                if (round.EssayGateSkipped) return;

                // 读取预生成阶段决定的题型标志
                bool useCloze = round.Prefetch.IsCloze;
                bool useTrans = round.Prefetch.IsTrans;
                round.Prefetch.IsCloze = false; // 复位
                round.Prefetch.IsTrans = false;

                if (useTrans)
                {
                    // === 考研 Part C 英译汉（英语二形态：整段翻译 + 一次评分，2026-11-19 / #146）===
                    Model.Ai.TransPassage trans = null;
                    List<Word> transWords = null;
                    Task transTask = null;
                    lock (round.Prefetch.Gate)
                    {
                        transTask = round.Prefetch.TransTask;
                        round.Prefetch.TransTask = null;
                        if (transTask == null)
                        {
                            trans = round.Prefetch.TransResult;
                            transWords = round.Prefetch.TransWords;
                            round.Prefetch.TransResult = null;
                            round.Prefetch.TransWords = null;
                        }
                    }
                    // Wait OUTSIDE lock — 防止死锁
                    if (transTask != null)
                    {
                        if (!transTask.IsCompleted)
                        {
                            PushMessage("AI 正在生成英译汉...");
                            int elapsed = 0;
                            bool asked = false;
                            const int ABORT_TIMEOUT_MS = 180000;
                            while (!transTask.IsCompleted)
                            {
                                if (transTask.Wait(5000)) break;
                                elapsed += 5000;
                                string t = Model.Ai.EssayGenerator.LiveThinking;
                                if (!string.IsNullOrEmpty(t))
                                {
                                    string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                    if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                    PushMessage("AI 思考: " + s);
                                }
                                if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                                {
                                    asked = true;
                                    if (AskContinueOrAbort())
                                    {
                                        PushMessage("已继续等待 AI 生成...");
                                        continue;
                                    }
                                    Model.Ai.EssayGenerator.AbortActiveRequest();
                                    string reason = "生成超时（>180 秒），用户终止";
                                    string diag = Model.Ai.EssayGenerator.LiveDiag;
                                    if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                    lock (round.Prefetch.Gate)
                                    {
                                        if (round.Prefetch.TransResult == null) round.Prefetch.TransError = reason;
                                    }
                                    try { System.IO.File.AppendAllText(
                                        System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                        DateTime.Now + "\nTRANS " + reason + "\n"); } catch { }
                                    PushMessage("已停止本次 AI 生成");
                                    break;
                                }
                            }
                        }
                        lock (round.Prefetch.Gate)
                        {
                            trans = round.Prefetch.TransResult;
                            transWords = round.Prefetch.TransWords;
                            round.Prefetch.TransResult = null;
                            round.Prefetch.TransWords = null;
                        }
                    }

                    if (trans == null)
                    {
                        string err = round.Prefetch.TransError ?? Model.Ai.EssayGenerator.LiveError;
                        string msg = "AI 生成失败";
                        if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                        try { System.IO.File.AppendAllText(
                            System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                            DateTime.Now + "\nTRANS " + msg + "\n"); } catch { }
                        PushMessage(msg); Thread.Sleep(6000);
                    }
                    round.Prefetch.TransError = null;

                    if (trans != null)
                    {
                        using (var done = new ManualResetEvent(false))
                        {
                            int transResult = -1;   // -1 = 用户直接关掉，没交卷
                            string transAnswersJson = "[]";
                            NotificationForm.ShowTransPassagePopup(
                                "✍️ 英译汉 · 整段翻译（英语二 Part C）", trans,
                                transWords != null ? transWords.Select(w => w.headWord).ToList() : new List<string>(),
                                r => { transResult = r; done.Set(); },
                                json => { transAnswersJson = json; }, 0);
                            done.WaitOne();
                            int attempted = transResult < 0 ? 0 : ((transResult >> 16) & 0xFFFF);
                            int correct = transResult < 0 ? 0 : (transResult & 0xFFFF);
                            SaveTransLog(transWords, trans, attempted, correct, transAnswersJson);
                        }
                        return;
                    }
                    // 英译汉失败 → fall through 到例句串读；绝不能掉进下面的 essay 分支
                }
                else if (useCloze)
                {
                    bool _kaoyan = Select.TABLE_NAME.StartsWith("KaoYan");
                    if (_kaoyan)
                    {
                        // === 20空四选一 完形填空（考研英语一真实题型）===
                        Model.Ai.Cloze4Result cloze4 = null;
                        List<Word> cloze4Words = null;
                        Task cloze4Task = null;
                        lock (round.Prefetch.Gate)
                        {
                            cloze4Task = round.Prefetch.Cloze4Task;
                            round.Prefetch.Cloze4Task = null;
                            if (cloze4Task == null)
                            {
                                cloze4 = round.Prefetch.Cloze4Result;
                                cloze4Words = round.Prefetch.Cloze4Words;
                                round.Prefetch.Cloze4Result = null;
                                round.Prefetch.Cloze4Words = null;
                            }
                        }
                        // Wait OUTSIDE lock
                        if (cloze4Task != null)
                        {
                            if (!cloze4Task.IsCompleted)
                            {
                                PushMessage("AI 正在生成 20空四选一 完形填空...");
                                int elapsed = 0;
                                bool asked = false;
                                const int ABORT_TIMEOUT_MS = 180000;
                                while (!cloze4Task.IsCompleted)
                                {
                                    if (cloze4Task.Wait(5000)) break;
                                    elapsed += 5000;
                                    string t = Model.Ai.EssayGenerator.LiveThinking;
                                    if (!string.IsNullOrEmpty(t))
                                    {
                                        string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                        if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                        PushMessage("AI 思考: " + s);
                                    }
                                    if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                                    {
                                        asked = true;
                                        if (AskContinueOrAbort())
                                        {
                                            PushMessage("已继续等待 AI 生成...");
                                            continue;
                                        }
                                        Model.Ai.EssayGenerator.AbortActiveRequest();
                                        string reason = "生成超时（>180 秒），用户终止";
                                        string diag = Model.Ai.EssayGenerator.LiveDiag;
                                        string thinking = Model.Ai.EssayGenerator.LiveThinking;
                                        if (!string.IsNullOrEmpty(thinking))
                                        {
                                            string s = thinking.Replace('\n', ' ').Replace('\r', ' ');
                                            if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                            reason += " 思考:" + s;
                                        }
                                        if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                        bool cloze4Done;
                                        lock (round.Prefetch.Gate)
                                        {
                                            cloze4Done = (round.Prefetch.Cloze4Result != null);
                                            if (!cloze4Done) round.Prefetch.Cloze4Error = reason;
                                        }
                                        try { System.IO.File.AppendAllText(
                                            System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                            DateTime.Now + "\nCLOZE4 " + reason + "\n"); } catch { }
                                        if (!cloze4Done) PushMessage("已停止本次 AI 生成");
                                        break;
                                    }
                                }
                            }
                            lock (round.Prefetch.Gate)
                            {
                                cloze4 = round.Prefetch.Cloze4Result;
                                cloze4Words = round.Prefetch.Cloze4Words;
                                round.Prefetch.Cloze4Result = null;
                                round.Prefetch.Cloze4Words = null;
                            }
                        }

                        if (cloze4 == null)
                        {
                            string err = round.Prefetch.Cloze4Error ?? Model.Ai.EssayGenerator.LiveError;
                            bool timeoutNotified = !string.IsNullOrEmpty(round.Prefetch.Cloze4Error) && round.Prefetch.Cloze4Error.Contains("超时");
                            string diag = Model.Ai.EssayGenerator.LiveDiag;
                            string msg = "AI 生成失败";
                            if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                            if (!string.IsNullOrEmpty(diag)) msg += " [" + diag + "]";
                            try { System.IO.File.WriteAllText(
                                System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                DateTime.Now + "\nCLOZE4 " + msg + "\n"); } catch { }
                            if (!timeoutNotified) { PushMessage(msg); Thread.Sleep(6000); }
                        }
                        round.Prefetch.Cloze4Error = null;

                        if (cloze4 != null)
                        {
                            using (var done = new ManualResetEvent(false))
                            {
                                int cloze4Result = 0;
                                string cloze4AnswersJson = "[]";   // 逐空作答（2026-10-28）
                                NotificationForm.ShowCloze4ChoicePopup(cloze4,
                                    cloze4Words.Select(w => w.headWord).ToList(),
                                    r => { cloze4Result = r; done.Set(); },
                                    0, json => { cloze4AnswersJson = json; });
                                done.WaitOne();
                                int attempted = cloze4Result < 0 ? 0 : (cloze4Result >> 16) & 0xFFFF;
                                int correct = cloze4Result < 0 ? 0 : cloze4Result & 0xFFFF;
                                if (attempted > 0)
                                {
                                    ApplyClozeSM2Feedback(cloze4Words, finishedCards, attempted, correct, cloze4AnswersJson);
                                    SaveCloze4Log(cloze4Words, cloze4, attempted, correct, cloze4AnswersJson);
                                }
                            }
                            return;
                        }
                        // 20空四选一失败 → fall through 到例句串读
                    }
                    if (!_kaoyan)
                    {
                    // === 15选10 完形填空（非考研）===
                    Model.Ai.ClozeResult cloze = null;
                    List<Word> clozeWords = null;
                    Task clozeTask = null;
                    lock (round.Prefetch.Gate)
                    {
                        clozeTask = round.Prefetch.ClozeTask;
                        round.Prefetch.ClozeTask = null;
                        if (clozeTask == null)
                        {
                            cloze = round.Prefetch.ClozeResult;
                            clozeWords = round.Prefetch.ClozeWords;
                            round.Prefetch.ClozeResult = null;
                            round.Prefetch.ClozeWords = null;
                        }
                    }
                    // Wait OUTSIDE lock — Task 完成后需要同一把锁写结果，锁内 Wait 导致死锁
                    if (clozeTask != null)
                    {
                        if (!clozeTask.IsCompleted)
                        {
                            PushMessage("AI 正在生成 15 选 10 完形填空...");
                            int elapsed = 0;
                            bool asked = false;                    // 已询问过用户则不再重复询问
                            const int ABORT_TIMEOUT_MS = 180000;   // 生成"不限时"，180 秒后询问是否继续
                            while (!clozeTask.IsCompleted)
                            {
                                if (clozeTask.Wait(5000)) break;
                                elapsed += 5000;
                                string t = Model.Ai.EssayGenerator.LiveThinking;
                                if (!string.IsNullOrEmpty(t))
                                {
                                    string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                    if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                    PushMessage("AI 思考: " + s);
                                }
                                if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                                {
                                    asked = true;
                                    if (AskContinueOrAbort())
                                    {
                                        // 用户选择继续等待（或超时未点）：不再询问，等 HTTP 层 600s 超时/降级兜底
                                        PushMessage("已继续等待 AI 生成...");
                                        continue;
                                    }
                                    // 用户选择立即终止：主动中止 HTTP + 记录失败原因
                                    Model.Ai.EssayGenerator.AbortActiveRequest();
                                    string reason = "生成超时（>180 秒），用户终止";
                                    string diag = Model.Ai.EssayGenerator.LiveDiag;
                                    string thinking = Model.Ai.EssayGenerator.LiveThinking;
                                    if (!string.IsNullOrEmpty(thinking))
                                    {
                                        string s = thinking.Replace('\n', ' ').Replace('\r', ' ');
                                        if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                        reason += " 思考:" + s;
                                    }
                                    if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                    // 已生成则保留结果、不弹「已停止」；仅未就绪时标记终止（2026-09-01 与 ESSAY 统一）
                                    bool clozeDone;
                                    lock (round.Prefetch.Gate)
                                    {
                                        clozeDone = (round.Prefetch.ClozeResult != null);
                                        if (!clozeDone) round.Prefetch.ClozeError = reason;
                                    }
                                    try { System.IO.File.AppendAllText(
                                        System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                        DateTime.Now + "\nCLOZE " + reason + "\n"); } catch { }
                                    if (!clozeDone) PushMessage("已停止本次 AI 生成");
                                    break;
                                }
                            }
                        }
                        // Re-enter lock to read result
                        lock (round.Prefetch.Gate)
                        {
                            cloze = round.Prefetch.ClozeResult;
                            clozeWords = round.Prefetch.ClozeWords;
                            round.Prefetch.ClozeResult = null;
                            round.Prefetch.ClozeWords = null;
                        }
                    }

                    // Task 完成但结果为 null → 展示错误，sleep 防覆盖
                    if (cloze == null)
                    {
                        string err = round.Prefetch.ClozeError ?? Model.Ai.EssayGenerator.LiveError;
                        bool timeoutNotified = !string.IsNullOrEmpty(round.Prefetch.ClozeError) && round.Prefetch.ClozeError.Contains("超时");
                        string diag = Model.Ai.EssayGenerator.LiveDiag;
                        string msg = "AI 生成失败";
                        if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                        if (!string.IsNullOrEmpty(diag)) msg += " [" + diag + "]";
                        try { System.IO.File.WriteAllText(
                            System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                            DateTime.Now + "\nCLOZE " + msg + "\n"); } catch { }
                        if (!timeoutNotified) { PushMessage(msg); Thread.Sleep(6000); }
                    }
                    round.Prefetch.ClozeError = null;

                    if (cloze != null)
                    {
                        using (var done = new ManualResetEvent(false))
                        {
                            int clozeResult = 0;
                            string clozeAnswersJson = "[]";   // 逐空作答（2026-10-28）
                            NotificationForm.ShowClozePopup(cloze,
                                clozeWords.Select(w => w.headWord).ToList(),
                                r => { clozeResult = r; done.Set(); },
                                0, json => { clozeAnswersJson = json; });
                            done.WaitOne();
                            int attempted = clozeResult < 0 ? 0 : (clozeResult >> 16) & 0xFFFF;
                            int correct = clozeResult < 0 ? 0 : clozeResult & 0xFFFF;

                            if (attempted > 0)
                            {
                                ApplyClozeSM2Feedback(clozeWords, finishedCards, attempted, correct, clozeAnswersJson);
                                SaveClozeLog(clozeWords, cloze, attempted, correct, clozeAnswersJson);
                            }
                        }
                        return;
                    }
                    // 完形填空失败 → fall through 到例句串读
                    }
                }
                else
                {
                // === AI 短文选择题 ===
                EssayPreFetchResult fetched = null;
                Task essayTask = null;
                lock (round.Prefetch.Gate)
                {
                    essayTask = round.Prefetch.EssayTask;
                    round.Prefetch.EssayTask = null;
                    if (essayTask == null)
                    {
                        fetched = round.Prefetch.EssayResult;
                        round.Prefetch.EssayResult = null;
                    }
                }
                // Wait OUTSIDE lock — 防止死锁
                if (essayTask != null)
                {
                    if (!essayTask.IsCompleted)
                    {
                        PushMessage("AI 正在生成短文...");
                        int elapsed = 0;
                        bool asked = false;                    // 已询问过用户则不再重复询问
                        const int ABORT_TIMEOUT_MS = 180000;   // 生成"不限时"，180 秒后询问是否继续
                        while (!essayTask.IsCompleted)
                        {
                            if (essayTask.Wait(5000)) break;
                            elapsed += 5000;
                            string t = Model.Ai.EssayGenerator.LiveThinking;
                            if (!string.IsNullOrEmpty(t))
                            {
                                string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                PushMessage("AI 思考: " + s);
                            }
                            if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                            {
                                asked = true;
                                if (AskContinueOrAbort())
                                {
                                    // 用户选择继续等待（或超时未点）：不再询问，等 HTTP 层 600s 超时/降级兜底
                                    PushMessage("已继续等待 AI 生成...");
                                    continue;
                                }
                                // 用户选择立即终止：主动中止 HTTP + 记录失败原因
                                Model.Ai.EssayGenerator.AbortActiveRequest();
                                string reason = "生成超时（>180 秒），用户终止";
                                string diag = Model.Ai.EssayGenerator.LiveDiag;
                                string thinking = Model.Ai.EssayGenerator.LiveThinking;
                                if (!string.IsNullOrEmpty(thinking))
                                {
                                    string s = thinking.Replace('\n', ' ').Replace('\r', ' ');
                                    if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                    reason += " 思考:" + s;
                                }
                                if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                // 已生成则保留结果、不弹「已停止」；仅未就绪时标记终止（2026-09-01 与 CLOZE 统一）
                                bool essayDone;
                                lock (round.Prefetch.Gate)
                                {
                                    essayDone = (round.Prefetch.EssayResult != null);
                                    if (!essayDone)
                                        round.Prefetch.EssayResult = new EssayPreFetchResult { Success = false, Result = null, Error = reason, EssayWords = null };
                                }
                                try { System.IO.File.AppendAllText(
                                    System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                    DateTime.Now + "\n" + reason + "\n"); } catch { }
                                if (!essayDone) PushMessage("已停止本次 AI 生成");
                                break;
                            }
                        }
                    }
                    lock (round.Prefetch.Gate)
                    {
                        fetched = round.Prefetch.EssayResult;
                        round.Prefetch.EssayResult = null;
                    }
                }

                // 预取超时/失败 → 展示错误，sleep 防止被后续消息覆盖
                if (fetched == null || !fetched.Success)
                {
                    string err = (fetched != null) ? fetched.Error : Model.Ai.EssayGenerator.LiveError;
                    bool timeoutNotified = !string.IsNullOrEmpty(err) && err.Contains("超时");
                    string diag = Model.Ai.EssayGenerator.LiveDiag;
                    string msg = "AI 生成失败";
                    if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                    if (!string.IsNullOrEmpty(diag)) msg += " [" + diag + "]";
                    // 写诊断文件供事后查看
                    try { System.IO.File.WriteAllText(
                        System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                        DateTime.Now + "\n" + msg + "\nfetched=" + (fetched != null) + "\n"); } catch { }
                    if (!timeoutNotified) { PushMessage(msg); Thread.Sleep(6000); }
                }

                // 3) 成功 → 阻塞展示短文+内嵌测验
                if (fetched != null && fetched.Success)
                {
                    var qs = fetched.Result.Questions.Count > 0 ? fetched.Result.Questions : null;
                    using (var done = new ManualResetEvent(false))
                    {
                        int quizResult = 0;
                        string answersJson = "[]";   // 逐题作答（2026-10-28）
                        NotificationForm.ShowEssayPopup(
                            fetched.Result.EssayEN, fetched.Result.EssayCN,
                            fetched.EssayWords.Select(w => w.headWord).ToList(),
                            fetched.EssayWords, qs,
                            result => { quizResult = result; done.Set(); },
                            0, json => { answersJson = json; },
                             fetched.Result.LongSentences, fetched.Result.Translations);
                        done.WaitOne(); // 阻塞直到用户完成阅读+测验
                        int attempted = quizResult < 0 ? 0 : (quizResult >> 16) & 0xFFFF;
                        int correct = quizResult < 0 ? 0 : quizResult & 0xFFFF;

                        // 持久化短文记录（2026-07-22）
                        SaveEssayLog(fetched, attempted, correct, answersJson);

                        if (attempted > 0)
                            ApplyEssaySM2Feedback(fetched.EssayWords, finishedCards, attempted, correct);
                    }
                    return; // AI 短文完成，不再走例句路径
                }
                } // end else (essay path)
            }
            // AI 短文失败/未启用 → fall through 到例句路径（下行）

            // === 例句串读（默认模式 / AI 失败的回退路径） ===
            {
                // 筛选有效例句
                List<Word> candidates = new List<Word>();
                foreach (var w in roundWords)
                    if (!string.IsNullOrEmpty(w.sentence) && w.sentence.Trim().Length >= 15)
                        candidates.Add(w);
                if (candidates.Count < 3) return;
                List<Word> reading = candidates.GetRange(0, Math.Min(6, candidates.Count));

                List<string[]> items = new List<string[]>();
                foreach (var w in reading)
                    items.Add(new[] { w.headWord, w.sentence.Trim(), (w.sentenceCN ?? "").Trim() });

                PushMessage("最后来读一读，在句子里认出它们！");
                Thread.Sleep(3000);

                NotificationForm.ShowReadingPopup(items, idx =>
                {
                    HotKeytObservable.raiseEvent(idx == 0 ? "1" : "RT");
                });

                // 等待用户操作
                int rst = -1;
                try { rst = ProcessToastNotificationReading().Result; }
                catch (Exception e) { Debug.WriteLine(e.Message); }
                if (rst != 1) return;

                // 例句测验：抽 2 词做"看释义选词"
                Random rd = new SafeRandom();
                List<Word> pool = new List<Word>(reading);
                int quizCount = Math.Min(2, pool.Count);
                for (int i = 0; i < quizCount; i++)
                {
                    Word cur = pool[rd.Next(pool.Count)]; pool.Remove(cur);
                    // #107：干扰项排除同义词，避免「两个选项都对」
                    List<Word> fakes = GetTransQuestionDistractors(cur, AllWordList, 2);
                    if (fakes.Count < 2)
                    {
                        continue;
                    }
                    bool ok = PushWaitTransQuestion(cur, fakes[0].headWord, fakes[1].headWord, round);
                    if (ok) { Thread.Sleep(500); }
                    else
                    {
                        ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" +
                            AnswerDict[QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + cur.headWord, 3000);
                        Thread.Sleep(3500);
                    }
                }
            }
        }

    }
}
