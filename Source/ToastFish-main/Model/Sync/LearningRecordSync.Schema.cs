using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.Linq;

namespace ToastFish.Model.Sync
{
    public static partial class LearningRecordSync
    {
        private static bool TableExists(SQLiteConnection db, SQLiteTransaction tx, string table)
        {
            using (var q = Cmd(db, tx, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@n"))
            {
                q.Parameters.AddWithValue("@n", table);
                return Convert.ToInt32(q.ExecuteScalar()) > 0;
            }
        }

        private static HashSet<string> ColumnsOf(SQLiteConnection db, SQLiteTransaction tx, string table)
        {
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!TableExists(db, tx, table)) return cols;
            using (var q = Cmd(db, tx, "PRAGMA table_info([" + table + "])"))
            using (var r = q.ExecuteReader())
                while (r.Read()) cols.Add(r.GetString(1));
            return cols;
        }

        private static string Meta(SQLiteConnection db, SQLiteTransaction tx, string key)
        {
            using (var q = Cmd(db, tx, "SELECT Value FROM SyncMetadata WHERE Key=@k"))
            {
                q.Parameters.AddWithValue("@k", key);
                object v = q.ExecuteScalar();
                return v == null || v == DBNull.Value ? null : Convert.ToString(v, Inv);
            }
        }

        private static void SetMeta(SQLiteConnection db, SQLiteTransaction tx, string key, string value)
        {
            using (var q = Cmd(db, tx, "INSERT INTO SyncMetadata(Key,Value) VALUES(@k,@v) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value"))
            {
                q.Parameters.AddWithValue("@k", key);
                q.Parameters.AddWithValue("@v", value ?? "");
                q.ExecuteNonQuery();
            }
        }

        internal static void EnsureSchema(SQLiteConnection db, SQLiteTransaction tx)
        {
            using (var q = Cmd(db, tx, @"CREATE TABLE IF NOT EXISTS SyncMetadata (
                Key TEXT PRIMARY KEY NOT NULL,
                Value TEXT NOT NULL)")) q.ExecuteNonQuery();
            string origin = Meta(db, tx, "installation_id");
            if (string.IsNullOrEmpty(origin))
            {
                origin = Guid.NewGuid().ToString("N");
                SetMeta(db, tx, "installation_id", origin);
            }
            if (Meta(db, tx, "sync_importing") == null) SetMeta(db, tx, "sync_importing", "0");

            using (var q = Cmd(db, tx, @"CREATE TABLE IF NOT EXISTS SyncWordState (
                TableName TEXT NOT NULL,
                WordRank INTEGER NOT NULL,
                UpdatedAt TEXT NOT NULL,
                OriginId TEXT NOT NULL,
                PRIMARY KEY(TableName, WordRank))")) q.ExecuteNonQuery();

            using (var q = Cmd(db, tx, @"CREATE TABLE IF NOT EXISTS StudyLog (
                id INTEGER PRIMARY KEY AUTOINCREMENT, date TEXT NOT NULL UNIQUE, bookName TEXT NOT NULL,
                wordsReviewed INTEGER DEFAULT 0, scoreEASY INTEGER DEFAULT 0, scoreGOOD INTEGER DEFAULT 0,
                scoreHARD INTEGER DEFAULT 0, scoreAGAIN INTEGER DEFAULT 0)")) q.ExecuteNonQuery();

            using (var q = Cmd(db, tx, @"CREATE TABLE IF NOT EXISTS SyncStudyContribution (
                OriginId TEXT NOT NULL,
                Date TEXT NOT NULL,
                BookName TEXT NOT NULL,
                WordsReviewed INTEGER NOT NULL DEFAULT 0,
                ScoreEASY INTEGER NOT NULL DEFAULT 0,
                ScoreGOOD INTEGER NOT NULL DEFAULT 0,
                ScoreHARD INTEGER NOT NULL DEFAULT 0,
                ScoreAGAIN INTEGER NOT NULL DEFAULT 0,
                UpdatedAt TEXT NOT NULL,
                PRIMARY KEY(OriginId, Date, BookName))")) q.ExecuteNonQuery();

            using (var q = Cmd(db, tx, @"CREATE TABLE IF NOT EXISTS EssayLog (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                createdAt TEXT, bookName TEXT, wordCount INTEGER,
                words TEXT, essayEN TEXT, essayCN TEXT, questions TEXT,
                attempted INTEGER, correct INTEGER, modelMode INTEGER, answers TEXT)")) q.ExecuteNonQuery();
            var essayCols = ColumnsOf(db, tx, "EssayLog");
            foreach (var col in new[] { "syncKey", "syncOriginId", "syncUpdatedAt", "answers" })
            {
                if (essayCols.Contains(col)) continue;
                string type = col == "syncKey" || col == "syncOriginId" || col == "syncUpdatedAt" ? "TEXT" : "TEXT";
                using (var q = Cmd(db, tx, "ALTER TABLE EssayLog ADD COLUMN " + col + " " + type)) q.ExecuteNonQuery();
            }

            // 旧 EssayLog 首次接入：给已有行稳定的同步键；已有键不重写。createdAt 是本地时间，转 UTC。
            var legacyEssays = new List<KeyValuePair<long, string>>();
            using (var q = Cmd(db, tx, "SELECT id,createdAt FROM EssayLog WHERE syncKey IS NULL OR syncKey=''"))
            using (var r = q.ExecuteReader())
                while (r.Read()) legacyEssays.Add(new KeyValuePair<long, string>(r.GetInt64(0), r.IsDBNull(1) ? "" : r.GetString(1)));
            foreach (var e in legacyEssays)
            {
                DateTime local;
                if (!DateTime.TryParseExact(e.Value ?? "", "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.AssumeLocal, out local))
                    local = DateTime.Now;
                using (var q = Cmd(db, tx, @"UPDATE EssayLog SET syncKey=@k,syncOriginId=@o,syncUpdatedAt=@u,
                    answers=CASE WHEN answers IS NULL THEN '[]' ELSE answers END WHERE id=@id"))
                {
                    q.Parameters.AddWithValue("@k", Guid.NewGuid().ToString("N"));
                    q.Parameters.AddWithValue("@o", origin);
                    q.Parameters.AddWithValue("@u", ToStamp(local));
                    q.Parameters.AddWithValue("@id", e.Key);
                    q.ExecuteNonQuery();
                }
            }
            // 修复较旧版本只写入了部分同步列的行；不改正文或已有键。
            using (var q = Cmd(db, tx, @"UPDATE EssayLog SET syncOriginId=@o WHERE syncOriginId IS NULL OR syncOriginId=''"))
            {
                q.Parameters.AddWithValue("@o", origin); q.ExecuteNonQuery();
            }
            using (var q = Cmd(db, tx, @"UPDATE EssayLog SET syncUpdatedAt=@u WHERE syncKey IS NOT NULL AND syncKey<>'' AND (syncUpdatedAt IS NULL OR syncUpdatedAt='')"))
            {
                q.Parameters.AddWithValue("@u", NowStamp()); q.ExecuteNonQuery();
            }
            using (var q = Cmd(db, tx, "CREATE UNIQUE INDEX IF NOT EXISTS UX_EssayLog_SyncKey ON EssayLog(syncKey) WHERE syncKey IS NOT NULL AND syncKey<>''")) q.ExecuteNonQuery();
            using (var q = Cmd(db, tx, @"CREATE TRIGGER IF NOT EXISTS TR_EssayLog_SyncInsert AFTER INSERT ON EssayLog
                WHEN NEW.syncKey IS NULL
                BEGIN
                  UPDATE EssayLog SET syncKey=lower(hex(randomblob(16))),
                    syncOriginId=(SELECT Value FROM SyncMetadata WHERE Key='installation_id'),
                    syncUpdatedAt=" + SqlUtcStamp + @" WHERE id=NEW.id;
                END")) q.ExecuteNonQuery();
            using (var q = Cmd(db, tx, "DROP TRIGGER IF EXISTS TR_EssayLog_SyncUpdate")) q.ExecuteNonQuery();
            using (var q = Cmd(db, tx, @"CREATE TRIGGER TR_EssayLog_SyncUpdate AFTER UPDATE OF answers,attempted,correct,modelMode,essayEN,essayCN,questions,words,wordCount ON EssayLog
                FOR EACH ROW WHEN COALESCE((SELECT Value FROM SyncMetadata WHERE Key='sync_importing'),'0') <> '1'
                  AND NEW.syncKey IS NOT NULL AND NEW.syncKey<>'' AND NEW.syncUpdatedAt IS OLD.syncUpdatedAt
                BEGIN
                  UPDATE EssayLog SET syncUpdatedAt=" + SqlUtcStamp + @",
                    syncOriginId=(SELECT Value FROM SyncMetadata WHERE Key='installation_id') WHERE id=NEW.id;
                END")) q.ExecuteNonQuery();

            foreach (string table in SupportedTables)
            {
                if (!TableExists(db, tx, table)) continue;
                var cols = ColumnsOf(db, tx, table);
                if (!cols.Contains("wordRank") || !cols.Contains("status")) continue;
                string trigger = "TR_" + table + "_SyncWord";
                using (var q = Cmd(db, tx, "DROP TRIGGER IF EXISTS [" + trigger + "]")) q.ExecuteNonQuery();
                var changed = SyncWordColumns.Where(x => cols.Contains(x)).Select(x => "[" + x + "]").ToArray();
                if (changed.Length == 0 || !cols.Contains("headWord")) continue;
                string sql = "CREATE TRIGGER [" + trigger + "] AFTER UPDATE OF " + string.Join(",", changed) +
                    " ON [" + table + "] FOR EACH ROW WHEN COALESCE((SELECT Value FROM SyncMetadata WHERE Key='sync_importing'),'0') <> '1' " +
                    "BEGIN INSERT OR REPLACE INTO SyncWordState(TableName,WordRank,UpdatedAt,OriginId) VALUES('" + table.Replace("'", "''") + "',NEW.wordRank," +
                    SqlUtcStamp + ",(SELECT Value FROM SyncMetadata WHERE Key='installation_id')); END";
                using (var q = Cmd(db, tx, sql)) q.ExecuteNonQuery();

                // 旧库首次接入：只给已有学习进度的词补元数据，不把未学词导进账本。
                var legacy = new List<KeyValuePair<int, string>>();
                using (var q = Cmd(db, tx, "SELECT t.wordRank,t.dateLastReviewed FROM [" + table + "] t LEFT JOIN SyncWordState s ON s.TableName=@t AND s.WordRank=t.wordRank WHERE s.WordRank IS NULL AND CAST(t.status AS TEXT) <> '0'"))
                {
                    q.Parameters.AddWithValue("@t", table);
                    using (var r = q.ExecuteReader())
                        while (r.Read()) legacy.Add(new KeyValuePair<int, string>(r.GetInt32(0), r.IsDBNull(1) ? "" : Convert.ToString(r.GetValue(1), Inv)));
                }
                foreach (var w in legacy)
                {
                    DateTime dt;
                    if (!DateTime.TryParse(w.Value ?? "", Inv, DateTimeStyles.AssumeLocal, out dt)) dt = DateTime.Now;
                    using (var q = Cmd(db, tx, "INSERT OR IGNORE INTO SyncWordState(TableName,WordRank,UpdatedAt,OriginId) VALUES(@t,@r,@u,@o)"))
                    {
                        q.Parameters.AddWithValue("@t", table); q.Parameters.AddWithValue("@r", w.Key);
                        q.Parameters.AddWithValue("@u", ToStamp(dt)); q.Parameters.AddWithValue("@o", origin); q.ExecuteNonQuery();
                    }
                }
            }

            if (Meta(db, tx, "study_seed_v1") != "1")
            {
                var legacyStudy = new List<object[]>();
                using (var q = Cmd(db, tx, "SELECT date,bookName,wordsReviewed,scoreEASY,scoreGOOD,scoreHARD,scoreAGAIN FROM StudyLog"))
                using (var r = q.ExecuteReader())
                {
                    while (r.Read())
                    {
                        int[] n = new int[5];
                        for (int i = 0; i < 5; i++) n[i] = r.IsDBNull(i + 2) ? 0 : Convert.ToInt32(r.GetValue(i + 2), Inv);
                        legacyStudy.Add(new object[] { r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0), Inv), r.IsDBNull(1) ? "CET6_3" : Convert.ToString(r.GetValue(1), Inv), n });
                    }
                }
                foreach (var row in legacyStudy)
                {
                    string date = (string)row[0];
                    DateTime localDay;
                    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", Inv, DateTimeStyles.AssumeLocal, out localDay)) localDay = DateTime.Now;
                    int[] n = (int[])row[2];
                    using (var q = Cmd(db, tx, @"INSERT OR IGNORE INTO SyncStudyContribution
                        (OriginId,Date,BookName,WordsReviewed,ScoreEASY,ScoreGOOD,ScoreHARD,ScoreAGAIN,UpdatedAt)
                        VALUES(@o,@d,@b,@w,@e,@g,@h,@a,@u)"))
                    {
                        q.Parameters.AddWithValue("@o", origin); q.Parameters.AddWithValue("@d", date);
                        q.Parameters.AddWithValue("@b", (string)row[1]); q.Parameters.AddWithValue("@w", n[0]);
                        q.Parameters.AddWithValue("@e", n[1]); q.Parameters.AddWithValue("@g", n[2]);
                        q.Parameters.AddWithValue("@h", n[3]); q.Parameters.AddWithValue("@a", n[4]);
                        q.Parameters.AddWithValue("@u", ToStamp(localDay)); q.ExecuteNonQuery();
                    }
                }
                SetMeta(db, tx, "study_seed_v1", "1");
            }
        }

        /// <summary>LogStudySession 的原子账本更新；StudyLog 仍是按日聚合的兼容视图/缓存。</summary>
        internal static void TrackStudyContribution(SQLiteConnection db, string bookName, int total,
            int easy, int good, int hard, int again)
        {
            using (var tx = db.BeginTransaction())
            {
                TrackStudyContribution(db, tx, bookName, total, easy, good, hard, again);
                tx.Commit();
            }
        }

        /// <summary>在调用方已开启的事务内记一笔本机贡献；用于导入事务内先结算本机 pending，失败时一并回滚。</summary>
        internal static void TrackStudyContribution(SQLiteConnection db, SQLiteTransaction tx, string bookName, int total,
            int easy, int good, int hard, int again)
        {
            if (string.IsNullOrEmpty(bookName)) bookName = "CET6_3";
            EnsureSchema(db, tx);
            string origin = Meta(db, tx, "installation_id");
            string today = DateTime.Today.ToString("yyyy-MM-dd", Inv);
            string oldStamp = null;
            using (var q = Cmd(db, tx, "SELECT UpdatedAt FROM SyncStudyContribution WHERE OriginId=@o AND Date=@d AND BookName=@b"))
            {
                q.Parameters.AddWithValue("@o", origin); q.Parameters.AddWithValue("@d", today); q.Parameters.AddWithValue("@b", bookName);
                object v = q.ExecuteScalar(); if (v != null && v != DBNull.Value) oldStamp = Convert.ToString(v, Inv);
            }
            DateTime nowUtc = DateTime.UtcNow, oldUtc;
            if (oldStamp != null && TryParseStamp(oldStamp, out oldUtc) && oldUtc >= nowUtc) nowUtc = oldUtc.AddTicks(1);
            string stamp = ToStamp(nowUtc);
            using (var q = Cmd(db, tx, @"INSERT INTO SyncStudyContribution
                (OriginId,Date,BookName,WordsReviewed,ScoreEASY,ScoreGOOD,ScoreHARD,ScoreAGAIN,UpdatedAt)
                VALUES(@o,@d,@b,@w,@e,@g,@h,@a,@u)
                ON CONFLICT(OriginId,Date,BookName) DO UPDATE SET
                WordsReviewed=WordsReviewed+excluded.WordsReviewed,ScoreEASY=ScoreEASY+excluded.ScoreEASY,
                ScoreGOOD=ScoreGOOD+excluded.ScoreGOOD,ScoreHARD=ScoreHARD+excluded.ScoreHARD,
                ScoreAGAIN=ScoreAGAIN+excluded.ScoreAGAIN,UpdatedAt=excluded.UpdatedAt"))
            {
                q.Parameters.AddWithValue("@o", origin); q.Parameters.AddWithValue("@d", today); q.Parameters.AddWithValue("@b", bookName);
                q.Parameters.AddWithValue("@w", total); q.Parameters.AddWithValue("@e", easy); q.Parameters.AddWithValue("@g", good);
                q.Parameters.AddWithValue("@h", hard); q.Parameters.AddWithValue("@a", again); q.Parameters.AddWithValue("@u", stamp);
                q.ExecuteNonQuery();
            }
            RebuildStudyDay(db, tx, today);
        }

        internal static void RebuildStudyDay(SQLiteConnection db, SQLiteTransaction tx, string date)
        {
            string book;
            using (var q = Cmd(db, tx, "SELECT BookName FROM SyncStudyContribution WHERE Date=@d ORDER BY UpdatedAt DESC,OriginId DESC,BookName DESC LIMIT 1"))
            {
                q.Parameters.AddWithValue("@d", date); object v = q.ExecuteScalar(); book = v == null || v == DBNull.Value ? "CET6_3" : Convert.ToString(v, Inv);
            }
            long[] sums = new long[5];
            using (var q = Cmd(db, tx, @"SELECT COALESCE(SUM(WordsReviewed),0),COALESCE(SUM(ScoreEASY),0),COALESCE(SUM(ScoreGOOD),0),COALESCE(SUM(ScoreHARD),0),COALESCE(SUM(ScoreAGAIN),0) FROM SyncStudyContribution WHERE Date=@d"))
            {
                q.Parameters.AddWithValue("@d", date);
                using (var r = q.ExecuteReader()) if (r.Read()) for (int i = 0; i < 5; i++) sums[i] = r.GetInt64(i);
            }
            using (var q = Cmd(db, tx, @"INSERT INTO StudyLog(date,bookName,wordsReviewed,scoreEASY,scoreGOOD,scoreHARD,scoreAGAIN)
                VALUES(@d,@b,@w,@e,@g,@h,@a)
                ON CONFLICT(date) DO UPDATE SET bookName=excluded.bookName,wordsReviewed=excluded.wordsReviewed,scoreEASY=excluded.scoreEASY,scoreGOOD=excluded.scoreGOOD,scoreHARD=excluded.scoreHARD,scoreAGAIN=excluded.scoreAGAIN"))
            {
                q.Parameters.AddWithValue("@d", date); q.Parameters.AddWithValue("@b", book);
                q.Parameters.AddWithValue("@w", sums[0]); q.Parameters.AddWithValue("@e", sums[1]); q.Parameters.AddWithValue("@g", sums[2]);
                q.Parameters.AddWithValue("@h", sums[3]); q.Parameters.AddWithValue("@a", sums[4]); q.ExecuteNonQuery();
            }
        }
    }
}