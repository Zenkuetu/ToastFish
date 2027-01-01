using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ToastFish.Model.Sync
{
    public sealed class SyncExportReport
    {
        public string OutputPath { get; set; }
        public string ExportId { get; set; }
        public string OriginId { get; set; }
        public string Sha256 { get; set; }
        public long Bytes { get; set; }
        public int Words { get; set; }
        public int StudyLog { get; set; }
        public int Essays { get; set; }
        public string SkippedTables { get; set; }
    }

    public sealed class SyncImportReport
    {
        public string ExportId { get; set; }
        public string ImportedOriginId { get; set; }
        public int WordsApplied { get; set; }
        public int LocalWordsSettled { get; set; }
        public int WordsSkippedOld { get; set; }
        public int StudyApplied { get; set; }
        public int StudySkippedOld { get; set; }
        public int EssaysApplied { get; set; }
        public int EssaysSkippedOld { get; set; }
        public string BackupDirectory { get; set; }
        public List<string> BackupFiles { get; set; }
        public bool RestartRequired { get { return true; } }
    }

    /// <summary>
    /// #162 学习记录跨设备同步：每个事实带 UTC 更新时间和来源安装 ID，按 LWW 合并。
    /// 只处理受支持词表的进度、日贡献账本、EssayLog；不读写配置、密钥、日志或安装选择。
    /// 所有公共方法的 dbPath 都显式传入，隔离测试不会接触运行目录或真实数据库。
    /// </summary>
    public static partial class LearningRecordSync
    {
        public const string SchemaName = "toastfish-learning-sync";
        public const int SchemaVersion = 1;
        private static int _activeOperations;
        [ThreadStatic] private static int _exclusiveDepth;
        private static readonly object ExclusiveStateLock = new object();
        private static ExclusiveOperationToken _operationToken;
        [ThreadStatic] private static ExclusiveOperationToken _threadOperationToken;
        private static long _nextOperationId;
        private const int ScopeOwned = 0, ScopeSuspended = 1, ScopeReleased = 2;

        /// <summary>一次明确取得、可明确交接的唯一作用域令牌。Id 仅用于诊断，所有权按对象身份判断。</summary>
        public sealed class ExclusiveOperationToken
        {
            public long Id { get; private set; }
            internal readonly int InitialThreadId;
            internal int OwnerThreadId;
            internal int State;
            internal ExclusiveOperationToken(long id, int ownerThreadId)
            {
                Id = id; InitialThreadId = ownerThreadId; OwnerThreadId = ownerThreadId; State = ScopeOwned;
            }
        }

        public static bool IsBusy { get { return Volatile.Read(ref _activeOperations) != 0; } }

        // 外部事件入口必须用 TryBeginExclusiveOperation：即使同一 UI 线程已作用域内，也不得趁模态消息泵重入。
        public static ExclusiveOperationToken TryBeginExclusiveOperation()
        {
            lock (ExclusiveStateLock)
            {
                if (_operationToken != null) return null;
                return CreateOwnedToken();
            }
        }

        private static ExclusiveOperationToken CreateOwnedToken()
        {
            int tid = Thread.CurrentThread.ManagedThreadId;
            var token = new ExclusiveOperationToken(Interlocked.Increment(ref _nextOperationId), tid);
            _operationToken = token;
            _threadOperationToken = token;
            _exclusiveDepth = 1;
            Volatile.Write(ref _activeOperations, 1);
            return token;
        }

        // 仅限已由同一逻辑作用域持有的内部嵌套调用；不得作为按钮、热键、输入钩子或定时器的外部入口。
        public static bool TryEnterExclusiveOperation()
        {
            lock (ExclusiveStateLock)
            {
                if (_threadOperationToken != null)
                {
                    var held = _threadOperationToken;
                    if (!ReferenceEquals(_operationToken, held) || held.State != ScopeOwned || _exclusiveDepth <= 0)
                        throw new InvalidOperationException("当前线程持有不一致的 ToastFish 写入门状态。");
                    _exclusiveDepth++;
                    return true;
                }
                if (_operationToken != null) return false;
                CreateOwnedToken();
                return true;
            }
        }

        public static void ReleaseExclusiveOperation(ExclusiveOperationToken operation)
        {
            if (operation == null) throw new ArgumentNullException("operation");
            lock (ExclusiveStateLock) { ExitOwnedToken(operation); }
        }

        private static void ExitOwnedToken(ExclusiveOperationToken operation)
        {
            int tid = Thread.CurrentThread.ManagedThreadId;
            if (!ReferenceEquals(_operationToken, operation) || !ReferenceEquals(_threadOperationToken, operation)
                || operation.State != ScopeOwned || operation.OwnerThreadId != tid || _exclusiveDepth <= 0)
                throw new InvalidOperationException("只能释放当前线程自己持有且尚未移交的 ToastFish 写门令牌。");
            _exclusiveDepth--;
            if (_exclusiveDepth != 0) return;
            _threadOperationToken = null;
            operation.OwnerThreadId = 0;
            operation.State = ScopeReleased;
            _operationToken = null;
            Volatile.Write(ref _activeOperations, 0);
        }

        public static void ExitExclusiveOperation()
        {
            lock (ExclusiveStateLock)
            {
                var token = _threadOperationToken;
                if (token == null || _exclusiveDepth <= 0)
                    throw new InvalidOperationException("当前线程未占用 ToastFish 写入门。");
                ExitOwnedToken(token);
            }
        }

        internal static ExclusiveOperationToken OwnedExclusiveOperationTokenForCurrentThread()
        {
            lock (ExclusiveStateLock)
            {
                var token = _threadOperationToken;
                if (token == null || !ReferenceEquals(_operationToken, token) || token.State != ScopeOwned
                    || token.OwnerThreadId != Thread.CurrentThread.ManagedThreadId || _exclusiveDepth <= 0)
                    throw new InvalidOperationException("当前线程未持有 ToastFish 写门令牌。");
                return token;
            }
        }

        internal static void RequireExclusiveOperationOwned(ExclusiveOperationToken operation)
        {
            if (operation == null) throw new ArgumentNullException("operation");
            lock (ExclusiveStateLock)
            {
                if (!ReferenceEquals(OwnedExclusiveOperationTokenForCurrentThread(), operation))
                    throw new InvalidOperationException("当前线程未持有指定的 ToastFish 写门令牌。");
            }
        }

        // 跨线程的惊喜流程只移交这一个显式令牌（active 保持 1），不出现释放后重新竞争的窗口。
        internal static void SuspendOwnedOperation(ExclusiveOperationToken operation)
        {
            if (operation == null) throw new ArgumentNullException("operation");
            lock (ExclusiveStateLock)
            {
                if (!ReferenceEquals(_operationToken, operation) || !ReferenceEquals(_threadOperationToken, operation)
                    || operation.State != ScopeOwned || operation.OwnerThreadId != Thread.CurrentThread.ManagedThreadId || _exclusiveDepth != 1)
                    throw new InvalidOperationException("只能挂起当前线程唯一持有的 ToastFish 写门令牌。");
                _threadOperationToken = null;
                _exclusiveDepth = 0;
                operation.OwnerThreadId = 0;
                operation.State = ScopeSuspended;
            }
        }

        internal static void SuspendExclusiveOperation()
        {
            SuspendOwnedOperation(OwnedExclusiveOperationTokenForCurrentThread());
        }

        internal static void AdoptOwnedOperation(ExclusiveOperationToken operation)
        {
            if (operation == null) throw new ArgumentNullException("operation");
            lock (ExclusiveStateLock)
            {
                if (_threadOperationToken != null || _exclusiveDepth != 0)
                    throw new InvalidOperationException("当前线程已经持有别的 ToastFish 写门作用域，不能接管。");
                if (!ReferenceEquals(_operationToken, operation) || operation.State != ScopeSuspended)
                    throw new InvalidOperationException("没有可接管且尚未被其他作用域持有的 ToastFish 写门令牌。");
                operation.OwnerThreadId = Thread.CurrentThread.ManagedThreadId;
                operation.State = ScopeOwned;
                _threadOperationToken = operation;
                _exclusiveDepth = 1;
            }
        }

        internal static void AdoptExclusiveOperation()
        {
            lock (ExclusiveStateLock)
            {
                if (_threadOperationToken != null || _exclusiveDepth != 0)
                    throw new InvalidOperationException("当前线程已经持有 ToastFish 写门作用域，不能接管。");
                AdoptOwnedOperation(_operationToken);
            }
        }

        internal static void AbandonSuspendedOperation(ExclusiveOperationToken operation)
        {
            if (operation == null) throw new ArgumentNullException("operation");
            lock (ExclusiveStateLock) { AbandonSuspendedToken(operation); }
        }

        internal static void AbandonReservedExclusiveOperation()
        {
            lock (ExclusiveStateLock)
            {
                var token = _operationToken;
                if (token == null || token.State != ScopeSuspended || token.InitialThreadId != Thread.CurrentThread.ManagedThreadId)
                    throw new InvalidOperationException("只有挂起该作用域的原线程可放弃尚未接管的预约。");
                AbandonSuspendedToken(token);
            }
        }

        private static void AbandonSuspendedToken(ExclusiveOperationToken operation)
        {
            if (!ReferenceEquals(_operationToken, operation) || operation.State != ScopeSuspended)
                throw new InvalidOperationException("只能放弃当前已挂起且尚未被其他线程接管的 ToastFish 写门令牌。");
            operation.State = ScopeReleased;
            operation.OwnerThreadId = 0;
            _operationToken = null;
            Volatile.Write(ref _activeOperations, 0);
        }
        public const string PackageExtension = ".toastfishsync";
        public const string RecordsEntry = "records.json";
        public const string ManifestEntry = "manifest.json";
        public const long MaxArchiveBytes = 64L * 1024 * 1024;
        public const long MaxRecordsBytes = 128L * 1024 * 1024;
        public const int MaxManifestBytes = 256 * 1024;
        public const string StampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
        public const string SqlUtcStamp = "strftime('%Y-%m-%dT%H:%M:%f0000Z','now')";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly object Gate = new object();
        public static readonly string[] SupportedTables = BuildSupportedTables();
        private static readonly string[] SyncWordColumns = { "status", "difficulty", "daysBetweenReviews", "lastScore", "dateLastReviewed", "dateLearingDue" };

        private static string[] BuildSupportedTables()
        {
            var t = new List<string>(ToastFish.Model.WordTables.English);
            t.Add("StdJp_Mid");
            return t.ToArray();
        }

        internal static SQLiteConnection Open(string dbPath)
        {
            var b = new SQLiteConnectionStringBuilder();
            b.DataSource = dbPath;
            b.FailIfMissing = true;
            return new SQLiteConnection(b.ConnectionString);
        }

        internal static SQLiteCommand Cmd(SQLiteConnection db, SQLiteTransaction tx, string sql)
        {
            var c = db.CreateCommand();
            c.CommandText = sql;
            if (tx != null) c.Transaction = tx;
            return c;
        }

        internal static string NowStamp()
        {
            return DateTime.UtcNow.ToString(StampFormat, Inv);
        }

        internal static string ToStamp(DateTime utc)
        {
            if (utc.Kind == DateTimeKind.Local) utc = utc.ToUniversalTime();
            else if (utc.Kind == DateTimeKind.Unspecified) utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
            return utc.ToString(StampFormat, Inv);
        }

        internal static bool TryParseStamp(string s, out DateTime value)
        {
            return DateTime.TryParseExact(s, StampFormat, Inv, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
        }

        internal static void RequireStamp(string s, string field)
        {
            DateTime d;
            if (string.IsNullOrEmpty(s) || s.Length != 28 || !TryParseStamp(s, out d))
                throw new LearningSyncException(field + " 不是固定 UTC 时间戳。");
        }

        internal static void RequireShortText(string s, string field, bool allowEmpty, int maxLen)
        {
            if (s == null) { if (allowEmpty) return; throw new LearningSyncException(field + " 缺失。"); }
            if (!allowEmpty && s.Length == 0) throw new LearningSyncException(field + " 为空。");
            if (s.Length > maxLen || s.IndexOf('\0') >= 0) throw new LearningSyncException(field + " 长度或内容非法。");
        }

        internal static string Sha256Hex(byte[] bytes)
        {
            using (var h = SHA256.Create())
            {
                var digest = h.ComputeHash(bytes);
                var sb = new StringBuilder(digest.Length * 2);
                foreach (byte x in digest) sb.Append(x.ToString("x2", Inv));
                return sb.ToString();
            }
        }

        internal static string Sha256File(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var digest = sha.ComputeHash(fs);
                var sb = new StringBuilder(digest.Length * 2);
                foreach (byte x in digest) sb.Append(x.ToString("x2", Inv));
                return sb.ToString();
            }
        }

        public static void EnsureSchema(string dbPath)
        {
            lock (Gate)
            {
                using (var db = Open(dbPath))
                {
                    db.Open();
                    using (var tx = db.BeginTransaction())
                    {
                        EnsureSchema(db, tx);
                        tx.Commit();
                    }
                }
            }
        }

        public static SyncExportReport ExportCurrent(string outputPath)
        {
            var operation = TryBeginExclusiveOperation();
            if (operation == null)
                throw new LearningSyncException("学习、惊喜复习、同步或另一项学习记录操作正在占用写入门，请稍后再试。");
            try { return ExportCurrent(outputPath, operation); }
            finally { ReleaseExclusiveOperation(operation); }
        }

        // UI 在整个文件对话框/确认/结果提示期间持有同一个令牌；本方法只校验并借用，不释放调用方的令牌。
        internal static SyncExportReport ExportCurrent(string outputPath, ExclusiveOperationToken operation)
        {
            RequireExclusiveOperationOwned(operation);
            lock (Gate)
            {
                // 先把尚未结算的分数写成当日贡献，再读快照；保存包不会改设置或日志。
                ToastFish.Model.StudyLog.StudyLogManager.FlushPendingStudyLog();
                string dbPath = Path.Combine(PathHelper.ExeDir, "Resources", "inami.db");
                return ExportDatabase(dbPath, outputPath);
            }
        }

        public static SyncImportReport ImportCurrent(string packagePath)
        {
            var operation = TryBeginExclusiveOperation();
            if (operation == null)
                throw new LearningSyncException("学习、惊喜复习、同步或另一项学习记录操作正在占用写入门，请稍后再试。");
            try { return ImportCurrent(packagePath, operation); }
            finally { ReleaseExclusiveOperation(operation); }
        }

        // 与导出相同：借用整个 UI 作用域的令牌，返回后调用方仍持有门，直到最外层 finally 才释放。
        internal static SyncImportReport ImportCurrent(string packagePath, ExclusiveOperationToken operation)
        {
            RequireExclusiveOperationOwned(operation);
            lock (Gate)
            {
                string dbPath = Path.Combine(PathHelper.ExeDir, "Resources", "inami.db");
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ToastFishSyncBackups");
                return ImportDatabase(dbPath, packagePath, root);
            }
        }
    }
}
