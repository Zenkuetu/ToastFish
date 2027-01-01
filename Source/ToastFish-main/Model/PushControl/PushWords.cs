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
    class MyHotObservable : IObservable<string>
    {
        private Subject<string> subject = new Subject<string>();
        string last_event = "";



        public IDisposable Subscribe(IObserver<string> observer)
        {
            return this.subject.Subscribe(observer);
        }

        public void raiseEvent(string events)
        {
            this.subject.OnNext(events);
            last_event = events;
        }

    }


    partial class PushWords
    {
        // 当前推送单词的状态
        public int WORD_CURRENT_STATUS = 0;  // 背单词时候的状态
        public string WORD_NUMBER_STRING = "";  // 设置的单词数量
        public int QUESTION_CURRENT_RIGHT_ANSWER = -1;  // 当前问题的答案
        public int QUESTION_CURRENT_STATUS = 0;  // 问题的回答状态
        public Dictionary<string, string> AnswerDict = new Dictionary<string, string> {
            {"0","A"},{"1","B"},{"2","C"},{"3","D"}
        };
        public static MyHotObservable HotKeytObservable = new MyHotObservable();
        /// <summary>UI 线程 Dispatcher，后台线程创建通知窗时使用</summary>
        public static System.Windows.Threading.Dispatcher UIDispatcher;
        /// <summary>是否有学习会话正在活跃。惊喜复习系统检查此标志以避免打断学习。</summary>
        public static volatile bool IsLearningActive = false;

        /// <summary>
        /// #94（3.4.1）：请求中断当前这一轮。等待热键的循环会尽快退出，
        /// 让 finally 里的 IsLearningActive = false 得以执行 —— 否则一旦弹窗被顶掉，
        /// 线程就永久阻塞、ALT+Q 只能弹"本轮复习仍在进行中，请稍候…"，只能重启软件。
        /// 每一轮开始时由入口方法复位为 false。
        /// </summary>
        public static volatile bool RoundAbort = false;

        private static readonly object _roundAbortSync = new object();
        private static RoundAbortToken _activeRoundAbort = null;
        /// <summary>中止请求同时通知当前显式轮次；旧线程只观察自己的 token，新轮不会把它复活。</summary>
        public static void RequestAbortRound()
        {
            lock (_roundAbortSync)
            {
                RoundAbort = true;
                if (_activeRoundAbort != null) _activeRoundAbort.Request();
            }
        }

        internal static bool IsRoundAborted(LearningRound round)
        {
            return round != null ? round.Abort.IsAborted : RoundAbort;
        }

        internal static void ActivateRound(LearningRound round)
        {
            lock (_roundAbortSync) { RoundAbort = false; _activeRoundAbort = round.Abort; }
            _legacyClockPeek.Clear();
            round.Prefetch.Reset();
        }

        internal static void DeactivateRoundAbort(LearningRound round)
        {
            lock (_roundAbortSync) { if (ReferenceEquals(_activeRoundAbort, round.Abort)) _activeRoundAbort = null; }
        }

        /// <summary>#155：中断哨兵。AwaitAnswer 收到 RoundAbort 时返回它，调用方必须立即退出本轮，
        /// 不能当成「重播」0 或「跳过/答错」-1 处理（否则会死循环、批量标已学或弹卡题框）。</summary>
        internal const int ABORT_SENTINEL = -2;


        /// <summary>测试模式：本轮学习结束后自动恢复数据库，不保存学习记录。</summary>
        public static volatile bool TestMode = false;

        /// <summary>
        /// 一个词在一轮学习里最多弹出几次（含第一次）。
        /// #137（3.4.10）：从 3 改成 1 —— 有了两段式记忆后，第一下 1/2 展开释义、第二下才翻页，
        /// 一个词一次弹窗里就能完成「回忆 + 确认」，本轮再弹一遍纯属重复（用户 m06000：没必要）。
        /// 始终答「不记得/模糊」也不会在一轮里被反复追着问，剩下的留到下一轮。
        /// </summary>
        private const int MAX_ROUND_SHOWS = 1;

        // 仅兼容直接调用公开 pushCard 的旧入口；主流程待预览属于 LearningRound.PendingPeek。
        private static readonly PendingPeekState _legacyClockPeek = new PendingPeekState();

        /// <summary>
        /// 记一次「本轮第 N 次弹出」；已达 MAX_ROUND_SHOWS 返回 false（调用方跳过，留到下一轮）。
        /// 抽成方法是因为新词/复习词/学习中词三条 pushCard 路径都要计数 —— 分散写容易漏一条，
        /// 漏掉任意一条就等于没有上限（2026-11-03 用户反馈：一直答「不记得/模糊」会弹出特别多次）。
        /// </summary>
        internal static bool TryEnterRoundShow(Dictionary<int, int> shown, int wordRank)
        {
            int n;
            shown.TryGetValue(wordRank, out n);
            if (n >= MAX_ROUND_SHOWS) return false;
            shown[wordRank] = n + 1;
            return true;
        }

        // === 答题节奏（#123 / 3.4.8）===
        // 旧实现里「答错」的提示条显示 3 秒（填空题 5 秒），循环却接着睡 5 秒（填空题 6 秒）：
        // 提示条先消失，屏幕上空等 2~3 秒才出下一题，看起来像卡住了。
        // 现在提示条显示多久就只等多久 —— 下一题正好接在提示条消失的那一刻出现。
        /// <summary>三选一答错时，「错误 正确答案：…」提示条显示时长（也是到下一题的等待时长）。</summary>
        private const int WRONG_MSG_MS = 2800;
        /// <summary>四选一填空题答错时，带例句解释的提示条显示时长。</summary>
        private const int FILL_WRONG_MSG_MS = 4200;
        /// <summary>每道题弹出前的极短停顿（只为了让上一帧窗口彻底消失，不再有 0.5 秒空档）。</summary>
        private const int QUIZ_GAP_MS = 120;
        /// <summary>答对后到下一题的停顿。</summary>
        private const int QUIZ_RIGHT_GAP_MS = 200;

        // === AI 短文累积门控（2026-09-16 新增，见 CLAUDE.md #67）===
        /// <summary>累计多少新词才生成一次 AI 短文/完形填空（此前每轮都生成，频率过高）。</summary>
        internal const int ESSAY_MIN_NEW_WORDS = 30;
        /// <summary>生成短文时额外混入的「已学词」数量（status != 0）。</summary>
        private const int ESSAY_MIX_LEARNED_WORDS = 10;
        /// <summary>最终作为短文目标词的词数。</summary>
        private const int ESSAY_TARGET_WORDS = 8;


        #region 测试模式（学完自动回滚数据库）
        /// <summary>在 Select.DataBase 连接上开启事务，学习线程结束时 ROLLBACK 即可回滚所有 SM2 写入。</summary>
        private static System.Data.SQLite.SQLiteTransaction BeginTestTransaction(Select query)
        {
            try
            {
                return query.DataBase.BeginTransaction();
            }
            catch (Exception ex) { Debug.WriteLine("BeginTestTransaction failed: " + ex.Message); return null; }
        }
        #endregion

        private static void Shuffle<T>(List<T> list, Random rnd)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rnd.Next(i + 1);
                T tmp = list[i]; list[i] = list[j]; list[j] = tmp;
            }
        }

        /// <summary>
        /// 刷新学习仪表盘 HTML（2026-07-22 新增；2026-10-07 修复 issue #2）。
        /// 返回是否成功生成；失败不抛异常、不影响学习流程。timeoutMs 为等待 Python 的超时。
        /// </summary>
        public static bool RefreshDashboard(int timeoutMs = 45000)
        {
            try
            {
                string exeDir = System.AppDomain.CurrentDomain.BaseDirectory;
                string script = System.IO.Path.GetFullPath(
                    System.IO.Path.Combine(exeDir, "Resources", "generate_dashboard.py"));
                if (!System.IO.File.Exists(script)) return false;

                // 依次尝试候选解释器，任一成功即返回（issue #2：旧版写死 "python"，
                // 新电脑上会命中微软商店的应用执行别名，脚本根本没执行）
                foreach (var interp in ResolvePythonInterpreters(exeDir))
                {
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = interp[0],
                            Arguments = interp[1] + "\"" + script + "\"",
                            WorkingDirectory = exeDir,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        using (var p = System.Diagnostics.Process.Start(psi))
                        {
                            if (p == null) continue;
                            // 等待最多 timeoutMs 毫秒，超时就杀（AI 模式下的 WAL 积压最多让查询慢几秒）
                            if (!p.WaitForExit(timeoutMs))
                            {
                                try { p.Kill(); } catch { }
                                Debug.WriteLine("RefreshDashboard: " + interp[0] + " 超时已终止");
                                continue;
                            }
                            if (p.ExitCode == 0) return true;
                            Debug.WriteLine("RefreshDashboard: " + interp[0] + " 退出码 " + p.ExitCode);
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("RefreshDashboard: " + interp[0] + " -> " + ex.Message);
                    }
                }
                return false;
            }
            catch (Exception ex) { Debug.WriteLine("RefreshDashboard: " + ex.Message); return false; }
        }

        /// <summary>
        /// 解析可用的 Python 解释器（2026-10-07，issue #2）。
        /// 优先级：随程序内置的精简运行时 → py 启动器 → PATH 中的 python.exe。
        /// 必须排除 %LOCALAPPDATA%\Microsoft\WindowsApps\python.exe——那是微软商店的
        /// 「应用执行别名」占位程序，运行它只会弹出商店、脚本根本不会被执行，
        /// 且会让调用方白等一个超时（旧版「仪表盘打不开、只有一个转圈」的根因）。
        /// 返回每项为 [可执行文件路径, 参数前缀]。
        /// </summary>
        private static System.Collections.Generic.List<string[]> ResolvePythonInterpreters(string exeDir)
        {
            var list = new System.Collections.Generic.List<string[]>();

            // 1) 随程序内置（安装包会带 Resources\python\python.exe）
            string bundled = System.IO.Path.Combine(exeDir, "Resources", "python", "python.exe");
            if (System.IO.File.Exists(bundled)) list.Add(new[] { bundled, "" });

            // 2) py 启动器（只有真正装过 Python 的机器才有）
            string winDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(winDir))
            {
                string pyLauncher = System.IO.Path.Combine(winDir, "py.exe");
                if (System.IO.File.Exists(pyLauncher)) list.Add(new[] { pyLauncher, "-3 " });
            }

            // 3) PATH 中的 python.exe，跳过微软商店别名
            string winApps = System.IO.Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps");
            string pathVar = System.Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathVar.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string cand;
                try { cand = System.IO.Path.Combine(dir.Trim(), "python.exe"); }
                catch { continue; }
                if (!System.IO.File.Exists(cand)) continue;
                if (cand.StartsWith(winApps, System.StringComparison.OrdinalIgnoreCase)) continue; // 商店别名
                list.Add(new[] { cand, "" });
                break;
            }
            return list;
        }


        public bool IsNumber(string str)
        {
            char[] ch = new char[str.Length];
            ch = str.ToCharArray();
            for (int i = 0; i < ch.Length; i++)
            {
                if (ch[i] < 48 || ch[i] > 57)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 从List中获取一个随机单词
        /// </summary>
        public Word GetRandomWord(List<Word> WordList)
        {
            Random Rd = new SafeRandom();
            int Index = Rd.Next(WordList.Count);
            return WordList[Index];
        }

        public List<Word> GetRandomWordLst(Word CurrentWord, List<Word> WordList, int num)
        {
            Debug.Assert(num < WordList.Count);
            Random Rd = new SafeRandom();
            List<Word> CopyList = new List<Word>(WordList.ToArray());  // Clone<Word>(WordList);

            int id1 = CopyList.FindIndex(wordi =>
            {
                return (wordi.wordRank == CurrentWord.wordRank);
            });
            if (id1 >= 0)
                CopyList.RemoveAt(id1);

            List<Word> randwordLst = new List<Word>();
            for (int i = 0; i < num; i++)
            {
                int Index = Rd.Next(CopyList.Count);
                randwordLst.Add(CopyList[Index]);
                CopyList.RemoveAt(Index);
            }
            Debug.WriteLine($"copyList.count={CopyList.Count}");
            Debug.WriteLine($"WordList.count={WordList.Count}");
            return randwordLst;
        }

        /// <summary>
        /// #107（3.4.4）：挑选「看释义选单词」的干扰项。
        /// 旧实现只排除同一个 wordRank，干扰项可能和目标词同义（本机实测 quiver 与 tremble 都译作「颤抖」），
        /// 那样题目就有两个正确答案，用户选哪个都可能被判错。
        /// 现在优先挑「和目标词不同义、彼此也不同义」的词；词库太小 / 同义词太多时才放宽到只要求不是同一个词。
        /// </summary>
        public List<Word> GetTransQuestionDistractors(Word CurrentWord, List<Word> WordList, int num)
        {
            List<Word> picked = new List<Word>();
            if (CurrentWord == null || WordList == null || num <= 0)
                return picked;

            Random Rd = new SafeRandom();

            // 第一轮：排除自身、同拼写、与正确释义相同或与已选干扰项同义的词
            List<Word> strict = new List<Word>();
            foreach (Word w in WordList)
            {
                if (w == null || w.wordRank == CurrentWord.wordRank) continue;
                if (string.Equals(w.headWord, CurrentWord.headWord, StringComparison.OrdinalIgnoreCase)) continue;
                if (MeaningUtil.SameMeaning(w.tranCN, CurrentWord.tranCN)) continue;
                strict.Add(w);
            }
            PickDistinctDistractors(strict, num, picked, Rd, true);

            // 兜底：仍然不够（词库太小）时允许同义干扰项，但绝不重复同一个词
            if (picked.Count < num)
            {
                List<Word> loose = new List<Word>();
                foreach (Word w in WordList)
                {
                    if (w == null || w.wordRank == CurrentWord.wordRank) continue;
                    if (string.Equals(w.headWord, CurrentWord.headWord, StringComparison.OrdinalIgnoreCase)) continue;
                    loose.Add(w);
                }
                PickDistinctDistractors(loose, num, picked, Rd, false);
            }
            return picked;
        }

        private static void PickDistinctDistractors(List<Word> Pool, int num, List<Word> Picked, Random Rd, bool avoidSameMeaning)
        {
            // 先洗牌再顺序取，保证随机
            for (int i = Pool.Count - 1; i > 0; i--)
            {
                int j = Rd.Next(i + 1);
                Word t = Pool[i]; Pool[i] = Pool[j]; Pool[j] = t;
            }
            foreach (Word w in Pool)
            {
                if (Picked.Count >= num) return;
                bool dup = false;
                foreach (Word p in Picked)
                {
                    if (p.wordRank == w.wordRank) { dup = true; break; }
                    if (avoidSameMeaning && MeaningUtil.SameMeaning(p.tranCN, w.tranCN)) { dup = true; break; }
                }
                if (!dup) Picked.Add(w);
            }
        }

        /// <summary>
        /// #94（3.4.1）：等待用户按键，同时具备自愈能力。
        /// 旧实现是 return await Tcs.Task：如果等待期间弹窗被别的通知顶掉 / 被强行关闭，
        /// 这个 Task 永远不会完成，线程永久阻塞，finally 里的 IsLearningActive = false 也永远不执行，
        /// 于是 ALT+Q / ALT+H 全部失效、只能重启软件。
        /// 现在改成 120ms 轮询：一旦「见过弹窗 → 现在一个都不剩」，或收到中断请求，
        /// 就返回 strandedValue（SM2 用 0 = 重播并重弹同一个词，选择题用 -1 = 跳过此题），让这一轮继续跑。
        /// </summary>

        /// <summary>公开入口不变；实际编排在 RoundRunner，使用本轮的取消 token 与预取槽。</summary>
        public static void RecitationSM2(Object wordtype)
        {
            RoundRunner.Run(wordtype);
        }


        public static void Recitation(Object Words)
        {
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null) return;
            try { RecitationWithOwnedOperation(Words, operation); }
            finally { ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation); }
        }

        // RoundRunner 取得唯一的轮次令牌后调用；这里借用同一令牌，不另开作用域、也不提前释放。
        internal static void RecitationWithOwnedOperation(Object Words, ToastFish.Model.Sync.LearningRecordSync.ExclusiveOperationToken operation)
        {
            ToastFish.Model.Sync.LearningRecordSync.RequireExclusiveOperationOwned(operation);
            IsLearningActive = true;
            RoundAbort = false;
            try
            {
            Select Query = new Select();
            PushWords pushWords = new PushWords();

            WordType WordList = (WordType)Words;
            List<Word> RandomList;
            bool ImportFlag = true;

            if (WordList.WordList == null)
            {
                Query.SelectWordList();
                RandomList = Query.GetRandomWordList((int)WordList.Number);
                ImportFlag = false;
            }
            else
            {
                RandomList = WordList.WordList;
            }

            if (ImportFlag == false)
            {
                CreateLog Log = new CreateLog();
                String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_英语.xlsx";
                Log.OutputExcel(LogName, RandomList, "英语");
            }

            if (RandomList.Count == 0 && ImportFlag == false)
            {
                pushWords.PushMessage("好..好像词库里没有单词了，您就是摸鱼之王！");
                return;
            }
            else if (RandomList.Count == 0 && ImportFlag == true)
            {
                return;
            }
            List<Word> CopyList = pushWords.Clone<Word>(RandomList);
            Word CurrentWord = new Word();
            Debug.WriteLine($"开始背单词 @{DateTime.Now}");
            while (CopyList.Count != 0)
            {
                if (RoundAbort) return;   // #155：Alt+Q 中断后立刻退出，别把剩余词全标已学
                if (pushWords.WORD_CURRENT_STATUS != 3)
                    CurrentWord = CopyList[0];// GetRandomWord(CopyList);
                pushWords.PushOneWord(CurrentWord);

                pushWords.WORD_CURRENT_STATUS = 2;
                while (pushWords.WORD_CURRENT_STATUS == 2)
                {
                    int result = -1;
                    try
                    {
                        var task = pushWords.ProcessToastNotificationRecitation();
                        result = task.Result;
                    }
                    catch (Exception e)
                    {
                        Debug.WriteLine(e.Message);
                        return;
                    }
                    if (result == ABORT_SENTINEL) return;   // #155：中断不再被当成「记住了」
                    if (result == 0)
                    {
                        pushWords.WORD_CURRENT_STATUS = 1;
                    }
                    else if (result == 1)
                    {
                        pushWords.WORD_CURRENT_STATUS = 0;
                    }
                    else if (result == 2)
                    {
                        pushWords.WORD_CURRENT_STATUS = 3;
                        string word_pron, word_save_name;
                        AccentVoice(CurrentWord.headWord, out word_save_name, out word_pron);
                        List<string> words = new List<string>();
                        //将Person对象放入集合
                        words.Add(word_save_name);
                        words.Add(word_pron);
                        bool ret = Download.DownloadMp3.PlayMp3(words);
                        if (ret == false)
                        {
                            SpeechSynthesizer synth = new SpeechSynthesizer();
                            synth.SpeakAsync(CurrentWord.headWord);
                        }
                    }
                }
                if (pushWords.WORD_CURRENT_STATUS == 1)
                {
                    if (ImportFlag == false)
                    {
                        Query.UpdateWord(CurrentWord.wordRank);
                        Query.UpdateCount();
                    }
                    CopyList.Remove(CurrentWord);
                }
                else if (pushWords.WORD_CURRENT_STATUS == 0)
                {
                    if (CopyList.Count == 2)
                    {
                        CopyList.Remove(CurrentWord);
                        CopyList.Add(CurrentWord);
                    }
                    else if (CopyList.Count >= 3)
                    {
                        CopyList.Remove(CurrentWord);
                        Random Rd = new SafeRandom();
                        int Index = Rd.Next(CopyList.Count - 1);
                        CopyList.Insert(Index + 1, CurrentWord);
                    }

                }
            }
            Debug.WriteLine($"背完了！接下来开始测验！@{DateTime.Now}");
            pushWords.PushMessage("背完了！接下来开始测验！");
            Thread.Sleep(3000);

            /* 背诵结束 */
            Debug.WriteLine($"开始做题 @{DateTime.Now}");
            Query.SelectWordList();
            pushWords.PushWaitAllQuestions(RandomList, (List<Word>)Query.AllWordList);

            Debug.WriteLine($"结束了！恭喜！ @{DateTime.Now}");

            // // History.Clear()
            pushWords.PushMessage("结束了！恭喜！");
            }
            finally { IsLearningActive = false; }
        }

        public void UnorderWord(Object Num)
        {
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null) return;
            IsLearningActive = true;
            RoundAbort = false;
            try
            {
            int Number = (int)Num;
            Select Query = new Select();
            Query.SelectWordList();

            // 2026-10-18：一个词都没学过时不该开始随机测试（旧版会从整本书里抽，包括没学过的词）
            if (Query.GetLearnedWordCount() == 0)
            {
                PushMessage("当前词库还没有学过的单词，先去学一轮再来测试吧");
                return;
            }

            List<Word> TestList = Query.GetRandomLearnedWords(Number);
            if (TestList.Count == 0)
            {
                PushMessage("当前词库还没有学过的单词，先去学一轮再来测试吧");
                return;
            }

            CreateLog Log = new CreateLog();
            String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_随机英语单词.xlsx";
            Log.OutputExcel(LogName, TestList, "英语");

            Word CurrentWord = new Word();

            while (TestList.Count != 0)
            {
                if (RoundAbort) break;   // #155：Alt+Q 中断随机测试
                // // History.Clear()
                Thread.Sleep(QUIZ_GAP_MS);
                CurrentWord = GetRandomWord(TestList);
                // #107：随机测试的干扰项也不能和目标词同义
                List<Word> FakeWordList = GetTransQuestionDistractors(CurrentWord, (List<Word>)Query.AllWordList, 2);
                if (FakeWordList.Count < 2)
                {
                    TestList.Remove(CurrentWord);
                    continue;
                }

                PushOneTransQuestion(CurrentWord, FakeWordList[0].headWord, FakeWordList[1].headWord);

                QUESTION_CURRENT_STATUS = 2;
                while (QUESTION_CURRENT_STATUS == 2)
                {
                    var task = ProcessToastNotificationQuestion();
                    if (task.Result == 1)
                        QUESTION_CURRENT_STATUS = 1;
                    else if (task.Result == 0)
                        QUESTION_CURRENT_STATUS = 0;
                    else if (task.Result == -1)
                        QUESTION_CURRENT_STATUS = -1;
                    else if (task.Result == ABORT_SENTINEL)
                    {
                        QUESTION_CURRENT_STATUS = ABORT_SENTINEL;
                        break;
                    }
                }
                if (QUESTION_CURRENT_STATUS == ABORT_SENTINEL) break;   // #155：别在 -1/中断时空转

                if (QUESTION_CURRENT_STATUS == 1)
                {
                    TestList.Remove(CurrentWord);
                    Thread.Sleep(QUIZ_RIGHT_GAP_MS);
                }
                else if (QUESTION_CURRENT_STATUS == 0)
                {
                    //CopyList.Remove(CurrentWord);
                    ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" + AnswerDict[QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + CurrentWord.headWord, 3000);
                    Thread.Sleep(3000);
                }
            }
            // // History.Clear()
            PushMessage("结束了！恭喜！");
            }
            finally { IsLearningActive = false; ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation); }
        }

        /// <summary>
        /// 推送一条通知
        /// </summary>
        public void PushMessage(string Message, string Buttom = "")
        {
            ToastBridge.ShowMessage("ToastFish", Message);
        }

        // === 读音口音（#125 / 3.4.9）===
        // 口音只有一个开关 Select.ENG_TYPE（1 美式 / 2 英式，写回 Global.EngType），
        // 之前音标选择在 3 处各写一遍 switch、音频缓存名/有道参数在 2 处各写一遍，
        // 这里收拢成两个helper，弹窗和音频都只认这两个入口。

        /// <summary>
        /// 按当前口音取音标。选中的那一侧为空时退回另一侧，免得切到美式后整屏没有音标
        /// （考研词频等词书本身就没有音标列，两侧都空就返回空字符串）。
        /// </summary>
        internal static string PhonemeOf(Word word)
        {
            if (word == null) return "";
            string us = word.usPhone ?? "";
            string uk = word.ukPhone ?? "";
            if (Select.ENG_TYPE == 1) return us.Length > 0 ? us : uk;
            return uk.Length > 0 ? uk : us;
        }

        /// <summary>
        /// 按当前口音给出音频缓存文件名与有道发音参数。**有道 type=1 是英音、type=2 是美音**
        /// （查 https://dict.youdao.com/w/eng/epoch/ 的 data-rel：英 [ˈiːpɒk] → epoch&amp;type=1，
        /// 美 [ˈepək] → epoch&amp;type=2），#127 之前这里写反了，导致「选英式放美音」。
        /// 缓存名带 _us / _uk 后缀，两套音频互不覆盖，来回切不用重下。
        /// </summary>
        internal static void AccentVoice(string headWord, out string saveName, out string urlParam)
        {
            if (Select.ENG_TYPE == 1)
            {
                saveName = headWord + "_us";
                urlParam = headWord + "&type=2";   // 美音
            }
            else
            {
                saveName = headWord + "_uk";
                urlParam = headWord + "&type=1";   // 英音
            }
        }

        /// <summary>
        /// 推送一个单词
        /// </summary>
        /// <param name="CurrentWord"></param>
        public void PushOneWord(Word CurrentWord)
        {
            // // History.Clear()
            string Phoneme = PhonemeOf(CurrentWord);
            string WordPhonePosTran = CurrentWord.headWord + "  (" + Phoneme + ")\n" + CurrentWord.pos + ". " + CurrentWord.tranCN;
            string SentenceTran = "";
            if (CurrentWord.sentence != null && CurrentWord.sentence.Length < 50)
            {
                SentenceTran = CurrentWord.sentence + '\n' + CurrentWord.sentenceCN;
            }
            else if (CurrentWord.phrase != null)
            {
                SentenceTran = CurrentWord.phrase + '\n' + CurrentWord.phraseCN;
            }
            ToastBridge.ShowMessage("ToastFish", WordPhonePosTran + "\n" + SentenceTran, 5000);
        }

        /// <param name="brief">#136 两段式记忆第一段：只放单词和音标，词性释义/例句/词组一律留空</param>
        public void PushOneWordSM2(Word CurrentWord, Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards, bool brief = false)
        {
            // // History.Clear()
            string Phoneme = PhonemeOf(CurrentWord);
            string word = CurrentWord.headWord;
            string phoneme = string.IsNullOrEmpty(Phoneme) ? "" : "  /" + Phoneme + "/";
            string posTran = string.IsNullOrEmpty(CurrentWord.pos) ? CurrentWord.tranCN : CurrentWord.pos + " " + CurrentWord.tranCN;
            string sentence = (CurrentWord.sentence != null && CurrentWord.sentence.Length < 50) ? CurrentWord.sentence : "";
            string sentenceCN = (CurrentWord.sentence != null && CurrentWord.sentence.Length < 50) ? CurrentWord.sentenceCN : "";
            string phrase = (CurrentWord.phrase != null) ? CurrentWord.phrase : "";
            string phraseCN = (CurrentWord.phraseCN != null) ? CurrentWord.phraseCN : "";

            // 用 ‖ 分隔各段落，弹窗内分别渲染不同样式
            // #136 brief：索引 2~6 全空 → ShowWordPopup 只画「单词 + 音标」两块
            string displayText = brief
                ? word + "‖" + phoneme + "‖‖‖‖‖"
                : word + "‖" + phoneme + "‖" + posTran + "‖" + sentence + "‖" + sentenceCN + "‖" + phrase + "‖" + phraseCN;

            string HeadTile;
            if (cardstatus == Cardstatus.Reviewed)
                HeadTile = "复习中  |  新词:" + numNewCards + "  学习中:" + numLearingCards + "  待复习:" + numReviewedCards;
            else if (cardstatus == Cardstatus.New)
                HeadTile = "新单词  |  新词:" + numNewCards + "  学习中:" + numLearingCards + "  待复习:" + numReviewedCards;
            else if (cardstatus == Cardstatus.Step1 || cardstatus == Cardstatus.Step2)
                HeadTile = "新学·阶段" + (int)cardstatus + "  |  新词:" + numNewCards + "  学习中:" + numLearingCards + "  待复习:" + numReviewedCards;
            else
                HeadTile = "重学·阶段" + ((int)cardstatus - (int)Cardstatus.Step2) + "  |  新词:" + numNewCards + "  学习中:" + numLearingCards + "  待复习:" + numReviewedCards;

            // #136 两段式记忆第一段：提示这两组键分别会做什么
            if (brief)
                HeadTile = "Alt+1/2 看释义 · Alt+3/4 直接过   |   " + HeadTile;

            // 非阻塞显示弹窗
            NotificationForm.ShowWordPopup(
                displayText + "‖‖" + HeadTile,
                new[] { "没印象", "模糊", "记住", "牢记" },
                answerIdx =>
                {
                    if (answerIdx >= 0 && answerIdx <= 3)
                        HotKeytObservable.raiseEvent((answerIdx + 1).ToString());
                },
                NotificationForm.TIMEOUT_WORD);
        }

        /// <summary>
        /// 推送翻译和填空选择题/
        /// </summary>

    }
}
