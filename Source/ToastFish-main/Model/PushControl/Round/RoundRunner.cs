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

using static ToastFish.Model.PushControl.PushWords;

namespace ToastFish.Model.PushControl
{
    /// <summary>主学习轮次编排：只搬运阶段顺序与状态，不直接写 SQL，不做 UI 布局。</summary>
    internal static class RoundRunner
    {
        public static void Run(object wordtype)
        {
            // 在写 IsLearningActive/建轮次之前先取得与惊喜/导出导入共用的唯一门令牌；嵌套 Recitation 借用同一令牌。
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null) return;
            LearningRound round = new LearningRound();
            round.TableName = Select.TABLE_NAME;
            round.IsTestMode = TestMode;
            System.Data.SQLite.SQLiteTransaction testTx = null;
            IsLearningActive = true;
            ActivateRound(round);   // 新轮：清静态标志、绑定自己的取消 token、重置本轮预取槽
            try
            {
            WordType WordList = (WordType)wordtype;
            round.WordType = WordList;
            PushWords pushWords = new PushWords();
            if (WordList.WordList != null)
            {
                RecitationWithOwnedOperation(wordtype, operation);
                return;
            }
            Select Query = new Select();
            Query.SelectWordList(); //import database

            // 测试模式：在数据连接上开启事务，finally 中 ROLLBACK
            if (TestMode)
            {
                testTx = Query.DataBase.BeginTransaction();
                round.TestTransaction = testTx;
                ToastBridge.ShowMessage("ToastFish", "🧪 测试模式 — 本轮结束后自动回滚数据");
            }
            // 本轮默认「不展示 AI 短文」；仅当下方预生成真正启动时才放开（2026-09-16 门控加固，
            // 防止门控未开 / 词池不足 / 异常中断时残留上一轮的值而误报「AI 生成失败」）
            round.EssayGateSkipped = true;

            // === AI 短文：本轮是否生成，改由用户在**轮次开头**确认（2026-10-11） ===
            // 原先累计满 30 词后在新词学完时自动生成，用户毫无准备、打乱安排。
            // 现在：进入新一轮时若累计已达门控，先问一句；「暂不生成」则本轮跳过，
            // 本轮新词仍继续累积（见 PrepareEssayWordPool 的门控 A）。
            round.EssayConfirmedThisRound = false;
            try
            {
                Model.Ai.AiConfig.Load();
                if (Model.Ai.AiConfig.ReadingMode == 1)
                {
                    int pendingNow = Select.LoadPendingEssayWords().Count;
                    if (pendingNow >= ESSAY_MIN_NEW_WORDS)
                    {
                        round.EssayConfirmedThisRound = AskGenerateEssay(pendingNow);
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine("AskGenerateEssay(gate): " + ex.Message); }

            List<Card> NewCardLst;
            Query.GenerateRandomNewCardList(WordList.Number, out NewCardLst);
            List<Card> ReviewedCardLst;
            Query.GetOverdueReviewedCardList(2 * WordList.Number, out ReviewedCardLst);
            round.NewCards = NewCardLst;
            round.ReviewedCards = ReviewedCardLst;
            // 本轮新词快照必须在 RemoveAt 清空前保存，供 AI 短文累积词池使用。
            List<Card> NewCardSnapshot = new List<Card>(NewCardLst);
            round.NewCardSnapshot = NewCardSnapshot;
            List<Card> LearningCardLst = Query.LearningCardLst
                .OrderBy(c => c.dateLearingDue)
                .Take(2 * WordList.Number)
                .ToList();
            round.LearningCards = LearningCardLst;
            List<Card> FinishedCardLst = round.FinishedCards;
            var roundShows = round.RoundShows;
            List<Card> LeftoverCardLst = round.LeftoverCards;
            double Score;
            // New Card First
            Debug.WriteLine($"开始背单词 @{DateTime.Now}");
            while (NewCardLst.Count != 0)
            {
                Card newCardi = NewCardLst[0];
                // Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards)
                TryEnterRoundShow(roundShows, newCardi.word.wordRank);
                Score = pushWords.pushCard(newCardi, newCardi.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count, round);
                if (Score == ABORT_SENTINEL || Score == -1)
                {
                    if (Score == -1) MessageBox.Show("卡题出错！");
                    return;
                }
                NewCardLst.RemoveAt(0);
                newCardi.updateCard(Score);
                if (newCardi.status != Cardstatus.Reviewed)
                {
                    LearningCardLst.Add(newCardi);
                }
                else
                {
                    FinishedCardLst.Add(newCardi);
                }
                LearningCardLst.Sort((a, b) =>
                {
                    // compare a to b to get ascending order
                    int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                    return result;
                });
                for (int j = 0; j < LearningCardLst.Count; j++)
                {
                    Card Cardj = LearningCardLst[j];
                    if (!Cardj.isDue())
                    {
                        break;
                    }
                    // 已达本轮出现上限 → 留到下一轮（LeftoverCardLst 负责落库）
                    if (!TryEnterRoundShow(roundShows, Cardj.word.wordRank))
                    {
                        LearningCardLst.RemoveAt(j);
                        LeftoverCardLst.Add(Cardj);
                        j--;
                        continue;
                    }
                    Score = pushWords.pushCard(Cardj, Cardj.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count, round);
                    if (Score == ABORT_SENTINEL || Score == -1)
                    {
                        if (Score == -1) MessageBox.Show("卡题出错！");
                        return;
                    }
                    Cardj.updateCard(Score);
                    if (Cardj.status == Cardstatus.Reviewed)
                    {
                        LearningCardLst.RemoveAt(j);
                        FinishedCardLst.Add(Cardj);
                    }
                }
            }

            // === AI 短文后台预生成（2026-07-21 / 累积门控改版 2026-09-16） ===
            // 新词阶段结束 → 把本轮新词累积到 Global.pendingEssayWords（持久化，跨程序重启）；
            // 累计新词 >= ESSAY_MIN_NEW_WORDS 才生成一次（此前每轮都生成，频率过高）。
            // 词池 = 全部累积新词（超额部分也进）+ ESSAY_MIX_LEARNED_WORDS 个随机已学词，
            // 再随机挑 ESSAY_TARGET_WORDS 个作为目标词。
            // 生成成功后由预生成 Task 清零累积；失败/超时则保留、下轮继续累加。
            Model.Ai.AiConfig.Load();
            if (Model.Ai.AiConfig.ReadingMode == 1)
            {
                List<Word> fetchWords = PrepareEssayWordPool(NewCardSnapshot, Query.AllWordList as List<Word>, round);

                if (fetchWords.Count >= 3)
                {
                    round.EssayGateSkipped = false;   // 预生成已启动 → 允许 PushMiniReading 进入 AI 分支

                    var hws = new List<string>();
                    foreach (var w in fetchWords) hws.Add(w.headWord);
                    var captureWords = fetchWords; // 闭包捕获

                    // 随机决定题型，只启动一种预生成（#143：考研三种轮换 essay/cloze4/trans，非考研仍两种）
                    bool kaoyanBook = Select.TABLE_NAME.StartsWith("KaoYan");
                    bool doClozePrefetch = false, doTransPrefetch = false;
                    if (kaoyanBook)
                    {
                        int kind = new SafeRandom().Next(3);
                        doClozePrefetch = (kind == 1);
                        doTransPrefetch = (kind == 2);
                    }
                    else
                    {
                        doClozePrefetch = (new SafeRandom().Next(2) == 1);
                    }
                    round.Prefetch.IsCloze = doClozePrefetch;
                    round.Prefetch.IsTrans = doTransPrefetch;

                    if (doTransPrefetch)
                    {
                        // 考研：Part C 英译汉（#146 英语二形态：一段 140~170 词，整段译成中文）
                        int preFetchEpoch = round.Prefetch.Epoch;   // #155：记下本轮 epoch，迟到的结果别写进新一轮
                        var transTask = new Task(() =>
                        {
                            try
                            {
                                Model.Ai.TransPassage tr; string terr;
                                bool ok = Model.Ai.EssayGenerator.TryGenerateTrans(hws, out tr, out terr);
                                if (preFetchEpoch != round.Prefetch.Epoch) return;
                                lock (round.Prefetch.Gate)
                                {
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    round.Prefetch.TransResult = ok ? tr : null;
                                    round.Prefetch.TransWords = ok ? captureWords : null;
                                    round.Prefetch.TransError = ok ? null : terr;
                                }
                                try { System.IO.File.AppendAllText(
                                    System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                    DateTime.Now + " TRANS " + (ok
                                        ? ("OK en=" + (tr.En != null ? tr.En.Length : 0) + "chars points=" + (tr.Points != null ? tr.Points.Count : 0))
                                        : ("FAIL err=" + (terr ?? "null") + " diag=" + (Model.Ai.EssayGenerator.LiveDiag ?? "null"))) + "\n"); } catch { }
                                // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加
                                if (ok && preFetchEpoch == round.Prefetch.Epoch) Select.ClearPendingEssayWords();
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine("AI 英译汉预生成异常: " + ex.Message);
                                if (preFetchEpoch != round.Prefetch.Epoch) return;
                                lock (round.Prefetch.Gate)
                                {
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    round.Prefetch.TransResult = null; round.Prefetch.TransWords = null;
                                    round.Prefetch.TransError = ex.Message;
                                }
                            }
                        });
                        lock (round.Prefetch.Gate) { round.Prefetch.TransTask = transTask; }
                        transTask.Start();
                    }
                    else if (doClozePrefetch)
                    {
                        bool kaoyan = Select.TABLE_NAME.StartsWith("KaoYan");
                        if (kaoyan)
                        {
                            // 考研：20空四选一（考研英语一完形填空真实题型）
                            int preFetchEpoch = round.Prefetch.Epoch;   // #155
                            var cloze4Task = new Task(() =>
                            {
                                try
                                {
                                    Model.Ai.Cloze4Result cr; string cerr;
                                    bool ok = Model.Ai.EssayGenerator.TryGenerateCloze4Choice(hws, out cr, out cerr);
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    lock (round.Prefetch.Gate)
                                    {
                                        if (preFetchEpoch != round.Prefetch.Epoch) return;
                                        round.Prefetch.Cloze4Result = ok ? cr : null;
                                        round.Prefetch.Cloze4Words = ok ? captureWords : null;
                                        if (!ok) round.Prefetch.Cloze4Error = cerr;
                                    }
                                    // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加（2026-09-16）
                                    if (ok && preFetchEpoch == round.Prefetch.Epoch) Select.ClearPendingEssayWords();
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine("AI 20空四选一预生成异常: " + ex.Message);
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    lock (round.Prefetch.Gate)
                                    {
                                        if (preFetchEpoch != round.Prefetch.Epoch) return;
                                        round.Prefetch.Cloze4Result = null; round.Prefetch.Cloze4Words = null;
                                        round.Prefetch.Cloze4Error = ex.Message;
                                    }
                                }
                            });
                            lock (round.Prefetch.Gate) { round.Prefetch.Cloze4Task = cloze4Task; }
                            cloze4Task.Start();
                        }
                        else
                        {
                            // 非考研：15选10
                            int preFetchEpoch = round.Prefetch.Epoch;   // #155
                            var clozeTask = new Task(() =>
                            {
                                try
                                {
                                    Model.Ai.ClozeResult cr; string cerr;
                                    bool ok = Model.Ai.EssayGenerator.TryGenerateCloze(hws, Select.TABLE_NAME, out cr, out cerr);
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    lock (round.Prefetch.Gate)
                                    {
                                        if (preFetchEpoch != round.Prefetch.Epoch) return;
                                        round.Prefetch.ClozeResult = ok ? cr : null;
                                        round.Prefetch.ClozeWords = ok ? captureWords : null;
                                        if (!ok) round.Prefetch.ClozeError = cerr;
                                    }
                                    // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加（2026-09-16）
                                    if (ok && preFetchEpoch == round.Prefetch.Epoch) Select.ClearPendingEssayWords();
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine("AI 完形填空预生成异常: " + ex.Message);
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    lock (round.Prefetch.Gate)
                                    {
                                        if (preFetchEpoch != round.Prefetch.Epoch) return;
                                        round.Prefetch.ClozeResult = null; round.Prefetch.ClozeWords = null;
                                        round.Prefetch.ClozeError = ex.Message;
                                    }
                                }
                            });
                            lock (round.Prefetch.Gate) { round.Prefetch.ClozeTask = clozeTask; }
                            clozeTask.Start();
                        }
                    }
                    else
                    {
                        int preFetchEpoch = round.Prefetch.Epoch;   // #155
                        var fetchTask = new Task(() =>
                        {
                            try
                            {
                                Model.Ai.EssayResult result;
                                string error;
                                bool ok = Model.Ai.EssayGenerator.TryGenerate(hws, Select.TABLE_NAME, out result, out error);
                                if (preFetchEpoch != round.Prefetch.Epoch) return;
                                string diag = ok
                                    ? ("OK en=" + (result.EssayEN != null ? result.EssayEN.Length + "chars" : "null") + " q=" + result.Questions.Count)
                                    : ("FAIL err=" + (error ?? "null") + " diag=" + (Model.Ai.EssayGenerator.LiveDiag ?? "null"));
                                try { System.IO.File.AppendAllText(
                                    System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                    DateTime.Now + " GEN " + diag + "\n"); } catch { }
                                lock (round.Prefetch.Gate)
                                {
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    round.Prefetch.EssayResult = new EssayPreFetchResult
                                    {
                                        Success = ok,
                                        Result = ok ? result : null,
                                        Error = ok ? null : error,
                                        EssayWords = captureWords
                                    };
                                }
                                // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加（2026-09-16）
                                if (ok && preFetchEpoch == round.Prefetch.Epoch) Select.ClearPendingEssayWords();
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine("AI 短文预生成异常: " + ex.Message);
                                if (preFetchEpoch != round.Prefetch.Epoch) return;
                                lock (round.Prefetch.Gate)
                                {
                                    if (preFetchEpoch != round.Prefetch.Epoch) return;
                                    round.Prefetch.EssayResult = new EssayPreFetchResult
                                    {
                                        Success = false,
                                        Error = ex.Message,
                                        EssayWords = captureWords
                                    };
                                }
                            }
                        });
                        lock (round.Prefetch.Gate) { round.Prefetch.EssayTask = fetchTask; }
                        fetchTask.Start();
                    }
                }
            }

            //Reviewed Card Next
            while (ReviewedCardLst.Count != 0)
            {
                Card newCardi = ReviewedCardLst[0];
                // Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards)
                TryEnterRoundShow(roundShows, newCardi.word.wordRank);
                Score = pushWords.pushCard(newCardi, newCardi.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count, round);
                if (Score == ABORT_SENTINEL || Score == -1)
                {
                    if (Score == -1) MessageBox.Show("卡题出错！");
                    return;
                }
                ReviewedCardLst.RemoveAt(0);
                newCardi.updateCard(Score);
                if (newCardi.status != Cardstatus.Reviewed)
                {
                    LearningCardLst.Add(newCardi);
                }
                else
                {
                    FinishedCardLst.Add(newCardi);
                }
                LearningCardLst.Sort((a, b) =>
                {
                    // compare a to b to get ascending order
                    int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                    return result;
                });
                for (int j = 0; j < LearningCardLst.Count; j++)
                {
                    Card Cardj = LearningCardLst[j];
                    if (!Cardj.isDue())
                    {
                        break;
                    }
                    // 已达本轮出现上限 → 留到下一轮（LeftoverCardLst 负责落库）
                    if (!TryEnterRoundShow(roundShows, Cardj.word.wordRank))
                    {
                        LearningCardLst.RemoveAt(j);
                        LeftoverCardLst.Add(Cardj);
                        j--;
                        continue;
                    }
                    Score = pushWords.pushCard(Cardj, Cardj.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count, round);
                    if (Score == ABORT_SENTINEL || Score == -1)
                    {
                        if (Score == -1) MessageBox.Show("卡题出错！");
                        return;
                    }
                    Cardj.updateCard(Score);
                    if (Cardj.status == Cardstatus.Reviewed)
                    {
                        LearningCardLst.RemoveAt(j);
                        FinishedCardLst.Add(Cardj);
                    }
                }
            }

            //the Remain Learing Card
            LearningCardLst.Sort((a, b) =>
            {
                // compare a to b to get ascending order
                int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                return result;
            });
            while (LearningCardLst.Count != 0)
            {
                Card Cardj = LearningCardLst[0];
                // #137：一个词本轮只出现一次（MAX_ROUND_SHOWS=1，新词/复习词/学习中词三条路径都计入），
                // 剩下的（含刚答错、本该走 SM2 learning step 的）留到下一轮 —— 两段式弹窗已经在一次弹窗里
                // 给了「先回忆、再看释义」的机会，本轮内再弹一遍只是重复。LeftoverCardLst 保证状态照旧落库。
                if (!TryEnterRoundShow(roundShows, Cardj.word.wordRank))
                {
                    LearningCardLst.RemoveAt(0);
                    LeftoverCardLst.Add(Cardj);
                    continue;
                }
                Score = pushWords.pushCard(Cardj, Cardj.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count, round);
                if (Score == ABORT_SENTINEL || Score == -1)
                {
                    if (Score == -1) MessageBox.Show("卡题出错！");
                    return;
                }
                Cardj.updateCard(Score);
                if (Cardj.status == Cardstatus.Reviewed)
                {
                    LearningCardLst.RemoveAt(0);
                    FinishedCardLst.Add(Cardj);
                }
                else
                {
                    LearningCardLst.Sort((a, b) =>
                    {
                        // compare a to b to get ascending order
                        int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                        return result;
                    });
                }

            }

            // 正常完成路径：先落词卡/统计，再测验与阅读；顺序与重构前完全一致。
            RoundSettlement.WriteWordCards(Query, round, testTx);
            RoundSettlement.PresentAfterLearning(pushWords, Query, round, testTx);

            }
            finally
            {
                RoundSettlement.RollbackTestTransaction(round);
                IsLearningActive = false;
                DeactivateRoundAbort(round);
                ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
            }
        }
    }
}
