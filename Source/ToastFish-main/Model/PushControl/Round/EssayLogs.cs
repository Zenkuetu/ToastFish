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
        internal static bool AskGenerateEssay(int pendingCount)
        {
            try
            {
                Task<int> t = ToastBridge.ShowInteractive(
                    "AI 短文",
                    // #141：文案改准 —— 生成不是等到整轮结束，而是新词学完就在后台跑，测验完直接读。
                    "已累计 " + pendingCount + " 个新词，是否在本轮生成 AI 短文？（新词学完即后台生成，测验结束后直接阅读）",
                    new[] { "生成短文", "暂不生成" }, 30000);

                // #161：全屏延期内不计时；来源弹窗自己只在真正可见后启动 30 秒时限并必定投递结果。
                // 不能再按墙鐘 35 秒提前判失败（否则迟到的选择会变成孤儿弹窗）。
                return t.Result == 0;               // 0=生成短文；1=暂不生成；-1=超时
            }
            catch (Exception ex)
            {
                Debug.WriteLine("AskGenerateEssay: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 累积本轮新词并决定是否生成 AI 短文/完形填空（2026-09-16 新增，见 CLAUDE.md #67）。
        /// 返回目标词列表；返回数量 &lt; 3 表示本轮不生成。
        /// 流程：pendingRanks += 本轮新词（持久化到 Global.pendingEssayWords）
        ///       → 累计 &gt;= ESSAY_MIN_NEW_WORDS 才继续
        ///       → 词池 = 全部累积新词（超出 30 的部分也全进）+ ESSAY_MIX_LEARNED_WORDS 个随机已学词
        ///       → 从池中随机挑 ESSAY_TARGET_WORDS 个。
        /// 注意：本方法只负责「累积 + 挑选」，清空累积由生成成功的 Task 调用 ClearPendingEssayWords 完成。
        /// </summary>
        internal static List<Word> PrepareEssayWordPool(List<Card> newCards, List<Word> allWords, LearningRound round)
        {
            var picked = new List<Word>();
            try
            {
                // 1. 累积本轮新词（无论是否达门控都要记录，供下次继续累加）
                List<int> pending = Select.LoadPendingEssayWords();
                if (newCards != null)
                {
                    foreach (var c in newCards)
                    {
                        if (c == null || c.word == null) continue;
                        if (!pending.Contains(c.word.wordRank)) pending.Add(c.word.wordRank);
                    }
                }
                Select.SavePendingEssayWords(pending);

                // 2. 门控 A（2026-10-11 新增）：本轮开头用户未确认生成 → 只累积、不生成。
                //    注意累积已在上面完成，故用户选「暂不生成」时本轮新词照样并入 pending，
                //    累积继续增长，下一轮开头会再次询问。
                if (round == null || !round.EssayConfirmedThisRound) return picked;

                // 3. 门控 B：累计新词不足 → 本轮不生成（返回 < 3 个词即不会启动预生成）
                if (pending.Count < ESSAY_MIN_NEW_WORDS) return picked;
                if (allWords == null || allWords.Count == 0) return picked;

                // 3. 词池 = 累积新词（按 wordRank 找回当前词库的 Word）+ 随机已学词
                var byRank = new Dictionary<int, Word>();
                foreach (var w in allWords) { if (w != null) byRank[w.wordRank] = w; }

                var pool = new List<Word>();
                var inPool = new HashSet<int>();
                foreach (int r in pending)
                {
                    Word w;
                    if (byRank.TryGetValue(r, out w) && w != null && inPool.Add(r)) pool.Add(w);
                }

                var learned = new List<Word>();
                foreach (var w in allWords)
                {
                    if (w == null || w.status == 0) continue;
                    if (!inPool.Contains(w.wordRank)) learned.Add(w);
                }
                Random rnd = new SafeRandom();
                Shuffle(learned, rnd);
                for (int i = 0; i < learned.Count && i < ESSAY_MIX_LEARNED_WORDS; i++)
                {
                    if (inPool.Add(learned[i].wordRank)) pool.Add(learned[i]);
                }

                // 4. 从词池随机挑目标词
                Shuffle(pool, rnd);
                for (int i = 0; i < pool.Count && i < ESSAY_TARGET_WORDS; i++) picked.Add(pool[i]);
            }
            catch (Exception ex) { Debug.WriteLine("PrepareEssayWordPool: " + ex.Message); }
            return picked;
        }

        private static void SaveEssayLog(EssayPreFetchResult fetched, int attempted, int correct,
            string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = fetched.EssayWords.Select(w => w.headWord).ToList();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                string questionsJson = "[]";
                if (fetched.Result.Questions != null && fetched.Result.Questions.Count > 0)
                {
                    var qList = fetched.Result.Questions.Select(q => new
                    {
                        q = q.Question,
                        choices = q.Choices,
                        answer = q.Answer
                    }).ToList();
                    questionsJson = jss.Serialize(qList);
                }

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, fetched.Result.EssayEN,
                    fetched.Result.EssayCN ?? "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveEssayLog: " + ex.Message); }
        }

        /// <summary>持久化 15选10 完形填空到 EssayLog 表（2026-07-22）。</summary>
        private static void SaveClozeLog(List<Word> clozeWords, Model.Ai.ClozeResult cloze,
            int attempted, int correct, string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = clozeWords.Select(w => w.headWord).ToList();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                var candidatesData = cloze.Candidates.Select(c => new {
                    word = c.Word,
                    blank = c.Blank
                }).ToList();
                var clozeData = new { type = "cloze", candidates = candidatesData };
                string questionsJson = jss.Serialize(clozeData);

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, cloze.Text, cloze.TextCN ?? "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveClozeLog: " + ex.Message); }
        }

        /// <summary>持久化 20空四选一 完形填空到 EssayLog 表（考研英语，2026-09-05）。</summary>
        private static void SaveCloze4Log(List<Word> cloze4Words, Model.Ai.Cloze4Result cloze4,
            int attempted, int correct, string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = cloze4Words.Select(w => w.headWord).ToList();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                var questionsData = cloze4.Questions.Select(q => new {
                    blank = q.Blank,
                    options = q.Options,
                    answer = q.Answer
                }).ToList();
                var cloze4Data = new { type = "cloze4", questions = questionsData };
                string questionsJson = jss.Serialize(cloze4Data);

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, cloze4.Text, cloze4.TextCN ?? "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveCloze4Log: " + ex.Message); }
        }

        /// <summary>持久化英译汉（考研 Part C）到 EssayLog 表（2026-11-18 / #143）。</summary>
        private static void SaveTransLog(List<Word> transWords, Model.Ai.TransPassage trans,
            int attempted, int correct, string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = transWords != null ? transWords.Select(w => w.headWord).ToList() : new List<string>();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                // questions 列复用：type=trans 标记题型；refer 是整段参考译文，points 是采分点（#146 整段形态）
                var transData = new { type = "trans", refer = trans.Reference, points = trans.Points };
                string questionsJson = jss.Serialize(transData);

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, trans.En, "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveTransLog: " + ex.Message); }
        }

        /// <summary>
        /// 判断字符串是否为数字
        /// </summary>
    }
}
