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


    class PushWords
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

        public static void RequestAbortRound() { RoundAbort = true; }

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

        /// <summary>
        /// #136 两步记忆：上一张卡按了 3/4 直接过关时置 true，
        /// 等**下一张卡的单词窗**弹出来才在它上方飘 3 秒「单词+释义」（跨 pushCard 调用保留，所以要放字段）。
        /// </summary>
        private static bool _pendingWordPeek = false;

        /// <summary>
        /// #136 预览文字必须在**设标志的那一刻**就抓下来：预览是在下一张卡的 pushCard 里弹的，
        /// 那时 CurrentWord 已经是新词，现算会显示成下一个词（用户实报缺陷）。
        /// </summary>
        private static string _pendingPeekText = null;

        /// <summary>
        /// #139 预览浮层的锚点：按下 3/4 那一刻单词窗还在，先把它的矩形记下来。
        /// 本轮最后一张卡没有「下一张卡」可挂，收尾时就用这块矩形把预览贴在同一位置上方。
        /// </summary>
        private static System.Drawing.Rectangle _pendingPeekRect = System.Drawing.Rectangle.Empty;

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
        private const int ESSAY_MIN_NEW_WORDS = 30;
        /// <summary>生成短文时额外混入的「已学词」数量（status != 0）。</summary>
        private const int ESSAY_MIX_LEARNED_WORDS = 10;
        /// <summary>最终作为短文目标词的词数。</summary>
        private const int ESSAY_TARGET_WORDS = 8;

        // === AI 短文预生成（2026-07-21） ===
        /// <summary>后台预生成的 AI 短文结果，新词学完后启动，复习词阶段异步生成。</summary>
        private static EssayPreFetchResult _essayPreFetchResult = null;
        private static Task _essayPreFetchTask = null;
        private static readonly object _essayPreFetchLock = new object();
        // === 15选10 完形填空预生成（2026-07-22） ===
        private static Model.Ai.ClozeResult _clozePreFetchResult = null;
        private static Task _clozePreFetchTask = null;
        private static List<Word> _clozePreFetchWords = null;
        private static string _clozePreFetchError = null;
        // === 20空四选一 完形填空预生成（考研英语，2026-09-05） ===
        private static Model.Ai.Cloze4Result _cloze4PreFetchResult = null;
        private static Task _cloze4PreFetchTask = null;
        private static List<Word> _cloze4PreFetchWords = null;
        private static string _cloze4PreFetchError = null;
        // === 英译汉（考研 Part C）预生成（2026-11-18 / #143） ===
        private static Model.Ai.TransPassage _transPreFetchResult = null;
        private static Task _transPreFetchTask = null;
        private static List<Word> _transPreFetchWords = null;
        private static string _transPreFetchError = null;
        /// <summary>预生成时决定题型，PushMiniReading 据此取用对应结果。</summary>
        private static bool _preFetchIsCloze = false;
        /// <summary>#143：本轮预生成的是英译汉（考研三种题型之一）。</summary>
        private static bool _preFetchIsTrans = false;

        /// <summary>#155：预生成代数。每轮开头自增并清空上一轮的所有预取结果/任务，
        /// 后台任务写结果前校验代数，避免上一轮迟到的任务污染新一轮。</summary>
        private static volatile int _preFetchEpoch = 0;

        /// <summary>#155：清空上一轮的预生成状态并推进代数（RecitationSM2 每轮开头调用）。</summary>
        private static void ResetPreFetchState()
        {
            lock (_essayPreFetchLock)
            {
                _preFetchEpoch++;
                _essayPreFetchResult = null;
                _essayPreFetchTask = null;
                _clozePreFetchResult = null;
                _clozePreFetchTask = null;
                _clozePreFetchWords = null;
                _clozePreFetchError = null;
                _cloze4PreFetchResult = null;
                _cloze4PreFetchTask = null;
                _cloze4PreFetchWords = null;
                _cloze4PreFetchError = null;
                _transPreFetchResult = null;
                _transPreFetchTask = null;
                _transPreFetchWords = null;
                _transPreFetchError = null;
                _preFetchIsCloze = false;
                _preFetchIsTrans = false;
            }
        }

        /// <summary>
        /// 本轮是否跳过 AI 短文展示（2026-09-16，见 CLAUDE.md #67）。
        /// **语义：默认 true（跳过）**，只有预生成真正启动时才在取词成功后置 false。
        /// 为 true 时 PushMiniReading 直接静默返回 —— 既不展示短文，也**不弹「AI 生成失败」**
        /// （否则门控未开 / 词池不足时都会误报失败）。
        /// 由 RecitationSM2 每轮开头重置为 true，故不存在跨轮残留。
        /// </summary>
        private static volatile bool _essayGateSkipped = true;

        /// <summary>
        /// 本轮是否已由用户确认生成 AI 短文（2026-10-11 新增）。
        ///
        /// 语义：**每轮开头由用户确认** —— 累计新词达到 ESSAY_MIN_NEW_WORDS 时，
        /// RecitationSM2 开头弹「是否在本轮生成短文」；用户选「暂不生成」则本轮跳过，
        /// 且**本轮新词继续累积**（下轮再问）。默认 false。
        ///
        /// 与 _essayGateSkipped 的分工：本标志表达**用户意愿**，
        /// _essayGateSkipped 表达**预生成是否真的启动**（供 PushMiniReading 判断），两者互不影响。
        /// </summary>
        private static volatile bool _essayConfirmedThisRound = false;


        /// <summary>Sigmoid 函数：1/(1+e^(-x))，用于难度→评分的非线性映射</summary>
        private static double Sigmoid(double x) => 1.0 / (1.0 + Math.Exp(-x));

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

        /// <summary>
        /// 新开一轮时询问用户「累计已满 N 个新词，本轮是否生成 AI 短文？」（2026-10-11 新增）。
        ///
        /// 背景：原先累计满 30 词后**每轮新词学完就自动生成**，用户毫无准备、会打乱安排。
        /// 现改为**轮次开头**由用户确认；选「暂不生成」则本轮跳过且新词继续累积，下轮再问。
        ///
        /// 返回 true=本轮生成，false=本轮跳过。
        /// **超时 / 异常 / 用户点「暂不生成」一律返回 false** —— 宁可下次再问，也不擅自打断学习。
        /// </summary>
        private static bool AskGenerateEssay(int pendingCount)
        {
            try
            {
                Task<int> t = ToastBridge.ShowInteractive(
                    "AI 短文",
                    // #141：文案改准 —— 生成不是等到整轮结束，而是新词学完就在后台跑，测验完直接读。
                    "已累计 " + pendingCount + " 个新词，是否在本轮生成 AI 短文？（新词学完即后台生成，测验结束后直接阅读）",
                    new[] { "生成短文", "暂不生成" }, 30000);

                if (!t.Wait(35000)) return false;   // 弹窗未正常返回：兜底不生成
                return t.Result == 0;               // 0=生成短文；1=暂不生成；-1=超时
            }
            catch (Exception ex)
            {
                Debug.WriteLine("AskGenerateEssay: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 累积本轮新词并决定是否生成 AI 短文/完形填空（2026-09-16 新增，见 CLAUDE.md #67）。
        /// 返回目标词列表；返回数量 &lt; 3 表示本轮不生成。
        /// 流程：pendingRanks += 本轮新词（持久化到 Global.pendingEssayWords）
        ///       → 累计 &gt;= ESSAY_MIN_NEW_WORDS 才继续
        ///       → 词池 = 全部累积新词（超出 30 的部分也全进）+ ESSAY_MIX_LEARNED_WORDS 个随机已学词
        ///       → 从池中随机挑 ESSAY_TARGET_WORDS 个。
        /// 注意：本方法只负责「累积 + 挑选」，清空累积由生成成功的 Task 调用 ClearPendingEssayWords 完成。
        /// </summary>
        private static List<Word> PrepareEssayWordPool(List<Card> newCards, List<Word> allWords)
        {
            var picked = new List<Word>();
            try
            {
                // 1. 累积本轮新词（无论是否达门控都要记录，供下次继续累加）
                List<int> pending = Select.LoadPendingEssayWords();
                if (newCards != null)
                {
                    foreach (var c in newCards)
                    {
                        if (c == null || c.word == null) continue;
                        if (!pending.Contains(c.word.wordRank)) pending.Add(c.word.wordRank);
                    }
                }
                Select.SavePendingEssayWords(pending);

                // 2. 门控 A（2026-10-11 新增）：本轮开头用户未确认生成 → 只累积、不生成。
                //    注意累积已在上面完成，故用户选「暂不生成」时本轮新词照样并入 pending，
                //    累积继续增长，下一轮开头会再次询问。
                if (!_essayConfirmedThisRound) return picked;

                // 3. 门控 B：累计新词不足 → 本轮不生成（返回 < 3 个词即不会启动预生成）
                if (pending.Count < ESSAY_MIN_NEW_WORDS) return picked;
                if (allWords == null || allWords.Count == 0) return picked;

                // 3. 词池 = 累积新词（按 wordRank 找回当前词库的 Word）+ 随机已学词
                var byRank = new Dictionary<int, Word>();
                foreach (var w in allWords) { if (w != null) byRank[w.wordRank] = w; }

                var pool = new List<Word>();
                var inPool = new HashSet<int>();
                foreach (int r in pending)
                {
                    Word w;
                    if (byRank.TryGetValue(r, out w) && w != null && inPool.Add(r)) pool.Add(w);
                }

                var learned = new List<Word>();
                foreach (var w in allWords)
                {
                    if (w == null || w.status == 0) continue;
                    if (!inPool.Contains(w.wordRank)) learned.Add(w);
                }
                Random rnd = new SafeRandom();
                Shuffle(learned, rnd);
                for (int i = 0; i < learned.Count && i < ESSAY_MIX_LEARNED_WORDS; i++)
                {
                    if (inPool.Add(learned[i].wordRank)) pool.Add(learned[i]);
                }

                // 4. 从词池随机挑目标词
                Shuffle(pool, rnd);
                for (int i = 0; i < pool.Count && i < ESSAY_TARGET_WORDS; i++) picked.Add(pool[i]);
            }
            catch (Exception ex) { Debug.WriteLine("PrepareEssayWordPool: " + ex.Message); }
            return picked;
        }

        /// <summary>Fisher-Yates 原地洗牌。</summary>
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

        /// <summary>持久化 AI 短文到 EssayLog 表（2026-07-22）。</summary>
        private static void SaveEssayLog(EssayPreFetchResult fetched, int attempted, int correct,
            string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = fetched.EssayWords.Select(w => w.headWord).ToList();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                string questionsJson = "[]";
                if (fetched.Result.Questions != null && fetched.Result.Questions.Count > 0)
                {
                    var qList = fetched.Result.Questions.Select(q => new
                    {
                        q = q.Question,
                        choices = q.Choices,
                        answer = q.Answer
                    }).ToList();
                    questionsJson = jss.Serialize(qList);
                }

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, fetched.Result.EssayEN,
                    fetched.Result.EssayCN ?? "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveEssayLog: " + ex.Message); }
        }

        /// <summary>持久化 15选10 完形填空到 EssayLog 表（2026-07-22）。</summary>
        private static void SaveClozeLog(List<Word> clozeWords, Model.Ai.ClozeResult cloze,
            int attempted, int correct, string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = clozeWords.Select(w => w.headWord).ToList();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                var candidatesData = cloze.Candidates.Select(c => new {
                    word = c.Word,
                    blank = c.Blank
                }).ToList();
                var clozeData = new { type = "cloze", candidates = candidatesData };
                string questionsJson = jss.Serialize(clozeData);

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, cloze.Text, cloze.TextCN ?? "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveClozeLog: " + ex.Message); }
        }

        /// <summary>持久化 20空四选一 完形填空到 EssayLog 表（考研英语，2026-09-05）。</summary>
        private static void SaveCloze4Log(List<Word> cloze4Words, Model.Ai.Cloze4Result cloze4,
            int attempted, int correct, string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = cloze4Words.Select(w => w.headWord).ToList();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                var questionsData = cloze4.Questions.Select(q => new {
                    blank = q.Blank,
                    options = q.Options,
                    answer = q.Answer
                }).ToList();
                var cloze4Data = new { type = "cloze4", questions = questionsData };
                string questionsJson = jss.Serialize(cloze4Data);

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, cloze4.Text, cloze4.TextCN ?? "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveCloze4Log: " + ex.Message); }
        }

        /// <summary>持久化英译汉（考研 Part C）到 EssayLog 表（2026-11-18 / #143）。</summary>
        private static void SaveTransLog(List<Word> transWords, Model.Ai.TransPassage trans,
            int attempted, int correct, string answersJson = null)
        {
            if (TestMode) return; // 测试模式不走独立连接写入
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var wordsArr = transWords != null ? transWords.Select(w => w.headWord).ToList() : new List<string>();
                string wordsJson = jss.Serialize(wordsArr);
                string createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                int modelMode = Model.Ai.AiConfig.ModelMode;

                // questions 列复用：type=trans 标记题型；refer 是整段参考译文，points 是采分点（#146 整段形态）
                var transData = new { type = "trans", refer = trans.Reference, points = trans.Points };
                string questionsJson = jss.Serialize(transData);

                Select.InsertEssayLog(createdAt, Select.TABLE_NAME, wordsArr.Count,
                    wordsJson, trans.En, "", questionsJson,
                    attempted, correct, modelMode, answersJson);
            }
            catch (Exception ex) { Debug.WriteLine("SaveTransLog: " + ex.Message); }
        }

        /// <summary>
        /// 判断字符串是否为数字
        /// </summary>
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
        private static int AwaitAnswer(TaskCompletionSource<int> Tcs, int strandedValue)
        {
            bool seenPopup = false;
            while (true)
            {
                Tcs.Task.Wait(60);   // #123：轮询间隔减半，按键后到下一题少 0~60ms 死等
                if (Tcs.Task.IsCompleted) return Tcs.Task.Result;
                if (RoundAbort) return ABORT_SENTINEL;   // #155：中断必须与「弹窗消失/跳过」区分开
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
                return Task.FromResult(AwaitAnswer(Tcs, 0));   // #94：弹窗人间蒸发时按"重播 → 重弹这个词"继续
            }
        }

        public Task<int> ProcessToastNotificationRecitationSM2()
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
                return Task.FromResult(AwaitAnswer(Tcs, 0));   // #94：弹窗人间蒸发时按"重播 → 重弹这个词"继续
            }
        }

        /// <summary>
        /// 推送问题的Task
        /// </summary>
        public Task<int> ProcessToastNotificationQuestion()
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
                return Task.FromResult(AwaitAnswer(Tcs, -1));  // #94：弹窗人间蒸发时跳过此题，别把整轮测试卡死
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

        /// <summary>#136 两段式记忆：一个按键 → SM2 分数（1 没印象 / 2 模糊 / 3 记住 / 4 牢记）</summary>
        private static double ScoreOfAnswer(int answer)
        {
            switch (answer)
            {
                case 1: return Parameters.Again;
                case 2: return Parameters.Hard;
                case 3: return Parameters.Good;
                case 4: return Parameters.Easy;
                default: return -1;
            }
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
        internal static void FlushPendingWordPeek()
        {
            if (!_pendingWordPeek) return;
            string text = _pendingPeekText;
            System.Drawing.Rectangle rect = _pendingPeekRect;
            _pendingWordPeek = false;
            _pendingPeekText = null;
            _pendingPeekRect = System.Drawing.Rectangle.Empty;
            if (string.IsNullOrEmpty(text)) return;
            try { NotificationForm.ShowWordPreviewAbove(text, NotificationForm.TIMEOUT_PREVIEW, rect); }
            catch (Exception ex) { Debug.WriteLine("#139 收尾预览失败: " + ex.Message); }
        }

        public double pushCard(Card card, Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards)
        {
            Word CurrentWord = card.word;
            string word_pron, word_save_name;
            AccentVoice(CurrentWord.headWord, out word_save_name, out word_pron);

            // #136 两段式记忆（默认开，托盘「参数设置 → 两步记忆」可关）：
            //   第一段弹窗只有单词+音标；按 1/2 → 展开完整释义、再按一次（两次按键都计分）；
            //   按 3/4 → 直接过关，下一张单词窗弹出时在它上方浮 3 秒「单词+释义」。
            bool recallMode = Select.RECALL_MODE != 0;
            if (RoundAbort) return ABORT_SENTINEL;   // #155：上一刻已被要求中断，别再弹新卡

            while (true)
            {
                bool showPreview = _pendingWordPeek;
                string peekText = _pendingPeekText;
                System.Drawing.Rectangle peekRect = _pendingPeekRect;
                _pendingWordPeek = false;
                _pendingPeekText = null;
                _pendingPeekRect = System.Drawing.Rectangle.Empty;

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
                    var task = this.ProcessToastNotificationRecitationSM2();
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
                            answer2 = this.ProcessToastNotificationRecitationSM2().Result;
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
                    _pendingPeekText = WordPeekText(CurrentWord);
                    _pendingWordPeek = true;
                    _pendingPeekRect = wordRect;   // #139：本轮最后一张卡没有下一张卡，收尾时靠它定位
                }
                return ScoreOfAnswer(answer);
            }
        }

        public static void RecitationSM2(Object wordtype)
        {
            // 测试模式：在 Select 实例的连接上开启事务，finally 中 ROLLBACK 回滚所有 SM2 写入
            System.Data.SQLite.SQLiteTransaction testTx = null;

            // #139：上一轮中途退出（卡题 -1 / 异常）会留下预览标志，别让它串到这一轮的第一张卡
            _pendingWordPeek = false;
            _pendingPeekText = null;
            _pendingPeekRect = System.Drawing.Rectangle.Empty;

            IsLearningActive = true;
            ResetPreFetchState();   // #155：清空上一轮迟到的预生成结果，防止串轮

            RoundAbort = false;
            try
            {
            WordType WordList = (WordType)wordtype;
            PushWords pushWords = new PushWords();
            if (WordList.WordList != null)
            {
                Recitation(wordtype);
                return;
            }
            Select Query = new Select();
            Query.SelectWordList(); //import database

            // 测试模式：在数据连接上开启事务，finally 中 ROLLBACK
            if (TestMode)
            {
                testTx = Query.DataBase.BeginTransaction();
                ToastBridge.ShowMessage("ToastFish", "🧪 测试模式 — 本轮结束后自动回滚数据");
            }
            // 本轮默认「不展示 AI 短文」；仅当下方预生成真正启动时才放开（2026-09-16 门控加固，
            // 防止门控未开 / 词池不足 / 异常中断时残留上一轮的值而误报「AI 生成失败」）
            _essayGateSkipped = true;

            // === AI 短文：本轮是否生成，改由用户在**轮次开头**确认（2026-10-11） ===
            // 原先累计满 30 词后在新词学完时自动生成，用户毫无准备、打乱安排。
            // 现在：进入新一轮时若累计已达门控，先问一句；「暂不生成」则本轮跳过，
            // 本轮新词仍继续累积（见 PrepareEssayWordPool 的门控 A）。
            _essayConfirmedThisRound = false;
            try
            {
                Model.Ai.AiConfig.Load();
                if (Model.Ai.AiConfig.ReadingMode == 1)
                {
                    int pendingNow = Select.LoadPendingEssayWords().Count;
                    if (pendingNow >= ESSAY_MIN_NEW_WORDS)
                    {
                        _essayConfirmedThisRound = AskGenerateEssay(pendingNow);
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine("AskGenerateEssay(gate): " + ex.Message); }

            Query.GenerateRandomNewCardList(WordList.Number, out List<Card> NewCardLst);
            Query.GetOverdueReviewedCardList(2 * WordList.Number, out List<Card> ReviewedCardLst);
            // 本轮新词快照（2026-09-17 修复）：NewCardLst 会在下面的 while 循环中被逐个 RemoveAt
            // 清空，循环退出时已是空列表。而 AI 短文门控需要「本轮学过的新词」完整列表，
            // 直接把 NewCardLst 传过去会导致累积永远为 0、短文永不生成（见 CHANGELOG #69）。
            List<Card> NewCardSnapshot = new List<Card>(NewCardLst);
            //NewCardLst.Count;
            //ReviewedCardLst.Count;
            // 每轮最多处理 2N 个「学习中」词（按到期时间最早优先），其余留待下一轮，
            // 避免历史累积（dateLearingDue 曾丢失的词）一次性涌出几十个。
            List<Card> LearningCardLst = Query.LearningCardLst
                .OrderBy(c => c.dateLearingDue)
                .Take(2 * WordList.Number)
                .ToList();
            List<Card> FinishedCardLst = new List<Card>();

            // 本轮每个词已经弹出的次数（key=wordRank）：一个词一轮最多 MAX_ROUND_SHOWS 次（#137 起 = 1 次）
            var roundShows = new Dictionary<int, int>();
            // 因达本轮上限而跳过的词 —— 必须落库，否则本轮 updateCard 的结果（status/间隔）全丢
            List<Card> LeftoverCardLst = new List<Card>();
            double Score;
            // New Card First
            Debug.WriteLine($"开始背单词 @{DateTime.Now}");
            while (NewCardLst.Count != 0)
            {
                Card newCardi = NewCardLst[0];
                // Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards)
                TryEnterRoundShow(roundShows, newCardi.word.wordRank);
                Score = pushWords.pushCard(newCardi, newCardi.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count);
                if (Score == ABORT_SENTINEL || Score == -1)
                {
                    if (Score == -1) MessageBox.Show("卡题出错！");
                    return;
                }
                NewCardLst.RemoveAt(0);
                newCardi.updateCard(Score);
                if (newCardi.status != Cardstatus.Reviewed)
                {
                    LearningCardLst.Add(newCardi);
                }
                else
                {
                    FinishedCardLst.Add(newCardi);
                }
                LearningCardLst.Sort((a, b) =>
                {
                    // compare a to b to get ascending order
                    int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                    return result;
                });
                for (int j = 0; j < LearningCardLst.Count; j++)
                {
                    Card Cardj = LearningCardLst[j];
                    if (!Cardj.isDue())
                    {
                        break;
                    }
                    // 已达本轮出现上限 → 留到下一轮（LeftoverCardLst 负责落库）
                    if (!TryEnterRoundShow(roundShows, Cardj.word.wordRank))
                    {
                        LearningCardLst.RemoveAt(j);
                        LeftoverCardLst.Add(Cardj);
                        j--;
                        continue;
                    }
                    Score = pushWords.pushCard(Cardj, Cardj.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count);
                    if (Score == ABORT_SENTINEL || Score == -1)
                    {
                        if (Score == -1) MessageBox.Show("卡题出错！");
                        return;
                    }
                    Cardj.updateCard(Score);
                    if (Cardj.status == Cardstatus.Reviewed)
                    {
                        LearningCardLst.RemoveAt(j);
                        FinishedCardLst.Add(Cardj);
                    }
                }
            }

            // === AI 短文后台预生成（2026-07-21 / 累积门控改版 2026-09-16） ===
            // 新词阶段结束 → 把本轮新词累积到 Global.pendingEssayWords（持久化，跨程序重启）；
            // 累计新词 >= ESSAY_MIN_NEW_WORDS 才生成一次（此前每轮都生成，频率过高）。
            // 词池 = 全部累积新词（超额部分也进）+ ESSAY_MIX_LEARNED_WORDS 个随机已学词，
            // 再随机挑 ESSAY_TARGET_WORDS 个作为目标词。
            // 生成成功后由预生成 Task 清零累积；失败/超时则保留、下轮继续累加。
            Model.Ai.AiConfig.Load();
            if (Model.Ai.AiConfig.ReadingMode == 1)
            {
                List<Word> fetchWords = PrepareEssayWordPool(NewCardSnapshot, Query.AllWordList as List<Word>);

                if (fetchWords.Count >= 3)
                {
                    _essayGateSkipped = false;   // 预生成已启动 → 允许 PushMiniReading 进入 AI 分支

                    var hws = new List<string>();
                    foreach (var w in fetchWords) hws.Add(w.headWord);
                    var captureWords = fetchWords; // 闭包捕获

                    // 随机决定题型，只启动一种预生成（#143：考研三种轮换 essay/cloze4/trans，非考研仍两种）
                    bool kaoyanBook = Select.TABLE_NAME.StartsWith("KaoYan");
                    bool doClozePrefetch = false, doTransPrefetch = false;
                    if (kaoyanBook)
                    {
                        int kind = new SafeRandom().Next(3);
                        doClozePrefetch = (kind == 1);
                        doTransPrefetch = (kind == 2);
                    }
                    else
                    {
                        doClozePrefetch = (new SafeRandom().Next(2) == 1);
                    }
                    _preFetchIsCloze = doClozePrefetch;
                    _preFetchIsTrans = doTransPrefetch;

                    if (doTransPrefetch)
                    {
                        // 考研：Part C 英译汉（#146 英语二形态：一段 140~170 词，整段译成中文）
                        int preFetchEpoch = _preFetchEpoch;   // #155：记下本轮 epoch，迟到的结果别写进新一轮
                        var transTask = new Task(() =>
                        {
                            try
                            {
                                Model.Ai.TransPassage tr; string terr;
                                bool ok = Model.Ai.EssayGenerator.TryGenerateTrans(hws, out tr, out terr);
                                if (preFetchEpoch != _preFetchEpoch) return;
                                lock (_essayPreFetchLock)
                                {
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    _transPreFetchResult = ok ? tr : null;
                                    _transPreFetchWords = ok ? captureWords : null;
                                    _transPreFetchError = ok ? null : terr;
                                }
                                try { System.IO.File.AppendAllText(
                                    System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                    DateTime.Now + " TRANS " + (ok
                                        ? ("OK en=" + (tr.En != null ? tr.En.Length : 0) + "chars points=" + (tr.Points != null ? tr.Points.Count : 0))
                                        : ("FAIL err=" + (terr ?? "null") + " diag=" + (Model.Ai.EssayGenerator.LiveDiag ?? "null"))) + "\n"); } catch { }
                                // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加
                                if (ok && preFetchEpoch == _preFetchEpoch) Select.ClearPendingEssayWords();
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine("AI 英译汉预生成异常: " + ex.Message);
                                if (preFetchEpoch != _preFetchEpoch) return;
                                lock (_essayPreFetchLock)
                                {
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    _transPreFetchResult = null; _transPreFetchWords = null;
                                    _transPreFetchError = ex.Message;
                                }
                            }
                        });
                        lock (_essayPreFetchLock) { _transPreFetchTask = transTask; }
                        transTask.Start();
                    }
                    else if (doClozePrefetch)
                    {
                        bool kaoyan = Select.TABLE_NAME.StartsWith("KaoYan");
                        if (kaoyan)
                        {
                            // 考研：20空四选一（考研英语一完形填空真实题型）
                            int preFetchEpoch = _preFetchEpoch;   // #155
                            var cloze4Task = new Task(() =>
                            {
                                try
                                {
                                    Model.Ai.Cloze4Result cr; string cerr;
                                    bool ok = Model.Ai.EssayGenerator.TryGenerateCloze4Choice(hws, out cr, out cerr);
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    lock (_essayPreFetchLock)
                                    {
                                        if (preFetchEpoch != _preFetchEpoch) return;
                                        _cloze4PreFetchResult = ok ? cr : null;
                                        _cloze4PreFetchWords = ok ? captureWords : null;
                                        if (!ok) _cloze4PreFetchError = cerr;
                                    }
                                    // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加（2026-09-16）
                                    if (ok && preFetchEpoch == _preFetchEpoch) Select.ClearPendingEssayWords();
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine("AI 20空四选一预生成异常: " + ex.Message);
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    lock (_essayPreFetchLock)
                                    {
                                        if (preFetchEpoch != _preFetchEpoch) return;
                                        _cloze4PreFetchResult = null; _cloze4PreFetchWords = null;
                                        _cloze4PreFetchError = ex.Message;
                                    }
                                }
                            });
                            lock (_essayPreFetchLock) { _cloze4PreFetchTask = cloze4Task; }
                            cloze4Task.Start();
                        }
                        else
                        {
                            // 非考研：15选10
                            int preFetchEpoch = _preFetchEpoch;   // #155
                            var clozeTask = new Task(() =>
                            {
                                try
                                {
                                    Model.Ai.ClozeResult cr; string cerr;
                                    bool ok = Model.Ai.EssayGenerator.TryGenerateCloze(hws, Select.TABLE_NAME, out cr, out cerr);
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    lock (_essayPreFetchLock)
                                    {
                                        if (preFetchEpoch != _preFetchEpoch) return;
                                        _clozePreFetchResult = ok ? cr : null;
                                        _clozePreFetchWords = ok ? captureWords : null;
                                        if (!ok) _clozePreFetchError = cerr;
                                    }
                                    // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加（2026-09-16）
                                    if (ok && preFetchEpoch == _preFetchEpoch) Select.ClearPendingEssayWords();
                                }
                                catch (Exception ex)
                                {
                                    Debug.WriteLine("AI 完形填空预生成异常: " + ex.Message);
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    lock (_essayPreFetchLock)
                                    {
                                        if (preFetchEpoch != _preFetchEpoch) return;
                                        _clozePreFetchResult = null; _clozePreFetchWords = null;
                                        _clozePreFetchError = ex.Message;
                                    }
                                }
                            });
                            lock (_essayPreFetchLock) { _clozePreFetchTask = clozeTask; }
                            clozeTask.Start();
                        }
                    }
                    else
                    {
                        int preFetchEpoch = _preFetchEpoch;   // #155
                        var fetchTask = new Task(() =>
                        {
                            try
                            {
                                Model.Ai.EssayResult result;
                                string error;
                                bool ok = Model.Ai.EssayGenerator.TryGenerate(hws, Select.TABLE_NAME, out result, out error);
                                if (preFetchEpoch != _preFetchEpoch) return;
                                string diag = ok
                                    ? ("OK en=" + (result.EssayEN != null ? result.EssayEN.Length + "chars" : "null") + " q=" + result.Questions.Count)
                                    : ("FAIL err=" + (error ?? "null") + " diag=" + (Model.Ai.EssayGenerator.LiveDiag ?? "null"));
                                try { System.IO.File.AppendAllText(
                                    System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                    DateTime.Now + " GEN " + diag + "\n"); } catch { }
                                lock (_essayPreFetchLock)
                                {
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    _essayPreFetchResult = new EssayPreFetchResult
                                    {
                                        Success = ok,
                                        Result = ok ? result : null,
                                        Error = ok ? null : error,
                                        EssayWords = captureWords
                                    };
                                }
                                // 生成成功 → 清空累积新词；失败/超时保留，下轮继续累加（2026-09-16）
                                if (ok && preFetchEpoch == _preFetchEpoch) Select.ClearPendingEssayWords();
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine("AI 短文预生成异常: " + ex.Message);
                                if (preFetchEpoch != _preFetchEpoch) return;
                                lock (_essayPreFetchLock)
                                {
                                    if (preFetchEpoch != _preFetchEpoch) return;
                                    _essayPreFetchResult = new EssayPreFetchResult
                                    {
                                        Success = false,
                                        Error = ex.Message,
                                        EssayWords = captureWords
                                    };
                                }
                            }
                        });
                        lock (_essayPreFetchLock) { _essayPreFetchTask = fetchTask; }
                        fetchTask.Start();
                    }
                }
            }

            //Reviewed Card Next
            while (ReviewedCardLst.Count != 0)
            {
                Card newCardi = ReviewedCardLst[0];
                // Cardstatus cardstatus, int numNewCards, int numLearingCards, int numReviewedCards)
                TryEnterRoundShow(roundShows, newCardi.word.wordRank);
                Score = pushWords.pushCard(newCardi, newCardi.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count);
                if (Score == ABORT_SENTINEL || Score == -1)
                {
                    if (Score == -1) MessageBox.Show("卡题出错！");
                    return;
                }
                ReviewedCardLst.RemoveAt(0);
                newCardi.updateCard(Score);
                if (newCardi.status != Cardstatus.Reviewed)
                {
                    LearningCardLst.Add(newCardi);
                }
                else
                {
                    FinishedCardLst.Add(newCardi);
                }
                LearningCardLst.Sort((a, b) =>
                {
                    // compare a to b to get ascending order
                    int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                    return result;
                });
                for (int j = 0; j < LearningCardLst.Count; j++)
                {
                    Card Cardj = LearningCardLst[j];
                    if (!Cardj.isDue())
                    {
                        break;
                    }
                    // 已达本轮出现上限 → 留到下一轮（LeftoverCardLst 负责落库）
                    if (!TryEnterRoundShow(roundShows, Cardj.word.wordRank))
                    {
                        LearningCardLst.RemoveAt(j);
                        LeftoverCardLst.Add(Cardj);
                        j--;
                        continue;
                    }
                    Score = pushWords.pushCard(Cardj, Cardj.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count);
                    if (Score == ABORT_SENTINEL || Score == -1)
                    {
                        if (Score == -1) MessageBox.Show("卡题出错！");
                        return;
                    }
                    Cardj.updateCard(Score);
                    if (Cardj.status == Cardstatus.Reviewed)
                    {
                        LearningCardLst.RemoveAt(j);
                        FinishedCardLst.Add(Cardj);
                    }
                }
            }

            //the Remain Learing Card
            LearningCardLst.Sort((a, b) =>
            {
                // compare a to b to get ascending order
                int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                return result;
            });
            while (LearningCardLst.Count != 0)
            {
                Card Cardj = LearningCardLst[0];
                // #137：一个词本轮只出现一次（MAX_ROUND_SHOWS=1，新词/复习词/学习中词三条路径都计入），
                // 剩下的（含刚答错、本该走 SM2 learning step 的）留到下一轮 —— 两段式弹窗已经在一次弹窗里
                // 给了「先回忆、再看释义」的机会，本轮内再弹一遍只是重复。LeftoverCardLst 保证状态照旧落库。
                if (!TryEnterRoundShow(roundShows, Cardj.word.wordRank))
                {
                    LearningCardLst.RemoveAt(0);
                    LeftoverCardLst.Add(Cardj);
                    continue;
                }
                Score = pushWords.pushCard(Cardj, Cardj.status, NewCardLst.Count, LearningCardLst.Count, ReviewedCardLst.Count);
                if (Score == ABORT_SENTINEL || Score == -1)
                {
                    if (Score == -1) MessageBox.Show("卡题出错！");
                    return;
                }
                Cardj.updateCard(Score);
                if (Cardj.status == Cardstatus.Reviewed)
                {
                    LearningCardLst.RemoveAt(0);
                    FinishedCardLst.Add(Cardj);
                }
                else
                {
                    LearningCardLst.Sort((a, b) =>
                    {
                        // compare a to b to get ascending order
                        int result = a.dateLearingDue.CompareTo(b.dateLearingDue);
                        return result;
                    });
                }

            }

            // #139：本轮卡片全部答完 —— 最后一张卡若按的是 3/4，那条预览现在补出来（再晚就被测验弹窗盖住）
            FlushPendingWordPeek();

            Debug.WriteLine($"更新数据库 @{DateTime.Now}");
            Query.updateCardDateBase(FinishedCardLst);
            Query.updateCardDateBase(LearningCardLst);  // 同时写入 Step1/Step2 词（status=1/2），避免进度丢失
            if (LeftoverCardLst.Count > 0) Query.updateCardDateBase(LeftoverCardLst);  // 达本轮上限的词：本轮状态照样落库，进度不丢
            Query.SyncCountTable();  // 同步 Count 表，确保进度计数实时准确
            Debug.WriteLine($"数据库更新完毕 @{DateTime.Now}");

            // #133（3.4.10）：卡片已全部落库，立刻结算一次本轮成绩 ——
            // 后面还有测验 / 微阅读（可能要几十秒，中途被杀的概率最高），先记一笔更安全。
            // 结算会把 dateLastReviewed_bak 同步成 dateLastReviewed，所以下面再结算一次不会重复计数。
            if (testTx == null)
            {
                try { StudyLogManager.FlushPendingStudyLog(); }
                catch (Exception ex) { Debug.WriteLine("#133 结算学习日志失败: " + ex.Message); }
            }

            FinishedCardLst.Sort((b, a) =>
            {
                // compare a to b to get decending order
                int result = a.percentOverdue.CompareTo(b.percentOverdue);
                return result;
            });
            List<Word> RandomList = new List<Word>();
            List<Word> AllFinshedWordList = new List<Word>();

            foreach (var cardi in FinishedCardLst)
            {
                AllFinshedWordList.Add(cardi.word);
                if (cardi.lastScore != Parameters.Easy)
                    RandomList.Add(cardi.word);
            }
            if (RandomList.Count > 0)
            {
                // #97（3.4.4）：这条提示原本紧接着就是测验弹窗，两块弹窗会叠在一起（提示压住题目/选项）。
                // 测验弹窗本身已经足够说明「接下来开始测验」，这里不再单独提示。
                pushWords.PushWaitAllQuestions(RandomList, (List<Word>)Query.AllWordList);
            }

            // 学后微阅读（2026-07-17 新增）：例句串读 + 抽查，异常不影响学习收尾
            try { pushWords.PushMiniReading(AllFinshedWordList, (List<Word>)Query.AllWordList, FinishedCardLst); }
            catch (Exception ex) { Debug.WriteLine("微阅读异常: " + ex.Message); }

            // #133（3.4.10）：本轮结束就把成绩结算进 StudyLog。
            // 原来只在托盘「退出」时写，程序常驻好几天不退出 → 仪表盘「累计学习词次」一直不变，
            // 刷新仪表盘时也读不到今天的数字。PostLearnApply() 结算过会同步 bak，不会重复计数。
            if (testTx == null)
            {
                try { StudyLogManager.FlushPendingStudyLog(); }
                catch (Exception ex) { Debug.WriteLine("#133 结算学习日志失败: " + ex.Message); }
            }

            pushWords.PushMessage("结束了！恭喜！");

            // 后台刷新学习仪表盘（2026-07-22），不影响收尾流程
            Task.Run(() => RefreshDashboard());

            if (Select.AUTO_LOG != 0)
            {
                CreateLog Log = new CreateLog();
                String LogName = "Log\\" + DateTime.Now.ToString().Replace('/', '-').Replace(' ', '_').Replace(':', '-') + "_英语.xlsx";
                Log.OutputExcel(LogName, AllFinshedWordList, "英语");
            }

            }
            finally
            {
                if (testTx != null)
                {
                    try { testTx.Rollback(); }
                    catch (Exception ex) { Debug.WriteLine("TestTx Rollback failed: " + ex.Message); }
                    try { testTx.Dispose(); } catch { }
                    ToastBridge.ShowMessage("ToastFish", "✅ 测试模式 — 数据已回滚，本轮学习未保存");
                }
                IsLearningActive = false;
            }
        }

        /// <summary>
        /// 背诵单词
        /// </summary>
        public static void Recitation(Object Words)
        {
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
            finally { IsLearningActive = false; }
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
        public void PushWaitAllQuestions(List<Word> RandomList, List<Word> AllWordList)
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
                if (RoundAbort) return;   // #155：Alt+Q 中断，立刻停止出题
                // // History.Clear()
                Thread.Sleep(QUIZ_GAP_MS);   // #123：原来每题先干等 0.5 秒
                CurrentWord = CopyList[0];

                // #153：拼写题与三选一按题随机二选一（各 50%）。拼写题是**替换**掉这道三选一，
                // 不新增题量、不额外停顿，所以一轮的总长度不变；答错同样重排到队尾（与三选一一致）。
                if (CanSpell(CurrentWord) && new SafeRandom().Next(2) == 0)
                {
                    bool spellOk = PushWaitSpellQuestion(CurrentWord);
                    if (RoundAbort) return;   // #155：中断后别弹「错误 正确答案」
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

                bool result = PushWaitTransQuestion(CurrentWord, rndWords[0].headWord, rndWords[1].headWord);
                if (RoundAbort) return;   // #155：中断后别弹错误提示/重排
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
                if (RoundAbort) return;   // #155：Alt+Q 中断，立刻停止填空题
                // // History.Clear()
                //CurrentWord = GetRandomWord(CopyList);
                CurrentWord = CopyList[0];
                QUESTION_CURRENT_RIGHT_ANSWER = int.Parse(CurrentWord.rightIndex) - 1;
                // #123：这里原本还调了一次 PushOneQuestion，而 PushWaitFillQuestion 内部又调一次，
                // 等于同一道题连推两个弹窗（第一个刚显示就被下一个顶掉，肉眼看到闪一下）。
                bool isFinished = PushWaitFillQuestion(CurrentWord);
                if (RoundAbort) return;   // #155：中断后别弹错误提示/重排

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
            bool isFinished = false;
            int rst = -1;
            PushOneQuestion(CurrentWord);
            try
            {
                var task = ProcessToastNotificationQuestion();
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
            bool isFinshed = false;
            int rst = -1;
            PushOneTransQuestion(CurrentWord, headWord1, headWord2);

            try
            {
                var task = ProcessToastNotificationQuestion();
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
            var Tcs = new TaskCompletionSource<int>();
            string posTran = string.IsNullOrEmpty(CurrentWord.pos)
                ? CurrentWord.tranCN
                : CurrentWord.pos + " " + CurrentWord.tranCN;

            NotificationForm.ShowSpellPopup("拼写", posTran, CurrentWord.headWord.Trim(),
                r => Tcs.TrySetResult(r));

            int rst = AwaitAnswer(Tcs, -1);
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

        /// <summary>
        /// 学后微阅读（2026-07-17 新增 / 2026-07-21 重构）：
        /// AI 短文支持后台预生成 + 阅读前信息页 + 读后 SM2+ 自适应反馈。
        /// finishedCards 用于获取本轮最新的 difficulty 值（而非 Word 对象中可能过期的值）。
        /// </summary>
        public void PushMiniReading(List<Word> roundWords, List<Word> AllWordList, List<Card> finishedCards)
        {
            // === 模式 1：AI 后阅读（预生成版，2026-07-22） ===
            Model.Ai.AiConfig.Load();
            if (Model.Ai.AiConfig.ReadingMode == 1 && roundWords.Count >= 3)
            {
                // 累积新词未达门控 → 本轮不生成短文，静默跳过整个微阅读环节（2026-09-16）
                // 必须在此返回：否则下方「预取超时/失败」分支会误报「AI 生成失败」
                if (_essayGateSkipped) return;

                // 读取预生成阶段决定的题型标志
                bool useCloze = _preFetchIsCloze;
                bool useTrans = _preFetchIsTrans;
                _preFetchIsCloze = false; // 复位
                _preFetchIsTrans = false;

                if (useTrans)
                {
                    // === 考研 Part C 英译汉（英语二形态：整段翻译 + 一次评分，2026-11-19 / #146）===
                    Model.Ai.TransPassage trans = null;
                    List<Word> transWords = null;
                    Task transTask = null;
                    lock (_essayPreFetchLock)
                    {
                        transTask = _transPreFetchTask;
                        _transPreFetchTask = null;
                        if (transTask == null)
                        {
                            trans = _transPreFetchResult;
                            transWords = _transPreFetchWords;
                            _transPreFetchResult = null;
                            _transPreFetchWords = null;
                        }
                    }
                    // Wait OUTSIDE lock — 防止死锁
                    if (transTask != null)
                    {
                        if (!transTask.IsCompleted)
                        {
                            PushMessage("AI 正在生成英译汉...");
                            int elapsed = 0;
                            bool asked = false;
                            const int ABORT_TIMEOUT_MS = 180000;
                            while (!transTask.IsCompleted)
                            {
                                if (transTask.Wait(5000)) break;
                                elapsed += 5000;
                                string t = Model.Ai.EssayGenerator.LiveThinking;
                                if (!string.IsNullOrEmpty(t))
                                {
                                    string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                    if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                    PushMessage("AI 思考: " + s);
                                }
                                if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                                {
                                    asked = true;
                                    if (AskContinueOrAbort())
                                    {
                                        PushMessage("已继续等待 AI 生成...");
                                        continue;
                                    }
                                    Model.Ai.EssayGenerator.AbortActiveRequest();
                                    string reason = "生成超时（>180 秒），用户终止";
                                    string diag = Model.Ai.EssayGenerator.LiveDiag;
                                    if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                    lock (_essayPreFetchLock)
                                    {
                                        if (_transPreFetchResult == null) _transPreFetchError = reason;
                                    }
                                    try { System.IO.File.AppendAllText(
                                        System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                        DateTime.Now + "\nTRANS " + reason + "\n"); } catch { }
                                    PushMessage("已停止本次 AI 生成");
                                    break;
                                }
                            }
                        }
                        lock (_essayPreFetchLock)
                        {
                            trans = _transPreFetchResult;
                            transWords = _transPreFetchWords;
                            _transPreFetchResult = null;
                            _transPreFetchWords = null;
                        }
                    }

                    if (trans == null)
                    {
                        string err = _transPreFetchError ?? Model.Ai.EssayGenerator.LiveError;
                        string msg = "AI 生成失败";
                        if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                        try { System.IO.File.AppendAllText(
                            System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                            DateTime.Now + "\nTRANS " + msg + "\n"); } catch { }
                        PushMessage(msg); Thread.Sleep(6000);
                    }
                    _transPreFetchError = null;

                    if (trans != null)
                    {
                        using (var done = new ManualResetEvent(false))
                        {
                            int transResult = -1;   // -1 = 用户直接关掉，没交卷
                            string transAnswersJson = "[]";
                            NotificationForm.ShowTransPassagePopup(
                                "✍️ 英译汉 · 整段翻译（英语二 Part C）", trans,
                                transWords != null ? transWords.Select(w => w.headWord).ToList() : new List<string>(),
                                r => { transResult = r; done.Set(); },
                                json => { transAnswersJson = json; }, 0);
                            done.WaitOne();
                            int attempted = transResult < 0 ? 0 : ((transResult >> 16) & 0xFFFF);
                            int correct = transResult < 0 ? 0 : (transResult & 0xFFFF);
                            SaveTransLog(transWords, trans, attempted, correct, transAnswersJson);
                        }
                        return;
                    }
                    // 英译汉失败 → fall through 到例句串读；绝不能掉进下面的 essay 分支
                }
                else if (useCloze)
                {
                    bool _kaoyan = Select.TABLE_NAME.StartsWith("KaoYan");
                    if (_kaoyan)
                    {
                        // === 20空四选一 完形填空（考研英语一真实题型）===
                        Model.Ai.Cloze4Result cloze4 = null;
                        List<Word> cloze4Words = null;
                        Task cloze4Task = null;
                        lock (_essayPreFetchLock)
                        {
                            cloze4Task = _cloze4PreFetchTask;
                            _cloze4PreFetchTask = null;
                            if (cloze4Task == null)
                            {
                                cloze4 = _cloze4PreFetchResult;
                                cloze4Words = _cloze4PreFetchWords;
                                _cloze4PreFetchResult = null;
                                _cloze4PreFetchWords = null;
                            }
                        }
                        // Wait OUTSIDE lock
                        if (cloze4Task != null)
                        {
                            if (!cloze4Task.IsCompleted)
                            {
                                PushMessage("AI 正在生成 20空四选一 完形填空...");
                                int elapsed = 0;
                                bool asked = false;
                                const int ABORT_TIMEOUT_MS = 180000;
                                while (!cloze4Task.IsCompleted)
                                {
                                    if (cloze4Task.Wait(5000)) break;
                                    elapsed += 5000;
                                    string t = Model.Ai.EssayGenerator.LiveThinking;
                                    if (!string.IsNullOrEmpty(t))
                                    {
                                        string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                        if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                        PushMessage("AI 思考: " + s);
                                    }
                                    if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                                    {
                                        asked = true;
                                        if (AskContinueOrAbort())
                                        {
                                            PushMessage("已继续等待 AI 生成...");
                                            continue;
                                        }
                                        Model.Ai.EssayGenerator.AbortActiveRequest();
                                        string reason = "生成超时（>180 秒），用户终止";
                                        string diag = Model.Ai.EssayGenerator.LiveDiag;
                                        string thinking = Model.Ai.EssayGenerator.LiveThinking;
                                        if (!string.IsNullOrEmpty(thinking))
                                        {
                                            string s = thinking.Replace('\n', ' ').Replace('\r', ' ');
                                            if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                            reason += " 思考:" + s;
                                        }
                                        if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                        bool cloze4Done;
                                        lock (_essayPreFetchLock)
                                        {
                                            cloze4Done = (_cloze4PreFetchResult != null);
                                            if (!cloze4Done) _cloze4PreFetchError = reason;
                                        }
                                        try { System.IO.File.AppendAllText(
                                            System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                            DateTime.Now + "\nCLOZE4 " + reason + "\n"); } catch { }
                                        if (!cloze4Done) PushMessage("已停止本次 AI 生成");
                                        break;
                                    }
                                }
                            }
                            lock (_essayPreFetchLock)
                            {
                                cloze4 = _cloze4PreFetchResult;
                                cloze4Words = _cloze4PreFetchWords;
                                _cloze4PreFetchResult = null;
                                _cloze4PreFetchWords = null;
                            }
                        }

                        if (cloze4 == null)
                        {
                            string err = _cloze4PreFetchError ?? Model.Ai.EssayGenerator.LiveError;
                            bool timeoutNotified = !string.IsNullOrEmpty(_cloze4PreFetchError) && _cloze4PreFetchError.Contains("超时");
                            string diag = Model.Ai.EssayGenerator.LiveDiag;
                            string msg = "AI 生成失败";
                            if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                            if (!string.IsNullOrEmpty(diag)) msg += " [" + diag + "]";
                            try { System.IO.File.WriteAllText(
                                System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                DateTime.Now + "\nCLOZE4 " + msg + "\n"); } catch { }
                            if (!timeoutNotified) { PushMessage(msg); Thread.Sleep(6000); }
                        }
                        _cloze4PreFetchError = null;

                        if (cloze4 != null)
                        {
                            using (var done = new ManualResetEvent(false))
                            {
                                int cloze4Result = 0;
                                string cloze4AnswersJson = "[]";   // 逐空作答（2026-10-28）
                                NotificationForm.ShowCloze4ChoicePopup(cloze4,
                                    cloze4Words.Select(w => w.headWord).ToList(),
                                    r => { cloze4Result = r; done.Set(); },
                                    0, json => { cloze4AnswersJson = json; });
                                done.WaitOne();
                                int attempted = cloze4Result < 0 ? 0 : (cloze4Result >> 16) & 0xFFFF;
                                int correct = cloze4Result < 0 ? 0 : cloze4Result & 0xFFFF;
                                if (attempted > 0)
                                {
                                    ApplyClozeSM2Feedback(cloze4Words, finishedCards, attempted, correct, cloze4AnswersJson);
                                    SaveCloze4Log(cloze4Words, cloze4, attempted, correct, cloze4AnswersJson);
                                }
                            }
                            return;
                        }
                        // 20空四选一失败 → fall through 到例句串读
                    }
                    if (!_kaoyan)
                    {
                    // === 15选10 完形填空（非考研）===
                    Model.Ai.ClozeResult cloze = null;
                    List<Word> clozeWords = null;
                    Task clozeTask = null;
                    lock (_essayPreFetchLock)
                    {
                        clozeTask = _clozePreFetchTask;
                        _clozePreFetchTask = null;
                        if (clozeTask == null)
                        {
                            cloze = _clozePreFetchResult;
                            clozeWords = _clozePreFetchWords;
                            _clozePreFetchResult = null;
                            _clozePreFetchWords = null;
                        }
                    }
                    // Wait OUTSIDE lock — Task 完成后需要同一把锁写结果，锁内 Wait 导致死锁
                    if (clozeTask != null)
                    {
                        if (!clozeTask.IsCompleted)
                        {
                            PushMessage("AI 正在生成 15 选 10 完形填空...");
                            int elapsed = 0;
                            bool asked = false;                    // 已询问过用户则不再重复询问
                            const int ABORT_TIMEOUT_MS = 180000;   // 生成"不限时"，180 秒后询问是否继续
                            while (!clozeTask.IsCompleted)
                            {
                                if (clozeTask.Wait(5000)) break;
                                elapsed += 5000;
                                string t = Model.Ai.EssayGenerator.LiveThinking;
                                if (!string.IsNullOrEmpty(t))
                                {
                                    string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                    if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                    PushMessage("AI 思考: " + s);
                                }
                                if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                                {
                                    asked = true;
                                    if (AskContinueOrAbort())
                                    {
                                        // 用户选择继续等待（或超时未点）：不再询问，等 HTTP 层 600s 超时/降级兜底
                                        PushMessage("已继续等待 AI 生成...");
                                        continue;
                                    }
                                    // 用户选择立即终止：主动中止 HTTP + 记录失败原因
                                    Model.Ai.EssayGenerator.AbortActiveRequest();
                                    string reason = "生成超时（>180 秒），用户终止";
                                    string diag = Model.Ai.EssayGenerator.LiveDiag;
                                    string thinking = Model.Ai.EssayGenerator.LiveThinking;
                                    if (!string.IsNullOrEmpty(thinking))
                                    {
                                        string s = thinking.Replace('\n', ' ').Replace('\r', ' ');
                                        if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                        reason += " 思考:" + s;
                                    }
                                    if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                    // 已生成则保留结果、不弹「已停止」；仅未就绪时标记终止（2026-09-01 与 ESSAY 统一）
                                    bool clozeDone;
                                    lock (_essayPreFetchLock)
                                    {
                                        clozeDone = (_clozePreFetchResult != null);
                                        if (!clozeDone) _clozePreFetchError = reason;
                                    }
                                    try { System.IO.File.AppendAllText(
                                        System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                        DateTime.Now + "\nCLOZE " + reason + "\n"); } catch { }
                                    if (!clozeDone) PushMessage("已停止本次 AI 生成");
                                    break;
                                }
                            }
                        }
                        // Re-enter lock to read result
                        lock (_essayPreFetchLock)
                        {
                            cloze = _clozePreFetchResult;
                            clozeWords = _clozePreFetchWords;
                            _clozePreFetchResult = null;
                            _clozePreFetchWords = null;
                        }
                    }

                    // Task 完成但结果为 null → 展示错误，sleep 防覆盖
                    if (cloze == null)
                    {
                        string err = _clozePreFetchError ?? Model.Ai.EssayGenerator.LiveError;
                        bool timeoutNotified = !string.IsNullOrEmpty(_clozePreFetchError) && _clozePreFetchError.Contains("超时");
                        string diag = Model.Ai.EssayGenerator.LiveDiag;
                        string msg = "AI 生成失败";
                        if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                        if (!string.IsNullOrEmpty(diag)) msg += " [" + diag + "]";
                        try { System.IO.File.WriteAllText(
                            System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                            DateTime.Now + "\nCLOZE " + msg + "\n"); } catch { }
                        if (!timeoutNotified) { PushMessage(msg); Thread.Sleep(6000); }
                    }
                    _clozePreFetchError = null;

                    if (cloze != null)
                    {
                        using (var done = new ManualResetEvent(false))
                        {
                            int clozeResult = 0;
                            string clozeAnswersJson = "[]";   // 逐空作答（2026-10-28）
                            NotificationForm.ShowClozePopup(cloze,
                                clozeWords.Select(w => w.headWord).ToList(),
                                r => { clozeResult = r; done.Set(); },
                                0, json => { clozeAnswersJson = json; });
                            done.WaitOne();
                            int attempted = clozeResult < 0 ? 0 : (clozeResult >> 16) & 0xFFFF;
                            int correct = clozeResult < 0 ? 0 : clozeResult & 0xFFFF;

                            if (attempted > 0)
                            {
                                ApplyClozeSM2Feedback(clozeWords, finishedCards, attempted, correct, clozeAnswersJson);
                                SaveClozeLog(clozeWords, cloze, attempted, correct, clozeAnswersJson);
                            }
                        }
                        return;
                    }
                    // 完形填空失败 → fall through 到例句串读
                    }
                }
                else
                {
                // === AI 短文选择题 ===
                EssayPreFetchResult fetched = null;
                Task essayTask = null;
                lock (_essayPreFetchLock)
                {
                    essayTask = _essayPreFetchTask;
                    _essayPreFetchTask = null;
                    if (essayTask == null)
                    {
                        fetched = _essayPreFetchResult;
                        _essayPreFetchResult = null;
                    }
                }
                // Wait OUTSIDE lock — 防止死锁
                if (essayTask != null)
                {
                    if (!essayTask.IsCompleted)
                    {
                        PushMessage("AI 正在生成短文...");
                        int elapsed = 0;
                        bool asked = false;                    // 已询问过用户则不再重复询问
                        const int ABORT_TIMEOUT_MS = 180000;   // 生成"不限时"，180 秒后询问是否继续
                        while (!essayTask.IsCompleted)
                        {
                            if (essayTask.Wait(5000)) break;
                            elapsed += 5000;
                            string t = Model.Ai.EssayGenerator.LiveThinking;
                            if (!string.IsNullOrEmpty(t))
                            {
                                string s = t.Replace('\n', ' ').Replace('\r', ' ');
                                if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                PushMessage("AI 思考: " + s);
                            }
                            if (!asked && elapsed >= ABORT_TIMEOUT_MS)
                            {
                                asked = true;
                                if (AskContinueOrAbort())
                                {
                                    // 用户选择继续等待（或超时未点）：不再询问，等 HTTP 层 600s 超时/降级兜底
                                    PushMessage("已继续等待 AI 生成...");
                                    continue;
                                }
                                // 用户选择立即终止：主动中止 HTTP + 记录失败原因
                                Model.Ai.EssayGenerator.AbortActiveRequest();
                                string reason = "生成超时（>180 秒），用户终止";
                                string diag = Model.Ai.EssayGenerator.LiveDiag;
                                string thinking = Model.Ai.EssayGenerator.LiveThinking;
                                if (!string.IsNullOrEmpty(thinking))
                                {
                                    string s = thinking.Replace('\n', ' ').Replace('\r', ' ');
                                    if (s.Length > 80) s = "…" + s.Substring(s.Length - 80);
                                    reason += " 思考:" + s;
                                }
                                if (!string.IsNullOrEmpty(diag)) reason += " " + diag;
                                // 已生成则保留结果、不弹「已停止」；仅未就绪时标记终止（2026-09-01 与 CLOZE 统一）
                                bool essayDone;
                                lock (_essayPreFetchLock)
                                {
                                    essayDone = (_essayPreFetchResult != null);
                                    if (!essayDone)
                                        _essayPreFetchResult = new EssayPreFetchResult { Success = false, Result = null, Error = reason, EssayWords = null };
                                }
                                try { System.IO.File.AppendAllText(
                                    System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                                    DateTime.Now + "\n" + reason + "\n"); } catch { }
                                if (!essayDone) PushMessage("已停止本次 AI 生成");
                                break;
                            }
                        }
                    }
                    lock (_essayPreFetchLock)
                    {
                        fetched = _essayPreFetchResult;
                        _essayPreFetchResult = null;
                    }
                }

                // 预取超时/失败 → 展示错误，sleep 防止被后续消息覆盖
                if (fetched == null || !fetched.Success)
                {
                    string err = (fetched != null) ? fetched.Error : Model.Ai.EssayGenerator.LiveError;
                    bool timeoutNotified = !string.IsNullOrEmpty(err) && err.Contains("超时");
                    string diag = Model.Ai.EssayGenerator.LiveDiag;
                    string msg = "AI 生成失败";
                    if (!string.IsNullOrEmpty(err)) msg += ": " + err;
                    if (!string.IsNullOrEmpty(diag)) msg += " [" + diag + "]";
                    // 写诊断文件供事后查看
                    try { System.IO.File.WriteAllText(
                        System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Resources", "ai_diag.log"),
                        DateTime.Now + "\n" + msg + "\nfetched=" + (fetched != null) + "\n"); } catch { }
                    if (!timeoutNotified) { PushMessage(msg); Thread.Sleep(6000); }
                }

                // 3) 成功 → 阻塞展示短文+内嵌测验
                if (fetched != null && fetched.Success)
                {
                    var qs = fetched.Result.Questions.Count > 0 ? fetched.Result.Questions : null;
                    using (var done = new ManualResetEvent(false))
                    {
                        int quizResult = 0;
                        string answersJson = "[]";   // 逐题作答（2026-10-28）
                        NotificationForm.ShowEssayPopup(
                            fetched.Result.EssayEN, fetched.Result.EssayCN,
                            fetched.EssayWords.Select(w => w.headWord).ToList(),
                            fetched.EssayWords, qs,
                            result => { quizResult = result; done.Set(); },
                            0, json => { answersJson = json; },
                             fetched.Result.LongSentences, fetched.Result.Translations);
                        done.WaitOne(); // 阻塞直到用户完成阅读+测验
                        int attempted = quizResult < 0 ? 0 : (quizResult >> 16) & 0xFFFF;
                        int correct = quizResult < 0 ? 0 : quizResult & 0xFFFF;

                        // 持久化短文记录（2026-07-22）
                        SaveEssayLog(fetched, attempted, correct, answersJson);

                        if (attempted > 0)
                            ApplyEssaySM2Feedback(fetched.EssayWords, finishedCards, attempted, correct);
                    }
                    return; // AI 短文完成，不再走例句路径
                }
                } // end else (essay path)
            }
            // AI 短文失败/未启用 → fall through 到例句路径（下行）

            // === 例句串读（默认模式 / AI 失败的回退路径） ===
            {
                // 筛选有效例句
                List<Word> candidates = new List<Word>();
                foreach (var w in roundWords)
                    if (!string.IsNullOrEmpty(w.sentence) && w.sentence.Trim().Length >= 15)
                        candidates.Add(w);
                if (candidates.Count < 3) return;
                List<Word> reading = candidates.GetRange(0, Math.Min(6, candidates.Count));

                List<string[]> items = new List<string[]>();
                foreach (var w in reading)
                    items.Add(new[] { w.headWord, w.sentence.Trim(), (w.sentenceCN ?? "").Trim() });

                PushMessage("最后来读一读，在句子里认出它们！");
                Thread.Sleep(3000);

                NotificationForm.ShowReadingPopup(items, idx =>
                {
                    HotKeytObservable.raiseEvent(idx == 0 ? "1" : "RT");
                });

                // 等待用户操作
                int rst = -1;
                try { rst = ProcessToastNotificationReading().Result; }
                catch (Exception e) { Debug.WriteLine(e.Message); }
                if (rst != 1) return;

                // 例句测验：抽 2 词做"看释义选词"
                Random rd = new SafeRandom();
                List<Word> pool = new List<Word>(reading);
                int quizCount = Math.Min(2, pool.Count);
                for (int i = 0; i < quizCount; i++)
                {
                    Word cur = pool[rd.Next(pool.Count)]; pool.Remove(cur);
                    // #107：干扰项排除同义词，避免「两个选项都对」
                    List<Word> fakes = GetTransQuestionDistractors(cur, AllWordList, 2);
                    if (fakes.Count < 2)
                    {
                        continue;
                    }
                    bool ok = PushWaitTransQuestion(cur, fakes[0].headWord, fakes[1].headWord);
                    if (ok) { Thread.Sleep(500); }
                    else
                    {
                        ToastBridge.ShowMessage("ToastFish", "错误 正确答案：" +
                            AnswerDict[QUESTION_CURRENT_RIGHT_ANSWER.ToString()] + '.' + cur.headWord, 3000);
                        Thread.Sleep(3500);
                    }
                }
            }
        }

        /// <summary>AI 短文读后 SM2+ 自适应反馈（Sigmoid 非线性，2026-07-21）。</summary>
        private static void ApplyEssaySM2Feedback(List<Word> essayWords, List<Card> finishedCards,
            int attempted, int correct)
        {
            if (TestMode) return; // 测试模式：事务会回滚，跳过 SM2 反馈避免多连接写 WAL 冲突
            if (essayWords == null || essayWords.Count == 0) return;

            // #155：反馈回写前先读库拿最新词条（含本轮刚写入的 status/interval/lastScore）。
            // 旧实现拿轮初的 Word 快照 new Card(w) 再整行 updateCardDateBase 回写，
            // 会把本轮已学成 Step1/Step2/Reviewed 的词打回 New，学习结果被覆盖。
            Select updateSelect = new Select();
            updateSelect.SelectWordList();
            var freshMap = new Dictionary<int, Word>();
            if (updateSelect.AllWordList != null)
            {
                foreach (var fw in updateSelect.AllWordList)
                    if (fw != null && !freshMap.ContainsKey(fw.wordRank)) freshMap[fw.wordRank] = fw;
            }

            var cardMap = new Dictionary<int, Card>();
            if (finishedCards != null)
            {
                foreach (var c in finishedCards)
                    if (!cardMap.ContainsKey(c.word.wordRank))
                        cardMap[c.word.wordRank] = c;
            }

            double correctRate = (double)correct / Math.Max(1, attempted);
            List<Card> updatedCards = new List<Card>();
            bool isGood = correctRate >= 0.5;

            foreach (var w in essayWords)
            {
                Word fresh;
                if (!freshMap.TryGetValue(w.wordRank, out fresh))
                {
                    // 词不在当前词库（中途切书/旧记录）：不拿旧快照乱写
                    continue;
                }
                double diff = cardMap.ContainsKey(w.wordRank)
                    ? Math.Max(0.01, Math.Min(0.99, cardMap[w.wordRank].difficulty))
                    : Math.Max(0.01, Math.Min(0.99, fresh.difficulty));
                double s = Sigmoid((diff - 0.25) * 10.0);
                double score = isGood
                    ? Math.Max(0.4, Math.Min(1.0, 0.77 + s * 0.18))
                    : Math.Max(0.4, Math.Min(1.0, 0.73 - s * 0.18));
                Card c2 = new Card(fresh); c2.updateCard(score); updatedCards.Add(c2);
            }

            if (updatedCards.Count > 0) updateSelect.updateCardDateBase(updatedCards);

            if (isGood)
                ToastBridge.ShowMessage("ToastFish", "阅读完成 ✓  本轮 " + essayWords.Count + " 个词的掌握度已自动提升", 4000);
            else
                ToastBridge.ShowMessage("ToastFish", "阅读完成 — 没关系，这轮较难，单词复习节奏已自动调整", 4000);
            Thread.Sleep(1500);
        }

        /// <summary>
        /// 完形填空逐空反馈（#117）：错词直接降级（lastScore←0.6、间隔×0.5、提前到期），
        /// 答对的词给一次小幅提升；没有逐空数据（老记录）时回退到整篇统一分。
        /// 阅读理解不做词级归因，仍走 ApplyEssaySM2Feedback。
        /// </summary>
        private static void ApplyClozeSM2Feedback(List<Word> clozeWords, List<Card> finishedCards,
            int attempted, int correct, string answersJson)
        {
            if (TestMode) return;
            HashSet<string> wrong, right;
            CollectClozeAnswers(answersJson, out wrong, out right);
            if (wrong.Count == 0 && right.Count == 0)
            {
                ApplyEssaySM2Feedback(clozeWords, finishedCards, attempted, correct);
                return;
            }

            // #155：完形填空的空位大多不是目标词（prompt 明确允许用任意词挖空），
            // 所以不能把 answers 里的单词直接当成目标词归因：先按词形把答案匹配回本轮目标词，
            // 只给匹配上的目标词加分/降级，非目标答案既不奖励也不惩罚。
            Select updateSelect = new Select();
            updateSelect.SelectWordList();
            var freshMap = new Dictionary<int, Word>();
            if (updateSelect.AllWordList != null)
            {
                foreach (var fw in updateSelect.AllWordList)
                    if (fw != null && !freshMap.ContainsKey(fw.wordRank)) freshMap[fw.wordRank] = fw;
            }

            var targetRight = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targetWrong = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (clozeWords != null)
            {
                foreach (var w in clozeWords)
                {
                    string head = (w.headWord ?? "").Trim();
                    if (head.Length == 0) continue;
                    if (right.Any(ans => WordFormMatcher.WordMatch(head, ans))) targetRight.Add(head);
                    if (wrong.Any(ans => WordFormMatcher.WordMatch(head, ans))) targetWrong.Add(head);
                }
            }
            targetRight.ExceptWith(targetWrong);
            // 一个目标词都没匹配上：说明这篇填空基本没考到目标词，退回整篇统一分（与阅读理解一致）
            if (targetRight.Count == 0 && targetWrong.Count == 0)
            {
                ApplyEssaySM2Feedback(clozeWords, finishedCards, attempted, correct);
                return;
            }

            var cardMap = new Dictionary<int, Card>();
            if (finishedCards != null)
            {
                foreach (var c in finishedCards)
                    if (!cardMap.ContainsKey(c.word.wordRank))
                        cardMap[c.word.wordRank] = c;
            }

            List<Card> updatedCards = new List<Card>();
            if (clozeWords != null)
            {
                foreach (var w in clozeWords)
                {
                    string head = (w.headWord ?? "").Trim();
                    if (head.Length == 0 || !targetRight.Contains(head)) continue;
                    Word fresh;
                    if (!freshMap.TryGetValue(w.wordRank, out fresh)) continue;
                    double diff = cardMap.ContainsKey(w.wordRank)
                        ? Math.Max(0.01, Math.Min(0.99, cardMap[w.wordRank].difficulty))
                        : Math.Max(0.01, Math.Min(0.99, fresh.difficulty));
                    double sc = EssayGoodScore(diff);
                    Card c2 = new Card(fresh); c2.updateCard(sc); updatedCards.Add(c2);
                }
            }

            if (updatedCards.Count > 0) updateSelect.updateCardDateBase(updatedCards);
            int penalized = targetWrong.Count > 0 ? updateSelect.PenalizeWrongWords(targetWrong) : 0;
            updateSelect.SyncCountTable();

            string msg = "完形填空 " + correct + "/" + attempted;
            if (penalized > 0)
                msg += " — " + penalized + " 个错词已降级，下一轮会更早出现";
            ToastBridge.ShowMessage("ToastFish", msg, 4000);
            Thread.Sleep(1500);
        }

        /// <summary>
        /// 从逐空作答 JSON 里取出错词与答对的词（#117）。
        /// 格式：[{"i":1,"pick":"as","ans":"than","ok":false}]，ans 是该空的正确词。
        /// 同一个词在多个空出现时：只要错过一次就算错。
        /// </summary>
        private static void CollectClozeAnswers(string answersJson,
            out HashSet<string> wrong, out HashSet<string> right)
        {
            wrong = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            right = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(answersJson)) return;
            string txt = answersJson.Trim();
            if (txt == "[]" || txt.Length < 2) return;
            try
            {
                var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
                var arr = ser.Deserialize<object[]>(txt);
                if (arr == null) return;
                foreach (var o in arr)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    object ansObj;
                    if (!d.TryGetValue("ans", out ansObj) || ansObj == null) continue;
                    // 阅读理解的 answers 里 ans 是选项下标（int），没有词级信息，直接跳过；
                    // 只有完形填空才是单词字符串
                    if (!(ansObj is string)) continue;
                    string ans = ((string)ansObj).Trim();
                    if (ans.Length == 0) continue;
                    bool ok = false;
                    object okObj;
                    if (d.TryGetValue("ok", out okObj) && okObj != null)
                    {
                        bool b;
                        if (bool.TryParse(Convert.ToString(okObj), out b)) ok = b;
                    }
                    if (ok) right.Add(ans); else wrong.Add(ans);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("CollectClozeAnswers: " + ex.Message);
            }
            right.ExceptWith(wrong);
        }

        /// <summary>
        /// 答对时的掌握度加分（与 ApplyEssaySM2Feedback 的 isGood 分支同一套 Sigmoid，2026-07-21）。
        /// </summary>
        private static double EssayGoodScore(double diff)
        {
            double s = Sigmoid((diff - 0.25) * 10.0);
            return Math.Max(0.4, Math.Min(1.0, 0.77 + s * 0.18));
        }

        /// <summary>
        /// 克隆Word列表
        /// </summary>
        /// <typeparam name="Word"></typeparam>
        /// <param name="RealObject"></param>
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

    /// <summary>
    /// AI 短文预生成结果容器（2026-07-21）。
    /// 在 RecitationSM2 新词学完后由后台线程填充，PushMiniReading 中检查使用。
    /// </summary>
    internal class EssayPreFetchResult
    {
        public bool Success;
        public Model.Ai.EssayResult Result;
        public string Error;
        public List<Word> EssayWords;
    }
}
