using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using ToastFish.Model.Log;
using ToastFish.Model.SqliteControl;
using ToastFish.Model.SM2plus;
using ToastFish.Model.StudyLog;

namespace ToastFish.Model.PushControl
{
    /// <summary>正常完成路径的收尾边界；不处理提前中断（保持旧行为：不补写未结算词卡）。</summary>
    internal static class RoundSettlement
    {
        /// <summary>补弹本轮末张卡的 3/4 预览，再把 Finished/Learning/Leftover 写入并尝试首次成绩结算。</summary>
        public static void WriteWordCards(Select query, LearningRound round, System.Data.SQLite.SQLiteTransaction testTx)
        {
            PushWords.FlushPendingWordPeek(round);
            Debug.WriteLine($"更新数据库 @{DateTime.Now}");
            query.updateCardDateBase(round.FinishedCards);
            query.updateCardDateBase(round.LearningCards);
            if (round.LeftoverCards.Count > 0) query.updateCardDateBase(round.LeftoverCards);
            query.SyncCountTable();
            Debug.WriteLine($"数据库更新完毕 @{DateTime.Now}");
            FlushStudyLogOnce(testTx);
        }

        internal static void FlushStudyLogOnce(System.Data.SQLite.SQLiteTransaction testTx)
        {
            if (testTx == null)
            {
                try { StudyLogManager.FlushPendingStudyLog(); }
                catch (Exception ex) { Debug.WriteLine("#133 结算学习日志失败: " + ex.Message); }
            }
        }

        /// <summary>测验（仅提醒，不改 SM2）→ 微阅读（可能独立回写）→ 二次结算/收尾提示/仪表盘/Excel。</summary>
        public static void PresentAfterLearning(PushWords pushWords, Select query, LearningRound round, System.Data.SQLite.SQLiteTransaction testTx)
        {
            List<Card> FinishedCardLst = round.FinishedCards;
            FinishedCardLst.Sort((b, a) => a.percentOverdue.CompareTo(b.percentOverdue));
            List<Word> RandomList = new List<Word>();
            List<Word> AllFinshedWordList = new List<Word>();
            foreach (var cardi in FinishedCardLst)
            {
                AllFinshedWordList.Add(cardi.word);
                if (cardi.lastScore != Parameters.Easy) RandomList.Add(cardi.word);
            }
            if (RandomList.Count > 0)
            {
                pushWords.PushWaitAllQuestions(RandomList, (List<Word>)query.AllWordList, round);
            }
            try { pushWords.PushMiniReading(AllFinshedWordList, (List<Word>)query.AllWordList, FinishedCardLst, round); }
            catch (Exception ex) { Debug.WriteLine("微阅读异常: " + ex.Message); }
            FlushStudyLogOnce(testTx);
            pushWords.PushMessage("结束了！恭喜！");
            Task.Run(() => PushWords.RefreshDashboard());
            if (Select.AUTO_LOG != 0)
            {
                CreateLog Log = new CreateLog();
                String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_英语.xlsx";
                Log.OutputExcel(LogName, AllFinshedWordList, "英语");
            }
        }

        /// <summary>仅回滚本轮 testTx，之后由 finally 释放学习活跃标志；正常模式无操作。</summary>
        public static void RollbackTestTransaction(LearningRound round)
        {
            if (round.TestTransaction != null)
            {
                try { round.TestTransaction.Rollback(); }
                catch (Exception ex) { Debug.WriteLine("TestTx Rollback failed: " + ex.Message); }
                try { round.TestTransaction.Dispose(); } catch { }
                round.TestTransaction = null;
                ToastBridge.ShowMessage("ToastFish", "✅ 测试模式 — 数据已回滚，本轮学习未保存");
            }
        }
    }
}
