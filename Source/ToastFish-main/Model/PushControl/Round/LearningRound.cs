using System.Collections.Generic;

using ToastFish.Model.SqliteControl;
using ToastFish.Model.SM2plus;

namespace ToastFish.Model.PushControl
{
    /// <summary>
    /// 一轮 SM2 学习的唯一状态所有者。由 RoundRunner 创建，贯穿新词、复习词、收尾和
    /// PushMiniReading 的整个生命周期。不持有 Form，不拥有 timer；UI 关闭与超时由弹窗层负责。
    /// </summary>
    internal sealed class LearningRound
    {
        public string TableName;
        public WordType WordType;
        public List<Card> NewCards;
        public List<Card> NewCardSnapshot;
        public List<Card> ReviewedCards;
        public List<Card> LearningCards;
        public List<Card> FinishedCards;
        public List<Card> LeftoverCards;
        public Dictionary<int, int> RoundShows;
        public RoundAbortToken Abort;
        public PrefetchCoordinator Prefetch;
        public PendingPeekState PendingPeek;
        public bool EssayGateSkipped = true;
        public bool EssayConfirmedThisRound = false;
        public System.Data.SQLite.SQLiteTransaction TestTransaction;
        public bool IsTestMode;

        public LearningRound()
        {
            Abort = new RoundAbortToken();
            Prefetch = new PrefetchCoordinator();
            PendingPeek = new PendingPeekState();
            NewCards = new List<Card>();
            NewCardSnapshot = new List<Card>();
            ReviewedCards = new List<Card>();
            LearningCards = new List<Card>();
            FinishedCards = new List<Card>();
            LeftoverCards = new List<Card>();
            RoundShows = new Dictionary<int, int>();
        }
    }
}
