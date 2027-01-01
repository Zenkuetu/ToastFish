using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace ToastFish.Model.Sync
{
    public static partial class LearningRecordSync
    {
        private sealed class BackupInfo
        {
            public string Directory;
            public List<string> Files = new List<string>();
        }

        public static SyncImportReport ImportDatabase(string dbPath, string packagePath, string backupRoot)
        {
            if (string.IsNullOrEmpty(dbPath) || string.IsNullOrEmpty(packagePath)) throw new LearningSyncException("导入参数不能为空。");
            string fullDb = Path.GetFullPath(dbPath), fullPackage = Path.GetFullPath(packagePath);
            if (!File.Exists(fullDb)) throw new LearningSyncException("数据库不存在：" + fullDb);
            LearningSyncManifest manifest;
            LearningSyncBundle bundle = ReadPackage(fullPackage, out manifest);
            string root = string.IsNullOrEmpty(backupRoot)
                ? Path.Combine(Path.GetDirectoryName(fullDb), "SyncBackups") : Path.GetFullPath(backupRoot);
            BackupInfo backup = null;
            bool backupReady = false;
            try
            {
                using (var db = Open(fullDb))
                {
                    db.Open();
                    db.DefaultTimeout = 5;
                    // deferredLock=false => BEGIN IMMEDIATE。取得唯一写者锁后才做一致备份；锁一直持有到提交/回滚。
                    // SQLite.NET 将此重载标为 Obsolete，但标准 BeginTransaction() 是 deferred，不能替代这里的写者锁。
#pragma warning disable 0618
                    using (var tx = db.BeginTransaction(IsolationLevel.Serializable, false))
#pragma warning restore 0618
                    {
                        try
                        {
                            backup = MakeBackup(fullDb, root);
                            backupReady = true;
                            EnsureSchema(db, tx);
                            SetMeta(db, tx, "sync_importing", "1");
                            var report = new SyncImportReport
                            {
                                ExportId = manifest.exportId, ImportedOriginId = manifest.originId,
                                BackupDirectory = backup.Directory, BackupFiles = backup.Files
                            };
                            var columns = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                            foreach (string table in SupportedTables) columns[table] = ColumnsOf(db, tx, table);
                            SettleLocalPending(db, tx, report);
                            ApplyWords(db, tx, bundle.words, columns, report);
                            ApplyStudy(db, tx, bundle.studyLog, report);
                            ApplyEssays(db, tx, bundle.essays, report);
                            RecomputeCounts(db, tx, columns);
                            using (var q = Cmd(db, tx, "PRAGMA integrity_check"))
                            using (var r = q.ExecuteReader())
                            {
                                bool any = false;
                                while (r.Read())
                                {
                                    any = true;
                                    string verdict = Convert.ToString(r.GetValue(0), Inv);
                                    if (!string.Equals(verdict, "ok", StringComparison.OrdinalIgnoreCase)) throw new LearningSyncException("导入后的 integrity_check 未通过：" + verdict);
                                }
                                if (!any) throw new LearningSyncException("integrity_check 未返回结果。");
                            }
                            SetMeta(db, tx, "sync_importing", "0");
                            tx.Commit();
                            return report;
                        }
                        catch (Exception)
                        {
                            try { tx.Rollback(); } catch { }
                            throw;
                        }
                    }
                }
            }
            catch (LearningSyncException) when (!backupReady)
            {
                throw;
            }
            catch (Exception ex) when (!backupReady)
            {
                throw new LearningSyncException("导入失败，数据库未修改，未生成可用备份。原因：" + ex.Message, ex);
            }
            catch (Exception ex)
            {
                throw new LearningSyncException("导入失败，事务已回滚，原学习数据未改变；导入前的一致快照保留在 " + backup.Directory + "。原因：" + ex.Message, ex);
            }
        }

        /// <summary>
        /// 调用方已持有 BEGIN IMMEDIATE。用 SQLite Online Backup API 生成一个同时间点的单文件快照，
        /// 包含已提交的 WAL 内容；随后只读打开备份并跑 integrity_check。失败只清理本次新建目录。
        /// </summary>
        private static BackupInfo MakeBackup(string db, string root)
        {
            var info = new BackupInfo();
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", Inv) + "-" + Guid.NewGuid().ToString("N");
            info.Directory = Path.Combine(root, stamp);
            string name = Path.GetFileName(db);
            string dest = Path.Combine(info.Directory, name);
            try
            {
                Directory.CreateDirectory(info.Directory);
                using (var source = Open(db))
                {
                    source.Open();
                    var destBuilder = new SQLiteConnectionStringBuilder();
                    destBuilder.DataSource = dest;
                    destBuilder.FailIfMissing = false;
                    using (var target = new SQLiteConnection(destBuilder.ConnectionString))
                    {
                        target.Open();
                        source.BackupDatabase(target, "main", "main", -1, null, 0);
                        // 备份会连同源库的 WAL 模式一起复制。验证前将快照本身切回 DELETE 日志模式，
                        // 这样备份目录只留下独立可打开的主库文件，不带源库或验证连接创建的 -wal/-shm。
                        using (var q = target.CreateCommand())
                        {
                            q.CommandText = "PRAGMA journal_mode=DELETE";
                            string mode = Convert.ToString(q.ExecuteScalar(), Inv);
                            if (!string.Equals(mode, "delete", StringComparison.OrdinalIgnoreCase)) throw new IOException("备份库切换单文件日志模式失败：" + mode);
                        }
                    }
                }
                long bytes = new FileInfo(dest).Length;
                if (bytes <= 0) throw new IOException("在线备份为空。");
                var readBuilder = new SQLiteConnectionStringBuilder();
                readBuilder.DataSource = dest;
                readBuilder.ReadOnly = true;
                readBuilder.FailIfMissing = true;
                using (var check = new SQLiteConnection(readBuilder.ConnectionString))
                {
                    check.Open();
                    using (var q = check.CreateCommand())
                    {
                        q.CommandText = "PRAGMA integrity_check";
                        using (var r = q.ExecuteReader())
                        {
                            bool any = false;
                            while (r.Read())
                            {
                                any = true;
                                string verdict = Convert.ToString(r.GetValue(0), Inv);
                                if (!string.Equals(verdict, "ok", StringComparison.OrdinalIgnoreCase)) throw new IOException("备份 integrity_check 未通过：" + verdict);
                            }
                            if (!any) throw new IOException("备份 integrity_check 未返回结果。");
                        }
                    }
                }
                info.Files.Add(name);
                return info;
            }
            catch (Exception ex)
            {
                foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
                {
                    try { if (File.Exists(dest + suffix)) File.Delete(dest + suffix); } catch { }
                }
                try { if (Directory.Exists(info.Directory)) Directory.Delete(info.Directory, true); } catch { }
                throw new LearningSyncException("导入前在线一致备份失败，未修改数据库：" + ex.Message, ex);
            }
        }

        /// <summary>
        /// 在同一导入事务内先按 #133 的资格/分桶规则结算本机合法 pending，再接收远端最新状态。
        /// 远端词稍后统一写 dateLastReviewed_bak 基线，因此启动/退出 PostLearnApply 不会把导入进度再记为本机成绩。
        /// </summary>
        private static void SettleLocalPending(SQLiteConnection db, SQLiteTransaction tx, SyncImportReport report)
        {
            int total = 0, easy = 0, good = 0, hard = 0, again = 0;
            foreach (string table in ToastFish.Model.WordTables.English)
            {
                if (!TableExists(db, tx, table)) continue;
                var pending = new List<KeyValuePair<int, string>>();
                using (var q = Cmd(db, tx, "SELECT wordRank,lastScore,dateLastReviewed FROM [" + table + "] WHERE status = 5 AND lastScore > 0 AND dateLastReviewed IS NOT NULL AND dateLastReviewed != '' AND (dateLastReviewed_bak IS NULL OR dateLastReviewed_bak = '' OR dateLastReviewed != dateLastReviewed_bak)"))
                using (var r = q.ExecuteReader())
                {
                    while (r.Read())
                    {
                        int rank = r.GetInt32(0);
                        double score = r.IsDBNull(1) ? 0 : Convert.ToDouble(r.GetValue(1), Inv);
                        string dlr = r.IsDBNull(2) ? "" : r.GetString(2);
                        pending.Add(new KeyValuePair<int, string>(rank, dlr));
                        total++;
                        if (score >= 0.95) easy++;
                        else if (score >= 0.75) good++;
                        else if (score >= 0.55) hard++;
                        else again++;
                    }
                }
                foreach (var row in pending)
                {
                    using (var q = Cmd(db, tx, "UPDATE [" + table + "] SET dateLastReviewed_bak=@dlr WHERE wordRank=@rank"))
                    {
                        q.Parameters.AddWithValue("@dlr", row.Value);
                        q.Parameters.AddWithValue("@rank", row.Key);
                        if (q.ExecuteNonQuery() != 1) Bad(table + " 结算本地 pending 的更新行数异常。");
                    }
                }
            }
            if (total == 0) return;
            string bookName = ToastFish.Model.SqliteControl.Select.TABLE_NAME;
            try
            {
                using (var q = Cmd(db, tx, "SELECT currentBookName FROM Global"))
                {
                    object value = q.ExecuteScalar();
                    if (value != null && value != DBNull.Value && Convert.ToString(value, Inv).Trim().Length > 0)
                        bookName = Convert.ToString(value, Inv).Trim();
                }
            }
            catch { }
            TrackStudyContribution(db, tx, bookName, total, easy, good, hard, again);
            report.LocalWordsSettled = total;
        }

        private static byte[] ReadBounded(ZipArchiveEntry entry, long limit, string label)
        {
            if (entry.Length < 0 || entry.Length > limit) throw new LearningSyncException(label + " 超过允许的大小。");
            var ms = new MemoryStream(entry.Length > int.MaxValue ? int.MaxValue : (int)entry.Length);
            using (var input = entry.Open())
            {
                var buf = new byte[81920]; long total = 0;
                while (true)
                {
                    int n = input.Read(buf, 0, buf.Length); if (n <= 0) break;
                    total += n;
                    if (total > limit || total > entry.Length) throw new LearningSyncException(label + " 实际长度超过声明或上限。");
                    ms.Write(buf, 0, n);
                }
                if (total != entry.Length) throw new LearningSyncException(label + " 实际长度与 ZIP 声明不符。");
            }
            return ms.ToArray();
        }

        private static LearningSyncBundle ReadPackage(string path, out LearningSyncManifest manifest)
        {
            if (!File.Exists(path)) throw new LearningSyncException("找不到同步包：" + path);
            string ext = Path.GetExtension(path);
            if (!string.Equals(ext, PackageExtension, StringComparison.OrdinalIgnoreCase)) throw new LearningSyncException("不是 ToastFish 同步包（扩展名应为 " + PackageExtension + "）。");
            manifest = null;
            try
            {
                long archiveBytes = new FileInfo(path).Length;
                if (archiveBytes <= 0 || archiveBytes > MaxArchiveBytes) throw new LearningSyncException("同步包必须大于 0 且不超过 64 MiB。");
                byte[] manifestBytes, recordsBytes;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, false))
                {
                    if (zip.Entries.Count != 2) throw new LearningSyncException("同步包必须且只能包含 manifest.json 与 records.json 两个根文件。");
                    ZipArchiveEntry me = null, re = null;
                    foreach (var entry in zip.Entries)
                    {
                        string n = entry.FullName;
                        if (n == ManifestEntry) { if (me != null) throw new LearningSyncException("manifest.json 重复。"); me = entry; }
                        else if (n == RecordsEntry) { if (re != null) throw new LearningSyncException("records.json 重复。"); re = entry; }
                        else throw new LearningSyncException("同步包含未知、目录或越界路径条目：" + n);
                        if (n.IndexOf('\\') >= 0 || n.IndexOf('/') >= 0 || n.IndexOf('\0') >= 0 || n.IndexOf(':') >= 0) throw new LearningSyncException("同步包含非法路径条目。");
                    }
                    if (me == null || re == null) throw new LearningSyncException("同步包缺少 manifest.json 或 records.json。");
                    manifestBytes = ReadBounded(me, MaxManifestBytes, ManifestEntry);
                    recordsBytes = ReadBounded(re, MaxRecordsBytes, RecordsEntry);
                }
                var utf = new UTF8Encoding(false, true);
                var js = new JavaScriptSerializer(); js.MaxJsonLength = int.MaxValue;
                manifest = js.Deserialize<LearningSyncManifest>(utf.GetString(manifestBytes));
                var bundle = js.Deserialize<LearningSyncBundle>(utf.GetString(recordsBytes));
                ValidateManifestShape(manifest);
                if (bundle == null || bundle.words == null || bundle.studyLog == null || bundle.essays == null) throw new LearningSyncException("records.json 缺少三类记录数组。");
                var file = manifest.files[0];
                if (recordsBytes.LongLength != file.bytes) throw new LearningSyncException("records.json 字节数不符。");
                if (!string.Equals(Sha256Hex(recordsBytes), file.sha256, StringComparison.OrdinalIgnoreCase)) throw new LearningSyncException("records.json SHA-256 校验失败。");
                if (manifest.counts.words != bundle.words.Count || manifest.counts.studyLog != bundle.studyLog.Count || manifest.counts.essays != bundle.essays.Count)
                    throw new LearningSyncException("manifest 记录数量与 records.json 不一致。");
                return bundle;
            }
            catch (LearningSyncException) { throw; }
            catch (Exception ex) { throw new LearningSyncException("同步包损坏、不是有效 ZIP，或 manifest/records 无法解析：" + ex.Message, ex); }
        }

        private static void ValidateManifestShape(LearningSyncManifest m)
        {
            if (m == null) throw new LearningSyncException("manifest.json 为空。");
            if (!string.Equals(m.schema, SchemaName, StringComparison.Ordinal)) throw new LearningSyncException("不认识的同步包 schema。");
            if (m.schemaVersion != SchemaVersion) throw new LearningSyncException("不支持的同步包版本：" + m.schemaVersion + "（当前只支持 1）。");
            RequireShortText(m.appVersion, "appVersion", false, 40);
            RequireShortText(m.exportId, "exportId", false, 128);
            RequireShortText(m.originId, "originId", false, 128);
            RequireStamp(m.exportedAtUtc, "exportedAtUtc");
            if (m.files == null || m.files.Count != 1) throw new LearningSyncException("manifest.files 必须且只能声明 records.json。");
            var f = m.files[0];
            if (f == null || f.path != RecordsEntry) throw new LearningSyncException("manifest 文件白名单不匹配。");
            if (f.bytes < 0 || f.bytes > MaxRecordsBytes) throw new LearningSyncException("manifest 声明的 records.json 大小非法。");
            if (string.IsNullOrEmpty(f.sha256) || f.sha256.Length != 64 || f.sha256.Any(c => !Uri.IsHexDigit(c))) throw new LearningSyncException("manifest 的 SHA-256 格式非法。");
            if (m.counts == null || m.counts.words < 0 || m.counts.studyLog < 0 || m.counts.essays < 0) throw new LearningSyncException("manifest.counts 非法。");
        }

        private static void Bad(string message) { throw new LearningSyncException(message); }
        private static void Finite(double? v, string field, double min, double max)
        {
            if (v.HasValue && (double.IsNaN(v.Value) || double.IsInfinity(v.Value) || v.Value < min || v.Value > max)) Bad(field + " 超出安全范围。");
        }

        private static bool ShouldReplace(string stamp, string origin, string oldStamp, string oldOrigin)
        {
            if (string.IsNullOrEmpty(oldStamp)) return true;
            int c = string.CompareOrdinal(stamp, oldStamp);
            if (c != 0) return c > 0;
            return string.CompareOrdinal(origin ?? "", oldOrigin ?? "") > 0;
        }

        private static string ReadState(SQLiteConnection db, SQLiteTransaction tx, string table, int rank, out string origin)
        {
            using (var q = Cmd(db, tx, "SELECT UpdatedAt,OriginId FROM SyncWordState WHERE TableName=@t AND WordRank=@r"))
            {
                q.Parameters.AddWithValue("@t", table); q.Parameters.AddWithValue("@r", rank);
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read()) { origin = null; return null; }
                    origin = r.IsDBNull(1) ? "" : r.GetString(1); return r.IsDBNull(0) ? null : r.GetString(0);
                }
            }
        }

        private static void ApplyWords(SQLiteConnection db, SQLiteTransaction tx, List<SyncWordRecord> words,
            Dictionary<string, HashSet<string>> columns, SyncImportReport report)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var w in words)
            {
                if (w == null) Bad("words 含空记录。");
                if (w.table == null || !SupportedTables.Contains(w.table, StringComparer.Ordinal)) Bad("不支持的词表：" + (w.table ?? "(null)") + "。Goin 不支持同步，必须安全跳过。");
                HashSet<string> cols = columns[w.table];
                if (cols.Count == 0) Bad("本机缺少词表 " + w.table + "，拒绝导入。");
                if (w.wordRank <= 0) Bad(w.table + " wordRank 非法。");
                if (!seen.Add(w.table + "\n" + w.wordRank)) Bad("同步包含重复词记录：" + w.table + "/" + w.wordRank);
                if (w.status < 0 || w.status > 5) Bad(w.table + " wordRank=" + w.wordRank + " status 超出 0..5。");
                RequireShortText(w.headWord, "headWord", false, 4096);
                RequireStamp(w.updatedAt, "word.updatedAt");
                RequireShortText(w.originId, "word.originId", false, 128);
                foreach (string req in new[] { "wordRank", "status", "headWord", "difficulty", "daysBetweenReviews", "lastScore", "dateLastReviewed" })
                    if (!cols.Contains(req)) Bad("本机 " + w.table + " 结构不符合可同步白名单（缺 " + req + "），整包拒绝。");
                if (w.table != "StdJp_Mid" && !cols.Contains("dateLastReviewed_bak")) Bad("本机 " + w.table + " 缺少 dateLastReviewed_bak，无法写入已结算基线，整包拒绝。");
                if (w.table == "StdJp_Mid" && (w.difficulty.HasValue || w.daysBetweenReviews.HasValue || w.lastScore.HasValue || w.dateLastReviewed != null || w.dateLearingDue != null))
                    Bad("StdJp_Mid 不支持 SM2 字段，整包拒绝。");
                Finite(w.difficulty, "difficulty", 0.0, 1.0);
                Finite(w.daysBetweenReviews, "daysBetweenReviews", 0.0, 10000000.0);
                Finite(w.lastScore, "lastScore", -1.0, 1.0);
                RequireShortText(w.dateLastReviewed, "dateLastReviewed", true, 64);
                RequireShortText(w.dateLearingDue, "dateLearingDue", true, 64);

                string oldOrigin;
                string oldStamp = ReadState(db, tx, w.table, w.wordRank, out oldOrigin);
                string actualHead = null;
                using (var q = Cmd(db, tx, "SELECT [headWord] FROM [" + w.table + "] WHERE wordRank=@r"))
                {
                    q.Parameters.AddWithValue("@r", w.wordRank); object v = q.ExecuteScalar();
                    if (v == null || v == DBNull.Value) Bad("本机 " + w.table + " 不存在 wordRank=" + w.wordRank + "，词身份不符。");
                    actualHead = Convert.ToString(v, Inv);
                }
                if (!string.Equals(actualHead, w.headWord, StringComparison.Ordinal)) Bad("词身份不符：" + w.table + " wordRank=" + w.wordRank + " 的 headWord 与包内不一致。");
                if (!ShouldReplace(w.updatedAt, w.originId, oldStamp, oldOrigin)) { report.WordsSkippedOld++; continue; }

                if (w.table == "StdJp_Mid")
                {
                    using (var q = Cmd(db, tx, "UPDATE [StdJp_Mid] SET [status]=@status WHERE wordRank=@r"))
                    {
                        q.Parameters.AddWithValue("@status", w.status); q.Parameters.AddWithValue("@r", w.wordRank);
                        if (q.ExecuteNonQuery() != 1) Bad("StdJp_Mid 更新行数异常。");
                    }
                }
                else
                {
                    bool reset = w.status == 0;
                    var parts = new List<string>();
                    using (var q = Cmd(db, tx, ""))
                    {
                        Action<string, object> set = (col, value) => { if (!cols.Contains(col)) return; parts.Add("[" + col + "]=@" + col); q.Parameters.AddWithValue("@" + col, value ?? DBNull.Value); };
                        set("status", w.status);
                        set("difficulty", reset ? (object)0.3 : w.difficulty);
                        set("daysBetweenReviews", reset ? (object)3.0 : w.daysBetweenReviews);
                        set("lastScore", reset ? (object)0.0 : w.lastScore);
                        set("dateLastReviewed", reset ? null : w.dateLastReviewed);
                        set("dateLearingDue", reset ? null : w.dateLearingDue);
                        // 导入的远端进度是已结算基线，不属于本机尚未记账的成绩。
                        // reset 的清零语义保留 NULL；其余状态令 bak=dlr（含空/NULL 的原样值），避免 PostLearnApply 再次记分。
                        if (reset) { if (cols.Contains("dateLastReviewed_bak")) parts.Add("[dateLastReviewed_bak]=NULL"); }
                        else set("dateLastReviewed_bak", w.dateLastReviewed);
                        q.CommandText = "UPDATE [" + w.table + "] SET " + string.Join(",", parts) + " WHERE wordRank=@wordRank";
                        q.Parameters.AddWithValue("@wordRank", w.wordRank);
                        if (q.ExecuteNonQuery() != 1) Bad(w.table + " 更新行数异常。");
                    }
                }
                using (var q = Cmd(db, tx, @"INSERT INTO SyncWordState(TableName,WordRank,UpdatedAt,OriginId) VALUES(@t,@r,@u,@o)
                    ON CONFLICT(TableName,WordRank) DO UPDATE SET UpdatedAt=excluded.UpdatedAt,OriginId=excluded.OriginId"))
                {
                    q.Parameters.AddWithValue("@t", w.table); q.Parameters.AddWithValue("@r", w.wordRank);
                    q.Parameters.AddWithValue("@u", w.updatedAt); q.Parameters.AddWithValue("@o", w.originId); q.ExecuteNonQuery();
                }
                report.WordsApplied++;
            }
        }

        private static void ApplyStudy(SQLiteConnection db, SQLiteTransaction tx, List<SyncStudyRecord> records, SyncImportReport report)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var affected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in records)
            {
                if (s == null) Bad("studyLog 含空记录。");
                RequireShortText(s.originId, "study.originId", false, 128);
                RequireShortText(s.date, "study.date", false, 10);
                DateTime d;
                if (!DateTime.TryParseExact(s.date, "yyyy-MM-dd", Inv, DateTimeStyles.None, out d)) Bad("StudyLog 日期不是合法 yyyy-MM-dd：" + s.date);
                RequireShortText(s.bookName, "study.bookName", false, 256);
                RequireStamp(s.updatedAt, "study.updatedAt");
                if (s.wordsReviewed < 0 || s.scoreEASY < 0 || s.scoreGOOD < 0 || s.scoreHARD < 0 || s.scoreAGAIN < 0) Bad("StudyLog 贡献计数不得为负。");
                long known = (long)s.scoreEASY + s.scoreGOOD + s.scoreHARD + s.scoreAGAIN;
                if (known > s.wordsReviewed) Bad("StudyLog 分数桶计数超过总词次（含 -1 未知余量语义）。");
                if (!seen.Add(s.originId + "\n" + s.date + "\n" + s.bookName)) Bad("StudyLog 含重复来源贡献键。");
                string oldStamp = null, oldOrigin = null;
                using (var q = Cmd(db, tx, "SELECT UpdatedAt,OriginId FROM SyncStudyContribution WHERE OriginId=@o AND Date=@d AND BookName=@b"))
                {
                    q.Parameters.AddWithValue("@o", s.originId); q.Parameters.AddWithValue("@d", s.date); q.Parameters.AddWithValue("@b", s.bookName);
                    using (var r = q.ExecuteReader()) if (r.Read()) { oldStamp = r.GetString(0); oldOrigin = r.GetString(1); }
                }
                if (!ShouldReplace(s.updatedAt, s.originId, oldStamp, oldOrigin)) { report.StudySkippedOld++; continue; }
                using (var q = Cmd(db, tx, @"INSERT INTO SyncStudyContribution(OriginId,Date,BookName,WordsReviewed,ScoreEASY,ScoreGOOD,ScoreHARD,ScoreAGAIN,UpdatedAt)
                    VALUES(@o,@d,@b,@w,@e,@g,@h,@a,@u)
                    ON CONFLICT(OriginId,Date,BookName) DO UPDATE SET WordsReviewed=excluded.WordsReviewed,ScoreEASY=excluded.ScoreEASY,ScoreGOOD=excluded.ScoreGOOD,ScoreHARD=excluded.ScoreHARD,ScoreAGAIN=excluded.ScoreAGAIN,UpdatedAt=excluded.UpdatedAt"))
                {
                    q.Parameters.AddWithValue("@o", s.originId); q.Parameters.AddWithValue("@d", s.date); q.Parameters.AddWithValue("@b", s.bookName);
                    q.Parameters.AddWithValue("@w", s.wordsReviewed); q.Parameters.AddWithValue("@e", s.scoreEASY); q.Parameters.AddWithValue("@g", s.scoreGOOD);
                    q.Parameters.AddWithValue("@h", s.scoreHARD); q.Parameters.AddWithValue("@a", s.scoreAGAIN); q.Parameters.AddWithValue("@u", s.updatedAt);
                    q.ExecuteNonQuery();
                }
                affected.Add(s.date); report.StudyApplied++;
            }
            foreach (string date in affected) RebuildStudyDay(db, tx, date);
        }

        private static string DbText(string value) { return value ?? ""; }

        private static void ApplyEssays(SQLiteConnection db, SQLiteTransaction tx, List<SyncEssayRecord> records, SyncImportReport report)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in records)
            {
                if (e == null) Bad("essays 含空记录。");
                RequireShortText(e.syncKey, "essay.syncKey", false, 128);
                if (!seen.Add(e.syncKey)) Bad("essays 含重复 syncKey：" + e.syncKey);
                RequireShortText(e.createdAt, "essay.createdAt", false, 64);
                RequireShortText(e.bookName, "essay.bookName", false, 256);
                RequireStamp(e.updatedAt, "essay.updatedAt");
                RequireShortText(e.originId, "essay.originId", false, 128);
                if (e.wordCount < 0 || e.wordCount > 100000 || e.attempted < 0 || e.correct < 0 || e.correct > e.attempted) Bad("essay 数量或得分范围非法。");
                RequireShortText(e.words, "essay.words", true, int.MaxValue);
                RequireShortText(e.essayEN, "essay.essayEN", true, int.MaxValue);
                RequireShortText(e.essayCN, "essay.essayCN", true, int.MaxValue);
                RequireShortText(e.questions, "essay.questions", true, int.MaxValue);
                RequireShortText(e.answers, "essay.answers", true, int.MaxValue);
                long id = -1; string oldStamp = null, oldOrigin = null;
                using (var q = Cmd(db, tx, "SELECT id,syncUpdatedAt,syncOriginId FROM EssayLog WHERE syncKey=@k"))
                {
                    q.Parameters.AddWithValue("@k", e.syncKey);
                    using (var r = q.ExecuteReader()) if (r.Read()) { id = r.GetInt64(0); oldStamp = r.IsDBNull(1) ? null : r.GetString(1); oldOrigin = r.IsDBNull(2) ? null : r.GetString(2); }
                }
                if (id >= 0 && !ShouldReplace(e.updatedAt, e.originId, oldStamp, oldOrigin)) { report.EssaysSkippedOld++; continue; }
                using (var q = Cmd(db, tx, ""))
                {
                    q.CommandText = id < 0
                        ? @"INSERT INTO EssayLog(createdAt,bookName,wordCount,words,essayEN,essayCN,questions,attempted,correct,modelMode,answers,syncKey,syncOriginId,syncUpdatedAt)
                            VALUES(@c,@b,@wc,@w,@en,@cn,@q,@at,@cr,@mm,@ans,@k,@o,@u)"
                        : @"UPDATE EssayLog SET createdAt=@c,bookName=@b,wordCount=@wc,words=@w,essayEN=@en,essayCN=@cn,questions=@q,attempted=@at,correct=@cr,modelMode=@mm,answers=@ans,syncOriginId=@o,syncUpdatedAt=@u WHERE id=@id AND syncKey=@k";
                    q.Parameters.AddWithValue("@c", DbText(e.createdAt)); q.Parameters.AddWithValue("@b", DbText(e.bookName)); q.Parameters.AddWithValue("@wc", e.wordCount);
                    q.Parameters.AddWithValue("@w", DbText(e.words)); q.Parameters.AddWithValue("@en", DbText(e.essayEN)); q.Parameters.AddWithValue("@cn", DbText(e.essayCN));
                    q.Parameters.AddWithValue("@q", DbText(e.questions)); q.Parameters.AddWithValue("@at", e.attempted); q.Parameters.AddWithValue("@cr", e.correct);
                    q.Parameters.AddWithValue("@mm", e.modelMode); q.Parameters.AddWithValue("@ans", DbText(e.answers));
                    q.Parameters.AddWithValue("@k", e.syncKey); q.Parameters.AddWithValue("@o", e.originId); q.Parameters.AddWithValue("@u", e.updatedAt);
                    if (id >= 0) { q.Parameters.AddWithValue("@id", id); if (q.ExecuteNonQuery() != 1) Bad("essay 更新行数异常。"); }
                    else q.ExecuteNonQuery();
                }
                report.EssaysApplied++;
            }
        }

        private static void RecomputeCounts(SQLiteConnection db, SQLiteTransaction tx, Dictionary<string, HashSet<string>> columns)
        {
            if (!TableExists(db, tx, "Count")) return;
            foreach (string table in SupportedTables)
            {
                if (columns[table].Count == 0) continue;
                using (var q = Cmd(db, tx, "UPDATE Count SET current=(SELECT COUNT(*) FROM [" + table + "] WHERE CAST(status AS TEXT) <> '0'), number=(SELECT COUNT(*) FROM [" + table + "]) WHERE bookName=@b"))
                {
                    q.Parameters.AddWithValue("@b", table); q.ExecuteNonQuery();
                }
            }
        }
    }
}
