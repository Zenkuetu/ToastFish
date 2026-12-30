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
        private static int AwaitAnswer(TaskCompletionSource<int> Tcs, int strandedValue, LearningRound round = null)
        {
            bool seenPopup = false;
            while (true)
            {
                Tcs.Task.Wait(60);   // #123：轮询间隔减半，按键后到下一题少 0~60ms 死等
                if (Tcs.Task.IsCompleted) return Tcs.Task.Result;
                if (IsRoundAborted(round)) return AnswerSignals.Abort;   // 显式轮次 token 优先，旧入口仍看兼容标志
                if (NotificationForm.HasAnyLivePopup) seenPopup = true;
                else if (seenPopup) return strandedValue;
            }
        }

        /// <summary>
        /// 推送单词的Task
        /// </summary>
        public Task<int> ProcessToastNotificationRecitation()
        {
            var Tcs = new TaskCompletionSource<int>();

            using (HotKeytObservable.Subscribe(events =>
            {
                switch (events)
                {
                    case "1": Tcs.TrySetResult(0); break;
                    case "2": Tcs.TrySetResult(1); break;
                    case "3": Tcs.TrySetResult(2); break;
                }
            }))
            {
                return Task.FromResult(AwaitAnswer(Tcs, 0, null));
            }
        }

        /// <summary>兼容入口（旁路子类/旧调用方）。</summary>
        public Task<int> ProcessToastNotificationRecitationSM2()
        {
            return ProcessToastNotificationRecitationSM2(null);
        }

        internal Task<int> ProcessToastNotificationRecitationSM2(LearningRound round)
        {
            var Tcs = new TaskCompletionSource<int>();

            using (HotKeytObservable.Subscribe(events =>
            {
                switch (events)
                {
                    case "1": Tcs.TrySetResult(1); break;
                    case "2": Tcs.TrySetResult(2); break;
                    case "3": Tcs.TrySetResult(3); break;
                    case "4": Tcs.TrySetResult(4); break;
                    case "S": Tcs.TrySetResult(0); break;
                }
            }))
            {
                return Task.FromResult(AwaitAnswer(Tcs, 0, round));
            }
        }

        /// <summary>
        /// 推送问题的Task
        /// </summary>
        public Task<int> ProcessToastNotificationQuestion()
        {
            return ProcessToastNotificationQuestion(null);
        }

        internal Task<int> ProcessToastNotificationQuestion(LearningRound round)
        {
            var Tcs = new TaskCompletionSource<int>();

            using (HotKeytObservable.Subscribe(events =>
            {
                int Ans = -1;
                switch (events)
                {
                    case "1": Ans = 0; break;
                    case "2": Ans = 1; break;
                    case "3": Ans = 2; break;
                    case "4": Ans = 3; break;
                }
                if (Ans >= 0)
                {
                    Tcs.TrySetResult(Ans == QUESTION_CURRENT_RIGHT_ANSWER ? 1 : 0);
                    // #98（3.4.2）：热键作答后立刻关掉这道题的弹窗。
                    // 原来要等下一题出来才关（中间还有 0.3~3.5 秒的 Sleep），这段空档里
                    // 题目还挂在屏幕上但已经没有订阅者了，用户再按 ALT+2 会被静默丢弃，
                    // 看起来就像「按了没反应」。答完就消失，视觉上也不会再误导。
                    NotificationForm.CloseCurrent();
                }
            }))
            {
                return Task.FromResult(AwaitAnswer(Tcs, -1, round));  // #94：弹窗人间蒸发时跳过此题
            }
        }

        /// <summary>
        /// 设置单词数量的Task
        /// </summary>
        public Task<int> ProcessToastNotificationSetNumber()
        {
            var Tcs = new TaskCompletionSource<int>();

            // 使用 MessageBox 输入代替 UWP Toast 文本输入
            UIDispatcher?.BeginInvoke(new Action(() =>
            {
                string input = Microsoft.VisualBasic.Interaction.InputBox(
                    "这次要背多少个？", "ToastFish - 设置单词数量", "10");
                if (int.TryParse(input, out int num) && num > 0)
                {
                    WORD_NUMBER_STRING = num.ToString();
                    Tcs.TrySetResult(1);
                }
                else
                {
                    Tcs.TrySetResult(0);
                }
            }));

            return Tcs.Task;
        }

        /// <summary>
        /// 设置单词数量
        /// </summary>
        public void SetWordNumber()
        {
            string input = Microsoft.VisualBasic.Interaction.InputBox(
                "这次要背多少个？(可选: 5/10/15/20)", "ToastFish - 单词个数",
                Select.WORD_NUMBER.ToString());
            if (int.TryParse(input, out int num) && num > 0)
            {
                Select.WORD_NUMBER = num;
                Select Temp = new Select();
                Temp.UpdateNumber(Select.WORD_NUMBER);
                PushMessage("已设置单词数量为：" + num);
            }
        }


        public void PushWaitAllQuestions(List<Word> RandomList, List<Word> AllWordList)
        {
            PushWaitAllQuestions(RandomList, AllWordList, null);
        }

        internal void PushWaitAllQuestions(List<Word> RandomList, List<Word> AllWordList, LearningRound round)
        {
            /* 背诵结束 */
            //中译英
            List<Word> CopyList = Clone<Word>(RandomList);
            Word CurrentWord;
            CopyList.RemoveAll(word =>
            {
                bool result = false;
                if (word.question != null && word.question != "")
                    result = true;
                return result;
            });
            Debug.WriteLine($"开始翻译选择 @{DateTime.Now}");
            while (CopyList.Count != 0)
            {
                if (IsRoundAborted(round)) return;   // #155：Alt+Q 中断，立刻停止出题
                // // History.Clear()
                Thread.Sleep(QUIZ_GAP_MS);   // #123：原来每题先干等 0.5 秒
                CurrentWord = CopyList[0];

                // #153：拼写题与三选一按题随机二选一（各 50%）。拼写题是**替换**掉这道三选一，
                // 不新增题量、不额外停顿，所以一轮的总长度不变；答错同样重排到队尾（与三选一一致）。
                if (CanSpell(CurrentWord) && new SafeRandom().Next(2) == 0)
                {
                    bool spellOk = PushWaitSpellQuestion(CurrentWord, round);
                    if (IsRoundAborted(round)) return;   // #155：中断后别弹「错误 正确答案」
                    if (spellOk)
                    {
                        CopyList.RemoveAt(0);
                        Thread.Sleep(QUIZ_RIGHT_GAP_MS);
                    }
                    else
                    {
                        // 拼写题没有 A/B/C 选项，正确答案直接给单词本身
                        ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" + CurrentWord.headWord, WRONG_MSG_MS);
                        CopyList.RemoveAt(0);
                        CopyList.Add(CurrentWord);
                        Thread.Sleep(WRONG_MSG_MS);
                    }
                    continue;
                }

                List<Word> rndWords;
                if (RandomList.Count >= 10)
                    rndWords = GetTransQuestionDistractors(CurrentWord, RandomList, 2);
                else
                    rndWords = GetTransQuestionDistractors(CurrentWord, AllWordList, 2);

                // #107：词库小到凑不出两个干扰词时跳过这道题，别让索引越界
                if (rndWords.Count < 2)
                {
                    CopyList.RemoveAt(0);
                    continue;
                }

                bool result = PushWaitTransQuestion(CurrentWord, rndWords[0].headWord, rndWords[1].headWord, round);
                if (IsRoundAborted(round)) return;   // #155：中断后别弹错误提示/重排
                if (result)
                {
                    CopyList.RemoveAt(0);
                    Thread.Sleep(QUIZ_RIGHT_GAP_MS);
                }
                else
                {
                    //CopyList.Remove(CurrentWord);
                    // #123：提示条时长与等待时长必须一致，否则提示消失后会出现 2~3 秒空白
                    ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" + AnswerDict[QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + CurrentWord.headWord, WRONG_MSG_MS);
                    CopyList.RemoveAt(0);
                    CopyList.Add(CurrentWord);
                    Thread.Sleep(WRONG_MSG_MS);
                }
            }
            //填空题
            CopyList = Clone<Word>(RandomList);
            CopyList.RemoveAll(word =>
            {
                bool result = false;
                if (word.question == null || word.question == "")
                    result = true;
                return result;
            });
            Debug.WriteLine($"开始填空 @{DateTime.Now}");
            while (CopyList.Count != 0)
            {
                if (IsRoundAborted(round)) return;   // #155：Alt+Q 中断，立刻停止填空题
                // // History.Clear()
                //CurrentWord = GetRandomWord(CopyList);
                CurrentWord = CopyList[0];
                QUESTION_CURRENT_RIGHT_ANSWER = int.Parse(CurrentWord.rightIndex) - 1;
                // #123：这里原本还调了一次 PushOneQuestion，而 PushWaitFillQuestion 内部又调一次，
                // 等于同一道题连推两个弹窗（第一个刚显示就被下一个顶掉，肉眼看到闪一下）。
                bool isFinished = PushWaitFillQuestion(CurrentWord, round);
                if (IsRoundAborted(round)) return;   // #155：中断后别弹错误提示/重排

                if (isFinished)
                {
                    CopyList.RemoveAt(0);
                    // CopyList.Remove(CurrentWord);
                    //Thread.Sleep(500);
                }
                else
                {
                    //RandomList.Remove(CurrentWord);
                    string explainText = "错误, 正确答案：" + AnswerDict[QUESTION_CURRENT_RIGHT_ANSWER.ToString()];
                    if (!string.IsNullOrEmpty(CurrentWord.explain))
                        explainText += "\n" + CurrentWord.explain;
                    // #123：同样是「提示条显示多久就等多久」（原来 5 秒 + 睡 6 秒）
                    ToastBridge.ShowMessage("ToastFish", explainText, FILL_WRONG_MSG_MS);
                    Thread.Sleep(FILL_WRONG_MSG_MS);
                    CopyList.RemoveAt(0);
                    CopyList.Add(CurrentWord);
                }
            }
            // // History.Clear()

        }

        /// <summary>
        /// 推送一道选择题
        /// </summary>
        public bool PushWaitFillQuestion(Word CurrentWord)
        {
            return PushWaitFillQuestion(CurrentWord, null);
        }

        internal bool PushWaitFillQuestion(Word CurrentWord, LearningRound round)
        {
            bool isFinished = false;
            int rst = -1;
            PushOneQuestion(CurrentWord);
            try
            {
                var task = ProcessToastNotificationQuestion(round);
                rst = task.Result;
            }
            catch (Exception e)
            {
                Debug.WriteLine(e.Message);
            }
            if (rst == 1)
                isFinished = true;
            return isFinished;
        }

        public void PushOneQuestion(Word CurrentWord)
        {
            string Question = CurrentWord.question;
            string A = CurrentWord.choiceIndexOne;
            string B = CurrentWord.choiceIndexTwo;
            string C = CurrentWord.choiceIndexThree;
            string D = CurrentWord.choiceIndexFour;

            NotificationForm.ShowQuizPopup("选择题", Question,
                new[] { A, B, C, D },
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 3)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                });
        }

        /// <summary>
        /// 推送翻译问题
        /// </summary>
        public bool PushWaitTransQuestion(Word CurrentWord, string headWord1, string headWord2)
        {
            return PushWaitTransQuestion(CurrentWord, headWord1, headWord2, null);
        }

        internal bool PushWaitTransQuestion(Word CurrentWord, string headWord1, string headWord2, LearningRound round)
        {
            bool isFinshed = false;
            int rst = -1;
            PushOneTransQuestion(CurrentWord, headWord1, headWord2);

            try
            {
                var task = ProcessToastNotificationQuestion(round);
                rst = task.Result;
            }
            catch (Exception e)
            {
                Debug.WriteLine(e.Message);
            }
            if (rst == 1)
                isFinshed = true;
            return isFinshed;
        }

        /// <summary>
        /// #153：这个词能不能出拼写题。只有纯 A~Z 字母、长度 3~20 的词才适合逐字母填空；
        /// 带空格 / 连字符 / 撇号的词组（in terms of、well-being、o'clock）继续走三选一，
        /// 否则用户根本不知道空格该不该打。
        /// </summary>
        private static bool CanSpell(Word w)
        {
            if (w == null || string.IsNullOrEmpty(w.headWord)) return false;
            string s = w.headWord.Trim();
            if (s.Length < 3 || s.Length > 20) return false;
            foreach (char c in s)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) return false;
            return true;
        }

        /// <summary>
        /// #153 拼写题：弹窗给中文释义 + 与单词等长的下划线，用户键入完整单词。
        /// 返回值与 PushWaitTransQuestion 一致：true = 拼对（拼错/跳过/超时都算错，重排队尾）。
        /// </summary>
        public bool PushWaitSpellQuestion(Word CurrentWord)
        {
            return PushWaitSpellQuestion(CurrentWord, null);
        }

        internal bool PushWaitSpellQuestion(Word CurrentWord, LearningRound round)
        {
            var Tcs = new TaskCompletionSource<int>();
            string posTran = string.IsNullOrEmpty(CurrentWord.pos)
                ? CurrentWord.tranCN
                : CurrentWord.pos + " " + CurrentWord.tranCN;

            NotificationForm.ShowSpellPopup("拼写", posTran, CurrentWord.headWord.Trim(),
                r => Tcs.TrySetResult(r));

            int rst = AwaitAnswer(Tcs, -1, round);
            NotificationForm.CloseCurrent();   // #98：答完立刻收掉弹窗（FinishSpell 已关，这里兜底）
            return rst == 0;
        }

        public void PushOneTransQuestion(Word CurrentWord, string B, string C)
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

            NotificationForm.ShowQuizPopup("翻译", Question, ordered,
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 2)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                });
        }

        /// <summary>
        /// 等待微阅读弹窗的用户操作："1"=开始测验, "RT"=超时跳过
        /// </summary>
        public async Task<int> ProcessToastNotificationReading()
        {
            var Tcs = new TaskCompletionSource<int>();

            using (HotKeytObservable.Subscribe(events =>
            {
                switch (events)
                {
                    case "1": Tcs.TrySetResult(1); break;
                    case "RT": Tcs.TrySetResult(0); break;
                }
            }))
            {
                return await Tcs.Task;
            }
        }

        /// <summary>
        /// AI 生成超过 180 秒时询问用户是否继续等待（2026-09-01 新增）。
        /// 返回 true=继续等待，false=立即终止。弹窗超时/异常默认「继续等待」，不打断学习。
        /// </summary>
        private static bool AskContinueOrAbort()
        {
            try
            {
                Task<int> t = ToastBridge.ShowInteractive(
                    "AI 生成时间较长",
                    "已超过 3 分钟仍未完成，是否继续等待？",
                    new[] { "继续等待", "立即终止" }, 30000);
                if (!t.Wait(35000)) return true;   // 弹窗未正常返回：兜底继续等待
                return t.Result != 1;               // 0=继续、-1=超时未点 → 继续；1=立即终止
            }
            catch { return true; }
        }

        public List<Word> Clone<Word>(List<Word> RealObject)
        {
            using (Stream objStream = new MemoryStream())
            {
                //利用 System.Runtime.Serialization序列化与反序列化完成引用对象的复制
                IFormatter formatter = new BinaryFormatter();
                formatter.Serialize(objStream, RealObject);
                objStream.Seek(0, SeekOrigin.Begin);
                return (List<Word>)formatter.Deserialize(objStream);
            }
        }
    }
}
