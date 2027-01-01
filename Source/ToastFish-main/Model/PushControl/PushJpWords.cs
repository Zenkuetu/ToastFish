using System;
using System.Collections.Generic;
using ToastFish.Model.SqliteControl;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Speech.Synthesis;
using System.Threading;
using ToastFish.Model.Log;
using ToastFish.View;

namespace ToastFish.Model.PushControl
{
    class PushJpWords : PushWords
    {
        public JpWord GetRandomWord(List<JpWord> WordList)
        {
            Random Rd = new SafeRandom();
            int Index = Rd.Next(WordList.Count);
            return WordList[Index];
        }

        public string GetJapaneseVoiceName()
        {
            SpeechSynthesizer synth = new SpeechSynthesizer();
            foreach (InstalledVoice voice in synth.GetInstalledVoices())
            {
                VoiceInfo info = voice.VoiceInfo;
                if (info.Culture.IetfLanguageTag == "ja-JP")
                    return info.Name;
            }
            return "";
        }

        /// <summary>#155：日语单词弹窗从已废弃的 UWP Toast 迁到应用内 WinForms 弹窗。</summary>
        public void PushOneWord(JpWord CurrentWord)
        {
            string OneLine = CurrentWord.headWord + "  (" + CurrentWord.hiragana + ")";
            if (CurrentWord.Phone != -1)
                OneLine += "  重音：" + CurrentWord.Phone.ToString();
            string posTran = string.IsNullOrEmpty(CurrentWord.pos)
                ? CurrentWord.tranCN
                : CurrentWord.tranCN + "  " + CurrentWord.pos;
            string displayText = OneLine + "‖‖" + posTran + "‖‖‖‖";
            NotificationForm.ShowWordPopup(
                displayText + "‖‖",
                new[] { "记住了！", "暂时跳过..", "发音" },
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 2)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                },
                NotificationForm.TIMEOUT_WORD);
        }

        public void PushOneTransQuestion(JpWord CurrentWord, string B, string C)
        {
            string Question = CurrentWord.tranCN;
            string A = CurrentWord.headWord;

            Random Rd = new SafeRandom();
            int AnswerIndex = Rd.Next(3);
            QUESTION_CURRENT_RIGHT_ANSWER = AnswerIndex;

            // 按正确顺序排列选项 [A, B, C]，正确答案在 AnswerIndex 位置
            string[] ordered;
            if (AnswerIndex == 0)
                ordered = new[] { "A." + A, "B." + B, "C." + C };
            else if (AnswerIndex == 1)
                ordered = new[] { "A." + B, "B." + A, "C." + C };
            else
                ordered = new[] { "A." + C, "B." + B, "C." + A };

            // 2026-10-18：改用应用内弹窗出题（与英语随机测试一致）。
            // 原来用 UWP Toast 的按钮，但按钮激活要靠 ToastNotificationManagerCompat.OnActivated，
            // 日语流程从来没订阅过它（只有五十音订阅过），所以 toast 上的 A/B/C 点了没反应，
            // 只能靠 ALT+1/2/3 答题。
            NotificationForm.ShowQuizPopup("翻译", Question, ordered,
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 2)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                });
        }

        public static new void Recitation(Object Words)
        {
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null) return;
            IsLearningActive = true;
            PushWords.RoundAbort = false;
            try
            {
            WordType WordList = (WordType)Words;
            PushJpWords pushJpWords = new PushJpWords();
            Select Query = new Select();
            List<JpWord> RandomList;
            bool ImportFlag = true;

            if (WordList.JpWordList == null)
            {
                RandomList = Query.GetRandomJpWordList((int)WordList.Number);
                ImportFlag = false;
            }
            else
            {
                RandomList = WordList.JpWordList;
            }

            if (RandomList.Count == 0 && ImportFlag == false)
            {
                pushJpWords.PushMessage("好..好像词库里没有单词了，您就是摸鱼之王！");
                return;
            }
            else if (RandomList.Count == 0 && ImportFlag == true)
            {
                return;
            }
            List<JpWord> CopyList = pushJpWords.Clone<JpWord>(RandomList);

            if (ImportFlag == false)
            {
                CreateLog Log = new CreateLog();
                String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_日语.xlsx";
                Log.OutputExcel(LogName, RandomList, "日语");
            }
            
            JpWord CurrentWord = new JpWord();
            while (CopyList.Count != 0)
            {
                if (PushWords.RoundAbort) return;   // #155：Alt+Q 中断
                if (pushJpWords.WORD_CURRENT_STATUS != 3)
                    CurrentWord = pushJpWords.GetRandomWord(CopyList);
                pushJpWords.PushOneWord(CurrentWord);

                pushJpWords.WORD_CURRENT_STATUS = 2;
                while (pushJpWords.WORD_CURRENT_STATUS == 2)
                {
                    int rst = pushJpWords.ProcessToastNotificationRecitation().Result;
                    if (rst == ABORT_SENTINEL) return;   // #155：中断哨兵
                    if (rst == 0)
                    {
                        pushJpWords.WORD_CURRENT_STATUS = 1;
                    }
                    else if (rst == 1)
                    {
                        pushJpWords.WORD_CURRENT_STATUS = 0;
                    }
                    else if (rst == 2)
                    {
                        pushJpWords.WORD_CURRENT_STATUS = 3;
                        SpeechSynthesizer synth = new SpeechSynthesizer();
                        try
                        {
                            synth.SelectVoice(pushJpWords.GetJapaneseVoiceName());
                        }
                        catch
                        {

                        }
                        synth.SpeakAsync(CurrentWord.hiragana);
                    }
                }
                if (PushWords.RoundAbort) return;
                if (pushJpWords.WORD_CURRENT_STATUS == 1)
                {
                    if (ImportFlag == false)
                    {
                        Query.UpdateWord(CurrentWord.wordRank);
                        Query.UpdateCount();
                    }
                    CopyList.Remove(CurrentWord);
                }
                else if (pushJpWords.WORD_CURRENT_STATUS == 0)
                {
                    // #155：旧版「暂时跳过」不移出 CopyList，词少时会无限原地打转；跳过就该离开本轮
                    CopyList.Remove(CurrentWord);
                }
            }
            pushJpWords.PushMessage("背完了！接下来开始测验！");
            Thread.Sleep(3000);
            if (PushWords.RoundAbort) return;


            while (RandomList.Count != 0)
            {
                if (PushWords.RoundAbort) return;
                Thread.Sleep(500);
                CurrentWord = pushJpWords.GetRandomWord(RandomList);
                // #107（3.4.4）：干扰词排除同义词，避免题目出现两个正确答案
                List<JpWord> FakeWordList = Query.GetRandomJpWords(2, CurrentWord);
                if (FakeWordList.Count < 2)
                {
                    RandomList.Remove(CurrentWord);
                    continue;
                }

                pushJpWords.PushOneTransQuestion(CurrentWord, FakeWordList[0].headWord, FakeWordList[1].headWord);

                pushJpWords.QUESTION_CURRENT_STATUS = 2;
                while (pushJpWords.QUESTION_CURRENT_STATUS == 2)
                {
                    int rst = pushJpWords.ProcessToastNotificationQuestion().Result;
                    if (rst == ABORT_SENTINEL) return;   // #155：中断哨兵
                    if (rst == 1)
                        pushJpWords.QUESTION_CURRENT_STATUS = 1;
                    else if (rst == 0)
                        pushJpWords.QUESTION_CURRENT_STATUS = 0;
                    else if (rst == -1)
                        pushJpWords.QUESTION_CURRENT_STATUS = -1;
                }
                if (PushWords.RoundAbort) return;

                if (pushJpWords.QUESTION_CURRENT_STATUS == 1)
                {
                    RandomList.Remove(CurrentWord);
                    Thread.Sleep(500);
                }
                else if (pushJpWords.QUESTION_CURRENT_STATUS == 0)
                {
                    //CopyList.Remove(CurrentWord);
                    ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" + pushJpWords.AnswerDict[pushJpWords.QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + CurrentWord.headWord, 3000);
                    Thread.Sleep(3000);
                }
                else if (pushJpWords.QUESTION_CURRENT_STATUS == -1)
                {
                    // #155：弹窗人间蒸发/超时被跳过时如果什么都不做，会无限重出同一题
                    RandomList.Remove(CurrentWord);
                }
            }

            pushJpWords.PushMessage("结束了！恭喜！");
            }
            finally { IsLearningActive = false; ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation); }
        }

        public static new void UnorderWord(Object Num)
        {
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null) return;
            IsLearningActive = true;
            PushWords.RoundAbort = false;
            try
            {
            int Number = (int)Num;
            Select Query = new Select();
            PushJpWords pushJpWords = new PushJpWords();

            // 2026-10-18：一个词都没学过时不该开始随机测试（旧版会从整本词库抽，包括没学过的词）
            if (Query.GetLearnedWordCount() == 0)
            {
                pushJpWords.PushMessage("当前词库还没有学过的单词，先去学一轮再来测试吧");
                return;
            }

            List<JpWord> TestList = Query.GetRandomLearnedJpWords(Number);
            if (TestList.Count == 0)
            {
                pushJpWords.PushMessage("当前词库还没有学过的单词，先去学一轮再来测试吧");
                return;
            }

            CreateLog Log = new CreateLog();
            String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_随机日语单词.xlsx";
            Log.OutputExcel(LogName, TestList, "日语");

            JpWord CurrentWord = new JpWord();

            while (TestList.Count != 0)
            {
                if (PushWords.RoundAbort) break;   // #155：Alt+Q 中断
                Thread.Sleep(500);
                CurrentWord = pushJpWords.GetRandomWord(TestList);
                // #107（3.4.4）：干扰词排除同义词，避免题目出现两个正确答案
                List<JpWord> FakeWordList = Query.GetRandomJpWords(2, CurrentWord);
                if (FakeWordList.Count < 2)
                {
                    TestList.Remove(CurrentWord);
                    continue;
                }

                pushJpWords.PushOneTransQuestion(CurrentWord, FakeWordList[0].headWord, FakeWordList[1].headWord);

                pushJpWords.QUESTION_CURRENT_STATUS = 2;
                while (pushJpWords.QUESTION_CURRENT_STATUS == 2)
                {
                    int rst = pushJpWords.ProcessToastNotificationQuestion().Result;
                    if (rst == ABORT_SENTINEL) return;   // #155：中断哨兵
                    if (rst == 1)
                        pushJpWords.QUESTION_CURRENT_STATUS = 1;
                    else if (rst == 0)
                        pushJpWords.QUESTION_CURRENT_STATUS = 0;
                    else if (rst == -1)
                        pushJpWords.QUESTION_CURRENT_STATUS = -1;
                }
                if (PushWords.RoundAbort) break;

                if (pushJpWords.QUESTION_CURRENT_STATUS == 1)
                {
                    TestList.Remove(CurrentWord);
                    Thread.Sleep(500);
                }
                else if (pushJpWords.QUESTION_CURRENT_STATUS == 0)
                {
                    //CopyList.Remove(CurrentWord);
                    ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" + pushJpWords.AnswerDict[pushJpWords.QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + CurrentWord.headWord, 3000);
                    Thread.Sleep(3000);
                }
                else if (pushJpWords.QUESTION_CURRENT_STATUS == -1)
                {
                    TestList.Remove(CurrentWord);   // #155：跳过，别让同一题无限重出
                }
            }
            pushJpWords.PushMessage("结束了！恭喜！");
            }
            finally { IsLearningActive = false; ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation); }
        }
    }
}
