using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ToastFish.Model.Log;
using ToastFish.Model.SqliteControl;
using ToastFish.View;

namespace ToastFish.Model.PushControl
{
    class PushCustomizeWords : PushWords
    {
        /// <summary>#155：自定义词弹窗从已废弃的 UWP Toast 迁到应用内 WinForms 弹窗。</summary>
        public static void PushOneWord(CustomizeWord CurrentWord)
        {
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(CurrentWord.secondLine)) lines.Add(CurrentWord.secondLine);
            if (!string.IsNullOrEmpty(CurrentWord.thirdLine)) lines.Add(CurrentWord.thirdLine);
            if (!string.IsNullOrEmpty(CurrentWord.fourthLine)) lines.Add(CurrentWord.fourthLine);
            string body = (CurrentWord.firstLine ?? "") + "‖‖" + string.Join("\n", lines) + "‖‖‖‖";
            NotificationForm.ShowWordPopup(
                body + "‖‖",
                new[] { "记住了！", "暂时跳过.." },
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 1)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                },
                NotificationForm.TIMEOUT_WORD);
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
            PushCustomizeWords pushCustomizeWords = new PushCustomizeWords();
            List<CustomizeWord> RandomList;

            if (WordList.CustWordList == null)
                return;
            else
                RandomList = WordList.CustWordList;

            if (RandomList.Count == 0)
                return;

            CustomizeWord CurrentWord = new CustomizeWord();
            while (RandomList.Count != 0)
            {
                if (PushWords.RoundAbort) return;   // #155：Alt+Q 中断
                CurrentWord = RandomList[0];
                PushOneWord(CurrentWord);

                pushCustomizeWords.WORD_CURRENT_STATUS = 2;
                while (pushCustomizeWords.WORD_CURRENT_STATUS == 2)
                {
                    int rst = pushCustomizeWords.ProcessToastNotificationRecitation().Result;
                    if (rst == ABORT_SENTINEL) return;   // #155：中断哨兵
                    if (rst == 0)
                    {
                        pushCustomizeWords.WORD_CURRENT_STATUS = 1;
                    }
                    else if (rst == 1)
                    {
                        pushCustomizeWords.WORD_CURRENT_STATUS = 0;
                    }
                }
                if (PushWords.RoundAbort) return;
                // #155：旧版跳过会把词加回队尾，只剩一个词时按「暂时跳过」永远跳不出去；跳过即离开本轮
                RandomList.Remove(CurrentWord);
            }
            pushCustomizeWords.PushMessage("背完了！");
            }
            finally { IsLearningActive = false; ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation); }
        }
    }
}
