using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ToastFish.Model.Ai
{
    /// <summary>
    /// AI 短文配置。存储于 Resources\ai_config.txt（key=value 格式，明文）。
    /// provider: 0=DeepSeek（默认）, 1=Kimi（月之暗面开放平台）, 2=自定义（任意 OpenAI 兼容端点）,
    ///           3=Kimi Code 订阅（www.kimi.com/code，与开放平台是两套 Key，不通用）
    /// readingMode: 0=例句串读（默认）, 1=AI短文
    /// modelMode: 0=快速（flash，秒级）, 1=推理（pro 深度思考，约1~2分钟，质量更高）
    /// </summary>
    public static class AiConfig
    {
        public const int ProviderDeepSeek = 0;
        public const int ProviderKimi = 1;
        public const int ProviderCustom = 2;
        public const int ProviderKimiCode = 3;

        public static int Provider = ProviderDeepSeek;
        public static int ReadingMode = 0;
        public static int ModelMode = 0;
        public static string ApiKey = "";
        public static string BaseUrl = "https://api.deepseek.com";
        public static string Model = "deepseek-v4-flash";
        public static string ReasonModel = "deepseek-v4-pro";

        /// <summary>各服务商独立保存的 Key（键 = provider 编号），切换服务商时自动换用，互不覆盖。</summary>
        private static readonly Dictionary<int, string> _providerKeys = new Dictionary<int, string>();

        /// <summary>各服务商独立保存的模型名（键 = provider 编号）。预设只是首次进入时的默认值，用户改过就以用户值为准。</summary>
        private static readonly Dictionary<int, string> _providerModels = new Dictionary<int, string>();
        private static readonly Dictionary<int, string> _providerReasonModels = new Dictionary<int, string>();

        /// <summary>自定义服务商的端点与模型名（兼容旧配置；新配置改用 _providerModels 按服务商记忆）。</summary>
        private static string[] _customEndpoint = null;

        /// <summary>服务商预设：{ 接口地址, 快速模型, 推理模型 }。自定义服务商返回 null，保留用户手填值。</summary>
        public static string[] ProviderPreset(int provider)
        {
            switch (provider)
            {
                case ProviderDeepSeek:
                    return new[] { "https://api.deepseek.com", "deepseek-v4-flash", "deepseek-v4-pro" };
                // Kimi（月之暗面）：OpenAI 兼容端点。注意 Key 与端点必须同平台——platform.kimi.com 的 Key 配 api.moonshot.cn，
                // platform.kimi.ai 的 Key 配 api.moonshot.ai，混用会被 401 拒绝。
                case ProviderKimi:
                    return new[] { "https://api.moonshot.cn/v1", "kimi-k2.6", "kimi-k3" };
                // Kimi Code 订阅：与开放平台是两套 API，Key 不通用（混用 401），Key 在 www.kimi.com/code/console 创建。
                // 快速用 kimi-for-coding（K2.8 Preview，1M 上下文），推理用 k3-256k（K3 的 256K 版，Plus 及以上可用）。
                case ProviderKimiCode:
                    return new[] { "https://api.kimi.com/coding/v1", "kimi-for-coding", "k3-256k" };
                default:
                    return null;
            }
        }

        /// <summary>切换服务商：记住当前 Key、换用目标服务商已存的 Key、套用预设的接口地址与模型（自定义除外），并立即落盘。</summary>
        public static void ApplyProvider(int provider)
        {
            if (provider != Provider)
            {
                if (ApiKey != "") _providerKeys[Provider] = ApiKey;
                // 模型名是按服务商记忆的，离开前先记住
                _providerModels[Provider] = Model;
                _providerReasonModels[Provider] = ReasonModel;
                // 自定义服务商的端点/模型是手填的，离开前必须先记住，否则切走再切回会串成上一个服务商的值
                if (Provider == ProviderCustom)
                    _customEndpoint = new[] { BaseUrl, Model, ReasonModel };
                ApiKey = _providerKeys.ContainsKey(provider) ? _providerKeys[provider] : "";
            }
            Provider = provider;
            string[] preset = ProviderPreset(provider);
            if (preset != null)
            {
                BaseUrl = preset[0];
                Model = preset[1];
                ReasonModel = preset[2];
            }
            else if (_customEndpoint != null)
            {
                // 回到自定义：还原上次手填的端点与模型
                BaseUrl = _customEndpoint[0];
                Model = _customEndpoint[1];
                ReasonModel = _customEndpoint[2];
            }
            else
            {
                // #155：首次进入自定义服务商时不能沿用上一个服务商的端点/模型（会直接拿 DeepSeek 地址去自定义请求）
                BaseUrl = "https://api.openai.com/v1";
                Model = "gpt-4o-mini";
                ReasonModel = "gpt-4o-mini";
            }
            // 预设只是首次进入该服务商的默认值：用户改过模型名就以用户值为准
            string savedModel, savedReason;
            if (_providerModels.TryGetValue(provider, out savedModel) && !string.IsNullOrEmpty(savedModel))
                Model = savedModel;
            if (_providerReasonModels.TryGetValue(provider, out savedReason) && !string.IsNullOrEmpty(savedReason))
                ReasonModel = savedReason;
            Save();
        }

        /// <summary>服务商显示名，用于菜单与提示文案。</summary>
        public static string ProviderName
        {
            get
            {
                switch (Provider)
                {
                    case ProviderKimi: return "Kimi";
                    case ProviderKimiCode: return "Kimi Code 订阅";
                    case ProviderCustom: return "自定义";
                    default: return "DeepSeek";
                }
            }
        }

        private static string _customUrl = null;
        private static string _customModel = null;
        private static string _customReasonModel = null;

        private static bool _loaded = false;

        private static string ConfigPath
        {
            get
            {
                string exeDir = PathHelper.ExeDir;
                return Path.Combine(exeDir, "Resources", "ai_config.txt");
            }
        }

        public static void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(ConfigPath)) return;
                bool sawApiKeyLine = false;
                foreach (string line in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "provider": int.TryParse(v, out Provider); break;
                        case "readingMode": int.TryParse(v, out ReadingMode); break;
                        case "modelMode": int.TryParse(v, out ModelMode); break;
                        case "apiKey": sawApiKeyLine = true; ApiKey = v; break;
                        case "baseUrl": if (v != "") BaseUrl = v; break;
                        case "model": if (v != "") Model = v; break;
                        case "reasonModel": if (v != "") ReasonModel = v; break;
                        case "customBaseUrl": _customUrl = v; break;
                        case "customModel": _customModel = v; break;
                        case "customReasonModel": _customReasonModel = v; break;
                        default:
                            // apiKey.1=xxx / model.1=xxx / reasonModel.1=xxx 形式：某个服务商专用值
                            if (k.StartsWith("apiKey.", StringComparison.Ordinal))
                            {
                                int pid;
                                if (int.TryParse(k.Substring("apiKey.".Length), out pid)) _providerKeys[pid] = v;
                            }
                            else if (k.StartsWith("model.", StringComparison.Ordinal))
                            {
                                int pid;
                                if (int.TryParse(k.Substring("model.".Length), out pid)) _providerModels[pid] = v;
                            }
                            else if (k.StartsWith("reasonModel.", StringComparison.Ordinal))
                            {
                                int pid;
                                if (int.TryParse(k.Substring("reasonModel.".Length), out pid)) _providerReasonModels[pid] = v;
                            }
                            break;
                    }
                }
                // apiKey 存的是当前服务商的 Key，回填到按服务商分组的表里
                if (ApiKey != "") _providerKeys[Provider] = ApiKey;
                // #155：只有配置里根本没有 apiKey 行时，才用分服务商的旧值兜底；
                // apiKey= 显式为空表示用户清除了 Key，不能又被 apiKey.N 复活
                else if (!sawApiKeyLine && _providerKeys.ContainsKey(Provider)) ApiKey = _providerKeys[Provider];
                // 当前服务商的模型名也记入按服务商分组的表，这样立刻切走再切回能还原
                _providerModels[Provider] = Model;
                _providerReasonModels[Provider] = ReasonModel;
                // 自定义服务商手填的端点/模型（三个键任一存在即视为有效）
                if (_customUrl != null || _customModel != null || _customReasonModel != null)
                    _customEndpoint = new[] { _customUrl ?? "", _customModel ?? "", _customReasonModel ?? "" };
                // 兼容旧配置：自定义服务商的模型名曾存在 customModel / customReasonModel 两个键里
                if (_customModel != null && !_providerModels.ContainsKey(ProviderCustom))
                    _providerModels[ProviderCustom] = _customModel;
                if (_customReasonModel != null && !_providerReasonModels.ContainsKey(ProviderCustom))
                    _providerReasonModels[ProviderCustom] = _customReasonModel;
            }
            catch { /* 配置损坏时使用默认值 */ }
        }

        public static void Save()
        {
            try
            {
                if (ApiKey != "") _providerKeys[Provider] = ApiKey;
                else _providerKeys.Remove(Provider); // #155：清除 Key 后同步删掉分服务商缓存
                // 当前服务商的模型名落盘（用户改过就记住，切换时优先于预设）
                _providerModels[Provider] = Model;
                _providerReasonModels[Provider] = ReasonModel;
                // 正停留在自定义服务商时，把当前端点/模型记为「自定义专用」，避免切换后被覆盖
                if (Provider == ProviderCustom) _customEndpoint = new[] { BaseUrl, Model, ReasonModel };
                var sb = new StringBuilder();
                sb.AppendLine("provider=" + Provider);
                sb.AppendLine("readingMode=" + ReadingMode);
                sb.AppendLine("modelMode=" + ModelMode);
                sb.AppendLine("apiKey=" + ApiKey);
                sb.AppendLine("baseUrl=" + BaseUrl);
                sb.AppendLine("model=" + Model);
                sb.AppendLine("reasonModel=" + ReasonModel);
                foreach (var kv in _providerKeys)
                {
                    if (kv.Value != "") sb.AppendLine("apiKey." + kv.Key + "=" + kv.Value);
                }
                if (_customEndpoint != null)
                {
                    sb.AppendLine("customBaseUrl=" + _customEndpoint[0]);
                    sb.AppendLine("customModel=" + _customEndpoint[1]);
                    sb.AppendLine("customReasonModel=" + _customEndpoint[2]);
                }
                foreach (var kv in _providerModels)
                {
                    if (!string.IsNullOrEmpty(kv.Value)) sb.AppendLine("model." + kv.Key + "=" + kv.Value);
                }
                foreach (var kv in _providerReasonModels)
                {
                    if (!string.IsNullOrEmpty(kv.Value)) sb.AppendLine("reasonModel." + kv.Key + "=" + kv.Value);
                }
                File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    /// <summary>AI 阅读理解题</summary>
    public class EssayQuestion
    {
        public string Question;
        public List<string> Choices = new List<string>();
        public int Answer = -1;   // 正确选项下标
    }

    /// <summary>长难句拆解中的一个成分片段（2026-10-30）</summary>
    public class LongSentencePart
    {
        public string Text;   // 原文片段（按原句顺序拼接即原句）
        public string Type;   // 成分类型：主语/谓语/定语从句/状语从句/非谓语/插入语...
        public string Role;   // 作用：修饰谁、干什么（中文短语）
    }

    /// <summary>长难句拆解结果（2026-10-30，考研英语精读）</summary>
    public class LongSentence
    {
        public string Sentence;   // 原句
        public string Main;       // 去掉修饰后的主干
        public List<LongSentencePart> Parts = new List<LongSentencePart>();
        public string Translation; // 整句中文
    }

    /// <summary>英译汉练习句（2026-10-30，考研英语精读）</summary>
    public class TransItem
    {
        public string Sentence;   // 待译英文原句
        public string Reference;  // 参考译文
        public List<string> Points = new List<string>();  // 采分点
    }

    /// <summary>AI 对一次英译汉的评分（2026-10-30）</summary>
    public class TransGrade
    {
        public double Score;               // 0~10（一位小数）
        public List<string> Hits = new List<string>();   // 译对的要点
        public List<string> Misses = new List<string>(); // 漏译/误译的要点
        public string Comment;             // 总评（≤80 字）
        public string Better;              // 改进译法
    }

    /// <summary>
    /// 英译汉整段题型（英语二 Part C 形态，2026-11-19 / #146）。
    /// 旧版是「短文 + 5 句划线」（英语一形态），划线密度远高于真题、且和精读里那 2 句重复，已改成本形态。
    /// </summary>
    public class TransPassage
    {
        public string En;                                     // 待译英文段落（约 150 词，一个自然段）
        public string Reference = "";                          // 整段参考译文
        public List<string> Points = new List<string>();       // 采分点（4~5 条，中文短语）
    }

    /// <summary>AI 短文生成结果</summary>
    public class EssayResult
    {
        public string EssayEN;
        public string EssayCN;
        public List<EssayQuestion> Questions = new List<EssayQuestion>();
        /// <summary>长难句拆解（仅考研词库生成，最多 2 条）</summary>
        public List<LongSentence> LongSentences = new List<LongSentence>();
        /// <summary>英译汉练习句（仅考研词库生成，最多 2 条）</summary>
        public List<TransItem> Translations = new List<TransItem>();
        /// <summary>命题质量问题（2026-11-03）：题干引用短文里不存在的词、段号越界等，修正轮的输入提示</summary>
        public List<string> QualityIssues = new List<string>();
    }

    /// <summary>15选10 完形填空候选词</summary>
    public class ClozeCandidate
    {
        public string Word;   // 候选词（已变形，如 adopted 而非 adopt）
        public int Blank = -1; // 正确词对应的空位下标(0~9)；干扰词=-1
    }

    /// <summary>15选10 完形填空 AI 生成结果</summary>
    public class ClozeResult
    {
        public string Text;     // 短文，含 [1]...[10] 挖空标记（1-based，与 Candidates[].Blank 的 0~9 差 1）
        public string TextCN;   // 中文翻译
        public List<ClozeCandidate> Candidates = new List<ClozeCandidate>(); // 15个候选
    }

    /// <summary>20空四选一 完形填空单个空（考研英语完形填空 Use of English 题型）</summary>
    public class Cloze4Question
    {
        public int Blank = -1;                          // 空位序号（1~20）
        public List<string> Options = new List<string>(); // 4 个选项（正确项位置已随机分布）
        public int Answer = -1;                         // 正确选项下标 0~3
    }

    /// <summary>20空四选一 完形填空 AI 生成结果（考研英语专用，2026-09-05）</summary>
    public class Cloze4Result
    {
        public string Text;     // 短文，含 [1]...[20] 挖空标记
        public string TextCN;   // 中文翻译
        public List<Cloze4Question> Questions = new List<Cloze4Question>(); // 20 个空
    }

    /// <summary>
    /// DeepSeek（OpenAI 兼容格式）短文生成。
    /// 同步调用（学习后台线程），失败返回 false 不抛异常，调用方回退例句串读。
    /// </summary>
    public static class EssayGenerator
    {
        private const int TIMEOUT_FAST_MS = 30000;     // 快速模式（flash，秒级生成）
        private const int TIMEOUT_REASON_MS = 600000;  // 推理模式（pro 深度思考，10 分钟；生成"不限时"，180 秒由上层主动中止兜底）

        // ===== 多轮自检生成（2026-08-08 方案 C）：快速模式生成后最多追加 MAX_REVISE_ROUNDS 次修正轮 =====
        private const int MAX_REVISE_ROUNDS = 1;   // 快速模式最多修正轮数（共 2 次调用）；推理模式保持单轮

        /// <summary>
        /// 根据词库表名返回中文难度标签，用于动态生成 AI 短文 prompt（2026-09-05）。
        /// 让短文/题目难度随当前学习的词库变化，而非固定为六级。
        /// </summary>
        public static string GetBookLevel(string tableName)
        {
            if (string.IsNullOrEmpty(tableName)) return "大学英语六级";
            if (tableName.StartsWith("CET4")) return "大学英语四级";
            if (tableName.StartsWith("CET6")) return "大学英语六级";
            if (tableName.StartsWith("KaoYan")) return "考研英语";
            if (tableName.StartsWith("GRE")) return "GRE";
            if (tableName.StartsWith("GMAT")) return "GMAT";
            if (tableName.StartsWith("IELTS")) return "雅思";
            if (tableName.StartsWith("TOEFL")) return "托福";
            if (tableName.StartsWith("SAT")) return "SAT";
            if (tableName.StartsWith("Level4")) return "英语专业四级";
            if (tableName.StartsWith("Level8")) return "英语专业八级";
            return "大学英语六级";
        }

        /// <summary>修正轮 system prompt（Essay 选择题版）。固定常量命中上下文缓存。模型满意回 {"ok":true} 省输出。</summary>
        private const string REVISE_PROMPT =
            "你是{LEVEL}阅读理解命题质量检查员。以下是 AI 生成的短文和 3 道题（JSON）。严格检查：" +
            "1) 正确选项是否照抄原文词句（必须同义替换/改写）；" +
            "2) 干扰项是否一眼排除（必须有一定迷惑性）；" +
            "3) 3 题题型是否互不相同（细节/推理/主旨/词义/态度）；" +
            "4) 词义猜测题的被猜词是否出现在短文中但【不在用户单词列表内】（禁止猜用户学过的词）；" +
            "5) 短文是否自然连贯、确实用上了全部给定单词；" +
            "6) 每题4个选项的长度是否严格均衡（单词数相同或仅相差1个；正确选项不得长于任何干扰项，否则视为长度泄露答案）。" +
            "若无问题，输出 {\"ok\":true}。" +
            "若存在问题，输出修正后的完整 JSON（格式与输入一致：{\"en\":\"英文短文\",\"cn\":\"中文翻译\",\"questions\":[{\"q\":\"题目\",\"choices\":[\"选项1\",\"选项2\",\"选项3\",\"选项4\"],\"answer\":0}]}）。" +
            "只输出 JSON。";

        /// <summary>修正轮 system prompt（考研 Essay 5 题版，2026-09-06）。</summary>
        private const string REVISE_PROMPT_KAOYAN =
            "你是考研英语阅读理解命题质量检查员。以下是 AI 生成的短文和 5 道题（JSON）。严格检查：" +
            "1) 正确选项是否照抄原文词句（必须同义替换/改写）；" +
            "2) 干扰项是否一眼排除（必须有一定迷惑性，模仿考研真题的偷换概念/以偏概全/无中生有/过度推断/正反混淆/过于绝对等方式）；" +
            "3) 5 题题型是否覆盖多种（细节理解/推理判断/例证/指代/词义句意猜测/主旨大意/作者态度 7 种，同一题型不超过 2 道）；" +
            "4) 词义/句意猜测题的被猜词是否出现在短文中但【不在用户单词列表内】（禁止猜用户学过的词）；" +
            "5) 短文是否自然连贯、确实用上了全部给定单词；" +
            "6) 每题4个选项的长度是否严格均衡（单词数相同或仅相差1个；正确选项不得长于任何干扰项，否则视为长度泄露答案）；" +
            "7) long（长难句拆解）与 trans（英译汉练习）是否齐全：long 恰好2项、trans 恰好2项；long 每项的 s 必须是短文中的原句、parts 各片段依次拼接必须恰好等于 s、main 必须是不含修饰成分的主干；trans 每项的 s 也必须是短文中的原句、ref 是通顺中文、points 有 3~4 条；" +
            "8) 短文是否分成了 4 段（段与段之间有空行）；题干里出现的 paragraph N 是否真实存在（N 不得大于实际段数）；题干以 the word / the phrase / the sentence 提问时，被问的词或短语是否**逐字**出现在短文中——若不在，必须换词改题或重写该题，绝不能保留一个原文里没有的词（这是最严重的问题）。" +
            "若无问题，输出 {\"ok\":true}。" +
            "若存在问题，输出修正后的完整 JSON（格式与输入一致：{\"en\":\"英文短文\",\"cn\":\"中文翻译\",\"questions\":[{\"q\":\"题目\",\"choices\":[\"选项1\",\"选项2\",\"选项3\",\"选项4\"],\"answer\":0}],\"long\":[{\"s\":\"原句\",\"main\":\"主干\",\"parts\":[{\"t\":\"片段\",\"type\":\"成分类型\",\"fn\":\"作用\"}],\"tr\":\"整句中译\"}],\"trans\":[{\"s\":\"原句\",\"ref\":\"参考译文\",\"points\":[\"采分点\"]}]}）。" +
            "只输出 JSON。";

        /// <summary>修正轮 system prompt（15选10 CLOZE 版）。</summary>
        private const string REVISE_CLOZE_PROMPT =
            "你是{LEVEL}选词填空命题质量检查员。以下是 AI 生成的 15选10 完形填空（JSON）。严格检查：" +
            "1) 正文中每个空位是否被 [N] 完全替代（不得残留答案词，即禁止答案泄漏）；" +
            "2) 干扰词是否与目标空位词性一致、屈折形式一致、有真实迷惑性（不得用用户单词列表中的词作干扰词）；干扰方式是否以词性混淆/搭配不当/语义偏离为主，严格近义词干扰项是否≤1个（若大量使用近义词辨析视为命题错误，需改为搭配/语义类干扰）；" +
            "3) candidates 是否恰好 15 项（10 正确 + 5 干扰），blank 1~10 为正确、-1 为干扰；" +
            "4) 中文翻译中是否残留 [N] 占位符（必须已填入对应中文词）。" +
            "若无问题，输出 {\"ok\":true}。" +
            "若存在问题，输出修正后的完整 JSON（格式与输入一致：{\"text\":\"短文含[1]...[10]标记\",\"cn\":\"中文翻译（无[N]标记）\",\"candidates\":[{\"word\":\"屈折形式\",\"blank\":1},...,{\"word\":\"干扰词\",\"blank\":-1}]}）。" +
            "只输出 JSON。";

        // ===== 考研英语专用 prompt（2026-09-05）=====
        // 考研英语与六级考查重点差异大：学术议论文题材、长难句、例证/指代/句意等 7 题型、
        // 干扰项以偷换概念/以偏概全/无中生有/过度推断为主，而非六级的简单迷惑项。

        /// <summary>考研英语专用 system prompt（快速版）：学术议论文题材、长难句、7 题型、考研式干扰项。</summary>
        private const string SYS_PROMPT_KAOYAN =
            "用户给出英语单词列表。完成四件事：" +
            "1)用全部单词（允许屈折变化形式）写一篇自然连贯的英语短文（150~220词），" +
            "短文必须分成 4 个自然段（每段 2~5 句），段与段之间用一个空行分隔（两个换行符），不得把全文写成一大段；" +
            "文体贴近考研英语（一）阅读理解 Part A：学术性议论文或说明文，题材选自人文社科、科技、经济、法律、心理等领域，" +
            "有明确的论点—论据—论证结构（可含让步、转折、因果、举例、对比），适当使用长难句（从句嵌套、非谓语、插入语、倒装），但表达必须自然地道，禁止为长而长的别扭句子。" +
            "2)根据短文出5道考研英语水准的英文阅读理解单选题，命题要求：" +
            "a.从以下7种题型中出5题，题型尽量多样、覆盖核心题型（同一题型最多出现2次）：细节理解、推理判断(infer/imply/suggest/conclude)、例证题(example/illustrate/case，问例子或引文所支持的论点)、指代题(refer to)、词义/句意猜测(the word/sentence ... most likely means)、主旨大意、作者态度；" +
            "若出例证题，正确选项必须是例子所支持的**论点**（对原文观点的同义改写），严禁就事论事复述例子本身细节；" +
            "若出指代题，被指代的词/短语必须在原文中有明确且唯一的先行词；" +
            "若出词义/句意猜测题，被猜的词/句必须能结合上下文推断，且【不在用户给定单词列表内】；" +
            "b.正确选项必须对原文同义替换或改写，禁止照抄原文词句；" +
            "c.干扰项须模仿考研英语真题的干扰方式并具有迷惑性，可综合使用：偷换概念（把部分换成整体、把可能换成必然、替换主语/宾语/程度或范围限定词）、以偏概全（把局部细节或例子当全文主旨）、无中生有（原文未提及或推不出的信息）、过度推断（在原文基础上主观延伸结论）、正反混淆（与原文观点相反）、过于绝对（only/never/all/everything 等绝对化表述）、杂糅拼凑（词都来自原文但组合成原文没有的新信息）；" +
            "d.每题4个选项（每个6~12个单词），只有1个正确，正确选项位置随机；4个选项长度必须严格均衡——单词数相同或仅相差1个，正确选项不得长于任何干扰项；为避免正确项天然偏长，正确选项要写得精炼，干扰项也必须写成结构完整的句子而非短语片段；任何选项明显偏长都会直接泄露答案，属于严重命题错误。" +
            "e.题干若提到段落，只能写「in paragraph N」，且 N 必须在 1~4 之间、与短文真实段数一致（短文只有 4 段，禁止出现 paragraph five 这类越界引用）；引用原文词句时必须与短文逐字一致（大小写、时态、拼写都不得改动）；" +
            "f.凡题干以 the word / the phrase / the sentence 提问，被问的那个词或短语必须原样出现在短文中、且能由该处上下文推出答案；一旦发现自己引用的词不在短文里，必须换一个真实存在的词重新命题，绝不能凭空捏造一个词。" +
            "3)从短文中挑2个最值得拆解的长难句（含从句嵌套/非谓语/插入语/倒装中的至少一种），逐句拆出结构：" +
            "main=去掉所有修饰成分后剩下的核心主干（英文，只保留主谓宾，尽量短）；" +
            "parts=按原句顺序把整句切成若干片段，每个片段{\"t\":原文片段,\"type\":成分类型,\"fn\":这个成分在句中的作用（中文短语，如\"修饰 the practice\"）}，各片段 t 依次拼接必须与原句完全一致（不得漏词、不得改词，只允许把相邻空格并进片段）；" +
            "tr=整句的中文翻译。" +
            "4)从短文中挑2个适合英译汉练习的句子（25~45词、含从句或非谓语、采分点密集），每句给：s=原句，ref=参考译文（通顺、符合考研翻译评分标准的中文），points=3~4 条采分点（中文，指明难点，如\"which 引导定语从句修饰 the practice\"\"非谓语作状语\"\"被动转主动\"）。" +
            "以JSON输出：{\"en\":\"英文短文\",\"cn\":\"短文的中文翻译\",\"questions\":[{\"q\":\"英文题目\",\"choices\":[\"选项1\",\"选项2\",\"选项3\",\"选项4\"],\"answer\":0}],\"long\":[{\"s\":\"原句\",\"main\":\"主干\",\"parts\":[{\"t\":\"片段\",\"type\":\"成分类型\",\"fn\":\"作用\"}],\"tr\":\"整句中译\"}],\"trans\":[{\"s\":\"原句\",\"ref\":\"参考译文\",\"points\":[\"采分点\"]}]}" +
            "，answer是正确选项下标(0~3)；questions 恰好5项，long 恰好2项，trans 恰好2项。只输出JSON。";

        /// <summary>考研英语专用 system prompt（推理版）。</summary>
        private const string SYS_PROMPT_REASON_KAOYAN =
            "用户给出英语单词列表。完成四件事：" +
            "1)用全部单词（允许屈折变化形式）写一篇自然连贯的英语短文，不设字数限制，篇幅按内容需要充分展开、不必刻意精简，" +
            "短文必须分成 4 个自然段，段与段之间用一个空行分隔（两个换行符），不得把全文写成一大段；" +
            "文体贴近考研英语（一）阅读理解 Part A：学术性议论文或说明文，题材选自人文社科、科技、经济、法律、心理等领域，" +
            "有明确的论点—论据—论证结构，内容有深度、值得一读，适当使用长难句（从句嵌套、非谓语、插入语）但表达自然地道。" +
            "2)根据短文出5道考研英语水准的英文阅读理解单选题，命题要求：" +
            "a.从以下7种题型中出5题，题型尽量多样、覆盖核心题型（同一题型最多出现2次）：细节理解、推理判断(infer/imply/suggest/conclude)、例证题(example/illustrate/case，问例子或引文所支持的论点)、指代题(refer to)、词义/句意猜测(the word/sentence ... most likely means)、主旨大意、作者态度；" +
            "若出例证题，正确选项必须是例子所支持的**论点**（对原文观点的同义改写），严禁就事论事复述例子本身细节；" +
            "若出指代题，被指代的词/短语必须在原文中有明确且唯一的先行词；" +
            "若出词义/句意猜测题，被猜的词/句必须能结合上下文推断，且【不在用户给定单词列表内】；" +
            "b.正确选项必须对原文同义替换或改写，禁止照抄原文词句；" +
            "c.干扰项须模仿考研英语真题的干扰方式并具有迷惑性，可综合使用：偷换概念（把部分换成整体、把可能换成必然、替换主语/宾语/程度或范围限定词）、以偏概全（把局部细节或例子当全文主旨）、无中生有（原文未提及或推不出的信息）、过度推断（在原文基础上主观延伸结论）、正反混淆（与原文观点相反）、过于绝对（only/never/all/everything 等绝对化表述）、杂糅拼凑（词都来自原文但组合成原文没有的新信息）；" +
            "d.每题4个选项（每个6~12个单词），只有1个正确，正确选项位置随机；4个选项长度必须严格均衡——单词数相同或仅相差1个，正确选项不得长于任何干扰项；为避免正确项天然偏长，正确选项要写得精炼，干扰项也必须写成结构完整的句子而非短语片段；任何选项明显偏长都会直接泄露答案，属于严重命题错误。" +
            "e.题干若提到段落，只能写「in paragraph N」，且 N 必须在 1~4 之间、与短文真实段数一致（短文只有 4 段，禁止出现 paragraph five 这类越界引用）；引用原文词句时必须与短文逐字一致（大小写、时态、拼写都不得改动）；" +
            "f.凡题干以 the word / the phrase / the sentence 提问，被问的那个词或短语必须原样出现在短文中、且能由该处上下文推出答案；一旦发现自己引用的词不在短文里，必须换一个真实存在的词重新命题，绝不能凭空捏造一个词。" +
            "3)从短文中挑2个最值得拆解的长难句（含从句嵌套/非谓语/插入语/倒装中的至少一种），逐句拆出结构：" +
            "main=去掉所有修饰成分后剩下的核心主干（英文，只保留主谓宾，尽量短）；" +
            "parts=按原句顺序把整句切成若干片段，每个片段{\"t\":原文片段,\"type\":成分类型,\"fn\":这个成分在句中的作用（中文短语，如\"修饰 the practice\"）}，各片段 t 依次拼接必须与原句完全一致（不得漏词、不得改词，只允许把相邻空格并进片段）；" +
            "tr=整句的中文翻译。" +
            "4)从短文中挑2个适合英译汉练习的句子（25~45词、含从句或非谓语、采分点密集），每句给：s=原句，ref=参考译文（通顺、符合考研翻译评分标准的中文），points=3~4 条采分点（中文，指明难点，如\"which 引导定语从句修饰 the practice\"\"非谓语作状语\"\"被动转主动\"）。" +
            "以JSON输出：{\"en\":\"英文短文\",\"cn\":\"短文的中文翻译\",\"questions\":[{\"q\":\"英文题目\",\"choices\":[\"选项1\",\"选项2\",\"选项3\",\"选项4\"],\"answer\":0}],\"long\":[{\"s\":\"原句\",\"main\":\"主干\",\"parts\":[{\"t\":\"片段\",\"type\":\"成分类型\",\"fn\":\"作用\"}],\"tr\":\"整句中译\"}],\"trans\":[{\"s\":\"原句\",\"ref\":\"参考译文\",\"points\":[\"采分点\"]}]}" +
            "，answer是正确选项下标(0~3)；questions 恰好5项，long 恰好2项，trans 恰好2项。只输出纯JSON文本，禁止用markdown代码块包裹。";

        /// <summary>考研英语专用 20空四选一 prompt（快速版）：逻辑连接词、固定搭配、上下文推理、语境辨析。</summary>
        private const string CLOZE_PROMPT_KAOYAN =
            "设计一道考研英语（一）完形填空（英语知识运用 Use of English，20 空四选一）。" +
            "用户给出一份单词列表，这是他们**刚刚学完的词，应当比较熟悉**。你需要写一篇短文，" +
            "把这些词自然地融入文中，让用户在阅读时看到这些词、巩固记忆。" +
            "" +
            "★★★ 关键原则：挖空与否只看这个词在文中有没有辨析价值，不看它是否在用户列表里 ★★★" +
            "不要刻意挖用户词、也不要刻意避开用户词。从短文本身出发，选出20个最值得挖的词即可。" +
            "" +
            "要求：" +
            "1) 写一篇240~300词的英文短文（考研英语完形填空难度：学术性议论文或说明文，逻辑严密、上下文衔接紧密）。" +
            "语域为**通用学术英语**、平实易懂，严禁密集堆砌特定学科（经济学/心理学/法学等）的专业术语或行话（如 marginal、mediated、alignment 这类依赖学科背景的表达）；偶有 1~2 个通用学术词可接受，但不得成篇集中在某一专业语域。" +
            "**必须**包含用户列表中的每一个词（允许屈折变化，如adopt→adopted；允许派生，如strategy→strategic），自然地融入。" +
            "" +
            "2) 从短文中选出**恰好20个词**挖空，用[1][2]...[20]依次标记。考研完形填空的选词侧重：" +
            "a) 逻辑关系词/过渡词（however/therefore/moreover/in contrast/for instance 等）的辨析；" +
            "b) 固定搭配（动词+介词、动词短语、习惯表达）；" +
            "c) 依赖上下文逻辑推理才能确定的词（前后句的转折、因果、递进、让步关系）；" +
            "d) 近义词在语境中的细微辨析。不选专有名词、数字、冠词。" +
            "e) 严禁挖依赖特定学科专业义项才能判断的词——如经济学的 marginal（边际的）、心理学的 mediated（由…中介）这类术语。真题挖空靠的是上下文逻辑 + 常见搭配，不是学科专业知识；若一个词的辨析必须借助某学科背景，就换掉它。" +
            "" +
            "★★★ 最重要规则：[N] 是替换符，它完全取代了原文中的一个词 ★★★" +
            "挖空后，该词的字母必须从正文 text 里彻底消失，只留下一个光秃秃的 [N]。答案词**只允许**出现在 questions 数组对应项的 options 里，正文 text 中绝不能出现任何答案词。" +
            "错误写法（严禁，等于把答案亮出来）：...compelled me to [1] revise that assumption.（[1] 后紧跟答案 revise）" +
            "正确写法：...compelled me to [1] that assumption.（revise 已从正文消失，只在 options 里）" +
            "输出前请逐空自检：把正文里每个 [N] 后面紧跟的那个词删掉——若删掉后句子读不通或语义改变，说明你写错了，必须重写该空。" +
            "" +
            "3) 为每个空制作**4个选项**（1 正确 + 3 干扰），共 20 组（questions 恰好 20 项）。" +
            "★★★ 干扰项必须模仿考研英语完形填空真题的干扰方式 ★★★" +
            "考研完形填空靠逻辑关系辨析、固定搭配、上下文语义和近义词的语境差异制造干扰。" +
            "干扰项设计标准（每组都必须满足）：" +
            "a) 4 个选项词性必须一致，使考生无法只靠词性排除；" +
            "b) 干扰项优先用三种方式之一：①逻辑关系错误（该填转折却给因果/递进，语法通但逻辑不通）；②固定搭配不当（动宾/介词/主谓搭配不符合英语母语者习惯）；③语境语义偏离（词性对、意思沾边但情感色彩/程度/范围/对象错误）；" +
            "c) 每组的 4 个选项应在词形或词义上同属一类（如都是连接词、都是近义动词），增强迷惑性；" +
            "d) 正确答案的位置（answer 下标 0~3）随机分布，避免集中在某一位置。" +
            "" +
            "4) 给出短文的中文翻译。★★★ 翻译中不要保留[1]...[20]这些占位符！★★★" +
            "直接把挖空词对应的中文填入译文，使译文通顺完整、像正常中文段落一样。" +
            "" +
            "输出纯JSON，格式：" +
            "{\"text\":\"短文含[1]...[20]标记\",\"cn\":\"中文翻译（无[N]标记，所有空位已填入对应中文词）\",\"questions\":[{\"blank\":1,\"options\":[\"选项A\",\"选项B\",\"选项C\",\"选项D\"],\"answer\":0},...]}" +
            "questions必须恰好20项，blank=1~20，每项options恰好4个选项，answer是正确选项下标(0~3)。只输出JSON。";

        /// <summary>考研英语专用 20空四选一 prompt（推理版）。</summary>
        private const string CLOZE_PROMPT_REASON_KAOYAN =
            "设计一道考研英语（一）完形填空（英语知识运用 Use of English，20 空四选一）。" +
            "用户给出一份单词列表，这是他们**刚刚学完的词，应当比较熟悉**。你需要写一篇短文，" +
            "把这些词自然地融入文中，让用户在阅读时看到这些词、巩固记忆。" +
            "" +
            "★★★ 关键原则：挖空与否只看这个词在文中有没有辨析价值，不看它是否在用户列表里 ★★★" +
            "不要刻意挖用户词、也不要刻意避开用户词。从短文本身出发，选出20个最值得挖的词即可。" +
            "" +
            "要求：" +
            "1) 写一篇英文短文（不设字数限制，按内容需要充分展开）。" +
            "**必须**包含用户列表中的每一个词（允许屈折变化，如adopt→adopted；允许派生，如strategy→strategic），自然地融入。" +
            "短文为学术性议论文或说明文，逻辑严密、上下文衔接紧密，有实质内容和思想深度，值得一读。" +
            "语域为**通用学术英语**、平实易懂，严禁密集堆砌特定学科（经济学/心理学/法学等）的专业术语或行话（如 marginal、mediated、alignment 这类依赖学科背景的表达）；偶有 1~2 个通用学术词可接受，但不得成篇集中在某一专业语域。" +
            "" +
            "2) 从短文中选出**恰好20个词**挖空，用[1][2]...[20]依次标记。考研完形填空的选词侧重：" +
            "a) 逻辑关系词/过渡词（however/therefore/moreover/in contrast/for instance 等）的辨析；" +
            "b) 固定搭配（动词+介词、动词短语、习惯表达）；" +
            "c) 依赖上下文逻辑推理才能确定的词（前后句的转折、因果、递进、让步关系）；" +
            "d) 近义词在语境中的细微辨析。不选专有名词、数字、冠词。" +
            "e) 严禁挖依赖特定学科专业义项才能判断的词——如经济学的 marginal（边际的）、心理学的 mediated（由…中介）这类术语。真题挖空靠的是上下文逻辑 + 常见搭配，不是学科专业知识；若一个词的辨析必须借助某学科背景，就换掉它。" +
            "" +
            "★★★ 最重要规则：[N] 是替换符，它完全取代了原文中的一个词 ★★★" +
            "挖空后，该词的字母必须从正文 text 里彻底消失，只留下一个光秃秃的 [N]。答案词**只允许**出现在 questions 数组对应项的 options 里，正文 text 中绝不能出现任何答案词。" +
            "错误写法（严禁，等于把答案亮出来）：...compelled me to [1] revise that assumption.（[1] 后紧跟答案 revise）" +
            "正确写法：...compelled me to [1] that assumption.（revise 已从正文消失，只在 options 里）" +
            "输出前请逐空自检：把正文里每个 [N] 后面紧跟的那个词删掉——若删掉后句子读不通或语义改变，说明你写错了，必须重写该空。" +
            "" +
            "3) 为每个空制作**4个选项**（1 正确 + 3 干扰），共 20 组（questions 恰好 20 项）。" +
            "★★★ 干扰项必须模仿考研英语完形填空真题的干扰方式 ★★★" +
            "考研完形填空靠逻辑关系辨析、固定搭配、上下文语义和近义词的语境差异制造干扰。" +
            "干扰项设计标准（每组都必须满足）：" +
            "a) 4 个选项词性必须一致，使考生无法只靠词性排除；" +
            "b) 干扰项优先用三种方式之一：①逻辑关系错误（该填转折却给因果/递进，语法通但逻辑不通）；②固定搭配不当（动宾/介词/主谓搭配不符合英语母语者习惯）；③语境语义偏离（词性对、意思沾边但情感色彩/程度/范围/对象错误）；" +
            "c) 每组的 4 个选项应在词形或词义上同属一类（如都是连接词、都是近义动词），增强迷惑性；" +
            "d) 正确答案的位置（answer 下标 0~3）随机分布，避免集中在某一位置。" +
            "" +
            "4) 给出短文的中文翻译。★★★ 翻译中不要保留[1]...[20]这些占位符！★★★" +
            "直接把挖空词对应的中文填入译文，使译文通顺完整、像正常中文段落一样。" +
            "" +
            "输出纯JSON文本，格式：" +
            "{\"text\":\"短文含[1]...[20]标记\",\"cn\":\"中文翻译（无[N]标记，所有空位已填入对应中文词）\",\"questions\":[{\"blank\":1,\"options\":[\"选项A\",\"选项B\",\"选项C\",\"选项D\"],\"answer\":0},...]}" +
            "questions必须恰好20项，blank=1~20，每项options恰好4个选项，answer是正确选项下标(0~3)。只输出纯JSON，**禁止用markdown代码块包裹**。";

        /// <summary>英译汉整段 prompt（快速版，2026-11-19 / #146：英语二 Part C 形态，一段 140~170 词整段翻译）。</summary>
        private const string TRANS_PROMPT_KAOYAN =
            "设计一道英语（二）Part C 英译汉：给一段英文，整段译成中文。" +
            "用户给出一份单词列表，这是他们**刚刚学完的词**：段落里要自然用上这些词，让用户在翻译时再见到它们。" +
            "" +
            "要求：" +
            "1) 写一段 140~170 词的英文（一个自然段；最多两段，段间空一行）：说明文/议论文风格——讨论抽象话题（制度、教育、技术与社会、学术方法等），" +
            "句法复杂、逻辑严密，语域为通用学术英语，不要堆砌某一学科的行话。**必须**包含用户列表中的每一个词（允许屈折变化），自然地融入；词多了就挑能自然融入的，绝不硬塞。" +
            "" +
            "2) 全段 2~4 处结构难点：定语从句 / 状语从句 / 非谓语短语 / 插入语 / 比较结构 / 被动语态 / 倒装 / 代词指代。" +
            "难度均匀分布，不要把所有难点堆在同一句里；不要标题、不要编号、不要括号注释、不要中文。" +
            "" +
            "3) 另给两项：" +
            "ref —— 整段参考译文：准确、通顺、符合汉语表达习惯（按中文语序调整，不要逐字硬译），每一处结构难点都要译到位；" +
            "points —— 4~5 条采分点，每条是一个短词或短语（如 \"not...but...\"、\"attribute A to B\"、\"which 引导的非限制性定语从句\"），不要写整句解释。" +
            "" +
            "输出纯 JSON，格式：{\"en\":\"英文段落\",\"ref\":\"整段参考译文\",\"points\":[\"采分点1\",\"采分点2\",\"采分点3\",\"采分点4\"]}。只输出 JSON。";

        /// <summary>英译汉整段 prompt（推理版，2026-11-19 / #146）。</summary>
        private const string TRANS_PROMPT_REASON_KAOYAN =
            "设计一道英语（二）Part C 英译汉：给一段英文，整段译成中文。" +
            "用户给出一份单词列表，这是他们**刚刚学完的词**：段落里要自然用上这些词，让用户在翻译时再见到它们。" +
            "" +
            "要求：" +
            "1) 写一段 140~170 词的英文（一个自然段；最多两段，段间空一行）：说明文/议论文风格——讨论抽象话题（制度、教育、技术与社会、学术方法等），" +
            "句法复杂、逻辑严密，语域为通用学术英语，不要堆砌某一学科的行话。**必须**包含用户列表中的每一个词（允许屈折变化），自然地融入；词多了就挑能自然融入的，绝不硬塞。" +
            "字数按真题控制，不要因为给了很多单词就把段落写成 300 词。" +
            "" +
            "2) 全段 2~4 处结构难点：定语从句 / 状语从句 / 非谓语短语 / 插入语 / 比较结构 / 被动语态 / 倒装 / 代词指代。" +
            "难度均匀分布，不要把所有难点堆在同一句里；不要标题、不要编号、不要括号注释、不要中文。" +
            "" +
            "3) 另给两项：" +
            "ref —— 整段参考译文：准确、通顺、符合汉语表达习惯（按中文语序调整，不要逐字硬译），每一处结构难点都要译到位；" +
            "points —— 4~5 条采分点，每条是一个短词或短语（如 \"not...but...\"、\"attribute A to B\"、\"which 引导的非限制性定语从句\"），不要写整句解释。" +
            "" +
            "输出纯 JSON 文本，格式：{\"en\":\"英文段落\",\"ref\":\"整段参考译文\",\"points\":[\"采分点1\",\"采分点2\",\"采分点3\",\"采分点4\"]}。" +
            "只输出纯 JSON，**禁止用markdown代码块包裹**。";

        /// <summary>流式请求时实时更新的 AI 思考原文。推理模式下预生成 Task 写入，PushMiniReading 读取。</summary>
        public static volatile string LiveThinking = null;

        /// <summary>最近一次 API 调用的失败原因。预生成 Task 写入，PushMiniReading 读取后展示给用户。</summary>
        public static volatile string LiveError = null;

        /// <summary>最近一次流式读取的诊断信息（行数、reasoning/content字节数等）。</summary>
        public static volatile string LiveDiag = null;

        /// <summary>最近一次流式读取是否因 max_tokens 耗尽被截断（finish_reason=length）。推理模式思考过长时触发。</summary>
        public static volatile bool LastTruncated = false;

        /// <summary>
        /// 上一次成功生成短文的对话记录（system prompt / 单词表 / 模型输出的 JSON）。
        /// 英译汉评分时接在这段对话后面继续问，复用同一次上下文，而不是重新开一段新对话。
        /// </summary>
        public static string LastSysPrompt = null;
        public static string LastUserContent = null;
        public static string LastAssistantContent = null;

        /// <summary>#155：最近一次成功生成的题型标签（ESSAY/CLOZE/…/TRANS/PRACTICE_TRANS），
        /// 评分复用时必须校验它，防止把别的题型（或别的短文）的对话历史拼进评分请求。</summary>
        public static string LastKind = null;
        /// <summary>#155：最近一次成功生成的英译汉原文，评分时校验 </summary>
        private static string _lastTransEn = null;

        /// <summary>当前活跃的 HTTP 请求，供 AbortActiveRequest 超时主动中止。</summary>
        private static volatile HttpWebRequest _activeRequest = null;

        /// <summary>主动中止当前进行中的 AI 请求（生成超时 180 秒兜底用）。</summary>
        public static void AbortActiveRequest()
        {
            var req = _activeRequest;
            if (req != null) { try { req.Abort(); } catch { } }
        }

        /// <summary>
        /// <summary>
        /// SSE 流式读取响应，累积 content 并实时更新 LiveThinking（reasoning_content）。
        /// 返回累积的完整 content 文本。诊断信息写入 DiagLog。
        /// </summary>
        /// <summary>
        /// SSE 流式读取响应，累积 content 并实时更新 LiveThinking（reasoning_content）。
        /// 返回累积的完整 content 文本。诊断信息写入 LiveDiag。
        /// </summary>
        private static string ReadStreamingResponse(HttpWebResponse resp)
        {
            LiveThinking = "";
            string content = "";
            string reasoning = "";
            int lineCount = 0, reasoningChunks = 0, contentChunks = 0;
            bool gotDone = false;
            bool finishLength = false;

            try
            {
                using (var stream = resp.GetResponseStream())
                using (var sr = new StreamReader(stream, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        lineCount++;
                        if (!line.StartsWith("data: ")) continue;
                        string json = line.Substring(6).Trim();
                        if (json == "[DONE]") { gotDone = true; break; }

                        try
                        {
                            var doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                            var choices = (System.Collections.ArrayList)doc["choices"];
                            if (choices.Count == 0) continue;
                            var c0 = (Dictionary<string, object>)choices[0];
                            var delta = (Dictionary<string, object>)c0["delta"];
                            object v;
                            if (delta.TryGetValue("reasoning_content", out v) && v is string && !string.IsNullOrEmpty((string)v))
                            {
                                reasoning += (string)v;
                                LiveThinking = reasoning;
                                reasoningChunks++;
                            }
                            if (delta.TryGetValue("content", out v) && v is string)
                            {
                                content += (string)v;
                                contentChunks++;
                            }
                            object fr;
                            if (c0.TryGetValue("finish_reason", out fr) && fr is string && (string)fr == "length")
                                finishLength = true;
                        }
                        catch { /* 个别 chunk 解析失败不中断流 */ }
                    }
                }
            }
            catch (Exception ex)
            {
                LiveDiag = string.Format("lines={0} reason={1}B content={2}B EX={3}",
                    lineCount, reasoning.Length, content.Length, ex.Message);
                LiveThinking = null;
                LiveError = "流读取异常: " + ex.Message;
                LastTruncated = false;
                return content;
            }

            LiveDiag = string.Format("lines={0} reason={1}B({2}c) content={3}B({4}c) done={5} trunc={6}",
                lineCount, reasoning.Length, reasoningChunks, content.Length, contentChunks, gotDone, finishLength);
            LiveThinking = null;
            LastTruncated = finishLength;
            return content;
        }

        /// <summary>解析器：把模型返回的文本转成结果对象（失败时 error 说明原因）。</summary>
        private delegate bool JsonParser<T>(string content, out T result, out string error);

        /// <summary>
        /// 三个生成入口（短文 / 15选10 / 20空四选一）共用的请求骨架（#121）：
        /// 读配置 → 拼请求 → 发一次 → 解析 → 推理模式失败时快速模式兜底 → 统一的异常文案。
        /// 每个入口只有三处不同，全部以参数给出：快速/推理两份 system prompt、解析函数、成功后的收尾。
        /// ⚠️ 收尾（修正轮 / 段落校验 / 记 LastSysPrompt）必须写在 afterParse 里，别在入口里另抄一份
        ///    —— #116 的 LastSysPrompt 记错就是复制粘贴造成的。
        /// </summary>
        private static bool TryGenerateJson<T>(
            string tag, List<string> words,
            string fastPrompt, string reasonPrompt, int maxTokens,
            JsonParser<T> parse, Func<T, bool, T> afterParse,
            out T result, out string error)
        {
            result = default(T); error = null;
            LiveError = null;
            AiConfig.Load();
            if (string.IsNullOrEmpty(AiConfig.ApiKey)) { error = "未设置 API Key"; LiveError = error; return false; }

            string userContent = string.Join(", ", words.ToArray());
            bool reason = AiConfig.ModelMode == 1;

            try
            {
                // 局部函数：推理模式失败（思考过长截断 / JSON 解析失败）→ 快速模式兜底重试一次。
                bool TryFastFallback(out T fb)
                {
                    fb = default(T);
                    string fbBody = BuildBody(fastPrompt, userContent, false, maxTokens);
                    string fbContent, fbError;
                    if (!PostChat(fbBody, false, out fbContent, out fbError)) return false;
                    if (!parse(fbContent, out fb, out fbError)) return false;
                    if (afterParse != null) fb = afterParse(fb, true);   // true = 用的是快速版 prompt
                    LastKind = tag;
                    return true;
                }

                string body = BuildBody(reason ? reasonPrompt : fastPrompt, userContent, reason, maxTokens);
                string content;
                if (!PostChat(body, reason, out content, out error))
                {
                    if (reason && TryFastFallback(out result)) return true;
                    result = default(T);
                    return false;
                }

                T parsed;
                string parseError;
                if (!parse(content, out parsed, out parseError))
                {
                    error = parseError;
                    LiveError = error;
                    LogFailedContent(tag, words, content, error);
                    if (reason && TryFastFallback(out result)) return true;
                    result = default(T);
                    return false;
                }

                if (afterParse != null) parsed = afterParse(parsed, false);
                result = parsed;
                LastKind = tag;
                return true;
            }
            catch (WebException we)
            {
                var r = we.Response as HttpWebResponse;
                if (r != null)
                    error = HttpErrorDetail((int)r.StatusCode, ReadResponseBodySafely(we.Response));
                else
                    error = "网络错误: " + we.Message;
                LiveError = error; result = default(T); return false;
            }
            catch (Exception e)
            {
                error = e.Message;
                LiveError = error; result = default(T); return false;
            }
        }

        public static bool TryGenerate(List<string> words, string bookName, out EssayResult result, out string error)
        {
            const string SYS_PROMPT =
                "用户给出英语单词列表。完成两件事：" +
                "1)用全部单词（允许屈折变化形式）写一篇自然连贯的英语短文（120~180词），" +
                "文体贴近{LEVEL}阅读：有具体细节、因果/转折等逻辑关系，避免流水账。" +
                "2)根据短文出3道{LEVEL}水准的英文阅读理解单选题，命题要求：" +
                "a.正确选项必须对原文同义替换或改写，禁止照抄原文词句；" +
                "b.干扰项要有迷惑性——可用原文出现过的词但表述错误、偷换概念、张冠李戴或过度推断，禁止一眼排除的选项；" +
                "c.3题题型必须不同，从中选取：细节理解、推理判断(infer/imply/suggest)、主旨大意、词义猜测(the word \\\"X\\\" most likely means)、作者态度；" +
                "若出词义猜测题，被猜的词X必须是短文中出现但【不在用户给定单词列表内】的生僻词，禁止用给定单词；" +
                "d.每题4个选项（每个6~10个单词），只有1个正确，正确选项位置随机；4个选项长度必须严格均衡——单词数相同或仅相差1个，正确选项不得长于任何干扰项；为避免正确项天然偏长，正确选项要写得精炼，干扰项也必须写成结构完整的句子而非短语片段；任何选项明显偏长都会直接泄露答案，属于严重命题错误。" +
                "以JSON输出：{\"en\":\"英文短文\",\"cn\":\"短文的中文翻译\"," +
                "\"questions\":[{\"q\":\"英文题目\",\"choices\":[\"选项1\",\"选项2\",\"选项3\",\"选项4\"],\"answer\":0}]}" +
                "，answer是正确选项下标(0~3)。只输出JSON。";

            // 推理模式专用 prompt：不限字数、自由发挥。命题要求与快速模式一致。
            // 推理模式不发 response_format（thinking 下不保证支持）→ 显式禁止 markdown 包裹兜底。
            const string SYS_PROMPT_REASON =
                "用户给出英语单词列表。完成两件事：" +
                "1)用全部单词（允许屈折变化形式）写一篇自然连贯的英语短文，不设字数限制，" +
                "篇幅按内容需要自由发挥、充分展开，不必刻意精简，" +
                "文体贴近{LEVEL}阅读：有具体细节、因果/转折等逻辑关系，内容有深度、值得一读，避免流水账。" +
                "2)根据短文出3道{LEVEL}水准的英文阅读理解单选题，命题要求：" +
                "a.正确选项必须对原文同义替换或改写，禁止照抄原文词句；" +
                "b.干扰项要有迷惑性——可用原文出现过的词但表述错误、偷换概念、张冠李戴或过度推断，禁止一眼排除的选项；" +
                "c.3题题型必须不同，从中选取：细节理解、推理判断(infer/imply/suggest)、主旨大意、词义猜测(the word \\\"X\\\" most likely means)、作者态度；" +
                "若出词义猜测题，被猜的词X必须是短文中出现但【不在用户给定单词列表内】的生僻词，禁止用给定单词；" +
                "d.每题4个选项（每个6~10个单词），只有1个正确，正确选项位置随机；4个选项长度必须严格均衡——单词数相同或仅相差1个，正确选项不得长于任何干扰项；为避免正确项天然偏长，正确选项要写得精炼，干扰项也必须写成结构完整的句子而非短语片段；任何选项明显偏长都会直接泄露答案，属于严重命题错误。" +
                "以JSON输出：{\"en\":\"英文短文\",\"cn\":\"短文的中文翻译\"," +
                "\"questions\":[{\"q\":\"英文题目\",\"choices\":[\"选项1\",\"选项2\",\"选项3\",\"选项4\"],\"answer\":0}]}" +
                "，answer是正确选项下标(0~3)。只输出纯JSON文本，禁止用markdown代码块包裹。";

            // 生成轮：system prompt 按当前词库难度动态化 + user 仅发单词表（同词库内命中上下文缓存）
            string level = GetBookLevel(bookName);
            // 考研英语与六级考查重点差异大，用专门的命题 prompt（2026-09-05）
            bool kaoyan = !string.IsNullOrEmpty(bookName) && bookName.StartsWith("KaoYan");
            string sysPrompt = kaoyan ? SYS_PROMPT_KAOYAN : SYS_PROMPT.Replace("{LEVEL}", level);
            string sysPromptReason = kaoyan ? SYS_PROMPT_REASON_KAOYAN : SYS_PROMPT_REASON.Replace("{LEVEL}", level);
            int maxTokens = kaoyan ? 3200 : 1400;  // 考研 5 题 + 长难句拆解 + 英译汉，上调上限防截断

            return TryGenerateJson("ESSAY", words, sysPrompt, sysPromptReason, maxTokens,
                ParseResult,
                (r, usedFast) =>
                {
                    // 考研短文要求 4 段：模型偷懒写成一大段时，「in paragraph four」这类段引用必然错位，
                    // 带一条提示进修正轮，让短文真的分段（2026-11-03，用户截图：整篇一段却问 paragraph four）
                    if (kaoyan && CountParagraphs(r.EssayEN) < 4)
                        r.QualityIssues.Add("短文只有 " + CountParagraphs(r.EssayEN)
                            + " 段，考研短文必须分成 4 个自然段（段与段之间用空行分隔），请重写短文并保留原有词汇与题目数量");

                    // 修正轮：快速模式必跑；推理模式本身单轮，只有检出问题（引用词不存在 / 段落数不足）时才补一次修正
                    if (usedFast || AiConfig.ModelMode != 1 || r.QualityIssues.Count > 0)
                        ReviseEssay(words, bookName, ref r);

                    // 记住本轮"system + 单词表 + 生成结果"，评分时接着这段对话继续问，
                    // 既复用同一次上下文（遵循用户要求），也能命中服务端前缀缓存。
                    // 必须记真正发出去的那份（快速兜底时是快速版），否则评分拿到的是 3 题版 prompt — #116
                    LastSysPrompt = (usedFast || AiConfig.ModelMode != 1) ? sysPrompt : sysPromptReason;
                    LastUserContent = string.Join(", ", words.ToArray());
                    LastAssistantContent = SerializeEssay(r);
                    return r;
                },
                out result, out error);
        }

        /// <summary>
        /// 15选10 完形填空生成。
        /// AI 写短文（含10个挖空标记）+ 15个候选词（10正+5干扰），
        /// 干扰词由 AI 设计保证语义/词形匹配，非本地随机抽取。
        /// </summary>
        public static bool TryGenerateCloze(List<string> words, string bookName, out ClozeResult result, out string error)
        {
            // Prompt 设计要点：
            // - 短文 150-200 词，含 10 个空
            // - 至少 5 个空来自用户词表（用正确的屈折形式）
            // - 15 候选 = 10 正 + 5 干扰
            // - 干扰词要求：同词性、形近/语义相近、符合空位屈折要求
            const string CLOZE_PROMPT =
                "设计一道15选10选词填空题（类似四六级Banked Cloze）。" +
                "用户给出一份单词列表，这是他们**刚刚学完的词，应当比较熟悉**。你需要写一篇短文，" +
                "把这些词自然地融入文中，让用户在阅读时看到这些词、巩固记忆。" +
                "" +
                "★★★ 关键原则：挖空与否只看这个词在文中有没有辨析价值，不看它是否在用户列表里 ★★★" +
                "不要刻意挖用户词、也不要刻意避开用户词。从短文本身出发，选出10个最值得挖的实词即可。" +
                "" +
                "要求：" +
                "1) 写一篇150~200词的英文短文（{LEVEL}阅读难度，有逻辑有细节）。" +
                "**必须**包含用户列表中的每一个词（允许屈折变化，如adopt→adopted；允许派生，如strategy→strategic）。" +
                "把它们自然地融入，不要让它们显得突兀或堆砌。" +
                "" +
                "2) 从短文中选出**恰好10个实词**（名/动/形/副）挖空，用[1][2]...[10]依次标记。选词只看两点：" +
                "a) 这个词在上下文中有推断空间——前后句的语义、逻辑连接、固定搭配能提供足够线索；" +
                "b) 这个词有辨析价值——存在词性相同、但语义或固定搭配不同的替换词（可用来做干扰项，不要求是近义词）。不选专有名词、数字、冠词。" +
                "" +
                "★★★ 最重要规则：[N] 是替换符，它完全取代了原文中的一个词 ★★★" +
                "挖空后，该词的字母必须从正文 text 里彻底消失，只留下一个光秃秃的 [N]。答案词**只允许**出现在 candidates 数组的 word 字段里，正文 text 中绝不能出现任何答案词。" +
                "错误写法（严禁，等于把答案亮出来）：...compelled me to [1] revise that assumption.（[1] 后紧跟答案 revise）" +
                "正确写法：...compelled me to [1] that assumption.（revise 已从正文消失，只在 candidates 里）" +
                "输出前请逐空自检：把正文里每个 [N] 后面紧跟的那个词删掉——若删掉后句子读不通或语义改变，说明你写错了，必须重写该空。" +
                "" +
                "3) 制作**恰好15个候选词**：10个正确答案（各空位在文中的确切屈折形式）+ 5个干扰词。" +
                "★★★ 干扰词必须模仿四六级真题的干扰方式，而非近义词辨析 ★★★" +
                "真题靠词性混淆、搭配不当、语义偏离制造干扰，让考生先按词性分组、再靠语义和固定搭配排除；严格近义词辨析在真题里只占极少数，且语境区分明显。" +
                "干扰词设计标准（每条都必须满足）：" +
                "a) 词性必须与某个空位相同（名/动/形/副匹配），使考生无法只靠词性直接排除；" +
                "b) 优先用三种干扰方式之一：①搭配不当（动宾/介词/主谓搭配错误，语法通但英语母语者不会这么说）；②语义偏离（词性对、意思沾边但语境不符——情感色彩、程度、范围、对象错误）；③词形或词性易混（-ed/-ing 形容词、名词单复数、动词时态、形近词）；" +
                "c) 严格近义词（如 examine/inspect、flaw/defect、precision/accuracy）做干扰项最多 1 个，且该近义词在语境中必须有明显区分（情感、语体、搭配对象不同）；" +
                "d) **使用与空位一致的屈折形式**（如空位需过去式 adopted，干扰词也是过去式 adapted，不能是 adapt）；" +
                "e) 5个干扰词各自瞄准**不同的**空位，分散干扰，不要扎堆攻击同一个空位；" +
                "f) **严禁**将用户列表中的词作为干扰词——用户刚学过，一眼能排除，毫无迷惑性。" +
                "" +
                "4) 给出短文的中文翻译。★★★ 翻译中不要保留[1]...[10]这些占位符！★★★" +
                "直接把挖空词对应的中文填入译文，使译文通顺完整、像正常中文段落一样。用户看翻译是为了理解短文含义，带洞的翻译没有意义。" +
                "" +
                "输出纯JSON，格式：" +
                "{\"text\":\"短文含[1]...[10]标记\",\"cn\":\"中文翻译（无[N]标记，所有空位已填入对应中文词）\"," +
                "\"candidates\":[{\"word\":\"正确屈折形式\",\"blank\":1},...,{\"word\":\"正确屈折形式\",\"blank\":10},{\"word\":\"干扰词\",\"blank\":-1},...]}" +
                "candidates必须恰好15项。blank=1~10为正确答案，-1为干扰词。只输出JSON。";

            const string CLOZE_PROMPT_REASON =
                "设计一道15选10选词填空题（类似四六级Banked Cloze）。" +
                "用户给出一份单词列表，这是他们**刚刚学完的词，应当比较熟悉**。你需要写一篇短文，" +
                "把这些词自然地融入文中，让用户在阅读时看到这些词、巩固记忆。" +
                "" +
                "★★★ 关键原则：挖空与否只看这个词在文中有没有辨析价值，不看它是否在用户列表里 ★★★" +
                "不要刻意挖用户词、也不要刻意避开用户词。从短文本身出发，选出10个最值得挖的实词即可。" +
                "" +
                "要求：" +
                "1) 写一篇英文短文（不设字数限制，按内容需要充分展开）。" +
                "**必须**包含用户列表中的每一个词（允许屈折变化，如adopt→adopted；允许派生，如strategy→strategic）。" +
                "把它们自然地融入，不要让它们显得突兀或堆砌。短文有实质内容和思想深度，{LEVEL}以上阅读水平，值得一读。" +
                "" +
                "2) 从短文中选出**恰好10个实词**（名/动/形/副）挖空，用[1][2]...[10]依次标记。选词只看两点：" +
                "a) 这个词在上下文中有推断空间——前后句的语义、逻辑连接、固定搭配能提供足够线索；" +
                "b) 这个词有辨析价值——存在词性相同、但语义或固定搭配不同的替换词（可用来做干扰项，不要求是近义词）。不选专有名词、数字、冠词。" +
                "" +
                "★★★ 最重要规则：[N] 是替换符，它完全取代了原文中的一个词 ★★★" +
                "挖空后，该词的字母必须从正文 text 里彻底消失，只留下一个光秃秃的 [N]。答案词**只允许**出现在 candidates 数组的 word 字段里，正文 text 中绝不能出现任何答案词。" +
                "错误写法（严禁，等于把答案亮出来）：...compelled me to [1] revise that assumption.（[1] 后紧跟答案 revise）" +
                "正确写法：...compelled me to [1] that assumption.（revise 已从正文消失，只在 candidates 里）" +
                "输出前请逐空自检：把正文里每个 [N] 后面紧跟的那个词删掉——若删掉后句子读不通或语义改变，说明你写错了，必须重写该空。" +
                "" +
                "3) 制作**恰好15个候选词**：10个正确答案（各空位在文中的确切屈折形式）+ 5个干扰词。" +
                "★★★ 干扰词必须模仿四六级真题的干扰方式，而非近义词辨析 ★★★" +
                "真题靠词性混淆、搭配不当、语义偏离制造干扰，让考生先按词性分组、再靠语义和固定搭配排除；严格近义词辨析在真题里只占极少数，且语境区分明显。" +
                "干扰词设计标准（每条都必须满足）：" +
                "a) 词性必须与某个空位相同（名/动/形/副匹配），使考生无法只靠词性直接排除；" +
                "b) 优先用三种干扰方式之一：①搭配不当（动宾/介词/主谓搭配错误，语法通但英语母语者不会这么说）；②语义偏离（词性对、意思沾边但语境不符——情感色彩、程度、范围、对象错误）；③词形或词性易混（-ed/-ing 形容词、名词单复数、动词时态、形近词）；" +
                "c) 严格近义词（如 examine/inspect、flaw/defect、precision/accuracy）做干扰项最多 1 个，且该近义词在语境中必须有明显区分（情感、语体、搭配对象不同）；" +
                "d) **使用与空位一致的屈折形式**（如空位需过去式 adopted，干扰词也是过去式 adapted，不能是 adapt）；" +
                "e) 5个干扰词各自瞄准**不同的**空位，分散干扰，不要扎堆攻击同一个空位；" +
                "f) **严禁**将用户列表中的词作为干扰词——用户刚学过，一眼能排除，毫无迷惑性。" +
                "" +
                "4) 给出短文的中文翻译。★★★ 翻译中不要保留[1]...[10]这些占位符！★★★" +
                "直接把挖空词对应的中文填入译文，使译文通顺完整、像正常中文段落一样。用户看翻译是为了理解短文含义，带洞的翻译没有意义。" +
                "" +
                "输出纯JSON文本，格式：" +
                "{\"text\":\"短文含[1]...[10]标记\",\"cn\":\"中文翻译（无[N]标记，所有空位已填入对应中文词）\"," +
                "\"candidates\":[{\"word\":\"正确屈折形式\",\"blank\":1},...,{\"word\":\"正确屈折形式\",\"blank\":10},{\"word\":\"干扰词\",\"blank\":-1},...]}" +
                "candidates必须恰好15项。blank=1~10为正确答案，-1为干扰词。" +
                "只输出纯JSON，**禁止用markdown代码块包裹**。";

            // 生成轮：15选10 仅用于非考研词库（考研词库走 TryGenerateCloze4Choice 的 20空四选一）
            string level = GetBookLevel(bookName);
            return TryGenerateJson("CLOZE", words,
                CLOZE_PROMPT.Replace("{LEVEL}", level), CLOZE_PROMPT_REASON.Replace("{LEVEL}", level), 2000,
                ParseClozeResult,
                (r, usedFast) =>
                {
                    // 修正轮：仅快速模式（推理模式保持单轮）；快速兜底也按快速模式处理
                    if (usedFast || AiConfig.ModelMode != 1)
                        ReviseCloze(words, bookName, ref r);
                    return r;
                },
                out result, out error);
        }

        // ===== 多轮自检生成辅助方法（2026-08-08）=====

        /// <summary>需要用顶层 reasoning_effort 控制思考强度、不接受 thinking 字段的 Kimi 模型：
        /// 开放平台 kimi-k3；Kimi Code 订阅的 k3 / k3-256k 与 kimi-for-coding（K2.8 Preview）。
        /// kimi-for-coding-highspeed 是 K2.7 Code 高速版，不走这里。</summary>
        private static bool IsKimiEffort(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return model.StartsWith("kimi-k3", StringComparison.OrdinalIgnoreCase)
                || model.StartsWith("k3", StringComparison.OrdinalIgnoreCase)
                || (model.StartsWith("kimi-for-coding", StringComparison.OrdinalIgnoreCase)
                    && !model.StartsWith("kimi-for-coding-highspeed", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>思考始终开启且不可关闭的 Kimi 模型（传 thinking.type=disabled 会被服务端拒绝）：
        /// 开放平台 kimi-k2.7-code；Kimi Code 订阅的 kimi-for-coding-highspeed。</summary>
        private static bool IsKimiAlwaysThink(string model)
        {
            if (string.IsNullOrEmpty(model)) return false;
            return model.StartsWith("kimi-k2.7-code", StringComparison.OrdinalIgnoreCase)
                || model.StartsWith("kimi-for-coding-highspeed", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 构造一次 /chat/completions 请求体。
        /// reason=true 用推理模型（stream + 32000 输出）；否则快速模型（json_object 强制 JSON + 关闭思考 + maxTokens）。
        /// 各服务商参数有差异，故按 AiConfig.Provider 分别拼装：
        ///   DeepSeek（0）—— thinking / temperature / max_tokens 均支持，保持原始行为不变。
        ///   Kimi（1/3）  —— max_tokens 已弃用（改用 max_completion_tokens）、temperature 未文档化故不发；
        ///                   k3 / kimi-for-coding 用 reasoning_effort=high，k2.7-code / highspeed 不可关闭思考，
        ///                   其余模型用 thinking.type 开关。（3 = Kimi Code 订阅，同协议不同端点与 Key）
        ///   自定义（2）  —— 只发 OpenAI 标准字段，不猜测厂商扩展参数。
        /// </summary>
        private static string BuildBody(string sysPrompt, string userContent, bool reason, int maxTokens)
        {
            var msgs = new List<KeyValuePair<string, string>>();
            msgs.Add(new KeyValuePair<string, string>("user", userContent));
            return BuildBodyMessages(sysPrompt, msgs, reason, maxTokens);
        }

        /// <summary>
        /// 多轮消息版：messages = system + 依次给出的 role/content。
        /// 用于「英译汉评分」接着上一次生成短文的对话继续问（system 与单词表都相同 → 命中前缀缓存）。
        /// </summary>
        private static string BuildBodyMessages(string sysPrompt, List<KeyValuePair<string, string>> msgs,
            bool reason, int maxTokens)
        {
            bool kimi = AiConfig.Provider == AiConfig.ProviderKimi
                || AiConfig.Provider == AiConfig.ProviderKimiCode;
            bool custom = AiConfig.Provider == AiConfig.ProviderCustom;
            string model = reason ? AiConfig.ReasonModel : AiConfig.Model;
            int limit = reason ? 32000 : maxTokens;

            var sb = new StringBuilder();
            sb.Append("{\"model\":\"").Append(JsonEscape(model)).Append("\",");
            sb.Append("\"messages\":[{\"role\":\"system\",\"content\":\"").Append(JsonEscape(sysPrompt)).Append("\"}");
            foreach (var m in msgs)
                sb.Append(",{\"role\":\"").Append(m.Key).Append("\",\"content\":\"").Append(JsonEscape(m.Value)).Append("\"}");
            sb.Append("],");

            if (reason)
            {
                sb.Append("\"stream\":true,");
                if (kimi)
                {
                    if (IsKimiEffort(model))
                        sb.Append("\"reasoning_effort\":\"high\",");
                    else if (!IsKimiAlwaysThink(model))
                        sb.Append("\"thinking\":{\"type\":\"enabled\"},");
                }
            }
            else
            {
                sb.Append("\"response_format\":{\"type\":\"json_object\"},");
                if (kimi)
                {
                    if (!IsKimiAlwaysThink(model))
                        sb.Append("\"thinking\":{\"type\":\"disabled\"},");
                }
                else if (custom)
                {
                    sb.Append("\"temperature\":0.7,");
                }
                else
                {
                    sb.Append("\"thinking\":{\"type\":\"disabled\"},");
                    sb.Append("\"temperature\":0.7,");
                }
            }

            sb.Append(kimi ? "\"max_completion_tokens\":" : "\"max_tokens\":").Append(limit).Append("}");
            return sb.ToString();
        }

        /// <summary>发送一次 chat/completions 并读回原始响应文本。reason=true 走 SSE 流式（更新 LiveThinking）；false 非流式整读。返回 false 时 error 含原因。</summary>
        private static bool PostChat(string body, bool reason, out string content, out string error)
        {
            content = null; error = null;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create(AiConfig.BaseUrl.TrimEnd('/') + "/chat/completions");
                _activeRequest = req;   // 供 AbortActiveRequest 超时主动中止
                req.Method = "POST";
                req.ContentType = "application/json";
                req.Headers.Add("Authorization", "Bearer " + AiConfig.ApiKey);
                req.KeepAlive = false;  // 流式响应必须关 KeepAlive，否则 ReadLine 读完 [DONE] 后死等 TCP 不超时
                int timeoutMs = reason ? TIMEOUT_REASON_MS : TIMEOUT_FAST_MS;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;

                byte[] data = Encoding.UTF8.GetBytes(body);
                using (var rs = req.GetRequestStream())
                    rs.Write(data, 0, data.Length);

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (reason)
                        content = ReadStreamingResponse(resp);
                    else
                        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                            content = (string)((Dictionary<string, object>)((Dictionary<string, object>)((System.Collections.ArrayList)
                                new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(sr.ReadToEnd())["choices"])[0])["message"])["content"];
                }
                return true;
            }
            catch (WebException we)
            {
                var r = we.Response as HttpWebResponse;
                if (r != null)
                    error = HttpErrorDetail((int)r.StatusCode, ReadResponseBodySafely(we.Response));
                else
                    error = "网络错误: " + we.Message;
                LiveError = error; return false;
            }
            catch (Exception e)
            {
                error = e.Message;
                LiveError = error; return false;
            }
        }

        /// <summary>Essay 修正轮：把当前结果序列化发给模型自检，模型满意回 {"ok":true} 则保持，否则接受修正版。失败一律回退上一版。</summary>
        private static void ReviseEssay(List<string> words, string bookName, ref EssayResult result)
        {
            for (int round = 0; round < MAX_REVISE_ROUNDS; round++)
            {
                string user = string.Join(", ", words.ToArray()) + "\n\n当前短文与题目(JSON):\n" + SerializeEssay(result);
                // 解析阶段发现的硬伤（段号越界已被本地改写，这里只剩「引用了短文中不存在的词」这类必须重出的题）
                if (result.QualityIssues != null && result.QualityIssues.Count > 0)
                    user += "\n\n已知问题（必须修正；修正后 questions 仍要有 5 道题）：\n- " + string.Join("\n- ", result.QualityIssues.ToArray());
                bool kaoyan = !string.IsNullOrEmpty(bookName) && bookName.StartsWith("KaoYan");
                string revisePrompt = kaoyan ? REVISE_PROMPT_KAOYAN : REVISE_PROMPT.Replace("{LEVEL}", GetBookLevel(bookName));
                string body = BuildBody(revisePrompt, user, false, kaoyan ? 3200 : 1400);
                string c, e;
                if (!PostChat(body, false, out c, out e))
                    break;
                if (IsOkFlag(c))
                    break;
                EssayResult revised;
                string rerr;
                if (ParseResult(c, out revised, out rerr))
                {
                    // 修正版偶尔会漏掉 long/trans（模型只重写了 en/cn/questions）。
                    // 短文没变时这些练习仍然对得上，直接沿用上一版，避免"修一次就丢功能"。
                    if (revised.EssayEN == result.EssayEN)
                    {
                        if (revised.LongSentences.Count == 0) revised.LongSentences = result.LongSentences;
                        if (revised.Translations.Count == 0) revised.Translations = result.Translations;
                    }
                    result = revised;
                }
                else
                    break;
            }
        }

        /// <summary>
        /// 英译汉评分（2026-10-29）。沿用生成该短文的同一段对话：system(作文 prompt) + user(单词表)
        /// + assistant(上一篇短文 JSON) + user(评分指令 + 学生译文)，既是"同一次对话"，也能命中服务端前缀缓存。
        /// 没有上次记录时退化为自包含请求（把短文原文一起发过去），保证功能不失效。
        /// </summary>
        public static bool TryGradeTranslation(string essayEN, string sentence, string reference,
            string userTranslation, out TransGrade grade, out string error)
        {
            grade = null; error = null;
            LiveError = null;
            AiConfig.Load();
            if (string.IsNullOrEmpty(AiConfig.ApiKey)) { error = "未设置 API Key"; LiveError = error; return false; }
            if (string.IsNullOrEmpty(userTranslation) || userTranslation.Trim().Length == 0)
            {
                error = "请先写下你的译文";
                return false;
            }

            string task =
                "现在批改学生这句英文的中文翻译。只批这一句，不要重新出题、不要改写短文。\n" +
                "英文原句：" + (sentence ?? "") + "\n" +
                "参考译文：" + (reference ?? "") + "\n" +
                "学生译文：" + userTranslation.Trim() + "\n" +
                "评分标准（满分 10 分）：意思准确 6 分（采分点是否译对、有无漏译误译）；中文通顺 2 分（符合汉语表达、无翻译腔）；结构与逻辑 2 分（从句关系、指代、修饰关系是否正确）。\n" +
                "输出纯 JSON，不要 markdown 包裹：{\"score\":0到10的小数,\"hits\":[\"译对的采分点\"],\"misses\":[\"漏译或译错的地方，并给出正确意思\"],\"comment\":\"两三句总评，指出最大问题\",\"better\":\"一句更贴近参考译文的改进译法\"}。\n" +
                "hits/misses/comment/better 全部用中文；score 保留一位小数。只输出 JSON。";

            var msgs = new List<KeyValuePair<string, string>>();
            string sys = LastSysPrompt;
            if (LastKind == "ESSAY" && !string.IsNullOrEmpty(sys) && !string.IsNullOrEmpty(LastAssistantContent)
                && !string.IsNullOrEmpty(LastUserContent) && LastAssistantContent.Length < 12000)
            {
                msgs.Add(new KeyValuePair<string, string>("user", LastUserContent));
                msgs.Add(new KeyValuePair<string, string>("assistant", LastAssistantContent));
                msgs.Add(new KeyValuePair<string, string>("user", task));
            }
            else
            {
                sys = "你是考研英语翻译阅卷老师，按采分点给分，指出漏译与误译。只输出 JSON。";
                string excerpt = essayEN ?? "";
                if (excerpt.Length > 4000) excerpt = excerpt.Substring(0, 4000);
                msgs.Add(new KeyValuePair<string, string>("user", "短文原文：\n" + excerpt + "\n\n" + task));
            }

            try
            {
                string body = BuildBodyMessages(sys, msgs, false, 700);
                string content;
                if (!PostChat(body, false, out content, out error))
                {
                    LiveError = error;
                    return false;
                }
                if (!ParseTransGrade(content, out grade, out error))
                {
                    LiveError = error;
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                LiveError = error;
                return false;
            }
        }

        /// <summary>
        /// 英译汉「整段」评分（2026-11-19 / #146，英语二 Part C 形态）。
        /// 与逐句评分（TryGradeTranslation，精读阶段用）的区别：一次批改整段译文，采分点来自整段。
        /// 沿用生成该段落的那次对话（system + user + assistant JSON），命中前缀缓存；没有历史时自包含发送。
        /// </summary>
        public static bool TryGradeTransPassage(string passage, string reference, List<string> points,
            string userTranslation, out TransGrade grade, out string error)
        {
            grade = null; error = null;
            LiveError = null;
            AiConfig.Load();
            if (string.IsNullOrEmpty(AiConfig.ApiKey)) { error = "未设置 API Key"; LiveError = error; return false; }
            if (string.IsNullOrEmpty(userTranslation) || userTranslation.Trim().Length == 0)
            {
                error = "请先写下你的译文";
                return false;
            }

            string pointText = "";
            if (points != null && points.Count > 0)
            {
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < points.Count; i++)
                    sb.Append(i + 1).Append(") ").Append(points[i]).Append("\n");
                pointText = sb.ToString();
            }

            string task =
                "现在批改学生把下面这段英文整段译成中文的译文。只批这一篇，不要重新出题、不要改写原文。\n" +
                "英文原文：\n" + (passage ?? "") + "\n\n" +
                "参考译文：\n" + (reference ?? "") + "\n\n" +
                (pointText.Length > 0 ? "采分点：\n" + pointText + "\n" : "") +
                "学生译文：\n" + userTranslation.Trim() + "\n\n" +
                "评分标准（满分 10 分）：意思准确 6 分（采分点是否译对、有无漏句/漏译/误译）；" +
                "中文通顺 2 分（符合汉语表达、无翻译腔）；结构与逻辑 2 分（从句关系、指代、修饰、被动/倒装的处理是否正确）。\n" +
                "输出纯 JSON，不要 markdown 包裹：{\"score\":0到10的小数,\"hits\":[\"译对的采分点\"],\"misses\":[\"漏译或译错的地方，并给出正确意思\"],\"comment\":\"两三句总评，指出最大问题\",\"better\":\"改得最好的一两句示范译法\"}。\n" +
                "hits/misses/comment/better 全部用中文；score 保留一位小数。只输出 JSON。";

            var msgs = new List<KeyValuePair<string, string>>();
            string sys = LastSysPrompt;
            // #155：只在本段原文就是上一次生成的那一篇时复用对话，避免串到别的题型/短文
            bool canReuse = (LastKind == "TRANS" || LastKind == "PRACTICE_TRANS")
                && _lastTransEn == (passage ?? "")
                && !string.IsNullOrEmpty(sys) && !string.IsNullOrEmpty(LastAssistantContent)
                && !string.IsNullOrEmpty(LastUserContent) && LastAssistantContent.Length < 12000;
            if (canReuse)
            {
                msgs.Add(new KeyValuePair<string, string>("user", LastUserContent));
                msgs.Add(new KeyValuePair<string, string>("assistant", LastAssistantContent));
                msgs.Add(new KeyValuePair<string, string>("user", task));
            }
            else
            {
                sys = "你是英语（二）翻译阅卷老师，按采分点给分，指出漏译与误译。只输出 JSON。";
                string excerpt = passage ?? "";
                if (excerpt.Length > 4000) excerpt = excerpt.Substring(0, 4000);
                msgs.Add(new KeyValuePair<string, string>("user", "段落原文：\n" + excerpt + "\n\n" + task));
            }

            try
            {
                string body = BuildBodyMessages(sys, msgs, false, 900);
                string content;
                if (!PostChat(body, false, out content, out error))
                {
                    LiveError = error;
                    return false;
                }
                if (!ParseTransGrade(content, out grade, out error))
                {
                    LiveError = error;
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                LiveError = error;
                return false;
            }
        }

        /// <summary>解析评分 JSON。字段缺失时给出可读错误，分数钳制到 0~10。</summary>
        private static bool ParseTransGrade(string content, out TransGrade grade, out string error)
        {
            grade = null; error = null;
            if (string.IsNullOrEmpty(content)) { error = "AI 返回内容为空"; return false; }
            int lb = content.IndexOf('{');
            int rb = content.LastIndexOf('}');
            if (lb < 0 || rb <= lb) { error = "AI 返回的不是 JSON"; return false; }

            Dictionary<string, object> doc;
            try
            {
                doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                    content.Substring(lb, rb - lb + 1));
            }
            catch (Exception e) { error = "评分 JSON 解析失败: " + e.Message; return false; }
            if (doc == null) { error = "评分 JSON 为空"; return false; }

            var g = new TransGrade();
            object v;
            // #155：没有 score / 不是数字 / NaN / 超出 0~10 都按评分失败处理，
            // 不能默认 0 分或悄悄钳制 —— 否则模型偶尔漏字段会被当成「0 分」记进成绩。
            if (!doc.TryGetValue("score", out v) || v == null)
            {
                error = "评分结果缺少 score（0~10）";
                return false;
            }
            double sc;
            try { sc = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { error = "评分结果的 score 不是数字"; return false; }
            if (double.IsNaN(sc) || double.IsInfinity(sc) || sc < 0 || sc > 10)
            {
                error = "评分结果的 score 超出 0~10";
                return false;
            }
            g.Score = sc;

            var hits = doc.TryGetValue("hits", out v) ? v as System.Collections.ArrayList : null;
            if (hits != null)
                foreach (object o in hits) { string s = o as string; if (!string.IsNullOrEmpty(s)) g.Hits.Add(s.Trim()); }
            var misses = doc.TryGetValue("misses", out v) ? v as System.Collections.ArrayList : null;
            if (misses != null)
                foreach (object o in misses) { string s = o as string; if (!string.IsNullOrEmpty(s)) g.Misses.Add(s.Trim()); }

            g.Comment = (GetStr(doc, "comment") ?? "").Trim();
            g.Better = (GetStr(doc, "better") ?? "").Trim();
            grade = g;
            return true;
        }

        /// <summary>
        /// 考研英语 20空四选一 完形填空生成（2026-09-05）。
        /// 同步调用（学习后台线程），失败返回 false 不抛异常，调用方回退。
        /// </summary>
        public static bool TryGenerateCloze4Choice(List<string> words, out Cloze4Result result, out string error)
        {
            // 20空四选一：prompt 是类级 const（文件顶部），这里只走公共骨架
            return TryGenerateJson("CLOZE4", words,
                CLOZE_PROMPT_KAOYAN, CLOZE_PROMPT_REASON_KAOYAN, 2000,
                ParseCloze4ChoiceResult, null, out result, out error);
        }

        /// <summary>解析 20空四选一 JSON 结果（考研英语完形填空）。</summary>
        private static bool ParseCloze4ChoiceResult(string content, out Cloze4Result result, out string error)
        {
            result = null; error = null;
            if (string.IsNullOrEmpty(content)) { error = "AI 返回内容为空"; return false; }

            int lb = content.IndexOf('{');
            int rb = content.LastIndexOf('}');
            if (lb < 0 || rb <= lb) { error = "AI 返回的不是 JSON"; return false; }
            content = content.Substring(lb, rb - lb + 1);

            Dictionary<string, object> doc;
            try
            {
                doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(content);
            }
            catch (Exception e) { error = "JSON 解析失败: " + e.Message; return false; }
            if (doc == null) { error = "JSON 解析结果为空"; return false; }

            var r = new Cloze4Result();
            r.Text = GetStr(doc, "text");
            r.TextCN = System.Text.RegularExpressions.Regex.Replace(
                GetStr(doc, "cn") ?? "", @"\[\d+\]", "");
            if (string.IsNullOrEmpty(r.Text) || r.Text.Length < 100)
            { error = "AI 返回短文缺失或过短"; return false; }

            // 解析 questions（AI 返回 blank 1~20）
            object qsObj;
            var qs = doc.TryGetValue("questions", out qsObj) ? qsObj as System.Collections.ArrayList : null;
            if (qs == null || qs.Count < 15) { error = "题目不足（需≥15空，实际" + (qs == null ? 0 : qs.Count) + "）"; return false; }

            var seenBlanks = new HashSet<int>();
            foreach (object qo in qs)
            {
                var qd = qo as Dictionary<string, object>;
                if (qd == null) continue;
                var q = new Cloze4Question();
                object bObj;
                if (qd.TryGetValue("blank", out bObj))
                {
                    try { q.Blank = Convert.ToInt32(bObj); } catch { q.Blank = -1; }
                }
                if (q.Blank < 1 || q.Blank > 20 || seenBlanks.Contains(q.Blank)) continue;
                seenBlanks.Add(q.Blank);

                object opObj;
                var ops = qd.TryGetValue("options", out opObj) ? opObj as System.Collections.ArrayList : null;
                if (ops != null)
                {
                    foreach (object oo in ops)
                    {
                        var s = oo as string;
                        if (!string.IsNullOrEmpty(s)) q.Options.Add(s);
                    }
                }
                if (q.Options.Count < 4) continue;

                object aObj;
                if (qd.TryGetValue("answer", out aObj))
                {
                    try { q.Answer = Convert.ToInt32(aObj); } catch { q.Answer = -1; }
                }
                if (q.Answer < 0 || q.Answer >= q.Options.Count) q.Answer = 0;

                r.Questions.Add(q);
            }

            if (r.Questions.Count < 15) { error = "有效空位不足（需≥15个，实际" + r.Questions.Count + "）"; return false; }

            result = r;
            return true;
        }

        /// <summary>
        /// 英译汉整段生成（2026-11-19 / #146，英语二 Part C 形态）。
        /// 一段 140~170 词英文 + 整段参考译文 + 4~5 条采分点。同步调用，失败返回 false 不抛异常。
        /// </summary>
        public static bool TryGenerateTrans(List<string> words, out TransPassage result, out string error)
        {
            return TryGenerateJson("TRANS", words,
                TRANS_PROMPT_KAOYAN, TRANS_PROMPT_REASON_KAOYAN, 3000,
                ParseTransPassage,
                (r, usedFast) =>
                {
                    RecordTransHistory(r,
                        (usedFast || AiConfig.ModelMode != 1) ? TRANS_PROMPT_KAOYAN : TRANS_PROMPT_REASON_KAOYAN,
                        words);
                    return r;
                }, out result, out error);
        }

        /// <summary>#155：英译汉生成成功后记录对话历史，供整段评分复用；同时记下原文供校验。</summary>
        private static void RecordTransHistory(TransPassage r, string usedSysPrompt, List<string> words)
        {
            if (r == null) return;
            LastSysPrompt = usedSysPrompt;
            LastUserContent = words == null ? "" : string.Join(", ", words.ToArray());
            var d = new Dictionary<string, object>();
            d["en"] = r.En ?? "";
            d["ref"] = r.Reference ?? "";
            d["points"] = r.Points ?? new List<string>();
            LastAssistantContent = new JavaScriptSerializer().Serialize(d);
            _lastTransEn = r.En ?? "";
        }

        // ===== 短文练习（Alt+R，#144 / 2026-11-18）=====
        // 与「学后短文」的区别：不依赖本轮新词，直接从正式出版物节选/改编，难度跟随当前词库。
        // 全部复用现有解析器（ParseResult / ParseClozeResult / ParseCloze4ChoiceResult / ParseTransPassage）——
        // 选项洗牌、答案泄漏检测、幻觉句丢弃这些保护一条都不用重写。

        private const string PRACTICE_SOURCE_RULE =
            " 取材必须来自真实存在的正式出版物：各国官方报刊（The Economist、The Guardian、The New York Times、BBC、中国日报、新华社英文等）、" +
            "经典书目或政府/国际组织正式文件；用自己的话改写压缩，保留原文的论点与事实；" +
            "禁止编造具体标题、作者、日期或数据，source 只写「刊物名（改编）」这类能核实的信息，拿不准就写「通用正式文体（改编）」。";

        private const string PRACTICE_WORDS_RULE =
            " 若给了单词列表，尽量自然地把它们用进短文（允许屈折变化），但不许为用词牺牲通顺；这些词只用于高亮，不要求全部出现。";

        /// <summary>短文练习的阅读篇目（4 道单选题）。</summary>
        public class PracticePassage
        {
            public string Source;
            public string EssayEN;
            public string EssayCN;
            public List<EssayQuestion> Questions = new List<EssayQuestion>();
        }

        /// <summary>短文练习：经典阅读（4 道单选，Alt+R → 经典阅读）。</summary>
        public static bool TryGeneratePracticeReading(string bookName, List<string> words,
            out PracticePassage result, out string error)
        {
            string level = GetBookLevel(bookName);
            string head = "用户在做" + level + "难度的英语阅读练习。写一篇英语议论文或说明文，分 4 段（段间空行），" +
                          "有明确论点、具体例证与转折，题材取自时政/科技/社会/文化/经济等正式话题。";
            string tail =
                " 然后出 4 道" + level + "水准的单选题：题型分别为细节理解、推理判断、主旨大意、词义或态度，互不重复；" +
                "每题 4 个选项（每个 6~12 个单词），只有 1 个正确，正确项必须同义改写（禁止照抄原文词句），" +
                "干扰项要有迷惑性，4 个选项长度均衡；以 the word / the phrase 提问时，被问的词必须逐字出现在短文中。" +
                " 另给全文中文翻译 cn。" + PRACTICE_SOURCE_RULE + PRACTICE_WORDS_RULE +
                " 输出 JSON：{\"source\":\"出处\",\"en\":\"英文短文\",\"cn\":\"中文翻译\"," +
                "\"questions\":[{\"q\":\"英文题干\",\"choices\":[\"A\",\"B\",\"C\",\"D\"],\"answer\":0}]}，" +
                "answer 是正确项下标(0~3)。只输出 JSON。";
            string fast = head + "篇幅 240~320 词。" + tail;
            string reason = head + "篇幅按内容需要自由发挥（400 词以内），不必刻意精简。" + tail;

            return TryGenerateJson("PRACTICE_READING", words, fast, reason, 2000,
                ParsePracticePassage, null, out result, out error);
        }

        /// <summary>解析短文练习（阅读）：复用 ParseResult 的题目容错/洗牌，再补一个 source。</summary>
        private static bool ParsePracticePassage(string content, out PracticePassage result, out string error)
        {
            result = null;
            EssayResult er;
            string inner;
            if (!ParseResult(content, out er, out inner)) { error = inner; return false; }
            if (er.Questions.Count < 3)
            {
                error = "题目不足（需≥3题，实际" + er.Questions.Count + "）";
                return false;
            }
            var r = new PracticePassage();
            r.Source = ExtractJsonField(content, "source");
            if (string.IsNullOrEmpty(r.Source)) r.Source = "正式出版物（改编）";
            r.EssayEN = er.EssayEN;
            r.EssayCN = er.EssayCN;
            r.Questions = er.Questions;
            result = r;
            error = null;
            return true;
        }

        /// <summary>从 JSON 里取一个顶层字符串字段（解析器只负责正文，出处是练习专用）。</summary>
        private static string ExtractJsonField(string content, string field)
        {
            if (string.IsNullOrEmpty(content)) return null;
            int lb = content.IndexOf('{'), rb = content.LastIndexOf('}');
            if (lb < 0 || rb <= lb) return null;
            try
            {
                var doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                    content.Substring(lb, rb - lb + 1));
                if (doc == null) return null;
                return (GetStr(doc, field) ?? "").Trim();
            }
            catch { return null; }
        }

        /// <summary>短文练习：15选10 选词填空（Alt+R → 15选10）。</summary>
        public static bool TryGeneratePracticeCloze(string bookName, List<string> words,
            out ClozeResult result, out string source, out string error)
        {
            string level = GetBookLevel(bookName);
            string head = "用户在做" + level + "难度的 15选10 选词填空（Banked Cloze）。写一篇英语说明文或议论文，分 3~4 段，挖 10 个空，" +
                          "正文里用 [1]…[10] 逐个顶替被挖掉的词，正文其他位置不得残留答案词（答案泄漏直接判错）。";
            string tail =
                " 给 15 个候选词：10 个是答案（blank 填 1~10，即对应空位编号）、5 个是干扰词（blank 填 -1）；" +
                "干扰词与被替换词词性一致、屈折形式一致，以搭配不当或语义偏离为主，近义辨析干扰不超过 1 个。" +
                " 再给填好答案后的中文翻译 cn，不得残留 [N]。" + PRACTICE_SOURCE_RULE + PRACTICE_WORDS_RULE +
                " 输出 JSON：{\"source\":\"出处\",\"text\":\"含[1]..[10]的短文\",\"cn\":\"中文翻译\"," +
                "\"candidates\":[{\"word\":\"答案词\",\"blank\":1}]}。只输出 JSON。";
            string fast = head + "篇幅 200~260 词。" + tail;
            string reason = head + "篇幅按内容需要自由发挥（320 词以内）。" + tail;

            string srcLocal = null;
            bool ok = TryGenerateJson("PRACTICE_CLOZE", words, fast, reason, 2000,
                (string content, out ClozeResult r, out string e) =>
                {
                    string s = ExtractJsonField(content, "source");
                    if (!string.IsNullOrEmpty(s)) srcLocal = s;
                    return ParseClozeResult(content, out r, out e);
                }, null, out result, out error);
            source = srcLocal;
            return ok;
        }

        /// <summary>短文练习：20空四选一完形填空（Alt+R → 20空四选一）。</summary>
        public static bool TryGeneratePracticeCloze4(string bookName, List<string> words,
            out Cloze4Result result, out string source, out string error)
        {
            string level = GetBookLevel(bookName);
            string head = "用户在做" + level + "难度的 20空四选一完形填空（Use of English）。写一篇英语说明文，挖 20 个空，" +
                          "正文里用 [1]…[20] 逐个顶替被挖掉的词，正文其他位置不得残留答案词。";
            string tail =
                " 每个空给 4 个选项（单词或短语），只有 1 个正确；干扰项与被替换词词性一致，以搭配不同或语义偏离为主，" +
                "正确项在 4 个位置里随机分布且长度与干扰项相当。" +
                " 再给填好答案后的中文翻译 cn，不得残留 [N]。" + PRACTICE_SOURCE_RULE + PRACTICE_WORDS_RULE +
                " 输出 JSON：{\"source\":\"出处\",\"text\":\"含[1]..[20]的短文\",\"cn\":\"中文翻译\"," +
                "\"questions\":[{\"blank\":1,\"options\":[\"A\",\"B\",\"C\",\"D\"],\"answer\":0}]}。只输出 JSON。";
            string fast = head + "篇幅 250~320 词。" + tail;
            string reason = head + "篇幅按内容需要自由发挥（420 词以内）。" + tail;

            string srcLocal = null;
            bool ok = TryGenerateJson("PRACTICE_CLOZE4", words, fast, reason, 2600,
                (string content, out Cloze4Result r, out string e) =>
                {
                    string s = ExtractJsonField(content, "source");
                    if (!string.IsNullOrEmpty(s)) srcLocal = s;
                    return ParseCloze4ChoiceResult(content, out r, out e);
                }, null, out result, out error);
            source = srcLocal;
            return ok;
        }

        /// <summary>短文练习：英译汉整段（Alt+R → 英译汉，英语二 Part C 形态）。</summary>
        public static bool TryGeneratePracticeTrans(string bookName, List<string> words,
            out TransPassage result, out string source, out string error)
        {
            string level = GetBookLevel(bookName);
            string head = "用户在做" + level + "难度的英译汉练习（英语二 Part C 形态：给一段英文，整段译成中文）。" +
                          "写一段 140~170 词的英文（一个自然段），全段含 2~4 处结构难点（从句/非谓语/插入语/比较/被动/倒装/指代），" +
                          "语言难度对齐该级别，主题统一、结尾有落点；不要标题、不要编号、不要中文。";
            string tail =
                " 另给 ref（整段通顺的中文参考译文，每处难点都译到位）与 points（4~5 条采分点，每条一个中文短词或短语）。" +
                PRACTICE_SOURCE_RULE + PRACTICE_WORDS_RULE +
                " 输出 JSON：{\"source\":\"出处\",\"en\":\"英文段落\",\"ref\":\"参考译文\",\"points\":[\"采分点\"]}。" +
                "只输出 JSON。";
            string fast = head + tail;
            string reason = head + tail;

            string srcLocal = null;
            bool ok = TryGenerateJson("PRACTICE_TRANS", words, fast, reason, 3000,
                (string content, out TransPassage r, out string e) =>
                {
                    string s = ExtractJsonField(content, "source");
                    if (!string.IsNullOrEmpty(s)) srcLocal = s;
                    return ParseTransPassage(content, out r, out e);
                },
                (r, usedFast) =>
                {
                    // 快速/推理两份 prompt 相同；记录实际发出去的那份
                    RecordTransHistory(r, usedFast ? fast : reason, words);
                    return r;
                }, out result, out error);
            source = srcLocal;
            return ok;
        }

        /// <summary>
        /// 解析英译汉整段 JSON（2026-11-19 / #146）。
        /// 旧版是 5 句划线：要求 s 逐字出现在 en 里，找不到就丢句。整段翻译没有划线句，
        /// 改为对「段落篇幅」与「参考译文」两处硬校验 —— 少了任何一个，评分都没有依据。
        /// </summary>
        private static bool ParseTransPassage(string content, out TransPassage result, out string error)
        {
            result = null; error = null;
            if (string.IsNullOrEmpty(content)) { error = "AI 返回内容为空"; return false; }

            int lb = content.IndexOf('{');
            int rb = content.LastIndexOf('}');
            if (lb < 0 || rb <= lb) { error = "AI 返回的不是 JSON"; return false; }
            content = content.Substring(lb, rb - lb + 1);

            Dictionary<string, object> doc;
            try
            {
                doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(content);
            }
            catch (Exception e) { error = "JSON 解析失败: " + e.Message; return false; }
            if (doc == null) { error = "JSON 解析结果为空"; return false; }

            var r = new TransPassage();
            r.En = (GetStr(doc, "en") ?? "").Replace("\r\n", "\n").Trim();
            int enWords = r.En.Split(new[] { ' ', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;
            if (r.En.Length < 300 || enWords < 90)
            { error = "英文段落缺失或过短（" + enWords + " 词，需≥90）"; return false; }

            r.Reference = (GetStr(doc, "ref") ?? GetStr(doc, "reference") ?? "").Trim();
            if (r.Reference.Length < 20) { error = "AI 没有给出整段参考译文"; return false; }

            object ptsObj;
            var pts = doc.TryGetValue("points", out ptsObj) ? ptsObj as System.Collections.ArrayList : null;
            if (pts != null)
            {
                foreach (object po in pts)
                {
                    var p = po as string;
                    if (string.IsNullOrEmpty(p)) continue;
                    p = p.Trim();
                    if (p.Length == 0 || r.Points.Count >= 5) continue;
                    r.Points.Add(p);
                }
            }
            if (r.Points.Count < 2)
            { error = "采分点不足（需≥2条，实际" + r.Points.Count + "）"; return false; }

            result = r;
            return true;
        }


        /// <summary>CLOZE 修正轮：同上。</summary>
        private static void ReviseCloze(List<string> words, string bookName, ref ClozeResult result)
        {
            for (int round = 0; round < MAX_REVISE_ROUNDS; round++)
            {
                string user = string.Join(", ", words.ToArray()) + "\n\n当前短文与题目(JSON):\n" + SerializeCloze(result);
                string body = BuildBody(REVISE_CLOZE_PROMPT.Replace("{LEVEL}", GetBookLevel(bookName)), user, false, 2000);
                string c, e;
                if (!PostChat(body, false, out c, out e))
                    break;
                if (IsOkFlag(c))
                    break;
                ClozeResult revised;
                string rerr;
                if (ParseClozeResult(c, out revised, out rerr))
                    result = revised;
                else
                    break;
            }
        }

        /// <summary>把 EssayResult 序列化为 JSON（发给修正轮用）。</summary>
        private static string SerializeEssay(EssayResult r)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"en\":").Append(JsonEscape(r.EssayEN));
            sb.Append(",\"cn\":").Append(JsonEscape(r.EssayCN ?? ""));
            sb.Append(",\"questions\":[");
            for (int i = 0; i < r.Questions.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var q = r.Questions[i];
                sb.Append("{\"q\":").Append(JsonEscape(q.Question));
                sb.Append(",\"choices\":[");
                for (int j = 0; j < q.Choices.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    sb.Append(JsonEscape(q.Choices[j]));
                }
                sb.Append("],\"answer\":").Append(q.Answer).Append("}");
            }
            sb.Append("]");

            // 长难句拆解 / 英译汉练习：非考研库为空，输出空数组即可（prompt 侧按考研校验）
            sb.Append(",\"long\":[");
            for (int i = 0; i < r.LongSentences.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var it = r.LongSentences[i];
                sb.Append("{\"s\":").Append(JsonEscape(it.Sentence));
                sb.Append(",\"main\":").Append(JsonEscape(it.Main ?? ""));
                sb.Append(",\"parts\":[");
                for (int j = 0; j < it.Parts.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    var pt = it.Parts[j];
                    sb.Append("{\"t\":").Append(JsonEscape(pt.Text));
                    sb.Append(",\"type\":").Append(JsonEscape(pt.Type ?? ""));
                    sb.Append(",\"fn\":").Append(JsonEscape(pt.Role ?? "")).Append("}");
                }
                sb.Append("],\"tr\":").Append(JsonEscape(it.Translation ?? "")).Append("}");
            }
            sb.Append("],\"trans\":[");
            for (int i = 0; i < r.Translations.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var it = r.Translations[i];
                sb.Append("{\"s\":").Append(JsonEscape(it.Sentence));
                sb.Append(",\"ref\":").Append(JsonEscape(it.Reference ?? ""));
                sb.Append(",\"points\":[");
                for (int j = 0; j < it.Points.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    sb.Append(JsonEscape(it.Points[j]));
                }
                sb.Append("]}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>把 ClozeResult 序列化为 JSON（发给修正轮用）。</summary>
        private static string SerializeCloze(ClozeResult r)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"text\":").Append(JsonEscape(r.Text));
            sb.Append(",\"cn\":").Append(JsonEscape(r.TextCN ?? ""));
            sb.Append(",\"candidates\":[");
            for (int i = 0; i < r.Candidates.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"word\":").Append(JsonEscape(r.Candidates[i].Word))
                  .Append(",\"blank\":").Append(r.Candidates[i].Blank).Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>判断修正轮响应是否为 {"ok":true}（模型满意，用上一版，省输出 token）。</summary>
        private static bool IsOkFlag(string content)
        {
            try
            {
                int lb = content.IndexOf('{');
                int rb = content.LastIndexOf('}');
                if (lb < 0 || rb < lb) return false;
                var doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(content.Substring(lb, rb - lb + 1));
                object v;
                return doc != null && doc.TryGetValue("ok", out v) && v is bool && (bool)v;
            }
            catch { return false; }
        }

        private static bool ParseClozeResult(string content, out ClozeResult result, out string error)
        {
            result = null; error = null;
            if (string.IsNullOrEmpty(content)) { error = "AI 返回内容为空"; return false; }

            int lb = content.IndexOf('{');
            int rb = content.LastIndexOf('}');
            if (lb < 0 || rb <= lb) { error = "AI 返回的不是 JSON"; return false; }
            content = content.Substring(lb, rb - lb + 1);

            Dictionary<string, object> doc;
            try
            {
                doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(content);
            }
            catch (Exception e)
            {
                error = "JSON 解析失败: " + e.Message;
                return false;
            }
            if (doc == null) { error = "JSON 解析结果为空"; return false; }

            var r = new ClozeResult();
            r.Text = GetStr(doc, "text");
            r.TextCN = System.Text.RegularExpressions.Regex.Replace(
                GetStr(doc, "cn") ?? "", @"\[\d+\]", "");  // 防御性清除[N]标记，确保中文翻译通顺完整
            if (string.IsNullOrEmpty(r.Text) || r.Text.Length < 50)
            {
                error = "AI 返回短文缺失或过短";
                return false;
            }

            // 校验空位标记：必须含 [1]~[10]（AI 返回 1-based）
            int blankCount = 0;
            for (int i = 1; i <= 10; i++)
                if (r.Text.Contains("[" + i + "]")) blankCount++;
            if (blankCount < 7) { error = "AI 返回短文空位不足（需≥7个，实际" + blankCount + "）"; return false; }

            // 解析 candidates — AI 返回的 blank 是 1-based（1~10），内部转为 0-based（0~9）
            object csObj;
            var cs = doc.TryGetValue("candidates", out csObj) ? csObj as System.Collections.ArrayList : null;
            if (cs == null || cs.Count < 10) { error = "候选词不足"; return false; }

            var usedBlanks = new HashSet<int>();
            foreach (object co in cs)
            {
                var cd = co as Dictionary<string, object>;
                if (cd == null) continue;
                var c = new ClozeCandidate();
                c.Word = GetStr(cd, "word") ?? "";
                if (string.IsNullOrEmpty(c.Word)) continue;
                object bObj;
                if (cd.TryGetValue("blank", out bObj))
                {
                    try { c.Blank = Convert.ToInt32(bObj); } catch { c.Blank = -1; }
                }
                // AI 返回 1-based blank（1~10），转为内部 0-based（0~9）
                if (c.Blank >= 1 && c.Blank <= 10)
                {
                    int blank0 = c.Blank - 1;
                    if (usedBlanks.Contains(blank0)) continue; // 重复空位丢弃
                    usedBlanks.Add(blank0);
                    c.Blank = blank0;
                }
                else
                {
                    c.Blank = -1; // 干扰词
                }
                r.Candidates.Add(c);
            }

            // ★ 答案泄漏检测：正确答案词不能出现在短文正文（非空位部分）中
            // 先剥离所有 [N] 标记，再提取单词集合，然后逐一比对
            string textStripped = System.Text.RegularExpressions.Regex.Replace(r.Text, @"\[\d+\]", " ");
            var wordsInText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string w in System.Text.RegularExpressions.Regex.Split(textStripped, @"[^a-zA-Z]+"))
                if (w.Length > 1) wordsInText.Add(w);
            var leaked = new List<string>();
            foreach (var c in r.Candidates)
            {
                if (c.Blank >= 0 && !string.IsNullOrEmpty(c.Word) && c.Word.Length > 1
                    && wordsInText.Contains(c.Word))
                    leaked.Add(c.Word);
            }
            if (leaked.Count > 0)
            {
                error = "AI 答案泄漏：以下正确词出现在短文正文中——" + string.Join(", ", leaked);
                return false;
            }

            // 质量检查：至少 6 个正确词（太少就没法做任何填空了）
            int correctCount = r.Candidates.FindAll(c => c.Blank >= 0).Count;
            int distractorCount = r.Candidates.FindAll(c => c.Blank < 0).Count;
            if (correctCount < 4 || distractorCount < 1) { error = "候选词不足"; return false; }

            // 补足正确词+干扰词到至少 12 个（保底可用），占位干扰词不会伤害功能
            int fillerIdx = 0;
            while (correctCount + distractorCount < 12)
            {
                var fillers = new[] { "declined", "rejected", "observed", "performed", "established", "processed", "promoted" };
                r.Candidates.Add(new ClozeCandidate { Word = fillers[fillerIdx % fillers.Length], Blank = -1 });
                fillerIdx++;
                distractorCount++;
            }

            // Fisher-Yates 打乱候选词顺序
            ShuffleCandidates(r.Candidates);

            result = r;
            return true;
        }

        /// <summary>打乱候选词顺序（Fisher-Yates）</summary>
        private static void ShuffleCandidates(List<ClozeCandidate> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = _shuffleRng.Next(i + 1);
                var tmp = list[i];
                list[i] = list[j];
                list[j] = tmp;
            }
        }

        /// <summary>
        /// 将 HTTP 状态码映射为用户可读的中文错误提示。
        /// 同时尝试读取响应体中的 JSON 错误详情（DeepSeek 兼容格式）。
        /// </summary>
        private static string HttpErrorDetail(int statusCode, string responseBody)
        {
            string detail = "";
            // 尝试解析 DeepSeek 风格的 JSON 错误消息
            if (!string.IsNullOrEmpty(responseBody))
            {
                try
                {
                    var errDoc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(responseBody);
                    object msgObj;
                    if (errDoc.TryGetValue("error", out msgObj))
                    {
                        var errInner = msgObj as Dictionary<string, object>;
                        if (errInner != null && errInner.TryGetValue("message", out msgObj))
                            detail = ": " + (string)msgObj;
                        else
                            detail = ": " + (msgObj as string ?? "");
                    }
                    if (string.IsNullOrEmpty(detail) && errDoc.TryGetValue("message", out msgObj))
                        detail = ": " + (msgObj as string ?? "");
                }
                catch { }
            }

            switch (statusCode)
            {
                case 401: return "API Key 无效或未设置（401）" + detail;
                case 402: return "账户余额不足，请充值（402）" + detail;
                case 403: return "API 访问被拒绝，检查 Key 权限（403）" + detail;
                case 429: return "请求太频繁，稍后再试（429）" + detail;
                case 500: return "AI 服务器内部错误（500）" + detail;
                case 502: return "AI 服务网关异常（502）" + detail;
                case 503: return "AI 服务暂时过载，稍后再试（503）" + detail;
                case 504: return "AI 服务响应超时（504）" + detail;
                default: return "HTTP " + statusCode + detail;
            }
        }

        /// <summary>HTTP 请求失败时读取响应体文本（用于错误详情）。</summary>
        private static string ReadResponseBodySafely(WebResponse response)
        {
            try
            {
                using (var sr = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return ""; }
        }

        /// <summary>将 AI 返回的原始内容写入失败日志，方便排查解析失败原因。</summary>
        private static void LogFailedContent(string type, List<string> words, string content, string error)
        {
            try
            {
                string dir = PathHelper.ExeDir;
                string path = Path.Combine(dir, "Resources", "ai_failed_content.log");
                var sb = new StringBuilder();
                sb.AppendLine("========================================");
                sb.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + type
                    + " FAIL [modelMode=" + AiConfig.ModelMode + "]");
                sb.AppendLine("--- words (" + words.Count + ") ---");
                sb.AppendLine(string.Join(", ", words.ToArray()));
                sb.AppendLine("--- error ---");
                sb.AppendLine(error);
                sb.AppendLine("--- raw content (" + (content != null ? content.Length : 0) + " chars) ---");
                sb.AppendLine(content ?? "(null)");
                sb.AppendLine("========================================");
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch { /* 日志写入失败不应影响主流程 */ }
        }

        /// 1) response_format=json_object 已在 API 层保证合法 JSON；
        /// 2) 仍截取首个 '{' 到末尾 '}' 兜底（防 markdown 代码块包裹等意外）；
        /// 3) 逐字段校验：en 缺失/过短 → 整体失败；questions 逐题校验，坏题丢弃、好题保留；
        ///    Questions 可能为空列表 —— 调用方回退抽词测验，短文仍可用。
        /// </summary>
        private static bool ParseResult(string content, out EssayResult result, out string error)
        {
            result = null; error = null;
            if (string.IsNullOrEmpty(content)) { error = "AI 返回内容为空"; return false; }

            // 兜底截取 JSON 主体
            int lb = content.IndexOf('{');
            int rb = content.LastIndexOf('}');
            if (lb < 0 || rb <= lb) { error = "AI 返回的不是 JSON"; return false; }
            content = content.Substring(lb, rb - lb + 1);

            Dictionary<string, object> doc;
            try
            {
                doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(content);
            }
            catch (Exception e)
            {
                error = "JSON 解析失败: " + e.Message;
                return false;
            }
            if (doc == null) { error = "JSON 解析结果为空"; return false; }

            var r = new EssayResult();
            r.EssayEN = GetStr(doc, "en");
            r.EssayCN = GetStr(doc, "cn") ?? "";
            if (string.IsNullOrEmpty(r.EssayEN) || r.EssayEN.Length < 30)
            {
                error = "AI 返回短文缺失或过短";
                return false;
            }

            object qsObj;
            var qs = doc.TryGetValue("questions", out qsObj) ? qsObj as System.Collections.ArrayList : null;
            if (qs != null)
            {
                foreach (object qo in qs)
                {
                    var qd = qo as Dictionary<string, object>;
                    if (qd == null) continue;
                    var eq = new EssayQuestion();
                    eq.Question = GetStr(qd, "q") ?? GetStr(qd, "question");   // 容忍字段名漂移
                    object csObj;
                    var cs = qd.TryGetValue("choices", out csObj) ? csObj as System.Collections.ArrayList : null;
                    if (cs != null)
                        foreach (object c in cs)
                        {
                            string sc = c as string;
                            if (!string.IsNullOrEmpty(sc)) eq.Choices.Add(sc.Trim());
                        }
                    object ansObj;
                    if (qd.TryGetValue("answer", out ansObj))
                    {
                        try { eq.Answer = Convert.ToInt32(ansObj); } catch { eq.Answer = -1; }
                    }
                    // 坏题丢弃：题干/选项/答案任一不合法都不进结果
                    if (!string.IsNullOrEmpty(eq.Question) && eq.Choices.Count >= 2
                        && eq.Choices.Count <= 4 && eq.Answer >= 0 && eq.Answer < eq.Choices.Count)
                    {
                        ShuffleChoices(eq);  // 打乱 AI 输出的选项顺序
                        r.Questions.Add(eq);
                    }
                }
            }

            // 题干质量兜底（2026-11-03）：AI 偶尔在只有一段的短文里问「in paragraph four」，
            // 或引用一个根本没出现在短文里的词（用户截图：The word sovereign in paragraph four...
            // 而全文没有 sovereign）——这类题无法作答，必须在解析阶段改掉或丢掉。
            SanitizeQuestionStems(r);

            // 长难句拆解（long）/ 英译汉练习（trans）：仅考研库生成，非考研库这两项为空。
            // 校验：原句必须是短文里真实出现过的句子；长难句至少拆成 2 段且有主干；英译汉必须有参考译文。
            object lsObj;
            var ls = doc.TryGetValue("long", out lsObj) ? lsObj as System.Collections.ArrayList : null;
            if (ls != null)
            {
                foreach (object lo in ls)
                {
                    if (r.LongSentences.Count >= 3) break;
                    var ld = lo as Dictionary<string, object>;
                    if (ld == null) continue;
                    var item = new LongSentence();
                    item.Sentence = (GetStr(ld, "s") ?? GetStr(ld, "sentence") ?? "").Trim();
                    item.Main = (GetStr(ld, "main") ?? "").Trim();
                    item.Translation = (GetStr(ld, "tr") ?? GetStr(ld, "translation") ?? "").Trim();
                    object psObj;
                    var ps = ld.TryGetValue("parts", out psObj) ? psObj as System.Collections.ArrayList : null;
                    if (ps != null)
                        foreach (object po in ps)
                        {
                            var pd = po as Dictionary<string, object>;
                            if (pd == null) continue;
                            var part = new LongSentencePart();
                            part.Text = GetStr(pd, "t") ?? GetStr(pd, "text") ?? "";
                            part.Type = (GetStr(pd, "type") ?? "").Trim();
                            part.Role = (GetStr(pd, "fn") ?? GetStr(pd, "role") ?? "").Trim();
                            if (!string.IsNullOrEmpty(part.Text)) item.Parts.Add(part);
                        }
                    if (item.Sentence.Length < 20) continue;
                    if (item.Parts.Count < 2 || string.IsNullOrEmpty(item.Main)) continue;
                    if (!ContainsLoose(r.EssayEN, item.Sentence)) continue;   // 原句必须出自短文
                    r.LongSentences.Add(item);
                }
            }

            object tsObj;
            var ts = doc.TryGetValue("trans", out tsObj) ? tsObj as System.Collections.ArrayList : null;
            if (ts != null)
            {
                foreach (object to in ts)
                {
                    if (r.Translations.Count >= 3) break;
                    var td = to as Dictionary<string, object>;
                    if (td == null) continue;
                    var item = new TransItem();
                    item.Sentence = (GetStr(td, "s") ?? GetStr(td, "sentence") ?? "").Trim();
                    item.Reference = (GetStr(td, "ref") ?? GetStr(td, "reference") ?? "").Trim();
                    object ptsObj;
                    var pts = td.TryGetValue("points", out ptsObj) ? ptsObj as System.Collections.ArrayList : null;
                    if (pts != null)
                        foreach (object po in pts)
                        {
                            string sp = po as string;
                            if (!string.IsNullOrEmpty(sp)) item.Points.Add(sp.Trim());
                        }
                    if (item.Sentence.Length < 20 || string.IsNullOrEmpty(item.Reference)) continue;
                    if (!ContainsLoose(r.EssayEN, item.Sentence)) continue;
                    r.Translations.Add(item);
                }
            }

            result = r;
            return true;
        }

        /// <summary>
        /// 题干质量兜底（2026-11-03）。两类在真实用户截图里出现过的错误：
        /// 1) 短文只有一段，题目却问「in paragraph four」——段号越界，改成 in the passage；
        /// 2) 题目以 the word X 提问，X 根本不在短文里（如 sovereign）——无解，整题丢弃并记入 QualityIssues，
        ///    修正轮会带着这条提示重出该题。
        /// </summary>
        private static void SanitizeQuestionStems(EssayResult r)
        {
            string[] paras = SplitParagraphs(r.EssayEN);
            var kept = new List<EssayQuestion>();
            for (int i = 0; i < r.Questions.Count; i++)
            {
                EssayQuestion q = r.Questions[i];
                string asked = FirstAskedWord(q.Question);       // 词义题问的那个词（没有就是 null）
                string stem = FixParagraphRefs(q.Question, paras, asked);
                string missing;
                if (FindMissingTerm(r.EssayEN, stem, out missing))
                {
                    r.QualityIssues.Add("第 " + (i + 1) + " 题引用的「" + missing + "」在短文中不存在（无法作答）");
                    continue;
                }
                q.Question = stem;
                kept.Add(q);
            }
            if (kept.Count != r.Questions.Count)
            {
                r.Questions.Clear();
                r.Questions.AddRange(kept);
            }
        }

        private static readonly Regex _paraSplitRe = new Regex(@"\n\s*\n", RegexOptions.Compiled);

        /// <summary>按空行切段（丢弃纯空白段；至少返回 1 段）。</summary>
        private static string[] SplitParagraphs(string essay)
        {
            if (string.IsNullOrEmpty(essay)) return new[] { "" };
            string text = essay.Replace("\r\n", "\n");
            string[] parts = _paraSplitRe.Split(text);
            var list = new List<string>();
            foreach (string p in parts) if (p != null && p.Trim().Length > 0) list.Add(p);
            // 模型偶尔只用单个换行分段（没有空行）：按单换行兜底，否则整篇会被当成第 1 段，
            // 明明有 4 段也会被判成「paragraph four 越界」
            if (list.Count == 1 && text.IndexOf('\n') >= 0)
            {
                list.Clear();
                foreach (string p in text.Split('\n')) if (p != null && p.Trim().Length > 0) list.Add(p);
            }
            if (list.Count == 0) list.Add(essay);
            return list.ToArray();
        }

        /// <summary>短文实际段数（空行分段；返回至少 1）。</summary>
        private static int CountParagraphs(string essay) { return SplitParagraphs(essay).Length; }

        /// <summary>题干里第一个被问的词（the word X / the term X）；没有返回 null。</summary>
        private static string FirstAskedWord(string stem)
        {
            if (string.IsNullOrEmpty(stem)) return null;
            Match m = _wordAskRe.Match(stem);
            if (!m.Success) return null;
            string w = m.Groups[1].Value.Trim().TrimEnd('.', ',', ';', ':', '?');
            return w.Length >= 2 ? w : null;
        }

        // 「in paragraph four」「from paragraph 3」「paragraph 2」这类段引用
        private static readonly Regex _paraRefRe = new Regex(
            @"\b(?:(in|from|of|to)\s+)?paragraph\s+(one|two|three|four|five|six|seven|eight|nine|ten|\d{1,2})\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 段引用兜底：段号越界、或「the word X in paragraph N」里第 N 段根本没有 X，都改成 the passage，
        /// 避免把读者指到错误位置（用户截图：全文一段却问 in paragraph four）。
        /// </summary>
        private static string FixParagraphRefs(string stem, string[] paras, string asked)
        {
            if (string.IsNullOrEmpty(stem)) return stem;
            int paraCount = paras.Length;
            return _paraRefRe.Replace(stem, m =>
            {
                int n = ParaWordToNumber(m.Groups[2].Value);
                bool ok = n >= 1 && n <= paraCount;
                if (ok && !string.IsNullOrEmpty(asked))
                    ok = Regex.IsMatch(paras[n - 1], @"\b" + Regex.Escape(asked) + @"\b", RegexOptions.IgnoreCase);
                if (ok) return m.Value;
                return m.Groups[1].Success ? "in the passage" : "the passage";
            });
        }

        private static int ParaWordToNumber(string s)
        {
            if (string.IsNullOrEmpty(s)) return -1;
            switch (s.Trim().ToLowerInvariant())
            {
                case "one": return 1;
                case "two": return 2;
                case "three": return 3;
                case "four": return 4;
                case "five": return 5;
                case "six": return 6;
                case "seven": return 7;
                case "eight": return 8;
                case "nine": return 9;
                case "ten": return 10;
            }
            int n;
            return int.TryParse(s.Trim(), out n) ? n : -1;
        }

        // the word sovereign / the term 「sovereign」
        private static readonly Regex _wordAskRe = new Regex(
            "the\\s+(?:word|term)\\s+[\u201c\u2018\u300c\"']?([A-Za-z][A-Za-z'\\-]{1,30})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // the phrase “...” / the sentence “...”
        private static readonly Regex _phraseAskRe = new Regex(
            "the\\s+(?:phrase|expression|sentence)\\s+[\u201c\u2018\u300c\"']([^\u201d\u2019\u300d\"']{3,120})[\u201d\u2019\u300d\"']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>题干里被问的词/短语是否真的出现在短文中；找不到就返回它（调用方丢题）。</summary>
        private static bool FindMissingTerm(string essay, string stem, out string missing)
        {
            missing = null;
            if (string.IsNullOrEmpty(essay) || string.IsNullOrEmpty(stem)) return false;
            foreach (Match m in _wordAskRe.Matches(stem))
            {
                string w = m.Groups[1].Value.Trim().TrimEnd('.', ',', ';', ':', '?');
                if (w.Length < 2) continue;
                if (!Regex.IsMatch(essay, @"\b" + Regex.Escape(w) + @"\b", RegexOptions.IgnoreCase))
                {
                    missing = w;
                    return true;
                }
            }
            foreach (Match m in _phraseAskRe.Matches(stem))
            {
                string p = m.Groups[1].Value.Trim();
                if (p.Length < 8) continue;
                if (WordCountOf(p) > 5) continue;   // 长句引用容错：不逐一核对（改写过的长句仍算合法题）
                if (!ContainsLoose(essay, p)) { missing = p; return true; }
            }
            return false;
        }

        private static int WordCountOf(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            return s.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;
        }

        /// <summary>宽松包含判断：忽略大小写与连续空白差异，用于校验 AI 引用的原句确实出自短文。</summary>
        private static bool ContainsLoose(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return false;
            string a = Collapse(haystack);
            string b = Collapse(needle);
            if (b.Length < 8) return false;
            return a.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Collapse(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            bool lastSpace = false;
            foreach (char ch in s)
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!lastSpace) sb.Append(' ');
                    lastSpace = true;
                }
                else { sb.Append(ch); lastSpace = false; }
            }
            return sb.ToString().Trim();
        }

        private static readonly Random _shuffleRng = new SafeRandom();

        /// <summary>
        /// Fisher-Yates 洗牌，打乱题目选项顺序并同步更新正确选项下标。
        /// 目的：消除 AI 输出中正确选项位置的系统性偏差。
        /// </summary>
        private static void ShuffleChoices(EssayQuestion q)
        {
            string correct = q.Choices[q.Answer];
            int n = q.Choices.Count;
            for (int i = n - 1; i > 0; i--)
            {
                int j = _shuffleRng.Next(i + 1);
                string tmp = q.Choices[i];
                q.Choices[i] = q.Choices[j];
                q.Choices[j] = tmp;
            }
            q.Answer = q.Choices.IndexOf(correct);
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v as string : null;
        }

        private static string JsonEscape(string s)
        {
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
