using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using ToastFish.Model.SqliteControl;

namespace ToastFish.Model.PushControl
{
    /// <summary>
    /// 一轮学习独占的 AI 预取槽。后台任务只持有创建时的 epoch；发布结果、写错误、
    /// 清 pending 词池前都验证 IsCurrent，旧轮迟到结果只能被丢弃，不能触摸新轮。
    /// 所有等待都在 Gate 外；Gate 只保护字段发布/消费，不跨 Task.Wait。
    /// </summary>
    internal sealed class PrefetchCoordinator
    {
        public readonly object Gate = new object();
        private int _epoch = 0;
        private int _generation = 0;
        // 所有轮次共享「当前活跃预取代」；新轮 Reset 会立即使旧协调器失效，
        // 不只是丢弃旧任务槽写入，也阻止旧任务成功回调清掉新轮的 pending 词池。
        private static int _activeGeneration = 0;
        /// <summary>旧协调器在失效后返回 -1，保证捕获的旧 epoch 永远不等于该值。</summary>
        public int Epoch
        {
            get
            {
                if (Volatile.Read(ref _generation) != Volatile.Read(ref _activeGeneration)) return -1;
                return Volatile.Read(ref _epoch);
            }
        }

        public EssayPreFetchResult EssayResult = null;
        public Task EssayTask = null;
        public Model.Ai.ClozeResult ClozeResult = null;
        public Task ClozeTask = null;
        public List<Word> ClozeWords = null;
        public string ClozeError = null;
        public Model.Ai.Cloze4Result Cloze4Result = null;
        public Task Cloze4Task = null;
        public List<Word> Cloze4Words = null;
        public string Cloze4Error = null;
        public Model.Ai.TransPassage TransResult = null;
        public Task TransTask = null;
        public List<Word> TransWords = null;
        public string TransError = null;
        public volatile bool IsCloze = false;
        public volatile bool IsTrans = false;

        public bool IsCurrent(int epoch) { return epoch >= 0 && epoch == Epoch; }

        /// <summary>清空全部槽并推进代数；须只在一轮开始（或隔离验证）时调用。</summary>
        public void Reset()
        {
            lock (Gate)
            {
                Interlocked.Increment(ref _epoch);
                _generation = Interlocked.Increment(ref _activeGeneration);
                EssayResult = null; EssayTask = null;
                ClozeResult = null; ClozeTask = null; ClozeWords = null; ClozeError = null;
                Cloze4Result = null; Cloze4Task = null; Cloze4Words = null; Cloze4Error = null;
                TransResult = null; TransTask = null; TransWords = null; TransError = null;
                IsCloze = false; IsTrans = false;
            }
        }
    }
}
