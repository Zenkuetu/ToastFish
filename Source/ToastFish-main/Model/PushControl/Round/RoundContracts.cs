using System;
using System.Collections.Generic;
using System.Drawing;
using ToastFish.Model.SM2plus;

using ToastFish.Model.SqliteControl;

namespace ToastFish.Model.PushControl
{
    /// <summary>每轮独占的取消信号；旧线程只观察自己拿到的 token，新轮不会复活它。</summary>
    internal sealed class RoundAbortToken
    {
        private volatile bool _isAborted;
        public bool IsAborted { get { return _isAborted; } }
        public void Request() { _isAborted = true; }
    }

    /// <summary>学习卡答案的业务哨兵与评分映射（不是 UI 按键值）。</summary>
    internal static class AnswerSignals
    {
        public const int Abort = -2;
        public const int StrandedQuizSkip = -1;
        public const int Replay = 0;
        public static double ScoreOfRating(int rating)
        {
            switch (rating)
            {
                case 1: return Parameters.Again;
                case 2: return Parameters.Hard;
                case 3: return Parameters.Good;
                case 4: return Parameters.Easy;
                default: return -1;
            }
        }
    }

    /// <summary>测验收尾回报的 packed 值；负数表示没有有效计数，绝不能拆位。</summary>
    internal static class PackedQuizResult
    {
        public static int Pack(int attempted, int correct)
        {
            return unchecked((attempted << 16) | (correct & 0xFFFF));
        }
        public static bool TryDecode(int raw, out int attempted, out int correct)
        {
            if (raw < 0) { attempted = 0; correct = 0; return false; }
            attempted = (raw >> 16) & 0xFFFF;
            correct = raw & 0xFFFF;
            return true;
        }
    }

    /// <summary>3/4 过关后延迟到下一张卡或收尾时补弹的预览；三字段一起消费、一起清空。</summary>
    internal sealed class PendingPeekState
    {
        private bool _hasPending;
        private string _text;
        private Rectangle _rect = Rectangle.Empty;
        public void Clear() { _hasPending = false; _text = null; _rect = Rectangle.Empty; }
        public void Arm(string text, Rectangle rect) { _hasPending = true; _text = text; _rect = rect; }
        public bool TryConsume(out string text, out Rectangle rect)
        {
            text = null; rect = Rectangle.Empty;
            if (!_hasPending) return false;
            text = _text; rect = _rect; Clear(); return true;
        }
    }

    internal sealed class EssayPreFetchResult
    {
        public bool Success { get; set; }
        public Model.Ai.EssayResult Result { get; set; }
        public string Error { get; set; }
        public List<Word> EssayWords { get; set; }
    }
}
