using System;
using System.Collections.Generic;

namespace ToastFish.Model.Sync
{
    /// <summary>跨安装设备的纯数据合并包（不包含配置、密钥、日志或安装记录）。</summary>
    [Serializable]
    public class LearningSyncManifest
    {
        public string schema { get; set; }
        public int schemaVersion { get; set; }
        public string appVersion { get; set; }
        public string exportId { get; set; }
        public string originId { get; set; }
        public string exportedAtUtc { get; set; }
        public List<LearningSyncFile> files { get; set; }
        public LearningSyncCounts counts { get; set; }
        public List<string> skippedTables { get; set; }
    }

    [Serializable]
    public class LearningSyncFile
    {
        public string path { get; set; }
        public long bytes { get; set; }
        public string sha256 { get; set; }
    }

    [Serializable]
    public class LearningSyncCounts
    {
        public int words { get; set; }
        public int studyLog { get; set; }
        public int essays { get; set; }
    }

    [Serializable]
    public class LearningSyncBundle
    {
        public List<SyncWordRecord> words { get; set; }
        public List<SyncStudyRecord> studyLog { get; set; }
        public List<SyncEssayRecord> essays { get; set; }
        public LearningSyncBundle()
        {
            words = new List<SyncWordRecord>();
            studyLog = new List<SyncStudyRecord>();
            essays = new List<SyncEssayRecord>();
        }
    }

    [Serializable]
    public class SyncWordRecord
    {
        public string table { get; set; }
        public int wordRank { get; set; }
        public string headWord { get; set; }
        public int status { get; set; }
        public double? difficulty { get; set; }
        public double? daysBetweenReviews { get; set; }
        public double? lastScore { get; set; }
        public string dateLastReviewed { get; set; }
        public string dateLearingDue { get; set; }
        public string updatedAt { get; set; }
        public string originId { get; set; }
    }

    [Serializable]
    public class SyncStudyRecord
    {
        public string originId { get; set; }
        public string date { get; set; }
        public string bookName { get; set; }
        public int wordsReviewed { get; set; }
        public int scoreEASY { get; set; }
        public int scoreGOOD { get; set; }
        public int scoreHARD { get; set; }
        public int scoreAGAIN { get; set; }
        public string updatedAt { get; set; }
    }

    /// <summary>AI 短文/完形/翻译历史；答案与评分在同一快照里，按 syncKey LWW。</summary>
    [Serializable]
    public class SyncEssayRecord
    {
        public string syncKey { get; set; }
        public string createdAt { get; set; }
        public string bookName { get; set; }
        public int wordCount { get; set; }
        public string words { get; set; }
        public string essayEN { get; set; }
        public string essayCN { get; set; }
        public string questions { get; set; }
        public int attempted { get; set; }
        public int correct { get; set; }
        public int modelMode { get; set; }
        public string answers { get; set; }
        public string updatedAt { get; set; }
        public string originId { get; set; }
    }

    public class LearningSyncException : Exception
    {
        public LearningSyncException(string message) : base(message) { }
        public LearningSyncException(string message, Exception inner) : base(message, inner) { }
    }
}