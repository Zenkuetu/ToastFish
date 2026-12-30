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
        private static double ScoreOfAnswer(int answer)
        {
            return AnswerSignals.ScoreOfRating(answer);
        }
        /// <summary>
        /// #136 过关预览用：单词 + 音标 + 释义 + 词组搭配（‖ 分隔，字段顺序与 ShowWordPopup 一致）。
        /// 例句不再塞进预览 —— 预览只挂 3 秒，塞满例句会把浮层撑到左边甚至下方，反而看不清词组。
        /// </summary>
        private static string WordPeekText(Word w)
        {
            string phoneme = PhonemeOf(w);
            string phonemePart = string.IsNullOrEmpty(phoneme) ? "" : "  /" + phoneme + "/";
            string posTran = string.IsNullOrEmpty(w.pos) ? w.tranCN : w.pos + " " + w.tranCN;
            string phrase = w.phrase ?? "";
            string phraseCN = w.phraseCN ?? "";
            return w.headWord + "‖" + phonemePart + "‖" + (posTran ?? "")
                + "‖‖‖" + phrase + "‖" + phraseCN + "‖‖";
        }

        /// <summary>#136 异步播放（不阻塞弹窗），弹窗刚出现时用</summary>
        private static void PlayWordSoundAsync(string saveName, string urlParam, string headWord)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<string> mp3List = new List<string>();
                mp3List.Add(saveName);
                mp3List.Add(urlParam);
                bool isOK = Download.DownloadMp3.PlayMp3(mp3List);
                if (isOK == false)
                {
                    SpeechSynthesizer synth = new SpeechSynthesizer();
                    synth.SpeakAsync(headWord);
                }
            });
        }

        /// <summary>#136 同步播放：重播当前词时用（等它播完再重弹，避免和下一次自动发音叠在一起）</summary>
        private static void PlayWordSoundNow(string saveName, string urlParam, string headWord)
        {
            List<string> mp3List = new List<string>();
            mp3List.Add(saveName);
            mp3List.Add(urlParam);
            bool isOK = Download.DownloadMp3.PlayMp3(mp3List);
            if (isOK == false)
            {
                SpeechSynthesizer synth = new SpeechSynthesizer();
                synth.SpeakAsync(headWord);
            }
        }

        /// <summary>
        /// #139 收尾补弹一次：最后一张卡按了 3/4，预览本来要等「下一张卡的单词窗」才出现 ——
        /// 本轮没有下一张卡，于是一次都不弹（用户实报）。卡片全部处理完、测验开始前补出来。
        /// 用按 3/4 时记下的弹窗矩形定位，3 秒自消；测验窗的 CloseMessageOverlays 不会收它。
        /// </summary>
        internal static void FlushPendingWordPeek(LearningRound round)
        {
            if (round == null) return;
            string text; System.Drawing.Rectangle rect;
            if (!round.PendingPeek.TryConsume(out text, out rect)) return;
            if (string.IsNullOrEmpty(text)) return;
            try { NotificationForm.ShowWordPreviewAbove(text, NotificationForm.TIMEOUT_PREVIEW, rect); }
            catch (Exception ex) { Debug.WriteLine("#139 收尾预览失败: " + ex.Message); }
        }

        /// <summary>兼容公开签名：直接调用方没有显式轮次时使用单独的取消/预览作用域。</summary>
        public double pushCard(Card card, Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards)
        {
            return pushCard(card, cardstatus, numNewCards, numLearingCards, numReviewedCards, null);
        }

        internal double pushCard(Card card, Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards, LearningRound round)
        {

            Word CurrentWord = card.word;
            string word_pron, word_save_name;
            AccentVoice(CurrentWord.headWord, out word_save_name, out word_pron);

            // #136 两段式记忆（默认开，托盘「参数设置 → 两步记忆」可关）：
            //   第一段弹窗只有单词+音标；按 1/2 → 展开完整释义、再按一次（两次按键都计分）；
            //   按 3/4 → 直接过关，下一张单词窗弹出时在它上方浮 3 秒「单词+释义」。
            bool recallMode = Select.RECALL_MODE != 0;
            if (IsRoundAborted(round)) return AnswerSignals.Abort;   // 上一刻已被要求中断，别再弹新卡

            while (true)
            {
                bool showPreview = false;
                string peekText = null;
                System.Drawing.Rectangle peekRect = System.Drawing.Rectangle.Empty;
                PendingPeekState peek = round != null ? round.PendingPeek : _legacyClockPeek;
                if (peek != null && peek.TryConsume(out peekText, out peekRect)) showPreview = true;

                // 先弹窗，再播语音
                PushOneWordSM2(CurrentWord, cardstatus, numNewCards, numLearingCards, numReviewedCards, recallMode);
                if (showPreview)
                {
                    // 下一张卡已经弹出来了（正常路径）→ 沿用「挂在当前弹窗正上方」；
                    // 只有它没弹出来（收尾路径）才用记下的矩形（#139）
                    System.Drawing.Rectangle liveRect = NotificationForm.CaptureCurrentPopupBounds();
                    NotificationForm.ShowWordPreviewAbove(
                        string.IsNullOrEmpty(peekText) ? WordPeekText(CurrentWord) : peekText,
                        NotificationForm.TIMEOUT_PREVIEW,
                        liveRect == System.Drawing.Rectangle.Empty ? peekRect : System.Drawing.Rectangle.Empty);
                }

                // #139：按 3/4 时单词窗马上就会被关掉，矩形得趁现在还活着先记下来
                System.Drawing.Rectangle wordRect = NotificationForm.CaptureCurrentPopupBounds();

                if (Select.AUTO_PLAY != 0)
                    PlayWordSoundAsync(word_save_name, word_pron, CurrentWord.headWord);

                int answer;
                try
                {
                    var task = this.ProcessToastNotificationRecitationSM2(round);
                    answer = task.Result;
                }
                catch (Exception e)
                {
                    Debug.WriteLine(e.Message);
                    return ABORT_SENTINEL;   // #155：异常按中断处理，不弹「卡题出错」框
                }

                if (answer == ABORT_SENTINEL) return ABORT_SENTINEL;   // #155：Alt+Q 中断，立刻收手

                if (answer == 0)
                {
                    // 「S」键或弹窗人间蒸发：重播并重弹当前词（旧行为）
                    PlayWordSoundNow(word_save_name, word_pron, CurrentWord.headWord);
                    continue;
                }

                if (recallMode && (answer == 1 || answer == 2))
                {
                    // 第二阶段：释义已展开，再等一次按键；第二下按什么算什么
                    int answer2 = 0;
                    while (answer2 == 0)
                    {
                        PushOneWordSM2(CurrentWord, cardstatus, numNewCards, numLearingCards, numReviewedCards, false);
                        try
                        {
                            answer2 = this.ProcessToastNotificationRecitationSM2(round).Result;
                        }
                        catch (Exception e)
                        {
                            Debug.WriteLine(e.Message);
                            card.updateCard(ScoreOfAnswer(answer));
                            return ABORT_SENTINEL;
                        }
                        if (answer2 == ABORT_SENTINEL)
                        {
                            // #155：第二阶段被中断 —— 第一下已经按过 1/2，先把那次评分记下，再退出本轮
                            card.updateCard(ScoreOfAnswer(answer));
                            return ABORT_SENTINEL;
                        }
                        if (answer2 == 0) PlayWordSoundNow(word_save_name, word_pron, CurrentWord.headWord);
                    }
                    // 两次评分：第一下在这里先算（卡状态当场前进），第二下由调用方的 updateCard(返回值) 算并落库
                    card.updateCard(ScoreOfAnswer(answer));
                    return ScoreOfAnswer(answer2);
                }

                if (recallMode)
                {
                    // 3/4 直接过关：下一张卡上方补 3 秒预览 —— 文字此刻就定下来，别等下一张卡（#136 修订）
                    if (peek != null) peek.Arm(WordPeekText(CurrentWord), wordRect);
                }
                return ScoreOfAnswer(answer);
            }
        }
    }
}
