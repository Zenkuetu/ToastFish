using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace ToastFish.Model.Sync
{
    public static partial class LearningRecordSync
    {
        public static SyncExportReport ExportDatabase(string dbPath, string outputPath)
        {
            if (string.IsNullOrEmpty(dbPath) || string.IsNullOrEmpty(outputPath)) throw new LearningSyncException("导出路径不能为空。");
            string fullDb = Path.GetFullPath(dbPath), fullOut = Path.GetFullPath(outputPath);
            if (!File.Exists(fullDb)) throw new LearningSyncException("数据库不存在：" + fullDb);
            foreach (string forbidden in new[] { fullDb, fullDb + "-wal", fullDb + "-shm" })
                if (string.Equals(fullOut, forbidden, StringComparison.OrdinalIgnoreCase)) throw new LearningSyncException("导出文件不能覆盖数据库或其 WAL/SHM。");
            string outDir = Path.GetDirectoryName(fullOut);
            if (!Directory.Exists(outDir)) throw new LearningSyncException("导出目录不存在。");
            string temp = fullOut + ".partial-" + Guid.NewGuid().ToString("N");
            try
            {
                var bundle = new LearningSyncBundle();
                string origin; string exportedAt;
                using (var db = Open(fullDb))
                {
                    db.Open();
                    using (var tx = db.BeginTransaction())
                    {
                        EnsureSchema(db, tx);
                        origin = Meta(db, tx, "installation_id");
                        exportedAt = NowStamp();
                        ReadWords(db, tx, bundle, origin);
                        ReadStudy(db, tx, bundle);
                        ReadEssays(db, tx, bundle);
                        tx.Commit();
                    }
                }
                var js = new JavaScriptSerializer();
                js.MaxJsonLength = int.MaxValue;
                byte[] recordsBytes = new UTF8Encoding(false, true).GetBytes(js.Serialize(bundle));
                if (recordsBytes.LongLength > MaxRecordsBytes) throw new LearningSyncException("记录数据超过 128 MiB 上限，未写入导出文件。");
                var manifest = new LearningSyncManifest
                {
                    schema = SchemaName, schemaVersion = SchemaVersion,
                    appVersion = typeof(LearningRecordSync).Assembly.GetName().Version.ToString(),
                    exportId = Guid.NewGuid().ToString("N"), originId = origin, exportedAtUtc = exportedAt,
                    files = new List<LearningSyncFile> { new LearningSyncFile { path = RecordsEntry, bytes = recordsBytes.LongLength, sha256 = Sha256Hex(recordsBytes) } },
                    counts = new LearningSyncCounts { words = bundle.words.Count, studyLog = bundle.studyLog.Count, essays = bundle.essays.Count },
                    skippedTables = new List<string>()
                };
                if (TableExists(dbPath, "Goin")) manifest.skippedTables.Add("Goin");
                byte[] manifestBytes = new UTF8Encoding(false, true).GetBytes(js.Serialize(manifest));
                if (manifestBytes.Length > MaxManifestBytes) throw new LearningSyncException("manifest 超出大小上限。");

                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, false))
                {
                    WriteZipEntry(zip, ManifestEntry, manifestBytes);
                    WriteZipEntry(zip, RecordsEntry, recordsBytes);
                }
                long archiveBytes = new FileInfo(temp).Length;
                if (archiveBytes > MaxArchiveBytes) throw new LearningSyncException("同步包超过 64 MiB 上限，未保存。");
                string hash = Sha256File(temp);
                if (File.Exists(fullOut)) File.Delete(fullOut);
                File.Move(temp, fullOut);
                return new SyncExportReport
                {
                    OutputPath = fullOut, ExportId = manifest.exportId, OriginId = origin, Sha256 = hash, Bytes = archiveBytes,
                    Words = bundle.words.Count, StudyLog = bundle.studyLog.Count, Essays = bundle.essays.Count,
                    SkippedTables = string.Join("、", manifest.skippedTables.ToArray())
                };
            }
            catch (LearningSyncException) { throw; }
            catch (Exception ex) { throw new LearningSyncException("导出失败：" + ex.Message, ex); }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }

        private static bool TableExists(string dbPath, string table)
        {
            using (var db = Open(dbPath))
            {
                db.Open();
                return TableExists(db, null, table);
            }
        }

        private static void WriteZipEntry(ZipArchive zip, string name, byte[] bytes)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var s = e.Open()) s.Write(bytes, 0, bytes.Length);
        }

        private static void ReadWords(SQLiteConnection db, SQLiteTransaction tx, LearningSyncBundle bundle, string localOrigin)
        {
            foreach (string table in SupportedTables)
            {
                if (!TableExists(db, tx, table)) continue;
                var cols = ColumnsOf(db, tx, table);
                if (!cols.Contains("wordRank") || !cols.Contains("headWord") || !cols.Contains("status")) continue;
                bool isEnglish = table != "StdJp_Mid";
                string sql = "SELECT t.wordRank,t.headWord,t.status";
                foreach (string col in SyncWordColumns) if (col != "status" && cols.Contains(col)) sql += ",t.[" + col + "]";
                sql += ",s.UpdatedAt,s.OriginId FROM [" + table + "] t LEFT JOIN SyncWordState s ON s.TableName=@t AND s.WordRank=t.wordRank";
                using (var q = Cmd(db, tx, sql))
                {
                    q.Parameters.AddWithValue("@t", table);
                    using (var r = q.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            int status;
                            try { status = Convert.ToInt32(r.GetValue(2), Inv); } catch { throw new LearningSyncException("本机 " + table + " 的 status 无法读取。"); }
                            string updated = r.IsDBNull(3 + CountPresent(cols)) ? null : r.GetString(3 + CountPresent(cols));
                            string origin = r.IsDBNull(4 + CountPresent(cols)) ? null : r.GetString(4 + CountPresent(cols));
                            if (status == 0 && string.IsNullOrEmpty(updated)) continue;
                            string head = r.IsDBNull(1) ? null : Convert.ToString(r.GetValue(1), Inv);
                            if (string.IsNullOrEmpty(head)) throw new LearningSyncException("本机 " + table + " wordRank=" + r.GetInt32(0) + " 缺少词形身份，无法安全导出。");
                            if (string.IsNullOrEmpty(updated) || string.IsNullOrEmpty(origin))
                            {
                                // 元数据在 EnsureSchema 已迁移；此兜底不覆盖真实数据。
                                DateTime legacyTime = DateTime.UtcNow; DateTime dlr;
                                int dx = IndexOfCol(cols, "dateLastReviewed");
                                if (dx >= 0 && !r.IsDBNull(3 + dx) && DateTime.TryParse(Convert.ToString(r.GetValue(3 + dx), Inv), Inv, System.Globalization.DateTimeStyles.AssumeLocal, out dlr)) legacyTime = dlr;
                                updated = ToStamp(legacyTime); origin = localOrigin;
                            }
                            RequireStamp(updated, "本机 SyncWordState.UpdatedAt"); RequireShortText(origin, "本机 OriginId", false, 128);
                            var w = new SyncWordRecord { table = table, headWord = head, status = status, updatedAt = updated, originId = origin, wordRank = r.GetInt32(0) };
                            if (isEnglish)
                            {
                                if (status == 0)
                                {
                                    w.difficulty = 0.3; w.daysBetweenReviews = 3; w.lastScore = 0;
                                    w.dateLastReviewed = null; w.dateLearingDue = null;
                                }
                                else
                                {
                                    int ix;
                                    if ((ix = IndexOfCol(cols, "difficulty")) >= 0) w.difficulty = ReadNullableDouble(r, 3 + ix);
                                    if ((ix = IndexOfCol(cols, "daysBetweenReviews")) >= 0) w.daysBetweenReviews = ReadNullableDouble(r, 3 + ix);
                                    if ((ix = IndexOfCol(cols, "lastScore")) >= 0) w.lastScore = ReadNullableDouble(r, 3 + ix);
                                    if ((ix = IndexOfCol(cols, "dateLastReviewed")) >= 0) w.dateLastReviewed = ReadText(r, 3 + ix);
                                    if ((ix = IndexOfCol(cols, "dateLearingDue")) >= 0) w.dateLearingDue = ReadText(r, 3 + ix);
                                }
                            }
                            bundle.words.Add(w);
                        }
                    }
                }
            }
        }

        private static int CountPresent(HashSet<string> cols)
        {
            return SyncWordColumns.Count(x => x != "status" && cols.Contains(x));
        }
        // 与 SELECT 的附加列顺序一致：按 SyncWordColumns 取实际存在的列。
        private static int IndexOfCol(HashSet<string> cols, string col)
        {
            int i = 0;
            foreach (string c in SyncWordColumns) { if (c != "status" && cols.Contains(c)) { if (c == col) return i; i++; } }
            return -1;
        }
        private static double? ReadNullableDouble(SQLiteDataReader r, int ordinal)
        {
            if (r.IsDBNull(ordinal)) return null;
            return Convert.ToDouble(r.GetValue(ordinal), Inv);
        }
        private static string ReadText(SQLiteDataReader r, int ordinal)
        {
            return r.IsDBNull(ordinal) ? null : Convert.ToString(r.GetValue(ordinal), Inv);
        }

        private static void ReadStudy(SQLiteConnection db, SQLiteTransaction tx, LearningSyncBundle bundle)
        {
            using (var q = Cmd(db, tx, @"SELECT OriginId,Date,BookName,WordsReviewed,ScoreEASY,ScoreGOOD,ScoreHARD,ScoreAGAIN,UpdatedAt
                FROM SyncStudyContribution ORDER BY Date,OriginId,BookName"))
            using (var r = q.ExecuteReader())
            {
                while (r.Read())
                {
                    bundle.studyLog.Add(new SyncStudyRecord
                    {
                        originId = r.GetString(0), date = r.GetString(1), bookName = r.GetString(2),
                        wordsReviewed = Convert.ToInt32(r.GetValue(3), Inv), scoreEASY = Convert.ToInt32(r.GetValue(4), Inv),
                        scoreGOOD = Convert.ToInt32(r.GetValue(5), Inv), scoreHARD = Convert.ToInt32(r.GetValue(6), Inv),
                        scoreAGAIN = Convert.ToInt32(r.GetValue(7), Inv), updatedAt = r.GetString(8)
                    });
                }
            }
        }

        private static void ReadEssays(SQLiteConnection db, SQLiteTransaction tx, LearningSyncBundle bundle)
        {
            using (var q = Cmd(db, tx, @"SELECT syncKey,createdAt,bookName,wordCount,words,essayEN,essayCN,questions,attempted,correct,modelMode,answers,syncOriginId,syncUpdatedAt
                FROM EssayLog WHERE syncKey IS NOT NULL AND syncKey<>'' ORDER BY syncKey"))
            using (var r = q.ExecuteReader())
            {
                while (r.Read())
                {
                    bundle.essays.Add(new SyncEssayRecord
                    {
                        syncKey = ReadText(r, 0), createdAt = ReadText(r, 1), bookName = ReadText(r, 2),
                        wordCount = r.IsDBNull(3) ? 0 : Convert.ToInt32(r.GetValue(3), Inv),
                        words = ReadText(r, 4), essayEN = ReadText(r, 5), essayCN = ReadText(r, 6), questions = ReadText(r, 7),
                        attempted = r.IsDBNull(8) ? 0 : Convert.ToInt32(r.GetValue(8), Inv), correct = r.IsDBNull(9) ? 0 : Convert.ToInt32(r.GetValue(9), Inv),
                        modelMode = r.IsDBNull(10) ? 0 : Convert.ToInt32(r.GetValue(10), Inv), answers = ReadText(r, 11),
                        originId = ReadText(r, 12), updatedAt = ReadText(r, 13)
                    });
                }
            }
        }
    }
}