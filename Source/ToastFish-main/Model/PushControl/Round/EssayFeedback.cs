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
        /// <summary>Sigmoid 函数：1/(1+e^(-x))，用于难度→评分的非线性映射</summary>
        private static double Sigmoid(double x) => 1.0 / (1.0 + Math.Exp(-x));

        private static void ApplyEssaySM2Feedback(List<Word> essayWords, List<Card> finishedCards,
            int attempted, int correct)
        {
            if (TestMode) return; // 测试模式：事务会回滚，跳过 SM2 反馈避免多连接写 WAL 冲突
            if (essayWords == null || essayWords.Count == 0) return;

            // #155：反馈回写前先读库拿最新词条（含本轮刚写入的 status/interval/lastScore）。
            // 旧实现拿轮初的 Word 快照 new Card(w) 再整行 updateCardDateBase 回写，
            // 会把本轮已学成 Step1/Step2/Reviewed 的词打回 New，学习结果被覆盖。
            Select updateSelect = new Select();
            updateSelect.SelectWordList();
            var freshMap = new Dictionary<int, Word>();
            if (updateSelect.AllWordList != null)
            {
                foreach (var fw in updateSelect.AllWordList)
                    if (fw != null && !freshMap.ContainsKey(fw.wordRank)) freshMap[fw.wordRank] = fw;
            }

            var cardMap = new Dictionary<int, Card>();
            if (finishedCards != null)
            {
                foreach (var c in finishedCards)
                    if (!cardMap.ContainsKey(c.word.wordRank))
                        cardMap[c.word.wordRank] = c;
            }

            double correctRate = (double)correct / Math.Max(1, attempted);
            List<Card> updatedCards = new List<Card>();
            bool isGood = correctRate >= 0.5;

            foreach (var w in essayWords)
            {
                Word fresh;
                if (!freshMap.TryGetValue(w.wordRank, out fresh))
                {
                    // 词不在当前词库（中途切书/旧记录）：不拿旧快照乱写
                    continue;
                }
                double diff = cardMap.ContainsKey(w.wordRank)
                    ? Math.Max(0.01, Math.Min(0.99, cardMap[w.wordRank].difficulty))
                    : Math.Max(0.01, Math.Min(0.99, fresh.difficulty));
                double s = Sigmoid((diff - 0.25) * 10.0);
                double score = isGood
                    ? Math.Max(0.4, Math.Min(1.0, 0.77 + s * 0.18))
                    : Math.Max(0.4, Math.Min(1.0, 0.73 - s * 0.18));
                Card c2 = new Card(fresh); c2.updateCard(score); updatedCards.Add(c2);
            }

            if (updatedCards.Count > 0) updateSelect.updateCardDateBase(updatedCards);

            if (isGood)
                ToastBridge.ShowMessage("ToastFish", "阅读完成 ✓  本轮 " + essayWords.Count + " 个词的掌握度已自动提升", 4000);
            else
                ToastBridge.ShowMessage("ToastFish", "阅读完成 — 没关系，这轮较难，单词复习节奏已自动调整", 4000);
            Thread.Sleep(1500);
        }

        /// <summary>
        /// 完形填空逐空反馈（#117）：错词直接降级（lastScore←0.6、间隔×0.5、提前到期），
        /// 答对的词给一次小幅提升；没有逐空数据（老记录）时回退到整篇统一分。
        /// 阅读理解不做词级归因，仍走 ApplyEssaySM2Feedback。
        /// </summary>
        private static void ApplyClozeSM2Feedback(List<Word> clozeWords, List<Card> finishedCards,
            int attempted, int correct, string answersJson)
        {
            if (TestMode) return;
            HashSet<string> wrong, right;
            CollectClozeAnswers(answersJson, out wrong, out right);
            if (wrong.Count == 0 && right.Count == 0)
            {
                ApplyEssaySM2Feedback(clozeWords, finishedCards, attempted, correct);
                return;
            }

            // #155：完形填空的空位大多不是目标词（prompt 明确允许用任意词挖空），
            // 所以不能把 answers 里的单词直接当成目标词归因：先按词形把答案匹配回本轮目标词，
            // 只给匹配上的目标词加分/降级，非目标答案既不奖励也不惩罚。
            Select updateSelect = new Select();
            updateSelect.SelectWordList();
            var freshMap = new Dictionary<int, Word>();
            if (updateSelect.AllWordList != null)
            {
                foreach (var fw in updateSelect.AllWordList)
                    if (fw != null && !freshMap.ContainsKey(fw.wordRank)) freshMap[fw.wordRank] = fw;
            }

            var targetRight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targetWrong = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (clozeWords != null)
            {
                foreach (var w in clozeWords)
                {
                    string head = (w.headWord ?? "").Trim();
                    if (head.Length == 0) continue;
                    if (right.Any(ans => WordFormMatcher.WordMatch(head, ans))) targetRight.Add(head);
                    if (wrong.Any(ans => WordFormMatcher.WordMatch(head, ans))) targetWrong.Add(head);
                }
            }
            targetRight.ExceptWith(targetWrong);
            // 一个目标词都没匹配上：说明这篇填空基本没考到目标词，退回整篇统一分（与阅读理解一致）
            if (targetRight.Count == 0 && targetWrong.Count == 0)
            {
                ApplyEssaySM2Feedback(clozeWords, finishedCards, attempted, correct);
                return;
            }

            var cardMap = new Dictionary<int, Card>();
            if (finishedCards != null)
            {
                foreach (var c in finishedCards)
                    if (!cardMap.ContainsKey(c.word.wordRank))
                        cardMap[c.word.wordRank] = c;
            }

            List<Card> updatedCards = new List<Card>();
            if (clozeWords != null)
            {
                foreach (var w in clozeWords)
                {
                    string head = (w.headWord ?? "").Trim();
                    if (head.Length == 0 || !targetRight.Contains(head)) continue;
                    Word fresh;
                    if (!freshMap.TryGetValue(w.wordRank, out fresh)) continue;
                    double diff = cardMap.ContainsKey(w.wordRank)
                        ? Math.Max(0.01, Math.Min(0.99, cardMap[w.wordRank].difficulty))
                        : Math.Max(0.01, Math.Min(0.99, fresh.difficulty));
                    double sc = EssayGoodScore(diff);
                    Card c2 = new Card(fresh); c2.updateCard(sc); updatedCards.Add(c2);
                }
            }

            if (updatedCards.Count > 0) updateSelect.updateCardDateBase(updatedCards);
            int penalized = targetWrong.Count > 0 ? updateSelect.PenalizeWrongWords(targetWrong) : 0;
            updateSelect.SyncCountTable();

            string msg = "完形填空 " + correct + "/" + attempted;
            if (penalized > 0)
                msg += " — " + penalized + " 个错词已降级，下一轮会更早出现";
            ToastBridge.ShowMessage("ToastFish", msg, 4000);
            Thread.Sleep(1500);
        }

        /// <summary>
        /// 从逐空作答 JSON 里取出错词与答对的词（#117）。
        /// 格式：[{"i":1,"pick":"as","ans":"than","ok":false}]，ans 是该空的正确词。
        /// 同一个词在多个空出现时：只要错过一次就算错。
        /// </summary>
        private static void CollectClozeAnswers(string answersJson,
            out HashSet<string> wrong, out HashSet<string> right)
        {
            wrong = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            right = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(answersJson)) return;
            string txt = answersJson.Trim();
            if (txt == "[]" || txt.Length < 2) return;
            try
            {
                var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
                var arr = ser.Deserialize<object[]>(txt);
                if (arr == null) return;
                foreach (var o in arr)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    object ansObj;
                    if (!d.TryGetValue("ans", out ansObj) || ansObj == null) continue;
                    // 阅读理解的 answers 里 ans 是选项下标（int），没有词级信息，直接跳过；
                    // 只有完形填空才是单词字符串
                    if (!(ansObj is string)) continue;
                    string ans = ((string)ansObj).Trim();
                    if (ans.Length == 0) continue;
                    bool ok = false;
                    object okObj;
                    if (d.TryGetValue("ok", out okObj) && okObj != null)
                    {
                        bool b;
                        if (bool.TryParse(Convert.ToString(okObj), out b)) ok = b;
                    }
                    if (ok) right.Add(ans); else wrong.Add(ans);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("CollectClozeAnswers: " + ex.Message);
            }
            right.ExceptWith(wrong);
        }

        /// <summary>
        /// 答对时的掌握度加分（与 ApplyEssaySM2Feedback 的 isGood 分支同一套 Sigmoid，2026-07-21）。
        /// </summary>
        private static double EssayGoodScore(double diff)
        {
            double s = Sigmoid((diff - 0.25) * 10.0);
            return Math.Max(0.4, Math.Min(1.0, 0.77 + s * 0.18));
        }
    }
}
