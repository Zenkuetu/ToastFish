using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Threading.Tasks;
using ToastFish.Model.SqliteControl;
using ToastFish.Model.Mp3;
using System.Threading;
using ToastFish.Model.Log;
using ToastFish.View;

namespace ToastFish.Model.PushControl
{
    class PushGoinWords : PushJpWords
    {
        // 当前推送单词的状态
        public static int WORD_NUMBER = 10;  // 单词数量

        public static void OrderGoin(Object Words)
        {
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null) return;
            IsLearningActive = true;
            PushWords.RoundAbort = false;
            try
            {
            WordType WordList = (WordType)Words;
            PushGoinWords pushGoinWords = new PushGoinWords();
            int Number = (int)WordList.Number;
            Select Query = new Select();
            List<GoinWord> GoinList = Query.GetGainWordList();
            if (GoinList.Count == 0)
            {
                pushGoinWords.PushMessage("五十音词库里没有单词");
                return;
            }
            int GoinProgress = Query.GetGoinProgress();
            List<GoinWord> TestList = new List<GoinWord>();

            CreateLog Log = new CreateLog();
            String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_五十音.xlsx";
            Log.OutputExcel(LogName, GoinList, "五十音");

            int remaining = Number;
            while (remaining > 0 && !PushWords.RoundAbort)
            {
                if (PushWords.RoundAbort) return;   // #155：Alt+Q 中断
                // #155：原来用 GoinList[GoinProgress - 1]，进度为 0 时直接越界；按进度取当前词并取模防越界
                int index = GoinProgress % GoinList.Count;
                if (index < 0) index = 0;
                GoinWord CurrentWord = GoinList[index];

                bool learned = false;
                while (!PushWords.RoundAbort)
                {
                    pushGoinWords.PushGoinWord(CurrentWord);
                    int rst = pushGoinWords.ProcessToastNotificationRecitation().Result;
                    if (rst == ABORT_SENTINEL) return;   // #155：中断哨兵
                    if (rst == 0) { learned = true; break; }
                    if (rst == 1) break;
                    if (rst == 2)
                    {
                        MUSIC temp = new MUSIC();
                        temp.FileName = ".\\Resources\\Goin\\" + CurrentWord.romaji + ".mp3";
                        temp.play();
                    }
                }
                if (PushWords.RoundAbort) return;
                if (learned)
                {
                    TestList.Add(CurrentWord);
                    Query.UpdateCount();
                    GoinProgress += 1;
                }
                // #155：每张卡（记住/跳过）都消耗一次配额，旧版按 GoinProgress<Limit 判断，全跳过会死循环
                remaining--;
            }
            pushGoinWords.PushMessage("背完了！接下来开始测验！");
            Thread.Sleep(3000);
            if (PushWords.RoundAbort) return;

            while (TestList.Count != 0 && !PushWords.RoundAbort)
            {
                if (PushWords.RoundAbort) return;
                Thread.Sleep(500);
                GoinWord CurrentWord = pushGoinWords.GetRandomGoinWord(TestList);
                List<GoinWord> FakeWordList = Query.GetTwoGoinRandomWords(CurrentWord);
                if (FakeWordList.Count < 2)
                {
                    TestList.Remove(CurrentWord);
                    continue;
                }

                Random Rd = new SafeRandom();
                int Type = Rd.Next(3);
                string RightAnswer = "";
                if (Type == 0)
                {
                    pushGoinWords.PushOneGoinWordQuestion_1(CurrentWord, FakeWordList[0], FakeWordList[1]);
                    RightAnswer = CurrentWord.hiragana;
                }
                else if (Type == 1)
                {
                    pushGoinWords.PushOneGoinWordQuestion_2(CurrentWord, FakeWordList[0], FakeWordList[1]);
                    RightAnswer = CurrentWord.katakana;
                }
                else
                {
                    pushGoinWords.PushOneGoinWordQuestion_3(CurrentWord, FakeWordList[0], FakeWordList[1]);
                    RightAnswer = CurrentWord.katakana;
                }

                pushGoinWords.QUESTION_CURRENT_STATUS = 2;
                while (pushGoinWords.QUESTION_CURRENT_STATUS == 2)
                {
                    int rst = pushGoinWords.ProcessToastNotificationQuestion().Result;
                    if (rst == ABORT_SENTINEL) return;   // #155：中断哨兵
                    if (rst == 1)
                        pushGoinWords.QUESTION_CURRENT_STATUS = 1;
                    else if (rst == 0)
                        pushGoinWords.QUESTION_CURRENT_STATUS = 0;
                    else if (rst == -1)
                        pushGoinWords.QUESTION_CURRENT_STATUS = -1;
                }
                if (PushWords.RoundAbort) return;

                if (pushGoinWords.QUESTION_CURRENT_STATUS == 1)
                {
                    TestList.Remove(CurrentWord);
                    Thread.Sleep(500);
                }
                else if (pushGoinWords.QUESTION_CURRENT_STATUS == 0)
                {
                    ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" + pushGoinWords.AnswerDict[pushGoinWords.QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + RightAnswer, 3000);
                    Thread.Sleep(3000);
                }
                else if (pushGoinWords.QUESTION_CURRENT_STATUS == -1)
                {
                    TestList.Remove(CurrentWord);   // #155：跳过，别让同一题无限重出
                }
            }
            pushGoinWords.PushMessage("结束了！恭喜！");
            }
            finally { IsLearningActive = false; ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation); }
        }

        public static void UnorderGoin(Object Num)
        {
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null) return;
            IsLearningActive = true;
            PushWords.RoundAbort = false;
            try
            {
            int Number = (int)Num;
            Select Query = new Select();
            PushGoinWords pushGoinWords = new PushGoinWords();
            List<GoinWord> AllList = Query.GetGainWordList();
            int GoinProgress = Math.Min(Query.GetGoinProgress(), AllList.Count);
            if (GoinProgress <= 0 || AllList.Count == 0)
            {
                pushGoinWords.PushMessage("当前五十音还没有学过的内容，先去学一轮再来测试吧");
                return;
            }
            // #155：旧版 GetGainWordList() 取的是全部 104 个五十音（未按学习进度过滤），会考到没学过的
            List<GoinWord> TestList = AllList.Take(GoinProgress).ToList();

            while (TestList.Count > Number)
            {
                Random Rd = new SafeRandom();
                int Index = Rd.Next(TestList.Count);
                TestList.RemoveAt(Index);
            }

            CreateLog Log = new CreateLog();
            String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_随机五十音.xlsx";
            Log.OutputExcel(LogName, TestList, "五十音");

            while (TestList.Count != 0)
            {
                if (PushWords.RoundAbort) break;   // #155：Alt+Q 中断
                Thread.Sleep(500);
                GoinWord CurrentWord = pushGoinWords.GetRandomGoinWord(TestList);
                List<GoinWord> FakeWordList = Query.GetTwoGoinRandomWords(CurrentWord);
                if (FakeWordList.Count < 2)
                {
                    TestList.Remove(CurrentWord);
                    continue;
                }

                Random Rd = new SafeRandom();
                int Type = Rd.Next(3);
                string RightAnswer = "";
                if (Type == 0)
                {
                    pushGoinWords.PushOneGoinWordQuestion_1(CurrentWord, FakeWordList[0], FakeWordList[1]);
                    RightAnswer = CurrentWord.hiragana;
                }
                else if (Type == 1)
                {
                    pushGoinWords.PushOneGoinWordQuestion_2(CurrentWord, FakeWordList[0], FakeWordList[1]);
                    RightAnswer = CurrentWord.katakana;
                }
                else
                {
                    pushGoinWords.PushOneGoinWordQuestion_3(CurrentWord, FakeWordList[0], FakeWordList[1]);
                    RightAnswer = CurrentWord.katakana;
                }

                pushGoinWords.QUESTION_CURRENT_STATUS = 2;
                while (pushGoinWords.QUESTION_CURRENT_STATUS == 2)
                {
                    int rst = pushGoinWords.ProcessToastNotificationQuestion().Result;
                    if (rst == ABORT_SENTINEL) return;   // #155：中断哨兵
                    if (rst == 1)
                        pushGoinWords.QUESTION_CURRENT_STATUS = 1;
                    else if (rst == 0)
                        pushGoinWords.QUESTION_CURRENT_STATUS = 0;
                    else if (rst == -1)
                        pushGoinWords.QUESTION_CURRENT_STATUS = -1;
                }
                if (PushWords.RoundAbort) break;

                if (pushGoinWords.QUESTION_CURRENT_STATUS == 1)
                {
                    TestList.Remove(CurrentWord);
                }
                else if (pushGoinWords.QUESTION_CURRENT_STATUS == 0)
                {
                    ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" + pushGoinWords.AnswerDict[pushGoinWords.QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + RightAnswer, 3000);
                    Thread.Sleep(3000);
                }
                else if (pushGoinWords.QUESTION_CURRENT_STATUS == -1)
                {
                    TestList.Remove(CurrentWord);   // #155：跳过，别让同一题无限重出
                }
            }
            pushGoinWords.PushMessage("结束了！恭喜！");
            }
            finally { IsLearningActive = false; ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation); }
        }

        /// <summary>#155：五十音样卡从已废弃的 UWP Toast 迁到应用内 WinForms 弹窗。</summary>
        public void PushGoinWord(GoinWord CurrentWord)
        {
            string OneLine = "平假名：" + CurrentWord.hiragana + "  片假名：" + CurrentWord.katakana;
            string TwoLine = "罗马音：" + CurrentWord.romaji;
            string displayText = OneLine + "‖‖" + TwoLine + "‖‖‖‖";
            NotificationForm.ShowWordPopup(
                displayText + "‖‖",
                new[] { "记住了！", "暂时跳过", "发音" },
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 2)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                },
                NotificationForm.TIMEOUT_WORD);
        }

        private void PushGoinQuestion(string title, string question, string A, string B, string C)
        {
            Random Rd = new SafeRandom();
            int AnswerIndex = Rd.Next(3);
            QUESTION_CURRENT_RIGHT_ANSWER = AnswerIndex;

            string[] pool = new[] { A, B, C };
            string[] ordered = new string[3];
            for (int i = 0; i < 3; i++)
                ordered[i] = "ABC"[i] + "." + pool[(i - AnswerIndex + 3) % 3];

            NotificationForm.ShowQuizPopup("五十音", title + "\n" + question, ordered,
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 2)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                });
        }

        public void PushOneGoinWordQuestion_1(GoinWord CurrentWord, GoinWord B, GoinWord C)
        {
            // 看罗马音选平假名
            PushGoinQuestion("选择平假名", CurrentWord.romaji, CurrentWord.hiragana, B.hiragana, C.hiragana);
        }

        public void PushOneGoinWordQuestion_2(GoinWord CurrentWord, GoinWord B, GoinWord C)
        {
            // 看平假名选片假名
            PushGoinQuestion("选择片假名", CurrentWord.hiragana, CurrentWord.katakana, B.katakana, C.katakana);
        }

        public void PushOneGoinWordQuestion_3(GoinWord CurrentWord, GoinWord B, GoinWord C)
        {
            // 看罗马音选片假名
            PushGoinQuestion("选择片假名", CurrentWord.romaji, CurrentWord.katakana, B.katakana, C.katakana);
        }

        public GoinWord GetRandomGoinWord(List<GoinWord> WordList)
        {
            Random Rd = new SafeRandom();
            int Index = Rd.Next(WordList.Count);
            return WordList[Index];
        }
    }
}
