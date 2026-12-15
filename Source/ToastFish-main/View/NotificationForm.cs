using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ToastFish.Model.Ai;
using ToastFish.Model.SqliteControl;

namespace ToastFish.View
{
    /// <summary>
    /// WinForms 通知弹窗
    /// </summary>
    public static class NotificationForm
    {
        private static Form _current;

        // ── P1 重构（2026-10-08）：供 PopupForm 基类使用的内部访问器 ──
        internal static Form Current { get { return _current; } set { _current = value; } }
        internal static bool Hidden  { get { return _isHidden; } set { _isHidden = value; } }

        // 弹窗状态跟踪（用于隐藏/显示切换）—— internal 供 PopupForm 使用
        internal class PopupState
        {
            public System.Windows.Forms.Timer Timer;
            public int TotalMs;            // 原始超时（毫秒）
            public DateTime StartedAt;     // Timer 启动时刻
            public int PausedRemainingMs;  // 暂停时剩余毫秒数（-1 = 未暂停）
            public bool Interactive;       // #94：是否"正在等用户按键"的弹窗（单词 / 测验）
            public bool Answered;          // #94：用户已经作答，可以安全关闭了
        }

        private static bool _isHidden = false;

        /// <summary>#140：当前弹窗是不是「学后短文」（信息页 / 阅读页 / 测验页）。
        /// Alt+Q 落在这类弹窗上时只提示「按 Alt+1」，绝不能把它关掉。</summary>
        internal static bool EssayPopupActive;

        /// <summary>
        /// #94（3.4.1）：当前是否还有活着的弹窗（被只隐藏、没关闭的也算）。
        /// 学习线程用它判断"我在等的那张弹窗是不是已经被别人关掉了"。
        /// </summary>
        public static bool HasAnyLivePopup
        {
            get { var f = _current; return f != null && !f.IsDisposed; }
        }

        /// <summary>
        /// #94（3.4.1）：当前弹窗是否正在等用户按键（单词窗 / 测验窗，且用户还没作答）。
        /// 这种弹窗绝不能被普通提示消息关掉：等待线程靠 HotKeytObservable 完成，
        /// 弹窗一旦消失就永远等不到回调，整轮复习卡死（IsLearningActive 永远为 true）。
        /// </summary>
        private static bool IsLiveInteractiveUnanswered()
        {
            var f = _current;
            if (f == null || f.IsDisposed) return false;
            var st = f.Tag as PopupState;
            return st != null && st.Interactive && !st.Answered;
        }

        // #96（3.4.3）：浮层提示必须避开答题弹窗。#94 的"简单上移 180px"会正好压在题目/选项上，
        // 用户看着像"提示把题目盖住了"。这里按 正上方 → 左侧 → 下方 依次找空位，并叠开多条提示。
        private static readonly List<Form> _overlayForms = new List<Form>();

        /// <summary>#139：两段式记忆的「单词+释义」预览浮层。3 秒自消，不能被下一个弹窗顺手收掉
        /// （本轮最后一张卡按 3/4 时，紧接着弹出的测验窗会 CloseMessageOverlays，预览还没看清就没了）。</summary>
        private static readonly HashSet<Form> _previewForms = new HashSet<Form>();

        /// <summary>#97：取最后一个还活着的提示浮层（顺带清理已销毁的引用）。</summary>
        private static Form LastLiveOverlay()
        {
            for (int i = _overlayForms.Count - 1; i >= 0; i--)
            {
                var f = _overlayForms[i];
                if (f == null || f.IsDisposed) _overlayForms.RemoveAt(i);
            }
            return _overlayForms.Count > 0 ? _overlayForms[_overlayForms.Count - 1] : null;
        }

        /// <summary>
        /// #97（3.4.4）：新的答题/阅读弹窗出现前，先把还在飘的提示消息关掉。
        /// 否则「背完了！接下来开始测验…」这类提示会和紧接着弹出的测验窗同时存在、叠在一起。
        /// </summary>
        private static void CloseMessageOverlays()
        {
            if (_overlayForms.Count == 0) return;
            var alive = new List<Form>(_overlayForms);
            _overlayForms.Clear();
            foreach (var f in alive)
            {
                if (f == null || f.IsDisposed) continue;
                if (_previewForms.Contains(f)) continue;   // #139 预览浮层自己会 3 秒后关
                try { f.Close(); } catch { }
            }
        }

        private static void PlaceOverlay(Form form, Rectangle wa, Form baseFormHint = null, Rectangle? baseBounds = null)
        {
            const int gap = 10;
            Rectangle b;
            if (baseBounds.HasValue)
            {
                // #139：宿主已经不在了（本轮最后一张卡按完 3/4，单词窗已关）——按记下来的那块矩形贴
                b = baseBounds.Value;
            }
            else
            {
                var host = _current;
                if (host == null || host.IsDisposed)
                {
                    form.Location = new Point(wa.Right - form.Width - 20, wa.Bottom - form.Height - 20);
                    return;
                }
                b = (baseFormHint ?? LastLiveOverlay() ?? host).Bounds;
            }

            int w = form.Width, h = form.Height;
            int left = b.Right - w;      // 与目标右对齐
            int top = b.Top - h - gap;   // 优先放正上方
            if (top < wa.Top + gap)
            {
                left = b.Left - w - gap; // 上方放不下 → 放左侧
                top = b.Bottom - h;
                if (left < wa.Left + gap)
                {
                    left = b.Left;       // 左侧也放不下 → 放下方
                    top = b.Bottom + gap;
                    if (top + h > wa.Bottom - gap)  // 下方也放不下 → 退回左上角
                    {
                        left = b.Left - w - gap;
                        top = wa.Top + gap;
                    }
                }
            }
            left = Math.Max(wa.Left + gap, Math.Min(left, wa.Right - w - gap));
            top = Math.Max(wa.Top + gap, Math.Min(top, wa.Bottom - h - gap));
            form.Location = new Point(left, top);
        }

        /// <summary>
        /// #136 修订三：宿主弹窗因为 Alt 放大 / 还原而改变尺寸或位置后，把挂在它上面的浮层重新贴一遍，
        /// 否则浮层还停在放大前的坐标，会和放大后的单词窗叠在一起（用户实报）。
        /// 只认 host 是否就是当前弹窗；其它弹窗缩放时不动浮层。
        /// </summary>
        internal static void RepositionOverlays(Form host)
        {
            if (host == null || host.IsDisposed) return;
            if (!ReferenceEquals(_current, host)) return;
            if (_overlayForms.Count == 0) return;

            var wa = Screen.PrimaryScreen.WorkingArea;
            var snapshot = new List<Form>(_overlayForms);
            _overlayForms.Clear();
            Form baseForm = host;   // 多个浮层依次往上叠，后面的避开前面的
            foreach (var f in snapshot)
            {
                if (f == null || f.IsDisposed) continue;
                _overlayForms.Add(f);
                if (!f.Visible) continue;
                try
                {
                    PlaceOverlay(f, wa, baseForm);
                    baseForm = f;
                }
                catch { }
            }
        }

        /// <summary>#94：标记这张弹窗已经作答，之后普通提示消息就可以安全关掉它了。</summary>
        private static void MarkAnswered(Form form)
        {
            var st = form?.Tag as PopupState;
            if (st != null) st.Answered = true;
        }

        // 弹窗超时常量（毫秒）
        public const int TIMEOUT_WORD  = 180000; // 单词弹窗：3分钟
        public const int TIMEOUT_QUIZ  = 300000;  // 测验弹窗：5分钟
        public const int TIMEOUT_MSG   = 5000;    // 简短通知：5秒
        public const int TIMEOUT_DIALOG = 180000; // 交互弹窗：3分钟
        public const int TIMEOUT_SURPRISE = 60000; // 惊喜复习弹窗：1分钟
        public const int TIMEOUT_PREVIEW = 3000;   // 答错预览弹窗：3秒
        public const int TIMEOUT_READING = 0;      // 学后微阅读/AI短文弹窗：0 = 无时限（阅读不限时）

        // ===== 阅读/短文/完形弹窗布局常量（2026-08-08 布局机制重设计，仅服务阅读家族，不影响其他弹窗）=====
        private const double MAX_SCREEN_RATIO_READING = 0.75; // 统一窗口高度上界 = 屏幕工作区 75%
        private const int LAYOUT_GAP = 10;                    // 段间间距
        private const int PAD_TOP = 14;                       // 顶部内边距
        private const int PAD_BOTTOM = 28;                    // 底部内边距
        private const int MIN_FORM_H = 180;                   // 结构下限（短内容窗口最小高度，替代旧 260）
        private const int CAND_PANEL_H = 130;                 // 15选10 候选词面板固定高

        /// <summary>
        /// 单词弹窗 —— 将 ‖ 分隔的各字段用不同样式渲染
        /// 字段索引: 0=单词, 1=音标, 2=词性+释义, 3=例句, 4=例句翻译, 5=词组, 6=词组翻译, 7=空, 8=SM2状态
        /// </summary>
        // 字体缓存，避免重复 new Font
        private static readonly Font FONT_WORD  = new Font("Microsoft YaHei UI", 15, FontStyle.Bold);
        private static readonly Font FONT_POS   = new Font("Microsoft YaHei UI", 11, FontStyle.Regular);
        private static readonly Font FONT_EX    = new Font("Microsoft YaHei UI", 10, FontStyle.Italic);
        private static readonly Font FONT_EXCN  = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);
        private static readonly Font FONT_STAT  = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);
        private static readonly Font FONT_BTN   = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);

        private static int MeasureH(string text, Font font, int maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            return TextRenderer.MeasureText(text, font,
                new Size(maxWidth, 9999),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        }

        /// <summary>#135 词组拆分上限：超过就当作脏数据整串显示（正常词条最多 12 条）</summary>
        private const int MAX_PHRASE_ITEMS = 16;
        private const int MAX_PHRASE_CHARS = 1000;

        /// <summary>#135 行内是否含中日韩字符（call 的义项里混着「人、组织、报告 + call for + 行动或措施」这类中文注释，要用中文字体画）</summary>
        private static bool HasCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s)
                if (c >= 0x3400 && c <= 0x9FFF) return true;
            return false;
        }

        /// <summary>
        /// #130 词组的插入格式是「义项1; 义项2; 义项3」（中英标点都算），这里按分隔符拆成多条，
        /// 让每个义项各占一行 —— 以前整串丢给 Label，只会按宽度随便折行，义项边界看不出来。
        /// #131 两条保护：① 括号里的分号不拆（如「西方国家（western 西方；country 的复数形式）；西域」）；
        /// ② 拆出超过 MAX_PHRASE_ITEMS 条（或总长超 MAX_PHRASE_CHARS）视为脏数据，整串原样显示，免得把弹窗撑爆。
        /// </summary>
        private static string[] SplitItems(string text)
        {
            if (string.IsNullOrEmpty(text)) return new string[0];
            var list = new List<string>();
            var sb = new StringBuilder();
            int depth = 0;
            foreach (char c in text)
            {
                if (c == '(' || c == '（' || c == '[' || c == '【' || c == '{' || c == '「' || c == '《')
                {
                    depth++;
                    sb.Append(c);
                    continue;
                }
                if (c == ')' || c == '）' || c == ']' || c == '】' || c == '}' || c == '」' || c == '》')
                {
                    if (depth > 0) depth--;
                    sb.Append(c);
                    continue;
                }
                if (depth == 0 && (c == ';' || c == '；' || c == '\n' || c == '\r'))
                {
                    string t = sb.ToString().Trim();
                    if (t.Length > 0) list.Add(t);
                    sb.Length = 0;
                    continue;
                }
                sb.Append(c);
            }
            string last = sb.ToString().Trim();
            if (last.Length > 0) list.Add(last);

            // #135 原来「>8 条当脏数据整串塞回」把 call 这种 12 条义项的正常词也打回一行。
            // 现在只拦明显是脏数据的：条数极多（整段文章）或总长极长。
            if (list.Count > MAX_PHRASE_ITEMS || text.Length > MAX_PHRASE_CHARS)
                return new string[] { text.Trim() };
            return list.ToArray();
        }

        /// <summary>
        /// #131 词组块的显示行：英文义项与它的中文翻译**逐条配对**（英-中-英-中），
        /// 以前是「英文一个 Label、中文一个 Label」，先画完全部英文再画全部中文，读起来要来回对位。
        /// 两边条数一致才配对；不一致时退回「英文全列 + 中文全列」。只有一条义项时中文不缩进，保持旧观感。
        /// </summary>
        private static List<KeyValuePair<string, bool>> PhraseRows(string phrase, string phraseCN)
        {
            var rows = new List<KeyValuePair<string, bool>>();   // Value=true 表示中文行
            var en = SplitItems(phrase);
            if (en.Length == 0) return rows;
            var cn = SplitItems(phraseCN);
            bool pair = cn.Length == en.Length;
            string cnPad = en.Length > 1 ? "   " : "";

            for (int i = 0; i < en.Length; i++)
                rows.Add(new KeyValuePair<string, bool>((i == 0 ? "◆ " : "   ") + en[i], HasCjk(en[i])));

            if (pair)
            {
                // 每条英文后面紧跟它的中文（插入到对应位置）
                for (int i = 0; i < cn.Length; i++)
                {
                    if (cn[i].Length == 0) continue;
                    rows.Insert(i * 2 + 1, new KeyValuePair<string, bool>(cnPad + cn[i], true));
                }
            }
            else
            {
                for (int i = 0; i < cn.Length; i++)
                    rows.Add(new KeyValuePair<string, bool>(cnPad + cn[i], true));
            }
            return rows;
        }

        /// <summary>#131 词组块总高：逐行量高 + 行间 2px（末尾不留空）</summary>
        private static int MeasurePhraseRows(List<KeyValuePair<string, bool>> rows, int width)
        {
            if (rows == null || rows.Count == 0) return 0;
            int h = 0;
            foreach (var row in rows)
                h += MeasureH(row.Key, row.Value ? FONT_EXCN : FONT_EX, width) + 2;
            return h - 2;
        }

        /// <summary>
        /// #135 词组块超过可用高时，尾部折叠成「…（还有 N 条没显示）」——
        /// 义项多的词（call 有 12 条）逐条展开后可能比窗口还高，宁可截断也不能让标签画到窗口外面。
        /// </summary>
        private static List<KeyValuePair<string, bool>> ClampPhraseRows(
            List<KeyValuePair<string, bool>> rows, int width, int maxH)
        {
            if (rows == null || rows.Count == 0) return rows;
            if (MeasurePhraseRows(rows, width) <= maxH) return rows;

            int hintH = MeasureH("   …（还有 99 条没显示）", FONT_EXCN, width) + 2;
            var keep = new List<KeyValuePair<string, bool>>();
            int used = 0, i = 0;
            for (; i < rows.Count; i++)
            {
                int h = MeasureH(rows[i].Key, rows[i].Value ? FONT_EXCN : FONT_EX, width) + 2;
                if (used + h + hintH > maxH) break;
                keep.Add(rows[i]);
                used += h;
            }
            if (i < rows.Count)
                keep.Add(new KeyValuePair<string, bool>("   …（还有 " + (rows.Count - i) + " 条没显示）", true));
            return keep;
        }

        /// <summary>当前屏幕工作区（非 DPI-aware 下与所有测量同处一个逻辑像素坐标系，125%/150% 比例自洽）</summary>
        private static Rectangle ScreenArea() => Screen.PrimaryScreen.WorkingArea;

        /// <summary>阅读/短文/完形弹窗统一窗口高度上界 = 屏幕工作区 75%</summary>
        private static int CapH() => (int)(ScreenArea().Height * MAX_SCREEN_RATIO_READING);

        /// <summary>
        /// 同步获取 RichTextBox 的真实内容高度（需句柄已创建）。
        /// ContentsResized 是异步事件（仅在句柄创建后触发），交互期内容变化时用它同步取高更可靠。
        /// </summary>
        private static int RealRtbHeight(RichTextBox rtb)
        {
            int n = rtb.TextLength;
            if (n == 0) return 0;
            Point p = rtb.GetPositionFromCharIndex(n - 1);
            return p.Y + rtb.Font.Height + 2;
        }

        /// <summary>
        /// 禁用空格/回车触发弹窗按钮（2026-10-07，GitHub issue #1）。
        /// WinForms 的 Button 获得焦点后，空格/回车都会触发 Click；而弹窗显示时
        /// 第一个按钮会自动获得焦点。惊喜复习弹窗是用户打字时突然弹出的，
        /// 误按空格会被判定为选择了第一个选项并写入 SM2 评分。
        /// KeyPreview 让窗体先接到按键，SuppressKeyPress 阻止其下发给焦点按钮。
        /// 答题仍可用 ALT+1~4 全局热键或鼠标点击。
        /// </summary>
        internal static void SuppressSpaceEnterKeys(Form form)
        {
            form.KeyPreview = true;
            form.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
            };
        }

        public static void ShowWordPopup(string data,
            string[] buttonLabels, Action<int> callback, int timeoutMs = TIMEOUT_WORD)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            // BeginInvoke 异步排队，不阻塞当前线程（避免启动时短暂未响应）
            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                string[] fields = data.Split(new[] { "‖" }, StringSplitOptions.None);
                string word      = fields.Length > 0 ? fields[0].Trim() : "";
                string phoneme   = fields.Length > 1 ? fields[1].Trim() : "";
                string posTran   = fields.Length > 2 ? fields[2].Trim() : "";
                string sentence  = fields.Length > 3 ? fields[3].Trim() : "";
                string sentCN    = fields.Length > 4 ? fields[4].Trim() : "";
                string phrase    = fields.Length > 5 ? fields[5].Trim() : "";
                string phraseCN  = fields.Length > 6 ? fields[6].Trim() : "";
                string status    = fields.Length > 8 ? fields[8].Trim() : "";

                int formW = 540, pad = 20;
                int cw = formW - pad * 2;   // 内容宽度
                int ciw = cw - 8;            // 缩进宽度

                // === 1) 用 MeasureText 预计算每块的像素高度 ===
                string wordLine = word;
                if (!string.IsNullOrEmpty(phoneme)) wordLine += "  " + phoneme;
                int hWord   = MeasureH(wordLine, FONT_WORD, cw);
                int hPos    = MeasureH(posTran, FONT_POS, cw);
                int hSent   = string.IsNullOrEmpty(sentence) ? 0 : MeasureH("「" + sentence + "」", FONT_EX, ciw);
                int hSentCN = string.IsNullOrEmpty(sentCN) ? 0 : MeasureH(sentCN, FONT_EXCN, ciw);
                var phrRows = PhraseRows(phrase, phraseCN);   // #131 英-中-英-中 逐条配对
                int hPhr    = MeasurePhraseRows(phrRows, ciw);
                int hStat   = string.IsNullOrEmpty(status) ? 0 : MeasureH(status, FONT_STAT, cw);

                // 段间固定间距（10px），只在两块都非空时计入
                const int GAP = 10;
                bool hasPos   = !string.IsNullOrEmpty(posTran);
                bool hasSent  = !string.IsNullOrEmpty(sentence);
                bool hasPhr   = !string.IsNullOrEmpty(phrase);
                bool hasStat  = !string.IsNullOrEmpty(status);
                bool hasSentCN = !string.IsNullOrEmpty(sentCN);

                // #135 义项多的词（call 有 12 条）逐条展开后可能高过窗口，按可用高折叠尾部
                int capH85 = (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85);
                if (hasPhr)
                {
                    int othersH = 14 + hWord
                        + (hasPos ? GAP + hPos : 0)
                        + (hasSent ? GAP + hSent + 2 + (hasSentCN ? hSentCN : 0) : 0)
                        + (hasStat ? GAP + hStat : 0)
                        + 8;
                    int budget = capH85 - 64 - othersH - GAP;   // 64 = 按钮区 44 + 底部留白 20
                    if (budget < 60) budget = 60;
                    if (hPhr > budget)
                    {
                        phrRows = ClampPhraseRows(phrRows, ciw, budget);
                        hPhr = MeasurePhraseRows(phrRows, ciw);
                    }
                }

                int contentH = 14 + hWord
                    + (hasPos ? GAP + hPos : 0)
                    + (hasSent ? GAP + hSent + 2 + (hasSentCN ? hSentCN : 0) : 0)
                    + (hasPhr ? GAP + hPhr : 0)
                    + (hasStat ? GAP + hStat : 0)
                    + 8;

                int btnH = 44;
                int formH = contentH + btnH + 20;
                formH = Math.Min(formH, (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85));
                formH = Math.Max(formH, 200);

                var form = new PopupForm(formW, formH, "ToastFish");

                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                // === 逐段放置，每段结束后加固定间距 ===
                int y = 14;
                int GAP_SECTION = 10;  // 段间间距

                // 单词 + 音标
                var wlbl = NewFixedLabel(wordLine, Color.White, FONT_WORD, pad, y, cw, hWord);
                form.Controls.Add(wlbl);
                y += hWord;
                if (hPos > 0 || hSent > 0 || hPhr > 0 || hStat > 0) y += GAP_SECTION;

                // 词性 + 释义
                if (!string.IsNullOrEmpty(posTran))
                {
                    var plbl = NewFixedLabel(posTran, Color.FromArgb(130, 210, 255), FONT_POS, pad, y, cw, hPos);
                    form.Controls.Add(plbl);
                    y += hPos;
                    if (hSent > 0 || hPhr > 0 || hStat > 0) y += GAP_SECTION;
                }

                // 例句（含翻译）
                if (!string.IsNullOrEmpty(sentence))
                {
                    int x1 = pad + 8, w1 = ciw;
                    var slbl = NewFixedLabel("「" + sentence + "」", Color.FromArgb(180, 180, 180), FONT_EX, x1, y, w1, MeasureH("「" + sentence + "」", FONT_EX, w1));
                    form.Controls.Add(slbl);
                    y += slbl.Height + 2;

                    if (!string.IsNullOrEmpty(sentCN))
                    {
                        var sclbl = NewFixedLabel(sentCN, Color.FromArgb(140, 140, 140), FONT_EXCN, x1, y, w1, hSentCN);
                        form.Controls.Add(sclbl);
                        y += hSentCN;
                    }
                    if (hPhr > 0 || hStat > 0) y += GAP_SECTION;
                }

                // 词组（含翻译）
                if (!string.IsNullOrEmpty(phrase))
                {
                    int x1 = pad + 8, w1 = ciw;
                    for (int ri = 0; ri < phrRows.Count; ri++)
                    {
                        var row = phrRows[ri];
                        int rh = MeasureH(row.Key, row.Value ? FONT_EXCN : FONT_EX, w1);
                        var rlbl = NewFixedLabel(row.Key,
                            row.Value ? Color.FromArgb(140, 140, 140) : Color.FromArgb(180, 180, 180),
                            row.Value ? FONT_EXCN : FONT_EX, x1, y, w1, rh);
                        form.Controls.Add(rlbl);
                        y += rh + (ri == phrRows.Count - 1 ? 0 : 2);
                    }
                    if (hStat > 0) y += GAP_SECTION;
                }

                // SM2 状态
                if (!string.IsNullOrEmpty(status))
                {
                    var stlbl = NewFixedLabel(status, Color.FromArgb(255, 200, 60), FONT_STAT, pad, y, cw, hStat);
                    form.Controls.Add(stlbl);
                }

                // === 4) 按钮 ===
                int btnY = form.ClientSize.Height - btnH - 14;
                int totalBw = buttonLabels.Length * 110 + (buttonLabels.Length - 1) * 10;
                int startX = (form.ClientSize.Width - totalBw) / 2;
                for (int i = 0; i < buttonLabels.Length; i++)
                {
                    int idx = i;
                    var btn = new Button
                    {
                        Text = buttonLabels[i],
                        Location = new Point(startX + i * 120, btnY),
                        Size = new Size(110, btnH),
                        BackColor = Color.FromArgb(51, 51, 51),
                        ForeColor = Color.White,
                        FlatStyle = FlatStyle.Flat,
                        Font = FONT_BTN,
                        TabStop = false,   // 不参与焦点，避免空格/回车误触（issue #1）
                        Tag = idx
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                    btn.Click += (s, e) => { MarkAnswered(form); form.Close(); callback(idx); };
                    form.Controls.Add(btn);
                }

                var timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                timer.Tick += (s, e) =>
                {
                    // 超时不再关闭弹窗（旧行为：关闭后本轮永久卡死，Alt+Q 也没有任何反应）。
                    // 改为隐藏并保留 _current，用户按 Alt+Q / Alt+H 可重新显示、继续本轮进度。
                    timer.Stop();
                    form.Hide();
                    _isHidden = true;
                };
                timer.Start();
                form.Tag = new PopupState { Timer = timer, TotalMs = timeoutMs, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                form.FormClosed += (s, e) =>
                {
                    timer.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    form.Dispose();
                };

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
            }));
        }

        private static Label NewFixedLabel(string text, Color color, Font font, int x, int y, int w, int h)
        {
            return new Label
            {
                Text = text,
                ForeColor = color,
                Font = font,
                Location = new Point(x, y),
                Size = new Size(w, h),
                AutoSize = false
            };
        }

        /// <summary>
        /// 答错预览弹窗 —— 与 ShowWordPopup 布局相同但无互动按钮，3 秒自动消失
        /// 用于惊喜复习答错后展示正确答案
        /// </summary>
        public static void ShowWordPreviewPopup(string data, int timeoutMs = TIMEOUT_PREVIEW)
        {
            ShowWordPreviewCore(data, timeoutMs, false, "✗ 回答错误");
        }

        /// <summary>
        /// #136 两段式记忆：第一段按了「记住 / 牢记」直接过关时，在**下一张单词弹窗上方**浮 3 秒的
        /// 「单词 + 音标 + 释义」预览。与 ShowWordPreviewPopup 的区别：
        /// 不接管 _current、不关掉正在等按键的单词弹窗，只作为一个浮层挂在它上方（PlaceOverlay）。
        /// </summary>
        public static void ShowWordPreviewAbove(string data, int timeoutMs = TIMEOUT_PREVIEW)
        {
            ShowWordPreviewCore(data, timeoutMs, true, "", null);
        }

        /// <summary>#139：宿主单词窗已经关掉了（本轮最后一张卡），按记下来的矩形贴上去。</summary>
        internal static void ShowWordPreviewAbove(string data, int timeoutMs, Rectangle anchor)
        {
            ShowWordPreviewCore(data, timeoutMs, true, "", anchor == Rectangle.Empty ? (Rectangle?)null : anchor);
        }

        /// <summary>#139：取还活着的弹窗矩形（3/4 按下前调用），供收尾时给预览浮层定位。</summary>
        internal static Rectangle CaptureCurrentPopupBounds()
        {
            var c = _current;
            if (c == null || c.IsDisposed) return Rectangle.Empty;
            try { return c.Bounds; } catch { return Rectangle.Empty; }
        }

        private static void ShowWordPreviewCore(string data, int timeoutMs, bool aboveCurrent, string footerHint, Rectangle? anchor = null)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) return;

            dispatcher.BeginInvoke(new Action(() =>
            {
                if (!aboveCurrent)
                {
                    // 不关闭当前弹窗（惊喜复习弹窗本身就是当前弹窗，由 ProcessAnswer 在回调中关闭）
                    // 但如果已有预览弹窗，先关掉旧的
                    CloseMessageOverlays();
                    _current?.Close();
                    _current?.Dispose();
                }

                string[] fields = data.Split(new[] { "‖" }, StringSplitOptions.None);
                string word      = fields.Length > 0 ? fields[0].Trim() : "";
                string phoneme   = fields.Length > 1 ? fields[1].Trim() : "";
                string posTran   = fields.Length > 2 ? fields[2].Trim() : "";
                string sentence  = fields.Length > 3 ? fields[3].Trim() : "";
                string sentCN    = fields.Length > 4 ? fields[4].Trim() : "";
                string phrase    = fields.Length > 5 ? fields[5].Trim() : "";
                string phraseCN  = fields.Length > 6 ? fields[6].Trim() : "";
                string status    = fields.Length > 8 ? fields[8].Trim() : "";

                int formW = 540, pad = 20;
                int cw = formW - pad * 2;
                int ciw = cw - 8;

                // === 预计算每块高度 ===
                string wordLine = word;
                if (!string.IsNullOrEmpty(phoneme)) wordLine += "  " + phoneme;
                int hWord   = MeasureH(wordLine, FONT_WORD, cw);
                int hPos    = MeasureH(posTran, FONT_POS, cw);
                int hSent   = string.IsNullOrEmpty(sentence) ? 0 : MeasureH("「" + sentence + "」", FONT_EX, ciw);
                int hSentCN = string.IsNullOrEmpty(sentCN) ? 0 : MeasureH(sentCN, FONT_EXCN, ciw);
                var phrRows = PhraseRows(phrase, phraseCN);   // #131 英-中-英-中 逐条配对
                int hPhr    = MeasurePhraseRows(phrRows, ciw);
                int hStat   = string.IsNullOrEmpty(status) ? 0 : MeasureH(status, FONT_STAT, cw);

                const int GAP = 10;
                bool hasPos   = !string.IsNullOrEmpty(posTran);
                bool hasSent  = !string.IsNullOrEmpty(sentence);
                bool hasPhr   = !string.IsNullOrEmpty(phrase);
                bool hasStat  = !string.IsNullOrEmpty(status);
                bool hasSentCN = !string.IsNullOrEmpty(sentCN);

                // #135 义项多的词（call 有 12 条）逐条展开后可能高过窗口，按可用高折叠尾部
                int capH85 = (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85);
                if (hasPhr)
                {
                    int othersH = 14 + hWord
                        + (hasPos ? GAP + hPos : 0)
                        + (hasSent ? GAP + hSent + 2 + (hasSentCN ? hSentCN : 0) : 0)
                        + (hasStat ? GAP + hStat : 0)
                        + 8;
                    int budget = capH85 - 64 - othersH - GAP;   // 64 = 按钮区 44 + 底部留白 20
                    if (budget < 60) budget = 60;
                    if (hPhr > budget)
                    {
                        phrRows = ClampPhraseRows(phrRows, ciw, budget);
                        hPhr = MeasurePhraseRows(phrRows, ciw);
                    }
                }

                int contentH = 14 + hWord
                    + (hasPos ? GAP + hPos : 0)
                    + (hasSent ? GAP + hSent + 2 + (hasSentCN ? hSentCN : 0) : 0)
                    + (hasPhr ? GAP + hPhr : 0)
                    + (hasStat ? GAP + hStat : 0)
                    + 8;

                // 无按钮区域，底部仅加提示行（惊喜复习预览是「✗ 回答错误」，两段式预览没有）
                int hintH = string.IsNullOrEmpty(footerHint) ? 0 : 24;
                int formH = contentH + hintH + 20;
                formH = Math.Min(formH, (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85));
                formH = Math.Max(formH, 140);

                var form = new PopupForm(formW, formH, "ToastFish");
                form.Zoomable = false;   // 浮层不自己放大，只跟着宿主挪（#136 修订三）

                var wa = Screen.PrimaryScreen.WorkingArea;
                if (aboveCurrent) PlaceOverlay(form, wa, null, anchor);   // #136 挂到当前单词弹窗正上方（#139 宿主不在时按锚点矩形）
                else form.PlaceBottomRight(wa);

                // === 逐段放置 ===
                int y = 14;
                const int GAP_SECTION = 10;

                // 单词 + 音标
                var wlbl = NewFixedLabel(wordLine, Color.White, FONT_WORD, pad, y, cw, hWord);
                form.Controls.Add(wlbl);
                y += hWord;
                if (hPos > 0 || hSent > 0 || hPhr > 0 || hStat > 0) y += GAP_SECTION;

                // 词性 + 释义
                if (!string.IsNullOrEmpty(posTran))
                {
                    var plbl = NewFixedLabel(posTran, Color.FromArgb(130, 210, 255), FONT_POS, pad, y, cw, hPos);
                    form.Controls.Add(plbl);
                    y += hPos;
                    if (hSent > 0 || hPhr > 0 || hStat > 0) y += GAP_SECTION;
                }

                // 例句
                if (!string.IsNullOrEmpty(sentence))
                {
                    int x1 = pad + 8, w1 = ciw;
                    var slbl = NewFixedLabel("「" + sentence + "」", Color.FromArgb(180, 180, 180), FONT_EX, x1, y, w1, MeasureH("「" + sentence + "」", FONT_EX, w1));
                    form.Controls.Add(slbl);
                    y += slbl.Height + 2;

                    if (!string.IsNullOrEmpty(sentCN))
                    {
                        var sclbl = NewFixedLabel(sentCN, Color.FromArgb(140, 140, 140), FONT_EXCN, x1, y, w1, hSentCN);
                        form.Controls.Add(sclbl);
                        y += hSentCN;
                    }
                    if (hPhr > 0 || hStat > 0) y += GAP_SECTION;
                }

                // 词组
                if (!string.IsNullOrEmpty(phrase))
                {
                    int x1 = pad + 8, w1 = ciw;
                    for (int ri = 0; ri < phrRows.Count; ri++)
                    {
                        var row = phrRows[ri];
                        int rh = MeasureH(row.Key, row.Value ? FONT_EXCN : FONT_EX, w1);
                        var rlbl = NewFixedLabel(row.Key,
                            row.Value ? Color.FromArgb(140, 140, 140) : Color.FromArgb(180, 180, 180),
                            row.Value ? FONT_EXCN : FONT_EX, x1, y, w1, rh);
                        form.Controls.Add(rlbl);
                        y += rh + (ri == phrRows.Count - 1 ? 0 : 2);
                    }
                    if (hStat > 0) y += GAP_SECTION;
                }

                // SM2 状态
                if (!string.IsNullOrEmpty(status))
                {
                    var stlbl = NewFixedLabel(status, Color.FromArgb(255, 200, 60), FONT_STAT, pad, y, cw, hStat);
                    form.Controls.Add(stlbl);
                }

                // === 底部答错提示 ===
                if (!string.IsNullOrEmpty(footerHint))
                {
                    int hintY = form.ClientSize.Height - hintH - 10;
                    var hintLbl = NewFixedLabel(footerHint, Color.FromArgb(255, 100, 100), FONT_BTN, pad, hintY, cw, hintH);
                    form.Controls.Add(hintLbl);
                }

                // 3 秒自动关闭
                var timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                timer.Tick += (s, e) => { timer.Stop(); form.Close(); };
                timer.Start();

                form.FormClosed += (s, e) =>
                {
                    timer.Dispose();
                    if (!aboveCurrent && _current == form) _current = null;
                    if (aboveCurrent)
                    {
                        _overlayForms.Remove(form);   // #136 浮层不接管 _current
                        _previewForms.Remove(form);   // #139
                    }
                    else
                    {
                        // #155：浮层关闭不能清掉宿主单词窗的隐藏标志（否则 Alt+Q 的 ResumeCurrentPopup 失效）
                        _isHidden = false;
                    }
                    form.Dispose();
                };

                if (aboveCurrent)
                {
                    // 只是浮层：挂进 _overlayForms；#139 起登记进 _previewForms，下一个弹窗的 CloseMessageOverlays 不再收它
                    _overlayForms.Add(form);
                    _previewForms.Add(form);
                    form.Show();
                }
                else
                {
                    _isHidden = false;
                    _current = form;
                    form.Show();
                }
            }));
        }

        /// <summary>
        /// 非阻塞显示交互式弹窗（纯文本版 — 向后兼容）
        /// </summary>
        public static void ShowWithButtonsAsync(string title, string message,
            string[] buttonLabels, Action<int> callback, int timeoutMs = TIMEOUT_DIALOG)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                // 清理和创建窗口逻辑同上，用 Async 路径不再详述
                // 此方法已废弃，保留仅为兼容
                callback(-1);
            }));
        }

        // #140：连按 Alt+Q 时同一条提示会一层层叠在弹窗上方，这里做个 1.5 秒去重
        private static string _lastMsgText;
        private static DateTime _lastMsgAt = DateTime.MinValue;
        private static readonly object _msgLock = new object();

        public static void ShowMessage(string title, string message, int autoDismissMs = TIMEOUT_MSG)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) return;

            lock (_msgLock)
            {
                if (message == _lastMsgText && (DateTime.Now - _lastMsgAt).TotalMilliseconds < 1500) return;
                _lastMsgText = message;
                _lastMsgAt = DateTime.Now;
            }

            dispatcher.BeginInvoke(new Action(() =>
            {
                // #94（3.4.1）：正在等用户按键的单词/测验弹窗不能被提示消息顶掉。
                // 旧行为是无条件 Close + Dispose，等待热键的线程从此永远等不到回调，
                // 整轮复习卡死（IsLearningActive 永远是 true），ALT+Q / ALT+H 全部失效、只能重启软件。
                // 现在改成叠在上方的一层浮层，并且不接管 _current，原弹窗继续等按键。
                bool overlay = IsLiveInteractiveUnanswered();
                if (!overlay)
                {
                    CloseMessageOverlays();
                    _current?.Close();
                    _current?.Dispose();
                }

                var form = new PopupForm(420, 160, title, font: new Font("Microsoft YaHei UI", 12), margin: 16);

                // 定位：普通提示在右下角；浮层提示吊在答题弹窗上方（绝不压住题目/选项）
                var wa = Screen.PrimaryScreen.WorkingArea;
                if (overlay)
                {
                    PlaceOverlay(form, wa);
                }
                else
                {
                    form.PlaceBottomRight(wa);
                }

                var titleLabel = new Label
                {
                    Text = title,
                    ForeColor = Color.FromArgb(136, 136, 136),
                    Font = new Font("Microsoft YaHei UI", 9),
                    Location = new Point(16, 12),
                    AutoSize = true
                };
                form.Controls.Add(titleLabel);

                var bodyLabel = new Label
                {
                    Text = message,
                    ForeColor = Color.White,
                    Font = new Font("Microsoft YaHei UI", 13),
                    Location = new Point(16, 32),
                    MaximumSize = new Size(380, 0),
                    AutoSize = true
                };
                form.Controls.Add(bodyLabel);

                var timer = new System.Windows.Forms.Timer { Interval = autoDismissMs };
                timer.Tick += (s, e) => { timer.Stop(); form.Close(); };
                timer.Start();
                form.Tag = new PopupState { Timer = timer, TotalMs = autoDismissMs, StartedAt = DateTime.Now, PausedRemainingMs = -1 };

                form.FormClosed += (s, e) =>
                {
                    // 浮层不接管 _current，关掉它不能影响正在等按键的弹窗状态
                    if (_current == form) { _current = null; _isHidden = false; }
                    _overlayForms.Remove(form);
                    form.Dispose();
                    timer.Dispose();
                };

                if (!overlay)
                {
                    _isHidden = false;
                    _current = form;
                }
                else
                {
                    _overlayForms.Add(form);
                }
                form.Show();
            }));
        }

        // ── #104（3.4.3）：下载进度浮层 ──
        /// <summary>
        /// 下载新版本时显示的进度浮层。它**不接管 _current、也不关闭任何弹窗**，只作为 overlay 存在：
        /// 学习轮次进行中手动点「检查更新」也不会打断正在答题的弹窗。
        /// Report / Close 可以从后台线程调用（内部切回 UI 线程）。
        /// </summary>
        public sealed class ProgressPopup
        {
            private readonly Form _form;
            private readonly Label _label;
            private readonly ProgressBar _bar;
            private volatile bool _closed;

            internal ProgressPopup(Form form, Label label, ProgressBar bar)
            {
                _form = form;
                _label = label;
                _bar = bar;
            }

            /// <summary>更新进度；percent &lt; 0 表示总长度未知（进度条走跑马灯）</summary>
            public void Report(int percent, string text)
            {
                if (_closed || _form == null) return;
                var dispatcher = Model.PushControl.PushWords.UIDispatcher;
                if (dispatcher == null) return;
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || _form.IsDisposed) return;
                    try
                    {
                        if (percent < 0)
                        {
                            if (_bar.Style != ProgressBarStyle.Marquee) _bar.Style = ProgressBarStyle.Marquee;
                        }
                        else
                        {
                            if (_bar.Style != ProgressBarStyle.Continuous) _bar.Style = ProgressBarStyle.Continuous;
                            int v = percent > 100 ? 100 : percent;
                            _bar.Value = v < 0 ? 0 : v;
                        }
                        _label.Text = text ?? "";
                    }
                    catch { }
                }));
            }

            /// <summary>关闭浮层（幂等，可从任意线程调用）</summary>
            public void Close()
            {
                if (_closed) return;
                _closed = true;
                var dispatcher = Model.PushControl.PushWords.UIDispatcher;
                if (dispatcher == null)
                {
                    try { if (_form != null) _form.Close(); } catch { }
                    return;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_form == null) return;
                        _overlayForms.Remove(_form);
                        _form.Close();
                    }
                    catch { }
                }));
            }
        }

        /// <summary>
        /// 显示「正在下载更新」的进度浮层，返回可更新的句柄。没有 UI 线程时返回空句柄（不会崩）。
        /// </summary>
        public static ProgressPopup ShowProgressPopup(string title, string initialText)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) return new ProgressPopup(null, null, null);

            ProgressPopup result = null;
            dispatcher.Invoke(new Action(() =>
            {
                CloseMessageOverlays();   // 先收掉还在飘的提示，避免三层叠在一起
                var form = new PopupForm(460, 154, title, font: new Font("Microsoft YaHei UI", 12), margin: 16);

                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                var titleLabel = new Label
                {
                    Text = title,
                    ForeColor = Color.FromArgb(136, 136, 136),
                    Font = new Font("Microsoft YaHei UI", 9),
                    Location = new Point(16, 12),
                    AutoSize = true
                };
                form.Controls.Add(titleLabel);

                var textLabel = new Label
                {
                    Text = initialText ?? "",
                    ForeColor = Color.White,
                    Font = new Font("Microsoft YaHei UI", 11),
                    Location = new Point(16, 36),
                    MaximumSize = new Size(420, 44),
                    AutoSize = false,
                    Size = new Size(420, 44)
                };
                form.Controls.Add(textLabel);

                var bar = new ProgressBar
                {
                    Location = new Point(16, 96),
                    Size = new Size(420, 14),
                    Minimum = 0,
                    Maximum = 100,
                    Value = 0,
                    Style = ProgressBarStyle.Marquee   // 总长度未知时先走跑马灯
                };
                form.Controls.Add(bar);

                form.FormClosed += (s2, e2) =>
                {
                    _overlayForms.Remove(form);
                    form.Dispose();
                };
                _overlayForms.Add(form);   // 只当 overlay：绝不接管 _current
                form.Show();

                result = new ProgressPopup(form, textLabel, bar);
            }));

            return result != null ? result : new ProgressPopup(null, null, null);
        }

        public static Task<int> ShowWithButtons(string title, string message,
            string[] buttonLabels, int timeoutMs = TIMEOUT_DIALOG, bool vertical = false)
        {
            var tcs = new TaskCompletionSource<int>();
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) return Task.FromResult(-1);

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                // #120：全部按真实文本量高/量宽。
                // 旧版写死 440×200、正文 MaximumSize(400,60)、按钮 95×30 →
                // 3 行正文被 60px 砍掉最后一行（「标了就不必重学一遍。」只剩「标了就不」），
                // 10pt 的「标记为已会」在 95px 里放不下，被截成「标记为已」。
                const int PadX = 16;
                const int BtnH = 30;
                const int BtnGap = 10;

                var titleFont = new Font("Microsoft YaHei UI", 9);
                var bodyFont = new Font("Microsoft YaHei UI", 13);
                var btnFont = new Font("Microsoft YaHei UI", 10);

                // 1) 先量按钮：文字宽 + 左右内边距，最少 96
                var btnW = new int[buttonLabels.Length];
                int rowW = 0, maxBtnW = 0;
                for (int i = 0; i < buttonLabels.Length; i++)
                {
                    btnW[i] = Math.Max(96, TextRenderer.MeasureText(buttonLabels[i], btnFont).Width + 30);
                    rowW += btnW[i];
                    if (btnW[i] > maxBtnW) maxBtnW = btnW[i];
                }
                rowW += BtnGap * Math.Max(0, buttonLabels.Length - 1);

                // 2) 窗体宽度：默认 440，按钮排不下就加宽（竖排时只需容下最宽的那个按钮）
                int formW = vertical
                    ? Math.Max(460, maxBtnW + PadX * 2)
                    : Math.Max(440, rowW + PadX * 2);
                int contentW = formW - PadX * 2;

                // 3) 再量正文高度（AutoSize=false + 显式尺寸，才能真正把整段画出来）
                int titleH = TextRenderer.MeasureText(title, titleFont, new Size(contentW, 9999),
                    TextFormatFlags.WordBreak).Height;
                int bodyH = TextRenderer.MeasureText(message, bodyFont, new Size(contentW, 9999),
                    TextFormatFlags.WordBreak).Height + 4;   // 4px 余量：Label 与 MeasureText 的行高取整不同

                int titleTop = 10;
                int bodyTop = titleTop + titleH + 6;
                int btnY = bodyTop + bodyH + 18;
                // #144：竖排选题（Alt+R 短文练习）——一行一个按钮、占满内容宽度，
                // 比横排 5 个窄按钮好点，也不会被 96px 最小宽截断标签。
                int btnHeight = vertical ? 40 : BtnH;
                int btnVGap = vertical ? 8 : BtnGap;
                int formH = vertical
                    ? btnY + buttonLabels.Length * (btnHeight + btnVGap) - btnVGap + 16
                    : btnY + BtnH + 16;

                var form = new PopupForm(formW, formH, title, font: bodyFont, margin: 16);

                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                var titleLabel = new Label
                {
                    Text = title,
                    ForeColor = Color.FromArgb(136, 136, 136),
                    Font = titleFont,
                    Location = new Point(PadX, titleTop),
                    Size = new Size(contentW, titleH),
                    AutoSize = false
                };
                form.Controls.Add(titleLabel);

                var bodyLabel = new Label
                {
                    Text = message,
                    ForeColor = Color.White,
                    Font = bodyFont,
                    Location = new Point(PadX, bodyTop),
                    Size = new Size(contentW, bodyH),
                    AutoSize = false
                };
                form.Controls.Add(bodyLabel);

                // Buttons（右对齐；宽度按文字量，绝不截断）
                int btnX = formW - PadX - rowW;
                for (int i = 0; i < buttonLabels.Length; i++)
                {
                    int idx = i;
                    var btn = new Button
                    {
                        Text = buttonLabels[i],
                        Location = new Point(vertical ? PadX : btnX, vertical ? btnY + i * (btnHeight + btnVGap) : btnY),
                        Size = new Size(vertical ? contentW : btnW[i], btnHeight),
                        BackColor = Color.FromArgb(51, 51, 51),
                        ForeColor = Color.White,
                        FlatStyle = FlatStyle.Flat,
                        Font = btnFont,
                        Tag = idx
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                    btn.Click += (s, e) =>
                    {
                        tcs.TrySetResult((int)((Button)s).Tag);
                        form.Close();
                    };
                    form.Controls.Add(btn);
                    btnX += btnW[i] + BtnGap;
                }

                // #119：timeoutMs <= 0 = 永久停留，只等用户点按钮（或按 ESC 关）。
                // 跨词书进度询问必须走这条：60 秒后自动消失，用户会说「弹窗自己没了」。
                System.Windows.Forms.Timer timer = null;
                if (timeoutMs > 0)
                {
                    timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                    timer.Tick += (s, e) => { timer.Stop(); tcs.TrySetResult(-1); form.Close(); };
                    timer.Start();
                }
                // #119：Interactive=true —— 这张弹窗在等用户做选择，普通提示消息不得把它关掉
                // （旧版为 false，切词库后紧跟的「当前词库：…」提示会把它顶掉，看起来像自己消失）。
                form.Tag = new PopupState { Timer = timer, TotalMs = timeoutMs > 0 ? timeoutMs : 0, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                // 快捷键：复用全局热键 ALT+1/2/3/4 → 按钮 0/1/2/3（2026-09-01 新增）
                IDisposable hotkeySub = null;
                try
                {
                    hotkeySub = Model.PushControl.PushWords.HotKeytObservable.Subscribe(key =>
                    {
                        int sel = -1;
                        if (key == "1") sel = 0;
                        else if (key == "2") sel = 1;
                        else if (key == "3") sel = 2;
                        else if (key == "4") sel = 3;
                        if (sel >= 0 && sel < buttonLabels.Length)
                        {
                            tcs.TrySetResult(sel);
                            form.Close();
                        }
                    });
                }
                catch { }

                // #119：无论被谁关掉（点按钮 / ESC / 被后一个弹窗顶掉），都要让等待方拿到结果，
                // 否则 await ShowWithButtons 会永远挂起 —— 无超时路径下尤其明显。
                form.FormClosed += (s, e) =>
                {
                    hotkeySub?.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    tcs.TrySetResult(-1);
                    form.Dispose();
                    if (timer != null) timer.Dispose();
                };

                _isHidden = false;
                _current = form;
                form.Show();
            }));
            return tcs.Task;
        }

        /// <summary>
        /// 复盘测验弹窗 —— 标题 + 题目 + 选项按钮（3 或 4 个）
        /// 点击按钮时回调 callback(idx)，超时返回 -1
        /// </summary>
        public static void ShowQuizPopup(string title, string question,
            string[] choices, Action<int> callback, int timeoutMs = TIMEOUT_QUIZ)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                int formW = 500, padX = 20, padTop = 14;
                int cw = formW - padX * 2;

                // 预计算题目文本高度
                int hTitle = string.IsNullOrEmpty(title) ? 0 :
                    TextRenderer.MeasureText(title, FONT_BTN,
                        new Size(cw, 9999),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                int hQuestion = string.IsNullOrEmpty(question) ? 0 :
                    TextRenderer.MeasureText(question, FONT_POS,
                        new Size(cw, 9999),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;

                // 按钮区域：高度按文字实测自适应（长释义/长选项自动换行完整显示），最小 42px
                // 文字可用宽 = 按钮宽 - 24（左 Padding 12 + 右缓冲 12）
                int btnGap = 8;
                int btnW = cw;
                int[] btnHs = new int[choices.Length];
                int btnAreaH = (choices.Length - 1) * btnGap;
                for (int i = 0; i < choices.Length; i++)
                {
                    int th = string.IsNullOrEmpty(choices[i]) ? 0 :
                        TextRenderer.MeasureText(choices[i], FONT_BTN,
                            new Size(btnW - 24, 9999),
                            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                    btnHs[i] = Math.Max(42, th + 14);
                    btnAreaH += btnHs[i];
                }

                int contentH = padTop
                    + (hTitle > 0 ? hTitle + 6 : 0)
                    + (hQuestion > 0 ? hQuestion + 14 : 0)
                    + btnAreaH
                    + 20;

                int formH = contentH;
                bool needsScroll = contentH > (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85);
                formH = Math.Min(formH, (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85));
                formH = Math.Max(formH, 180);

                var form = new PopupForm(formW, formH, "ToastFish");

                // 内容超出屏高时启用滚动，选项不会被截断
                if (needsScroll)
                {
                    form.AutoScroll = true;
                    form.AutoScrollMinSize = new Size(formW - SystemInformation.VerticalScrollBarWidth, contentH);
                }

                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                int y = padTop;

                // 标题
                if (!string.IsNullOrEmpty(title))
                {
                    var tlbl = NewFixedLabel(title,
                        Color.FromArgb(136, 136, 136), FONT_BTN, padX, y, cw, hTitle);
                    form.Controls.Add(tlbl);
                    y += hTitle + 6;
                }

                // 题目正文
                if (!string.IsNullOrEmpty(question))
                {
                    var qlbl = NewFixedLabel(question,
                        Color.White, FONT_POS, padX, y, cw, hQuestion);
                    form.Controls.Add(qlbl);
                    y += hQuestion + 14;
                }

                // 选项按钮（垂直堆叠，高度自适应）
                for (int i = 0; i < choices.Length; i++)
                {
                    int idx = i;
                    var btn = new Button
                    {
                        Text = choices[i],
                        Location = new Point(padX, y),
                        Size = new Size(btnW, btnHs[i]),
                        BackColor = Color.FromArgb(51, 51, 51),
                        ForeColor = Color.White,
                        FlatStyle = FlatStyle.Flat,
                        Font = FONT_BTN,
                        TextAlign = ContentAlignment.MiddleLeft,
                        Padding = new Padding(12, 0, 0, 0),
                        TabStop = false,   // 不参与焦点，避免空格/回车误触（issue #1）
                        Tag = idx
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                    btn.Click += (s, e) => { MarkAnswered(form); form.Close(); callback(idx); };
                    form.Controls.Add(btn);
                    y += btnHs[i] + btnGap;
                }

                var timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                timer.Tick += (s, e) =>
                {
                    // 超时不再关闭弹窗（旧行为：关闭后等待答案的复习线程永久卡死）。
                    // 改为隐藏并保留 _current，用户按 Alt+Q / Alt+H 可重新显示、继续答题。
                    timer.Stop();
                    form.Hide();
                    _isHidden = true;
                };
                timer.Start();
                form.Tag = new PopupState { Timer = timer, TotalMs = timeoutMs, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                form.FormClosed += (s, e) =>
                {
                    timer.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    form.Dispose();
                };

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
                form.BringToFront();   // 重新抢回置顶带顶部（其他 TopMost 窗口可能在上）
                // 关闭前一个弹窗时激活权会异步转交给其他窗口（如视频小窗），可能在 BringToFront
                // 之后才发生并把该窗口抬到上面；排队一次置顶重申，在激活转交完成后执行
                form.BeginInvoke(new Action(() => { form.TopMost = true; form.BringToFront(); }));
            }));
        }

        // ===== #153 拼写题：中文释义 + 与单词等长的下划线，用户直接键入，输满自动判定 =====
        //
        // 输入通道为什么走全局钩子而不是窗体的 KeyPress：
        // 所有弹窗都继承 NoActivateForm（ShowWithoutActivation），显示时不抢焦点，
        // 所以键盘焦点很可能还在用户原来的程序里（浏览器 / 编辑器），KeyPress 根本收不到。
        // 这里复用惊喜复习已经在跑的 InputMonitor 低层键盘钩子，只在拼写弹窗可见时接管
        // A~Z / Backspace / Esc 三类键并吞掉（否则用户会在别的窗口里打出一串乱码）。

        /// <summary>当前正在作答的拼写题（null = 没有）。</summary>
        private static SpellSession _spell;

        private sealed class SpellSession
        {
            public SpellSlots Slots;
            public string Answer;
            public Action<int> Finish;   // 0 = 拼对，1 = 拼错，-1 = 跳过 / 超时 / 被关闭
            public bool Done;
        }

        /// <summary>注册给 InputMonitor.KeyFilter 的入口：返回 true 表示这个键归拼写题所有。</summary>
        private static bool SpellKeyFilter(int vk)
        {
            var s = _spell;
            var form = _current;
            if (s == null || s.Done || form == null || form.IsDisposed || !form.Visible) return false;
            bool letter = vk >= 0x41 && vk <= 0x5A;                  // A~Z
            if (!letter && vk != 0x08 && vk != 0x1B) return false;   // 只接管字母 / Backspace / Esc
            if ((Control.ModifierKeys & (Keys.Control | Keys.Alt)) != 0) return false;  // 别抢 Ctrl+C / Alt+Tab
            try { form.BeginInvoke(new Action(() => HandleSpellKey(s, vk))); } catch { }
            return true;
        }

        private static void HandleSpellKey(SpellSession s, int vk)
        {
            if (s == null || s.Done || !ReferenceEquals(s, _spell)) return;
            var form = _current;
            if (form == null || form.IsDisposed) return;

            if (vk == 0x1B) { FinishSpell(s, form, -1); return; }        // Esc = 跳过
            if (vk == 0x08)                                              // Backspace = 退一个字母
            {
                if (s.Slots.Typed > 0) { s.Slots.Back(); s.Slots.Invalidate(); }
                return;
            }

            if (s.Slots.Typed >= s.Answer.Length) return;
            s.Slots.Type((char)('a' + (vk - 0x41)));
            s.Slots.Invalidate();
            if (s.Slots.Typed < s.Answer.Length) return;

            bool ok = string.Equals(s.Slots.InputText, s.Answer, StringComparison.OrdinalIgnoreCase);
            FinishSpell(s, form, ok ? 0 : 1);
        }

        /// <summary>收尾：先回调再关窗（#143/#151 的教训：Close() 会同步触发 FormClosed 里的兜底回调）。</summary>
        private static void FinishSpell(SpellSession s, Form form, int result)
        {
            if (s == null || s.Done) return;
            s.Done = true;
            if (ReferenceEquals(_spell, s)) _spell = null;
            Model.PushControl.InputMonitor.KeyFilter = null;
            try { if (s.Finish != null) s.Finish(result); } catch { }
            try { if (form != null && !form.IsDisposed) form.Close(); } catch { }
        }

        /// <summary>
        /// #153 拼写题弹窗：上方中文释义，下方与单词等长的下划线；用户直接键入字母，填满即判定。
        /// callback(0)=拼对，callback(1)=拼错，callback(-1)=跳过（Esc / 跳过按钮）/ 超时 / 被关闭。
        /// </summary>
        public static void ShowSpellPopup(string title, string meaning, string answer,
            Action<int> callback, int timeoutMs = TIMEOUT_QUIZ)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null || string.IsNullOrEmpty(answer)) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();

                // 万一上一题还没收干净（正常不会），先把它的会话作废，避免两题抢键
                _spell = null;
                Model.PushControl.InputMonitor.KeyFilter = null;

                _current?.Close();
                _current?.Dispose();

                int formW = 500, padX = 20, padTop = 14;
                int cw = formW - padX * 2;

                int hTitle = string.IsNullOrEmpty(title) ? 0 : MeasureH(title, FONT_BTN, cw);
                string meaningLine = "释义：" + meaning;
                int hMeaning = MeasureH(meaningLine, FONT_POS, cw);
                const int slotH = 58;   // 只留一条下划线 + 字母的高度，别在释义和字母之间空一大片
                const string hint = "直接键入这个单词，输满自动判定 · Esc 跳过";
                int hHint = MeasureH(hint, FONT_STAT, cw);

                int formH = padTop
                    + (hTitle > 0 ? hTitle + 6 : 0)
                    + hMeaning + 12
                    + slotH + 10
                    + hHint + 20;

                var form = new PopupForm(formW, formH, "ToastFish");
                form.PlaceBottomRight(Screen.PrimaryScreen.WorkingArea);

                int y = padTop;
                if (hTitle > 0)
                {
                    form.Controls.Add(NewFixedLabel(title, Color.FromArgb(136, 136, 136),
                        FONT_BTN, padX, y, cw, hTitle));
                    y += hTitle + 6;
                }
                form.Controls.Add(NewFixedLabel(meaningLine, Color.White, FONT_POS, padX, y, cw, hMeaning));
                y += hMeaning + 12;

                var slots = new SpellSlots
                {
                    Answer = answer,
                    Location = new Point(padX, y),
                    Size = new Size(cw, slotH)
                };
                form.Controls.Add(slots);
                y += slotH + 10;

                form.Controls.Add(NewFixedLabel(hint, Color.FromArgb(136, 136, 136),
                    FONT_STAT, padX, y, cw - 88, hHint));

                // 兜底出口：钩子万一被安全软件拦掉，用户还能用鼠标跳过这道题
                var btnSkip = new Button
                {
                    Text = "跳过",
                    Location = new Point(formW - padX - 76, y - 2),
                    Size = new Size(76, hHint + 6),
                    BackColor = Color.FromArgb(45, 45, 45),
                    ForeColor = Color.FromArgb(170, 170, 170),
                    FlatStyle = FlatStyle.Flat,
                    Font = FONT_STAT,
                    TabStop = false
                };
                btnSkip.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 70);
                form.Controls.Add(btnSkip);

                var session = new SpellSession { Slots = slots, Answer = answer, Finish = callback };
                _spell = session;
                btnSkip.Click += (s, e) => FinishSpell(session, form, -1);

                var timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                timer.Tick += (s, e) => { timer.Stop(); FinishSpell(session, form, -1); };
                timer.Start();
                form.Tag = new PopupState { Timer = timer, TotalMs = timeoutMs, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                form.FormClosed += (s, e) =>
                {
                    timer.Dispose();
                    if (ReferenceEquals(_spell, session)) _spell = null;
                    Model.PushControl.InputMonitor.KeyFilter = null;
                    if (_current == form) _current = null;
                    _isHidden = false;
                    if (!session.Done)
                    {
                        session.Done = true;
                        try { if (session.Finish != null) session.Finish(-1); } catch { }
                    }
                    form.Dispose();
                };

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
                form.BringToFront();
                form.BeginInvoke(new Action(() => { form.TopMost = true; form.BringToFront(); }));

                // 必须放在 Show 之后：SpellKeyFilter 要求弹窗已可见才开始吞键
                Model.PushControl.InputMonitor.KeyFilter = SpellKeyFilter;
            }));
        }

        /// <summary>
        /// 切换当前弹窗的显示/隐藏状态（ALT+H 热键入口）
        /// 隐藏时暂停计时器并记录剩余时间，显示时恢复计时并刷新剩余时间
        /// </summary>

        /// <summary>给阅读 RichTextBox 挂「点击任意单词查有道词典」：悬停单词变手型，点击跳转浏览器。</summary>
        private static void AttachWordLookup(RichTextBox rtb)
        {
            rtb.MouseUp += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                var mk = rtb as MarkupRichTextBox;
                if (mk != null && mk.MarkupEnabled) return;   // 划重点模式下拖动是划线，不能弹浏览器
                // #148：拖动选中文字（复制/摘抄）时不要顺手把浏览器弹出来，只有「点一下」才查词
                if (rtb.SelectionLength > 0) return;
                string w = GetWordAtPosition(rtb, e.Location);
                if (!string.IsNullOrEmpty(w)) OpenYoudaoDict(w);
            };
            rtb.MouseMove += (s, e) =>
            {
                var mk = rtb as MarkupRichTextBox;
                if (mk != null && mk.MarkupEnabled) { rtb.Cursor = Cursors.IBeam; return; }
                string w = GetWordAtPosition(rtb, e.Location);
                rtb.Cursor = string.IsNullOrEmpty(w) ? Cursors.IBeam : Cursors.Hand;
            };
        }

        /// <summary>从 RichTextBox 的点击位置反查完整英文单词；点击处非字母返回 null。</summary>
        private static string GetWordAtPosition(RichTextBox rtb, Point location)
        {
            try
            {
                int idx = rtb.GetCharIndexFromPosition(location);
                if (idx < 0 || idx >= rtb.TextLength) return null;
                if (!char.IsLetter(rtb.Text[idx])) return null;
                int start = idx, end = idx;
                while (start > 0 && char.IsLetter(rtb.Text[start - 1])) start--;
                while (end < rtb.TextLength - 1 && char.IsLetter(rtb.Text[end + 1])) end++;
                return rtb.Text.Substring(start, end - start + 1);
            }
            catch { return null; }
        }

        /// <summary>用默认浏览器打开有道词典查词页。</summary>
        private static void OpenYoudaoDict(string word)
        {
            if (string.IsNullOrEmpty(word)) return;
            try
            {
                string url = "https://dict.youdao.com/result?word="
                    + Uri.EscapeDataString(word) + "&lang=en";
                System.Diagnostics.Process.Start(url);
            }
            catch { /* 默认浏览器不可用时静默失败，不影响阅读 */ }
        }

        /// <summary>
        /// 学后微阅读弹窗：本轮学过单词的例句串读，目标词高亮显示。
        /// items[i] = {headWord, sentence, sentenceCN}。
        /// callback(0) = 点击"开始测验"按钮；callback(-1) = 超时。
        /// </summary>
        public static void ShowReadingPopup(List<string[]> items,
            Action<int> callback, int timeoutMs = TIMEOUT_READING)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                int formW = 560, pad = 20;
                int cw = formW - pad * 2;

                var fontTitle = new Font("Microsoft YaHei UI", 11, FontStyle.Bold);
                var fontSent  = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular);
                var fontSentB = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
                var fontCN    = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);

                string title = "学后微阅读 — 在句子里认出刚学的词";
                int hTitle = MeasureH(title, fontTitle, cw);

                // 预估内容高度（RichTextBox 超出部分自动滚动，估算偏差无害）
                int estH = 0;
                foreach (var it in items)
                {
                    estH += MeasureH("① " + it[1], fontSent, cw - 24) + 2;
                    if (!string.IsNullOrEmpty(it[2]))
                        estH += MeasureH(it[2], fontCN, cw - 24);
                    estH += 12;   // 条目间距
                }

                int btnH = 44;
                // 窗口高度 = 内容自适应，上界 = 屏幕 75%（仅达到上界才允许正文区滚动条）
                int formH = PAD_TOP + hTitle + LAYOUT_GAP + estH + LAYOUT_GAP + btnH + PAD_BOTTOM;
                formH = Math.Max(MIN_FORM_H, Math.Min(formH, CapH()));

                var form = new PopupForm(formW, formH, "ToastFish");
                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                int y = 14;
                var tlbl = NewFixedLabel(title, Color.FromArgb(255, 200, 60), fontTitle, pad, y, cw, hTitle);
                form.Controls.Add(tlbl);
                y += hTitle + 10;

                // === 正文：RichTextBox 实现句内目标词高亮，超长自动滚动 ===
                var rtb = new RichTextBox
                {
                    ReadOnly = true,
                    BorderStyle = BorderStyle.None,
                    BackColor = Color.FromArgb(31, 31, 31),
                    ForeColor = Color.FromArgb(200, 200, 200),
                    Location = new Point(pad, y),
                    Size = new Size(cw, formH - y - btnH - 28),
                    ScrollBars = RichTextBoxScrollBars.None,   // 初始无滚动条，Shown 校正时才按需开启
                    TabStop = false,
                    DetectUrls = false,
                    Font = fontSent
                };
                rtb.RightMargin = cw - 28;   // 文字与右缘留白，不贴滚动条
                int contentH = 0;            // ContentsResized 报告的真实渲染高度
                rtb.ContentsResized += (s, e) => contentH = e.NewRectangle.Height;
                string[] nums = { "①", "②", "③", "④", "⑤", "⑥", "⑦", "⑧" };
                for (int i = 0; i < items.Count; i++)
                {
                    string hw = items[i][0], sent = items[i][1], cn = items[i][2];
                    string prefix = (i < nums.Length ? nums[i] : "·") + " ";

                    int hs, hl;
                    bool hit = Model.PushControl.WordFormMatcher.TryFindInSentence(hw, sent, out hs, out hl);

                    rtb.SelectionFont = fontSent;
                    rtb.SelectionColor = Color.FromArgb(200, 200, 200);
                    rtb.AppendText(prefix);
                    if (hit)
                    {
                        rtb.AppendText(sent.Substring(0, hs));
                        rtb.SelectionFont = fontSentB;
                        rtb.SelectionColor = Color.FromArgb(255, 200, 60);
                        rtb.AppendText(sent.Substring(hs, hl));
                        rtb.SelectionFont = fontSent;
                        rtb.SelectionColor = Color.FromArgb(200, 200, 200);
                        rtb.AppendText(sent.Substring(hs + hl));
                    }
                    else
                    {
                        rtb.AppendText(sent);   // 匹配不到则整句正常显示（优雅降级）
                    }
                    rtb.AppendText("\n");
                    if (!string.IsNullOrEmpty(cn))
                    {
                        rtb.SelectionFont = fontCN;
                        rtb.SelectionColor = Color.FromArgb(130, 130, 130);
                        rtb.AppendText(cn + "\n");
                    }
                    if (i < items.Count - 1) rtb.AppendText("\n");
                }
                rtb.SelectionStart = 0;
                rtb.SelectionLength = 0;
                form.Controls.Add(rtb);
                AttachWordLookup(rtb);   // 点击任意单词查有道词典（悬停变手型）

                // 高度校正已移至下方 btn 创建后的 form.Shown（ArrangeReading）中执行

                // === 按钮（宽度按文字实测，避免截断） ===
                string btnText = "读完了，开始测验 (ALT+1)";
                int btnW = TextRenderer.MeasureText(btnText, FONT_BTN).Width + 36;
                var btn = new Button
                {
                    Text = btnText,
                    Size = new Size(btnW, btnH),
                    BackColor = Color.FromArgb(51, 51, 51),
                    ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat,
                    Font = FONT_BTN
                };
                btn.Location = new Point((form.ClientSize.Width - btn.Width) / 2,
                                         form.ClientSize.Height - btnH - 14);
                btn.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                // #155：finished/finish 守卫 —— 任何关闭路径都只回调一次，且先回调再 Close()
                // （Close() 同步触发 FormClosed，那里会兜底 finish(-1)）
                bool finished = false;
                Action<int> finish = r => { if (finished) return; finished = true; callback(r); };
                btn.Click += (s, e) => { finish(0); form.Close(); };
                form.Controls.Add(btn);

                // === 按真实内容高度校正窗口 ===
                // 原实现：Show() 之前同步读 contentH → 句柄未建、ContentsResized 未触发 → 恒为 0，
                // 窗口被钳到最小高度、短内容也出现滚动条。改为在 Shown 事件（句柄已建、事件已触发）里校正。
                // 滚动条唯一出现条件 = 内容高度超过 75% 屏高上界。
                bool arranged = false;
                void ArrangeReading()
                {
                    int fixedTop = y;   // 标题已排到 y（rtb.Top）
                    int overhead = LAYOUT_GAP + btnH + PAD_BOTTOM;
                    int content = contentH > 0 ? contentH : RealRtbHeight(rtb);
                    int desired = fixedTop + content + overhead;
                    bool scroll = desired > CapH();
                    int newH = Math.Max(MIN_FORM_H, Math.Min(desired, CapH()));
                    if (newH != form.Height)
                    {
                        form.SuspendLayout();
                        form.Height = newH;
                        form.Top = wa.Bottom - form.Height - 20;
                        form.ResumeLayout();
                    }
                    rtb.ScrollBars = scroll ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.None;
                    rtb.Height = Math.Max(0, form.ClientSize.Height - fixedTop - overhead);
                    // 按钮锚定窗体底部（原定位依赖 Show 前旧 ClientSize，必须在重排后重算）
                    btn.Location = new Point((form.ClientSize.Width - btn.Width) / 2,
                                             form.ClientSize.Height - btnH - 14);
                }
                form.Shown += (s, e) => { if (!arranged) { arranged = true; ArrangeReading(); } };

                System.Windows.Forms.Timer timer = null;
                if (timeoutMs > 0)   // 0 = 无时限，阅读材料不限时
                {
                    timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                    timer.Tick += (s, e) => { timer.Stop(); finish(-1); form.Close(); };
                    timer.Start();
                }
                // #155：阅读理解等短文窗也必须标 Interactive —— 否则 ShowMessage 会把它们当普通弹窗关掉，
                // 而调用方 done.WaitOne() 永不返回、学习挂死（同 #140 教训）
                form.Tag = new PopupState { Timer = timer, TotalMs = timeoutMs, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                form.FormClosed += (s, e) =>
                {
                    timer?.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    if (!finished) finish(-1);
                    form.Dispose();
                };

                _isHidden = false;
                _current = form;
                form.Show();
                form.BringToFront();   // 重新抢回置顶带顶部（其他 TopMost 窗口可能在上）
                btn.Focus();   // 避免 RichTextBox 获得焦点显示光标
                // 排队一次置顶重申（原理见 ShowQuizPopup 处注释）
                form.BeginInvoke(new Action(() => { form.TopMost = true; form.BringToFront(); }));
            }));
        }

        /// <summary>
        /// 学后 AI 短文弹窗：AI 生成的连贯短文 + 中文翻译，文中所有学过的词高亮。
        /// essayWords 非 null 时先展示阅读前信息页（2026-07-21）。
        /// </summary>
        public static void ShowEssayPopup(string essayEN, string essayCN,
            List<string> highlightWords, List<ToastFish.Model.SqliteControl.Word> essayWords,
            List<Model.Ai.EssayQuestion> questions,
            Action<int> callback, int timeoutMs = TIMEOUT_READING,
            Action<string> answersSink = null,
            List<Model.Ai.LongSentence> longSentences = null,
            List<Model.Ai.TransItem> translations = null,
            string titleOverride = null)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                // === Phase 1：阅读前信息页（2026-07-21） ===
                if (essayWords != null && essayWords.Count > 0)
                {
                    ShowEssayInfoPage(essayEN, essayCN, highlightWords, essayWords, questions, callback, timeoutMs, answersSink,
                        longSentences, translations);
                    return;
                }

                // 无 Word 列表（回退）：直接进入 Phase 2；#155 必须把 questions 传下去，
                // 否则 Alt+R 短文练习（essayWords=null）永远没有测验
                ShowEssayContent(essayEN, essayCN, highlightWords, questions, callback, timeoutMs, answersSink,
                    longSentences, translations, titleOverride);
            }));
        }

        /// <summary>Phase 1：阅读前信息页，展示词数统计和预计时间。</summary>
        private static void ShowEssayInfoPage(string essayEN, string essayCN,
            List<string> highlightWords, List<ToastFish.Model.SqliteControl.Word> essayWords,
            List<Model.Ai.EssayQuestion> questions,
            Action<int> callback, int timeoutMs, Action<string> answersSink = null,
            List<Model.Ai.LongSentence> longSentences = null,
            List<Model.Ai.TransItem> translations = null)
        {
            // 关闭上一个弹窗（测验弹窗等）
            CloseMessageOverlays();
            _current?.Close();
            _current?.Dispose();

            // #140：回调只允许生效一次。旧版这里被别的弹窗顶掉（FormClosed）时什么都不做，
            // 学习线程的 done.WaitOne() 就永远醒不过来 —— 整轮卡死、Alt+Q 连按还会叠出新一轮。
            bool finished = false;
            Action<int> finish = r => { if (finished) return; finished = true; callback(r); };

            int formW = 480, pad = 24;
            int cw = formW - pad * 2;

            var fontTitle = new Font("Microsoft YaHei UI", 13, FontStyle.Bold);
            var fontBody = new Font("Microsoft YaHei UI", 11, FontStyle.Regular);
            var fontSmall = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);

            // 词数统计 + 短文信息
            int easy = 0, normal = 0, hard = 0;
            foreach (var w in essayWords)
            {
                double d = Math.Max(0.0, Math.Min(1.0, w.difficulty));
                if (d < 0.1) easy++;
                else if (d < 0.3) normal++;
                else hard++;
            }
            // 计算短文词数（简单按空格分词）
            int essayWordCount = essayEN.Split(new[] { ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries).Length;
            Model.Ai.AiConfig.Load();
            string estTime = Model.Ai.AiConfig.ModelMode == 1 ? "约 3-5 分钟" : "约 2 分钟";

            string title = "📖 学后 AI 短文";
            int hTitle = MeasureH(title, fontTitle, cw);
            string infoLine = "短文约 " + essayWordCount + " 词  ·  包含你刚学的 " + essayWords.Count + " 个目标词";
            int hInfo = MeasureH(infoLine, fontBody, cw);
            string statLine = "简单词 " + easy + " 个  ·  普通词 " + normal + " 个  ·  困难词 " + hard + " 个";
            int hStat = MeasureH(statLine, fontSmall, cw);
            string timeLine = "预计阅读时间：" + estTime;
            int hTime = MeasureH(timeLine, fontSmall, cw);

            int btnH = 44;
            // 高度 = 内容自适应，上界统一 75%（2026-08-08 布局机制重设计）
            int formH = PAD_TOP + hTitle + 14 + hInfo + 8 + hStat + 8 + hTime + 14 + btnH + PAD_BOTTOM;
            formH = Math.Max(MIN_FORM_H, Math.Min(formH, CapH()));

            var form = new PopupForm(formW, formH, "ToastFish");
            var wa = Screen.PrimaryScreen.WorkingArea;
            form.PlaceBottomRight(wa);

            int y = PAD_TOP;
            var lblTitle = NewFixedLabel(title, Color.FromArgb(255, 200, 60), fontTitle, pad, y, cw, hTitle);
            form.Controls.Add(lblTitle);
            y += hTitle + 14;

            var lblInfo = NewFixedLabel(infoLine, Color.FromArgb(220, 220, 220), fontBody, pad, y, cw, hInfo);
            form.Controls.Add(lblInfo);
            y += hInfo + 8;

            var lblStat = NewFixedLabel(statLine, Color.FromArgb(160, 160, 180), fontSmall, pad, y, cw, hStat);
            form.Controls.Add(lblStat);
            y += hStat + 8;

            var lblTime = NewFixedLabel(timeLine, Color.FromArgb(160, 160, 180), fontSmall, pad, y, cw, hTime);
            form.Controls.Add(lblTime);

            string btnText = "开始阅读 (ALT+1)";
            int btnW = TextRenderer.MeasureText(btnText, FONT_BTN).Width + 36;
            var btn = new Button
            {
                Text = btnText,
                Size = new Size(btnW, btnH),
                BackColor = Color.FromArgb(51, 51, 51),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = FONT_BTN
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
            int bx = (form.ClientSize.Width - btnW) / 2;
            int by2 = form.ClientSize.Height - btnH - 14;
            btn.Location = new Point(bx, by2);

            bool phase2Entered = false;
            Action enterPhase2 = () =>
            {
                if (phase2Entered) return;
                phase2Entered = true;
                form.Close();
                ShowEssayContent(essayEN, essayCN, highlightWords, questions, callback, timeoutMs, answersSink,
                    longSentences, translations);
            };
            btn.Click += (s, e) => enterPhase2();
            form.Controls.Add(btn);

            // 监听全局 ALT+1 热键（复用 HotKeytObservable）
            IDisposable hotkeySub = null;
            try
            {
                hotkeySub = Model.PushControl.PushWords.HotKeytObservable.Subscribe(
                    key => { if (key == "1") enterPhase2(); });
            }
            catch { }

            System.Windows.Forms.Timer phase1Timer = null;
            if (timeoutMs > 0)
            {
                phase1Timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                phase1Timer.Tick += (s, e) => { phase1Timer.Stop(); form.Close(); finish(-1); };
                phase1Timer.Start();
            }

            form.FormClosed += (s, e) =>
            {
                phase1Timer?.Dispose();
                hotkeySub?.Dispose();
                if (_current == form) _current = null;
                _isHidden = false;
                form.Dispose();
                EssayPopupActive = false;
                // #140：被顶掉 / 被别处关闭时也要把等待线程放出来（进第二阶段时 phase2Entered 已为 true，不能重复回调）
                if (!phase2Entered) finish(-1);
            };

            // #140：这是「等用户按 Alt+1」的常驻弹窗，必须标记成交互弹窗，
            // 否则 ShowMessage 会把它当成普通弹窗直接 Close 掉（按一次 Alt+Q 就能毁掉整个短文流程）。
            form.Tag = new PopupState
            {
                Timer = phase1Timer, TotalMs = timeoutMs, StartedAt = DateTime.Now,
                PausedRemainingMs = -1, Interactive = true
            };

            EssayPopupActive = true;
            _isHidden = false;
            _current = form;
            form.Show();
            form.BringToFront();
            btn.Focus();
            form.BeginInvoke(new Action(() => { form.TopMost = true; form.BringToFront(); }));
        }

        /// <summary>Phase 2：短文阅读 + 内嵌测验（2026-07-21 重构）。</summary>
        private static void ShowEssayContent(string essayEN, string essayCN,
            List<string> highlightWords, List<Model.Ai.EssayQuestion> questions,
            Action<int> callback, int timeoutMs, Action<string> answersSink = null,
            List<Model.Ai.LongSentence> longSentences = null,
            List<Model.Ai.TransItem> translations = null,
            string titleOverride = null)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            // #140：回调只生效一次；被顶掉时也要放行学习线程（否则 done.WaitOne() 永久阻塞）
            bool finished = false;
            Action<int> finish = r => { if (finished) return; finished = true; callback(r); };

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                int formW = 560, pad = 20;
                int cw = formW - pad * 2;

                var fontTitle = new Font("Microsoft YaHei UI", 11, FontStyle.Bold);
                var fontSent  = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular);
                var fontSentB = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
                var fontQuiz  = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);
                var fontQuizB = new Font("Microsoft YaHei UI", 10, FontStyle.Bold);
                var fontSmall = new Font("Microsoft YaHei UI", 9, FontStyle.Regular);

                // #144：短文练习的标题要带「短文练习 · 出处」，学习流程仍用原标题
                string title = titleOverride ?? "学后 AI 短文 — 在文章里认出刚学的词";
                int hTitle = MeasureH(title, fontTitle, cw);
                int hPassageMeasured = MeasureH(essayEN, fontSent, cw - 28);
                int panelH_reading = 70;   // 阅读阶段底部按钮面板（开始测验 + 显示翻译）
                int maxPassageH = CapH() - (PAD_TOP + hTitle + LAYOUT_GAP + 8 + panelH_reading + 10); // 短文区可用高 = 75% 屏高减其余开销
                int passageH = Math.Min(hPassageMeasured + 180, maxPassageH); // +180 兜底高亮词加宽的换行增幅（占位，Shown 校正）
                int formH = PAD_TOP + hTitle + LAYOUT_GAP + passageH + 8 + panelH_reading + 10;
                formH = Math.Max(MIN_FORM_H, Math.Min(formH, CapH()));

                // 2026-10-29：正文用 MarkupRichTextBox，支持「划重点」多层下划线（见类定义）
                var rtb = new MarkupRichTextBox
                {
                    ReadOnly = true, BorderStyle = BorderStyle.None,
                    BackColor = Color.FromArgb(31, 31, 31),
                    ForeColor = Color.FromArgb(200, 200, 200),
                    Size = new Size(cw, passageH),
                    ScrollBars = RichTextBoxScrollBars.None,  // 占位；Shown 校正时按真实内容高度决定是否开启
                    TabStop = false, DetectUrls = false, Font = fontSent,
                    HideSelection = false   // 弹窗不抢焦点，但拖动选中时仍要看见选区
                };
                rtb.RightMargin = cw - 28;
                int essayContentH = 0;   // ContentsResized 报告的真实渲染高度（Shown 时已就绪，比 RealRtbHeight 更可靠）
                rtb.ContentsResized += (s, e) => essayContentH = e.NewRectangle.Height;

                var form = new PopupForm(formW, formH, "ToastFish");
                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                int y = PAD_TOP;
                form.Controls.Add(NewFixedLabel(title, Color.FromArgb(255, 200, 60), fontTitle, pad, y, cw, hTitle));
                y += hTitle + LAYOUT_GAP;

                rtb.Location = new Point(pad, y);
                form.Controls.Add(rtb);
                y += passageH + 8;

                var bottomPanel = new Panel
                {
                    Location = new Point(pad, y),
                    Size = new Size(cw, panelH_reading),
                    BackColor = Color.FromArgb(31, 31, 31)
                };
                form.Controls.Add(bottomPanel);

                // === 逐 token 渲染短文 ===
                var tokenRe = new System.Text.RegularExpressions.Regex(
                    @"[^\W\d_][^\W\d_]*(?:['\-][^\W\d_]+)*");
                int pos = 0;
                foreach (System.Text.RegularExpressions.Match m in tokenRe.Matches(essayEN))
                {
                    bool hit = false;
                    foreach (string hw in highlightWords)
                        if (Model.PushControl.WordFormMatcher.WordMatch(hw, m.Value)) { hit = true; break; }
                    if (m.Index > pos)
                    {
                        rtb.SelectionFont = fontSent;
                        rtb.SelectionColor = Color.FromArgb(200, 200, 200);
                        rtb.AppendText(essayEN.Substring(pos, m.Index - pos));
                    }
                    rtb.SelectionFont = hit ? fontSentB : fontSent;
                    rtb.SelectionColor = hit ? Color.FromArgb(255, 200, 60) : Color.FromArgb(200, 200, 200);
                    rtb.AppendText(m.Value);
                    pos = m.Index + m.Length;
                }
                if (pos < essayEN.Length)
                {
                    rtb.SelectionFont = fontSent;
                    rtb.SelectionColor = Color.FromArgb(200, 200, 200);
                    rtb.AppendText(essayEN.Substring(pos));
                }
                rtb.SelectionStart = 0; rtb.SelectionLength = 0;
                AttachWordLookup(rtb);   // 点击任意单词查有道词典（悬停变手型）

                // === 测验状态 ===
                int quizIdx = -1, correctCnt = 0, attemptedCnt = 0;
                var picks = new List<int>();   // 逐题所选下标（2026-10-28：仪表盘复盘具体错题用）

                // ---- 阅读阶段按钮 ----
                int btnH = 40;
                string readBtnText = "读完了，开始测验 (ALT+1)";
                int readBtnW = TextRenderer.MeasureText(readBtnText, FONT_BTN).Width + 36;
                var btnQuiz = new Button
                {
                    Text = readBtnText, Size = new Size(readBtnW, btnH),
                    BackColor = Color.FromArgb(51, 51, 51), ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                };
                btnQuiz.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                bottomPanel.Controls.Add(btnQuiz);

                // ---- 划重点（2026-10-29）----
                // 进入后拖动选中正文即划一条下划线；同一处可反复叠层、可部分错位，
                // 层号按「与已有划线重叠」自动递增（越上层越往下错开 3px 并换色）。
                // 右键擦掉该处最上面一条，「清除划线」一次清空。
                var btnMarkup = new Button
                {
                    Text = "✎ 划重点", Size = new Size(150, btnH),   // 固定宽：划线计数变化时不挤动其它按钮
                    BackColor = Color.FromArgb(51, 51, 51), ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                };
                btnMarkup.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                bottomPanel.Controls.Add(btnMarkup);

                var btnClearMarks = new Button
                {
                    Text = "清除划线", Size = new Size(96, btnH), Enabled = false,
                    BackColor = Color.FromArgb(51, 51, 51), ForeColor = Color.FromArgb(200, 200, 200),
                    FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                };
                btnClearMarks.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                bottomPanel.Controls.Add(btnClearMarks);

                // 布局阅读阶段按钮：[划重点] [清除划线] [读完了，开始测验]
                //（「显示翻译」已移除，翻译见仪表盘 AI 短文历史页）
                Action layoutReadingBtns = () =>
                {
                    if (btnQuiz.Parent != bottomPanel) return;   // 测验阶段面板已被 ShowQuizInPanel 清空
                    int gap = 10;
                    int by = (bottomPanel.ClientSize.Height - btnH) / 2;
                    int total = btnMarkup.Width + gap + btnClearMarks.Width + gap + btnQuiz.Width;
                    int x = Math.Max(6, (bottomPanel.ClientSize.Width - total) / 2);
                    btnMarkup.Location = new Point(x, by);
                    x += btnMarkup.Width + gap;
                    btnClearMarks.Location = new Point(x, by);
                    x += btnClearMarks.Width + gap;
                    btnQuiz.Location = new Point(x, by);
                };

                // 刷新划重点按钮的文案/配色与「清除划线」可见性（划线数量写在按钮上）
                Action syncMarkupUi = () =>
                {
                    if (btnMarkup.Parent != bottomPanel) return;
                    bool on = rtb.MarkupEnabled;
                    int n = rtb.MarkCount;
                    btnMarkup.Text = on ? (n > 0 ? "✎ 划线中 · " + n : "✎ 划线中") : "✎ 划重点";
                    btnMarkup.BackColor = on ? Color.FromArgb(92, 72, 22) : Color.FromArgb(51, 51, 51);
                    btnMarkup.ForeColor = on ? Color.FromArgb(255, 210, 100) : Color.White;
                    // 清除按钮始终占位（布局不跳动），只在有划线时可点
                    btnClearMarks.Enabled = n > 0;
                    btnClearMarks.ForeColor = n > 0 ? Color.FromArgb(220, 220, 220) : Color.FromArgb(110, 110, 110);
                    layoutReadingBtns();
                };

                btnMarkup.Click += (s, e) =>
                {
                    rtb.MarkupEnabled = !rtb.MarkupEnabled;
                    if (!rtb.MarkupEnabled) rtb.SelectionLength = 0;
                    rtb.Cursor = Cursors.IBeam;
                    syncMarkupUi();
                    btnMarkup.Focus();   // 焦点留在按钮上，正文不出现插入符
                };
                btnClearMarks.Click += (s, e) => { rtb.ClearMarks(); syncMarkupUi(); };
                rtb.MarksChanged += (s, e) => syncMarkupUi();   // 画/擦一条就刷新计数（面板已清空时自动跳过）

                layoutReadingBtns();

                // === 阅读阶段布局校正（Shown 校正 + 「显示翻译」后共用） ===
                // 规则：窗口高度 = 短文真实渲染高度 + 固定开销，上界 75%；仅超过上界才开启正文区滚动条
                bool readingArranged = false;
                Action ArrangeReadingStage = () =>
                {
                    form.ResetZoomForLayout();   // 重排前回 1x（#128）
                    int fixedTop = rtb.Top;   // rtb 顶部（注意：不能用 y——y 在 rtb 定位后已累加到 rtb 底部）
                    int overhead = 8 + panelH_reading + 10;
                    int content = essayContentH > 0 ? essayContentH : (rtb.TextLength > 0 ? RealRtbHeight(rtb) : 0);
                    int desired = fixedTop + content + overhead;
                    bool scroll = desired > CapH();
                    int newH = Math.Max(MIN_FORM_H, Math.Min(desired, CapH()));
                    if (newH != form.Height)
                    {
                        form.SuspendLayout();
                        form.Height = newH;
                        form.Top = wa.Bottom - form.Height - 20;
                        form.ResumeLayout();
                    }
                    rtb.ScrollBars = scroll ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.None;
                    rtb.Height = Math.Max(0, form.ClientSize.Height - fixedTop - overhead);
                    bottomPanel.Top = rtb.Bottom + 8;
                    layoutReadingBtns();
                };

                // ====== 面板排版：把「面板内容高 contentH」套进窗体 ======
                // 规则：优先「短文全显示 + 面板全显示」；放不下就以 75% 屏高封顶，从短文让高给面板
                //（短文区滚动），最后才让面板自己滚动（#108 / #111）。测验与精读共用这一套公式。
                Action<int> fitPanel = contentH =>
                {
                    form.ResetZoomForLayout();   // 重排前回 1x（#128）
                    int rtbTop = rtb.Top;
                    int essayH = Math.Max(60, rtb.Height);
                    const int minPassageH = 150;             // 面板再高，短文也至少留这么高

                    int wantH = rtbTop + essayH + 8 + contentH + 10;
                    int fitFormH = Math.Min(wantH, CapH());
                    int panelH_new = Math.Min(contentH, Math.Max(120, fitFormH - rtbTop - 18 - minPassageH));
                    int passageH2 = fitFormH - rtbTop - 8 - panelH_new - 10;
                    if (passageH2 < 60) passageH2 = 60;
                    // 短文高对齐整行高，避免底部露出半行字（2026-10-28）
                    int lineH2 = Math.Max(12, rtb.Font.Height);
                    try
                    {
                        int i1 = rtb.GetFirstCharIndexFromLine(1);
                        if (i1 > 0)
                        {
                            int dyy = rtb.GetPositionFromCharIndex(i1).Y - rtb.GetPositionFromCharIndex(0).Y;
                            if (dyy > 0) lineH2 = dyy;   // RichEdit 实际行距（含段落间距）
                        }
                    }
                    catch { }
                    if (passageH2 % lineH2 != 0) passageH2 = Math.Max(60, (passageH2 / lineH2) * lineH2);
                    fitFormH = Math.Min(CapH(), rtbTop + passageH2 + 8 + panelH_new + 10);

                    bottomPanel.Location = new Point(pad, rtbTop + passageH2 + 8);
                    bottomPanel.Height = panelH_new;
                    rtb.Height = passageH2;

                    bottomPanel.AutoScroll = contentH > panelH_new;
                    bottomPanel.AutoScrollMinSize = contentH > panelH_new
                        ? new Size(bottomPanel.ClientSize.Width, contentH) : Size.Empty;
                    bottomPanel.AutoScrollPosition = new Point(0, 0);

                    // 兜底（2026-10-29）：万一某环境下控件实际渲染高比量出来的高，
                    // 以「面板底 + 10」为准把窗口再撑一下；撑到上限就让面板自己滚动。
                    int needH = bottomPanel.Bottom + 10;
                    if (needH > fitFormH)
                    {
                        int grown = Math.Min(needH, CapH());
                        if (grown > fitFormH)
                        {
                            fitFormH = grown;
                            passageH2 = Math.Max(60, fitFormH - rtbTop - 8 - panelH_new - 10);
                            rtb.Height = passageH2;
                            bottomPanel.Location = new Point(pad, rtbTop + passageH2 + 8);
                        }
                        if (bottomPanel.Bottom + 10 > Math.Min(CapH(), fitFormH))
                        {
                            panelH_new = Math.Max(120, Math.Min(CapH(), fitFormH) - rtbTop - 8 - passageH2 - 10);
                            bottomPanel.Height = panelH_new;
                            bottomPanel.AutoScroll = contentH > panelH_new;
                            bottomPanel.AutoScrollMinSize = new Size(bottomPanel.ClientSize.Width, contentH);
                        }
                    }

                    if (fitFormH != form.Height) { form.Height = fitFormH; form.Top = wa.Bottom - fitFormH - 20; }
                    PopupForm.LogPopup("PANEL", string.Format(
                        "contentH={0} formH={1} panelH={2} passageH={3} autoScroll={4}",
                        contentH, fitFormH, bottomPanel.Height, rtb.Height, bottomPanel.AutoScroll));
                };

                // 清空底部面板（切阶段用）。Controls.Clear 不释放句柄，这里逐个 Dispose，
                // 否则精读阶段的 TextBox/Label 会一直堆在窗口上。
                Action clearBottomPanel = () =>
                {
                    form.ResetZoomForLayout();   // 切阶段前回 1x，新面板按 1x 量高（#128）
                    bottomPanel.SuspendLayout();
                    var olds = new System.Collections.Generic.List<Control>();
                    foreach (Control c in bottomPanel.Controls) olds.Add(c);
                    bottomPanel.Controls.Clear();
                    foreach (Control c in olds) c.Dispose();
                    bottomPanel.AutoScroll = false;
                    bottomPanel.AutoScrollMinSize = Size.Empty;
                    bottomPanel.AutoScrollPosition = new Point(0, 0);
                    bottomPanel.ResumeLayout();
                };

                // 往底部面板加一条自动换行的文字，返回下一行的 y
                Func<string, Font, Color, int, int, int> addPanelLabel = (text, fnt, col, y0, width) =>
                {
                    int h = MeasureH(text, fnt, width);
                    var lb = new Label
                    {
                        Text = text, AutoSize = false,
                        Location = new Point(8, y0),
                        Size = new Size(width, h),
                        ForeColor = col, BackColor = Color.Transparent,
                        Font = fnt
                    };
                    bottomPanel.Controls.Add(lb);
                    return y0 + h + 6;
                };

                // ====== 测验 + 精读 内嵌逻辑 ======
                bool hasQuiz = (questions != null && questions.Count > 0);
                // 精读（2026-10-29）：长难句拆解 + 英译汉（AI 评分）。只有考研库生成这两项，其余词库为空 → 行为不变。
                var longList = longSentences ?? new List<Model.Ai.LongSentence>();
                var transList = translations ?? new List<Model.Ai.TransItem>();
                bool hasIntensive = longList.Count > 0 || transList.Count > 0;
                var transGrades = new Model.Ai.TransGrade[transList.Count];   // 精读 ②：每句的评分结果（null = 未评）
                var transInputs = new string[transList.Count];                // 精读 ②：每句的译文草稿
                var transErrors = new string[transList.Count];                // 精读 ②：评分失败原因（显示给用户，便于自查 Key/网络）
                Action closeIntensive = null;                                 // 精读收尾：与测验结束的 doClose 同一套回调
                Action<int> showLongStage = null;                             // 精读 ①：长难句拆解（下方定义）
                Action<int> showTransStage = null;                            // 精读 ②：英译汉 + AI 评分

                // 修正按钮文案（创建时用了默认文案）
                btnQuiz.Text = hasQuiz ? "读完了，开始测验 (ALT+1)" : "读完了 (ALT+1)";
                btnQuiz.Size = new Size(
                    TextRenderer.MeasureText(btnQuiz.Text, FONT_BTN).Width + 36, btnH);
                layoutReadingBtns();

                Action startQuiz = () =>
                {
                    if (quizIdx >= 0) return;
                    // #151：必须先 finish 再 Close —— Close() 同步触发 FormClosed 的 finish(-1)，会把真实结果挡掉
                    if (!hasQuiz) { finish(0); form.Close(); return; }
                    quizIdx = 0;
                    // 测验控件一律在 1x 下新建（#128）：放大态下新建会让宽度沿用放大后的值，
                    // 松开 Alt 时又只还原旧控件，文字就会越过窗口右边缘。
                    form.ResetZoomForLayout();
                    // 划重点开关属于阅读阶段：进测验后面板按钮被清空，这里顺手关掉模式（已画的下划线保留）
                    rtb.MarkupEnabled = false;
                    rtb.SelectionLength = 0;

                    // 测验阶段的短文 / 面板 / 窗体高度全部交由 showNext 按「题目真实内容高」决定
                    // （2026-10-28 修复：旧实现先写死 panelH=220 再排版，长选项必然被面板下沿裁掉）
                    rtb.ScrollBars = RichTextBoxScrollBars.Vertical;

                    int cc = 0, ac = 0;
                    int qi = 0;

                    // 逐题作答（2026-10-28）：picks 按作答顺序记录所选下标，
                    // 结束时序列化进 EssayLog.answers，仪表盘据此标出具体错题。
                    Action<int> onAnswer = pick =>
                    {
                        ac++;
                        picks.Add(pick);
                        if (pick == questions[qi].Answer) cc++;
                    };

                    Action showNext = null;
                    showNext = () =>
                    {
                        form.ResetZoomForLayout();   // 每题重排前先回 1x，量出来的高度才和最终布局一致（#128）
                        if (qi < questions.Count)
                        {
                            // 先按满宽排版量真实内容高；若放不下（需要面板滚动），预留滚动条宽度重排一次，
                            // 避免滚动条压住选项右边缘（2026-10-28）
                            int sbW = SystemInformation.VerticalScrollBarWidth + 2;
                            int qContentH = ShowQuizInPanel(bottomPanel, questions, qi, fontQuiz, fontQuizB, fontSmall,
                                onAnswer, () => { qi++; showNext(); });
                            int maxPanelH = CapH() - rtb.Top - 150 - 18;
                            if (qContentH > maxPanelH)
                            {
                                qContentH = ShowQuizInPanel(bottomPanel, questions, qi, fontQuiz, fontQuizB, fontSmall,
                                    onAnswer, () => { qi++; showNext(); }, sbW);
                            }
                            // 窗口高度 / 短文稿 / 面板高 全部交给 fitPanel（与精读阶段共用）
                            fitPanel(qContentH);
                        }
                        else
                        {
                            ShowQuizSummary(bottomPanel, cc, ac, fontQuiz);
                            bool closed = false;
                            Action doClose = () =>
                            {
                                if (closed) return; closed = true;
                                answersSink?.Invoke(BuildChoiceAnswersJson(picks, questions));
                                // #151：先 finish 再 Close（Close() 同步触发 FormClosed 里的 finish(-1)，顺序反了就会把真实成绩记成「没作答」）
                                finish((ac << 16) | cc);
                                form.Close();
                            };
                            closeIntensive = doClose;   // 精读走完也回到这里收尾

                            if (hasIntensive)
                            {
                                // 有精读材料：不自动关闭，给「开始精读」和「关闭」两个按钮（2026-10-29）
                                int gap2 = 10;
                                int bw2 = Math.Max(90, (bottomPanel.ClientSize.Width - 16 - gap2) / 2);
                                int by2 = bottomPanel.ClientSize.Height - 44;
                                var goBtn = new Button
                                {
                                    Text = longList.Count > 0 ? "开始精读：长难句拆解" : "开始精读：英译汉",
                                    Size = new Size(bw2, 36),
                                    Location = new Point(8, by2),
                                    BackColor = Color.FromArgb(26, 60, 102),
                                    ForeColor = Color.FromArgb(200, 232, 255),
                                    FlatStyle = FlatStyle.Flat,
                                    Font = FONT_BTN
                                };
                                goBtn.FlatAppearance.BorderColor = Color.FromArgb(60, 140, 220);
                                goBtn.Click += (s2, e2) =>
                                {
                                    clearBottomPanel();
                                    if (longList.Count > 0) showLongStage(0); else showTransStage(0);
                                };
                                bottomPanel.Controls.Add(goBtn);

                                var closeBtn2 = new Button
                                {
                                    Text = "关闭",
                                    Size = new Size(bw2, 36),
                                    Location = new Point(8 + bw2 + gap2, by2),
                                    BackColor = Color.FromArgb(0, 100, 70),
                                    ForeColor = Color.FromArgb(200, 255, 220),
                                    FlatStyle = FlatStyle.Flat,
                                    Font = FONT_BTN
                                };
                                closeBtn2.FlatAppearance.BorderColor = Color.FromArgb(0, 150, 100);
                                closeBtn2.Click += (s2, e2) => doClose();
                                bottomPanel.Controls.Add(closeBtn2);
                            }
                            else
                            {
                                // 无精读材料（非考研词库）：保持原来的 5 秒自动关闭
                                var closeBtn = new Button
                                {
                                    Text = "关闭 (5s 后自动关闭)",
                                    Size = new Size(bottomPanel.ClientSize.Width - 16, 36),
                                    Location = new Point(8, bottomPanel.ClientSize.Height - 44),
                                    BackColor = Color.FromArgb(0, 100, 70),
                                    ForeColor = Color.FromArgb(200, 255, 220),
                                    FlatStyle = FlatStyle.Flat,
                                    Font = FONT_BTN
                                };
                                closeBtn.FlatAppearance.BorderColor = Color.FromArgb(0, 150, 100);
                                closeBtn.Click += (s2, e2) => doClose();
                                bottomPanel.Controls.Add(closeBtn);
                                // 备用定时器（WinForms Timer 偶发不触发，按钮兜底）
                                var closeTimer = new System.Windows.Forms.Timer { Interval = 5000 };
                                closeTimer.Tick += (s2, e2) => { closeTimer.Stop(); doClose(); };
                                closeTimer.Start();
                            }
                        }
                    };
                    showNext();
                };

// ====== 精读 ①：长难句拆解 ======
                // 只读展示：原句 / 主干 / 逐段成分（类型 + 片段 + 作用）/ 整句翻译，逐句翻页。
                showLongStage = idx =>
                {
                    if (idx < 0) idx = 0;
                    if (longList.Count == 0 || idx >= longList.Count) { if (transList.Count > 0) showTransStage(0); else closeIntensive(); return; }
                    clearBottomPanel();
                    int sbW2 = SystemInformation.VerticalScrollBarWidth + 2;
                    int contentW = Math.Max(120, cw - 16 - sbW2);
                    var ls = longList[idx];

                    int yy = 8;
                    yy = addPanelLabel(string.Format("长难句拆解 {0}/{1}", idx + 1, longList.Count),
                        fontQuizB, Color.FromArgb(120, 200, 255), yy, contentW);
                    yy = addPanelLabel(ls.Sentence, fontSentB, Color.FromArgb(235, 235, 240), yy, contentW);
                    yy += 2;
                    yy = addPanelLabel("主干：" + ls.Main, fontQuiz, Color.FromArgb(255, 210, 120), yy, contentW);
                    if (ls.Parts != null)
                    {
                        foreach (var pt in ls.Parts)
                        {
                            yy = addPanelLabel("【" + pt.Type + "】" + pt.Text,
                                fontSmall, Color.FromArgb(205, 205, 215), yy, contentW);
                            if (!string.IsNullOrEmpty(pt.Role))
                                yy = addPanelLabel("　　" + pt.Role, fontSmall, Color.FromArgb(150, 150, 168), yy, contentW);
                        }
                    }
                    if (!string.IsNullOrEmpty(ls.Translation))
                        yy = addPanelLabel("翻译：" + ls.Translation, fontSmall, Color.FromArgb(160, 230, 182), yy, contentW);

                    int gap2 = 10;
                    int bw2 = Math.Max(80, (contentW - gap2) / 2);
                    int yyBtn = yy + 2;
                    var prevBtn = new Button
                    {
                        Text = "上一句", Size = new Size(bw2, 36), Location = new Point(8, yyBtn),
                        Enabled = idx > 0,
                        BackColor = Color.FromArgb(51, 51, 51), ForeColor = Color.FromArgb(220, 220, 220),
                        FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                    };
                    prevBtn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 100);
                    prevBtn.Click += (s2, e2) => showLongStage(idx - 1);
                    bottomPanel.Controls.Add(prevBtn);

                    var nextBtn = new Button
                    {
                        Text = idx + 1 < longList.Count ? "下一句" : (transList.Count > 0 ? "进入英译汉" : "完成精读"),
                        Size = new Size(bw2, 36), Location = new Point(8 + bw2 + gap2, yyBtn),
                        BackColor = Color.FromArgb(26, 60, 102), ForeColor = Color.FromArgb(200, 232, 255),
                        FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                    };
                    nextBtn.FlatAppearance.BorderColor = Color.FromArgb(60, 140, 220);
                    nextBtn.Click += (s2, e2) =>
                    {
                        if (idx + 1 < longList.Count) showLongStage(idx + 1);
                        else if (transList.Count > 0) showTransStage(0);
                        else closeIntensive();
                    };
                    bottomPanel.Controls.Add(nextBtn);

                    fitPanel(yyBtn + 36 + 8);
                };

                // ====== 精读 ②：英译汉 + AI 评分 ======
                // 用户手打译文 → 提交给 AI（复用同一段短文那次对话，见 EssayGenerator.TryGradeTranslation）
                // → 显示得分 / 命中要点 / 漏译要点 / 总评 / 改进译法。
                // 导航按钮放在面板顶部：评分结果可能比面板高（要滚动），按钮固定在最上面才点得到。
                showTransStage = idx =>
                {
                    if (idx < 0) idx = 0;
                    if (transList.Count == 0 || idx >= transList.Count) { closeIntensive(); return; }
                    clearBottomPanel();
                    int sbW2 = SystemInformation.VerticalScrollBarWidth + 2;
                    int contentW = Math.Max(120, cw - 16 - sbW2);
                    var it = transList[idx];

                    int yy = 8;
                    // #155：评分进行中禁止切句/按完成 —— 否则评分回来 showTransStage(idx) 会把会话拉回旧句，
                    // 并把用户正在输入的下一句清掉；失败分支还会去写已被 Dispose 的旧 submitBtn。
                    bool grading = false;
                    yy = addPanelLabel(string.Format("英译汉 {0}/{1}　把下面这句译成中文，AI 来评分", idx + 1, transList.Count),
                        fontQuizB, Color.FromArgb(120, 200, 255), yy, contentW);

                    int gap3 = 10;
                    int bw3 = Math.Max(80, (contentW - gap3) / 2);
                    TextBox txt = null;

                    var prevBtn = new Button
                    {
                        Text = "← 上一句", Size = new Size(bw3, 34), Location = new Point(8, yy),
                        Enabled = idx > 0,
                        BackColor = Color.FromArgb(51, 51, 51), ForeColor = Color.FromArgb(220, 220, 220),
                        FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                    };
                    prevBtn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 100);
                    prevBtn.Click += (s2, e2) =>
                    {
                        if (grading) return;
                        if (txt != null) transInputs[idx] = txt.Text;
                        showTransStage(idx - 1);
                    };
                    bottomPanel.Controls.Add(prevBtn);

                    var nextBtn = new Button
                    {
                        Text = idx + 1 < transList.Count ? "下一句 →" : "完成精读",
                        Size = new Size(bw3, 34), Location = new Point(8 + bw3 + gap3, yy),
                        BackColor = Color.FromArgb(0, 100, 70), ForeColor = Color.FromArgb(200, 255, 220),
                        FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                    };
                    nextBtn.FlatAppearance.BorderColor = Color.FromArgb(0, 150, 100);
                    nextBtn.Click += (s2, e2) =>
                    {
                        if (grading) return;
                        if (txt != null) transInputs[idx] = txt.Text;
                        if (idx + 1 < transList.Count) showTransStage(idx + 1); else closeIntensive();
                    };
                    bottomPanel.Controls.Add(nextBtn);
                    yy += 34 + 8;

                    yy = addPanelLabel(it.Sentence, fontSentB, Color.FromArgb(235, 235, 240), yy, contentW);
                    yy += 2;

                    txt = new TextBox
                    {
                        Multiline = true,
                        ScrollBars = ScrollBars.Vertical,
                        Size = new Size(contentW, 96),
                        Location = new Point(8, yy),
                        BackColor = Color.FromArgb(44, 44, 60),
                        ForeColor = Color.White,
                        BorderStyle = BorderStyle.FixedSingle,
                        Font = fontSent,
                        Text = transInputs[idx] ?? ""
                    };
                    bottomPanel.Controls.Add(txt);
                    yy += 96 + 6;

                    var grade = transGrades[idx];
                    var submitBtn = new Button
                    {
                        Text = grade != null ? "重新评分" : "提交 AI 评分",
                        Size = new Size(contentW, 36),
                        Location = new Point(8, yy),
                        BackColor = Color.FromArgb(26, 60, 102),
                        ForeColor = Color.FromArgb(200, 232, 255),
                        FlatStyle = FlatStyle.Flat,
                        Font = FONT_BTN
                    };
                    submitBtn.FlatAppearance.BorderColor = Color.FromArgb(60, 140, 220);
                    bottomPanel.Controls.Add(submitBtn);
                    yy += 36 + 8;

                    if (grade != null)
                    {
                        yy = addPanelLabel(string.Format("得分：{0:0.#}/10", grade.Score),
                            fontQuizB, Color.FromArgb(255, 210, 120), yy, contentW);
                        if (grade.Hits != null && grade.Hits.Count > 0)
                            yy = addPanelLabel("命中要点：" + string.Join("；", grade.Hits.ToArray()),
                                fontSmall, Color.FromArgb(160, 230, 182), yy, contentW);
                        if (grade.Misses != null && grade.Misses.Count > 0)
                            yy = addPanelLabel("漏译/欠准：" + string.Join("；", grade.Misses.ToArray()),
                                fontSmall, Color.FromArgb(255, 150, 160), yy, contentW);
                        if (!string.IsNullOrEmpty(grade.Comment))
                            yy = addPanelLabel("总评：" + grade.Comment, fontSmall, Color.FromArgb(205, 205, 215), yy, contentW);
                        if (!string.IsNullOrEmpty(grade.Better))
                            yy = addPanelLabel("参考译法：" + grade.Better, fontSmall, Color.FromArgb(160, 200, 255), yy, contentW);
                    }
                    if (!string.IsNullOrEmpty(transErrors[idx]))
                        yy = addPanelLabel("评分失败：" + transErrors[idx], fontSmall, Color.FromArgb(255, 150, 160), yy, contentW);

                    var txtRef = txt;
                    submitBtn.Click += (s2, e2) =>
                    {
                        string mine = (txtRef.Text ?? "").Trim();
                        transInputs[idx] = mine;
                        if (mine.Length == 0) { submitBtn.Text = "先写下你的译文"; return; }
                        submitBtn.Enabled = false;
                        submitBtn.Text = "AI 评分中…";
                        grading = true;
                        prevBtn.Enabled = false;
                        nextBtn.Enabled = false;
                        string sentence = it.Sentence, reference = it.Reference;
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            Model.Ai.TransGrade g = null; string err = null;
                            bool ok = Model.Ai.EssayGenerator.TryGradeTranslation(
                                essayEN, sentence, reference, mine, out g, out err);
                            return new object[] { ok, g, err };
                        }).ContinueWith(t =>
                        {
                            object[] res = null;
                            try { res = t.Result; } catch { }
                            try
                            {
                                form.BeginInvoke(new Action(() =>
                                {
                                    if (form.IsDisposed) return;
                                    bool ok = res != null && (bool)res[0];
                                    var g = res != null ? res[1] as Model.Ai.TransGrade : null;
                                    grading = false;
                                    if (ok && g != null) { transGrades[idx] = g; transErrors[idx] = null; showTransStage(idx); }
                                    else
                                    {
                                        transErrors[idx] = res != null ? (res[2] as string) : null;
                                        if (!form.IsDisposed)
                                        {
                                            submitBtn.Enabled = true;
                                            submitBtn.Text = "评分失败，点此重试";
                                            prevBtn.Enabled = idx > 0;
                                            nextBtn.Enabled = true;
                                        }
                                    }
                                }));
                            }
                            catch { }
                        });
                    };

                    // 结果可能很高：超出面板时 fitPanel 会让面板自己滚动，滚动条宽度已在 contentW 预留
                    fitPanel(yy + 4);
                };

                btnQuiz.Click += (s, e) => startQuiz();

                // ALT+1 热键开始测验（Phase 2 独立注册，Phase 1 的热键已随 form 关闭释放）
                IDisposable quizHotkey = null;
                try { quizHotkey = Model.PushControl.PushWords.HotKeytObservable.Subscribe(
                    key => { if (key == "1") startQuiz(); }); } catch { }

                // 超时管理
                System.Windows.Forms.Timer timer = null;
                if (timeoutMs > 0)
                {
                    timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                    timer.Tick += (s, e) =>
                    {
                        timer.Stop();
                        answersSink?.Invoke(BuildChoiceAnswersJson(picks, questions));
                        finish((attemptedCnt << 16) | correctCnt);
                        form.Close();
                    };
                    timer.Start();
                }

                // #140：短文窗必须标记成交互弹窗，否则 Alt+Q 的提示消息会顺手把它 Close 掉
                form.Tag = new PopupState
                {
                    Timer = timer, TotalMs = timeoutMs, StartedAt = DateTime.Now,
                    PausedRemainingMs = -1, Interactive = true
                };
                EssayPopupActive = true;

                form.FormClosed += (s, e) =>
                {
                    quizHotkey?.Dispose();
                    timer?.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    form.Dispose();
                    EssayPopupActive = false;
                    // #140：窗口被别处关掉时补一次回调，把 WaitOne 的线程放出来
                    if (!finished) finish(-1);
                };

                // Shown 时句柄已建、内容已渲染，按真实高度做一次最终布局校正
                form.Shown += (s, e) =>
                {
                    if (!readingArranged) { readingArranged = true; ArrangeReadingStage(); }
                };

                _isHidden = false;
                _current = form;
                form.Show();
                form.BringToFront();
                btnQuiz.Focus();
                form.BeginInvoke(new Action(() => { form.TopMost = true; form.BringToFront(); }));
            }));
        }

        /// <summary>
        /// 英译汉「整段翻译」弹窗（2026-11-19 / #146，英语二 Part C 形态）。
        /// 一段英文 + 一个输入框 + 一次 AI 评分；交卷后原地换成「得分 / 命中 / 漏译 / 总评 / 参考译文」。
        /// callback((attempted &lt;&lt; 16) | correct)：交卷则 attempted=1，得分 ≥6 记 correct=1；直接关掉回 -1。
        /// </summary>
        internal static void ShowTransPassagePopup(string title, Model.Ai.TransPassage trans,
            List<string> highlightWords, Action<int> callback, Action<string> answersSink, int timeoutMs = 0)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            bool finished = false;
            Action<int> finish = r => { if (finished) return; finished = true; callback(r); };
            _transLastScore = -1;

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                int formW = 560, pad = 22;
                int cw = formW - pad * 2;
                var fontTitle = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold);
                var fontHint = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
                var fontBody = new Font("Microsoft YaHei UI", 11f, FontStyle.Regular);
                var fontResult = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);

                string head = string.IsNullOrEmpty(title) ? "✍️ 英译汉 · 整段翻译（英语二 Part C）" : title;
                int hTitle = MeasureH(head, fontTitle, cw);
                string hintText = "把下面这段英文整段译成中文，交卷后 AI 按采分点评分。点文中任意单词可跳有道词典。";
                int hHint = MeasureH(hintText, fontHint, cw);

                int btnH = 38;
                // #147：高度改成「段落按内容 + 整体封顶 75% 屏高」，不再写死 176 ——
                // 143 词的一段在 516px 宽下要 9 行，176px 只装得下两行半，用户看到的是带滚动条的半截段落。
                // 段落高度必须问 RichEdit 自己：TextRenderer 对 YaHei 的折行比 RichEdit 乐观（实测 150 词差 90px）
                int passNeed;
                using (var rtbProbe = new RichTextBox
                {
                    Multiline = true, ReadOnly = true, WordWrap = true,
                    ScrollBars = RichTextBoxScrollBars.Vertical, DetectUrls = false,
                    BorderStyle = BorderStyle.None, Font = fontBody,
                    Width = cw, Text = trans.En ?? ""
                })
                {
                    IntPtr hProbe = rtbProbe.Handle;   // 没句柄时 GetPositionFromCharIndex 取不到行位置
                    passNeed = RealRtbHeight(rtbProbe) + 12;
                }
                const int passMin = 140, inputMin = 112, inputMax = 200;
                int chromeH = PAD_TOP + hTitle + 6 + hHint + 8 + 8 + 8 + btnH + PAD_BOTTOM; // 不含段落区与输入框
                int capH = CapH();
                int formH = Math.Max(MIN_FORM_H, Math.Min(chromeH + Math.Max(passMin, passNeed) + inputMin, capH));
                int availH = formH - chromeH;                                      // 段落区 + 输入框可用高度
                // 段落优先拿够自己的高度，剩下的才给译文框 —— 反过来先切三分之一给输入框，段落照样会被砍出滚动条
                int passH = Math.Max(passMin, Math.Min(passNeed, availH - inputMin));
                int inputH = Math.Min(inputMax, Math.Max(inputMin, availH - passH));

                var form = new PopupForm(formW, formH, "ToastFish");
                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                int y = PAD_TOP;
                form.Controls.Add(NewFixedLabel(head, Color.FromArgb(255, 200, 60), fontTitle, pad, y, cw, hTitle));
                y += hTitle + 6;
                form.Controls.Add(NewFixedLabel(hintText, Color.FromArgb(160, 160, 180), fontHint, pad, y, cw, hHint));
                y += hHint + 8;

                var rtbPassage = new RichTextBox
                {
                    Multiline = true, ReadOnly = true, WordWrap = true,
                    ScrollBars = RichTextBoxScrollBars.Vertical,
                    DetectUrls = false, TabStop = false,
                    Size = new Size(cw, passH), Location = new Point(pad, y),
                    BackColor = Color.FromArgb(32, 32, 44), ForeColor = Color.FromArgb(234, 234, 240),
                    BorderStyle = BorderStyle.None, Font = fontBody,
                    Text = trans.En ?? ""
                };
                form.Controls.Add(rtbPassage);
                AttachWordLookup(rtbPassage);   // #148：点击文中单词跳有道词典（与短文/阅读窗一致）
                // 目标词高亮：与短文窗一致（逐 token 上色），让用户译的时候能看见本轮学的词
                if (highlightWords != null && highlightWords.Count > 0 && !string.IsNullOrEmpty(trans.En))
                {
                    var tokenRe = new System.Text.RegularExpressions.Regex(
                        @"[^\W\d_][^\W\d_]*(?:['\-][^\W\d_]+)*");
                    rtbPassage.Clear();
                    int ppos = 0;
                    foreach (System.Text.RegularExpressions.Match m in tokenRe.Matches(trans.En))
                    {
                        bool hit = false;
                        foreach (string hw in highlightWords)
                            if (Model.PushControl.WordFormMatcher.WordMatch(hw, m.Value)) { hit = true; break; }
                        if (m.Index > ppos)
                        {
                            rtbPassage.SelectionFont = fontBody;
                            rtbPassage.SelectionColor = Color.FromArgb(210, 210, 218);
                            rtbPassage.AppendText(trans.En.Substring(ppos, m.Index - ppos));
                        }
                        rtbPassage.SelectionFont = hit ? new Font(fontBody, FontStyle.Bold) : fontBody;
                        rtbPassage.SelectionColor = hit ? Color.FromArgb(255, 200, 60) : Color.FromArgb(210, 210, 218);
                        rtbPassage.AppendText(m.Value);
                        ppos = m.Index + m.Length;
                    }
                    if (ppos < trans.En.Length)
                    {
                        rtbPassage.SelectionFont = fontBody;
                        rtbPassage.SelectionColor = Color.FromArgb(210, 210, 218);
                        rtbPassage.AppendText(trans.En.Substring(ppos));
                    }
                    rtbPassage.SelectionStart = 0; rtbPassage.SelectionLength = 0;
                }
                y += passH + 8;

                var txtInput = new TextBox
                {
                    Multiline = true, ScrollBars = ScrollBars.Vertical,
                    Size = new Size(cw, inputH), Location = new Point(pad, y),
                    BackColor = Color.FromArgb(44, 44, 60), ForeColor = Color.White,
                    BorderStyle = BorderStyle.FixedSingle, Font = fontBody
                };
                form.Controls.Add(txtInput);
                y += inputH + 8;

                var btnSubmit = new Button
                {
                    Text = "交卷 · AI 评分", Size = new Size(cw, btnH), Location = new Point(pad, y),
                    BackColor = Color.FromArgb(26, 60, 102), ForeColor = Color.FromArgb(200, 232, 255),
                    FlatStyle = FlatStyle.Flat, Font = FONT_BTN
                };
                btnSubmit.FlatAppearance.BorderColor = Color.FromArgb(60, 140, 220);
                form.Controls.Add(btnSubmit);

                // 结果区（交卷后才出现，占用输入框 + 按钮的位置）
                var lblScore = NewFixedLabel("", Color.FromArgb(255, 210, 120), fontHint, pad, txtInput.Top, cw, 22);
                lblScore.Visible = false;
                form.Controls.Add(lblScore);
                var rtbResult = new RichTextBox
                {
                    Multiline = true, ReadOnly = true, WordWrap = true,
                    ScrollBars = RichTextBoxScrollBars.Vertical,
                    DetectUrls = false, TabStop = false,
                    Size = new Size(cw, inputH + 8 + btnH - 26), Location = new Point(pad, txtInput.Top + 26),
                    BackColor = Color.FromArgb(32, 32, 44), ForeColor = Color.FromArgb(226, 226, 234),
                    BorderStyle = BorderStyle.None, Font = fontResult, Visible = false
                };
                form.Controls.Add(rtbResult);
                var btnClose = new Button
                {
                    Text = "关闭", Size = new Size(cw, btnH), Location = new Point(pad, y),
                    BackColor = Color.FromArgb(40, 90, 62), ForeColor = Color.FromArgb(210, 255, 226),
                    FlatStyle = FlatStyle.Flat, Font = FONT_BTN, Visible = false
                };
                btnClose.FlatAppearance.BorderColor = Color.FromArgb(0, 150, 100);
                form.Controls.Add(btnClose);

                btnClose.Click += (s2, e2) =>
                {
                    double sc = _transLastScore;
                    finish((1 << 16) | (sc >= 6 ? 1 : 0));
                    form.Close();
                };

                btnSubmit.Click += (s2, e2) =>
                {
                    string mine = (txtInput.Text ?? "").Trim();
                    if (mine.Length == 0) { btnSubmit.Text = "先写下你的译文"; return; }
                    btnSubmit.Enabled = false;
                    btnSubmit.Text = "AI 评分中…";
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        Model.Ai.TransGrade g = null; string err = null;
                        bool ok = Model.Ai.EssayGenerator.TryGradeTransPassage(
                            trans.En, trans.Reference, trans.Points, mine, out g, out err);
                        return new object[] { ok, g, err };
                    }).ContinueWith(t =>
                    {
                        object[] res = null;
                        try { res = t.Result; } catch { }
                        try
                        {
                            form.BeginInvoke(new Action(() =>
                            {
                                if (form.IsDisposed) return;
                                bool ok = res != null && (bool)res[0];
                                var g = res != null ? res[1] as Model.Ai.TransGrade : null;
                                if (!ok || g == null)
                                {
                                    btnSubmit.Enabled = true;
                                    btnSubmit.Text = "评分失败，点此重试";
                                    lblScore.Visible = true;
                                    lblScore.Text = "评分失败：" + (res != null ? (res[2] as string) : "未知错误");
                                    return;
                                }

                                _transLastScore = g.Score;
                                try
                                {
                                    var payload = new
                                    {
                                        user = mine, score = g.Score,
                                        hits = g.Hits, misses = g.Misses,
                                        comment = g.Comment, better = g.Better,
                                        @ref = trans.Reference
                                    };
                                    answersSink?.Invoke(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(payload));
                                }
                                catch { }

                                txtInput.Visible = false;
                                btnSubmit.Visible = false;
                                lblScore.Visible = true;
                                lblScore.Text = string.Format("得分：{0:0.#}/10　{1}", g.Score,
                                    g.Score >= 6 ? "· 译对了" : "· 还差一点，看看下面的参考译文");
                                var sb = new System.Text.StringBuilder();
                                if (g.Hits != null && g.Hits.Count > 0)
                                    sb.Append("命中要点：").Append(string.Join("；", g.Hits.ToArray())).Append("\n\n");
                                if (g.Misses != null && g.Misses.Count > 0)
                                    sb.Append("漏译/欠准：").Append(string.Join("；", g.Misses.ToArray())).Append("\n\n");
                                if (!string.IsNullOrEmpty(g.Comment))
                                    sb.Append("总评：").Append(g.Comment).Append("\n\n");
                                if (!string.IsNullOrEmpty(g.Better))
                                    sb.Append("参考译法：").Append(g.Better).Append("\n\n");
                                if (!string.IsNullOrEmpty(trans.Reference))
                                    sb.Append("整段参考译文：\n").Append(trans.Reference);
                                rtbResult.Text = sb.ToString();
                                // #149：结果区原来按「输入框 + 按钮」的高度画，正好把「关闭」整块盖住
                                // （控件后加 = z-order 更靠后 = 被压在下面），用户看到的就是「没有关闭按钮」。
                                // 现在：趁屏幕还有余量把窗口往下加高（上限仍是 75%），按钮钉在窗口底部，结果区只占按钮上方。
                                int grow = Math.Max(0, Math.Min(360, capH - form.Height));
                                if (grow > 0)
                                {
                                    form.Height = form.Height + grow;
                                    form.PlaceBottomRight(wa);
                                }
                                int btnTop = form.Height - PAD_BOTTOM - btnH;
                                btnClose.Top = btnTop;
                                int resH = btnTop - 8 - rtbResult.Top;
                                if (resH < 80) resH = 80;
                                rtbResult.Height = resH;
                                // #150：结果框高度对齐整行 —— RichEdit 从顶部逐行绘制，框高不是行高整数倍时
                                // 最后一行只露半截（用户截图里那个「比」字被切掉一半，看着像内容没显示完）。
                                // 行高必须实测（相邻两行首字符的 Y 差），Font.Height 只有 18px 而真实行距 26px。
                                try
                                {
                                    if (rtbResult.TextLength > 0 && rtbResult.Lines.Length > 1)
                                    {
                                        int i0 = rtbResult.GetFirstCharIndexFromLine(0);
                                        int i1 = rtbResult.GetFirstCharIndexFromLine(1);
                                        if (i0 >= 0 && i1 > i0)
                                        {
                                            int offY = rtbResult.GetPositionFromCharIndex(i0).Y;      // RichEdit 内部首行上边距
                                            int lineAdv = rtbResult.GetPositionFromCharIndex(i1).Y - offY;
                                            if (lineAdv > 0 && resH > offY + lineAdv)
                                            {
                                                int lines = (resH - offY) / lineAdv;
                                                int snapped = offY + lines * lineAdv;
                                                if (snapped >= 80) rtbResult.Height = snapped;
                                            }
                                        }
                                    }
                                }
                                catch { }
                                rtbResult.Visible = true;
                                btnClose.Visible = true;
                                rtbResult.BringToFront();
                                btnClose.BringToFront();
                                btnClose.Focus();
                            }));
                        }
                        catch { }
                    });
                };

                System.Windows.Forms.Timer timer = null;
                if (timeoutMs > 0)
                {
                    timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                    timer.Tick += (s, e) =>
                    {
                        timer.Stop();
                        finish(-1);
                        form.Close();
                    };
                    timer.Start();
                }

                form.FormClosed += (s, e) =>
                {
                    timer?.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    form.Dispose();
                    // #140 教训：被别的弹窗顶掉 / 被 Esc 关掉时也要放行学习线程，否则 done.WaitOne() 永久阻塞
                    finish(-1);
                };

                // #140：这是要用户输入的交互弹窗，必须带 Interactive 标记，否则 ShowMessage 会把它直接关掉
                form.Tag = new PopupState
                {
                    Timer = timer, TotalMs = timeoutMs, StartedAt = DateTime.Now,
                    PausedRemainingMs = -1, Interactive = true
                };

                _isHidden = false;
                _current = form;
                form.Show();
                form.BringToFront();
                txtInput.Focus();
                form.BeginInvoke(new Action(() => { form.TopMost = true; form.BringToFront(); }));
            }));
        }

        /// <summary>整段英译汉「最近一次得分」：关闭按钮要拿它算 attempted/correct。</summary>
        private static double _transLastScore = -1;

        /// <summary>在内嵌面板中展示一道测验题（2026-07-21）。</summary>
        /// <summary>在内嵌面板中展示一道测验题。返回该题所需内容高度（2026-08-08 改为返回 int，供面板自适应高度）。</summary>
        private static int ShowQuizInPanel(Panel panel,
            List<Model.Ai.EssayQuestion> questions, int idx,
            Font fontQ, Font fontQB, Font fontS,
            Action<int> onAnswer, Action onNext,
            int reservedW = 0)
        {
            panel.Controls.Clear();
            var q = questions[idx];
            int pad = 8;
            int cw = panel.ClientSize.Width - pad * 2 - reservedW;   // reservedW：面板滚动条预留宽

            // 题目标签
            string qText = "Q" + (idx + 1) + ". " + q.Question;
            int qH = MeasureH(qText, fontQB, cw);
            var lblQ = new Label
            {
                Text = qText, AutoSize = false, Size = new Size(cw, qH),
                Location = new Point(pad, 8),
                ForeColor = Color.FromArgb(220, 220, 255),
                Font = fontQB, BackColor = Color.Transparent
            };
            panel.Controls.Add(lblQ);

            // 答案状态标签：固定尺寸结果条（按最长错误消息量定高度），位于题目下方、选项上方。
            // 旧版与第一个选项按钮同 y 且按钮后 Add 在上层 → 结果文字被按钮盖住；此布局从根上消除重叠。
            string resultMsg = "✗ 正确答案是 X — 在上面短文里找找对应的部分";
            int resultStripH = MeasureH(resultMsg, fontS, cw);
            var lblResult = new Label
            {
                Text = "", AutoSize = false,
                Size = new Size(cw, resultStripH),
                Location = new Point(pad, 8 + qH + 6),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = fontS, BackColor = Color.Transparent, Visible = false
            };
            panel.Controls.Add(lblResult);
            lblResult.BringToFront();

            // 选项按钮（从结果条下方开始纵向堆叠）
            int startBtnY = 8 + qH + 6 + resultStripH + 4;
            int btnY = startBtnY;
            int btnW = cw - 16;
            List<Button> choiceBtns = new List<Button>();
            bool answered = false;

            for (int i = 0; i < q.Choices.Count; i++)
            {
                string label = (char)('A' + i) + ". " + q.Choices[i];
                // 先建按钮拿到它自己的可用宽度再量行高：Button 的边框+默认内边距（高 DPI 下更宽）
                // 会吃掉可用宽度，之前用 btnW-16 量出的行数常比实际渲染少一行，第二行被下沿裁掉
                // （2026-10-28：用户截图里 B 选项第二行被压到 C 选项上就是这个原因）
                var b = new Button
                {
                    Text = label, Size = new Size(btnW, 38),
                    Location = new Point(pad + 8, btnY),
                    BackColor = Color.FromArgb(44, 44, 60),
                    ForeColor = Color.FromArgb(200, 200, 200),
                    FlatStyle = FlatStyle.Flat, Font = fontS,
                    TextAlign = ContentAlignment.MiddleLeft
                };
                b.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 90);

                // 量行高必须用「按钮自己绘图时用的那个 DC」：
                // 静态 TextRenderer.MeasureText(...) 取的是屏幕 DC（GetDC(NULL)），在
                // 高 DPI / 缩放比例非 100% 的机器上它和窗口 DC 的 DPI 未必一致 ——
                // 一旦量出的字宽比实际绘制的小，就会量成 1 行、实际画出 2 行，第二行被按钮下沿裁掉
                // （2026-10-29 用户报的 D 选项「prevention.」只露一半就是这个：
                //   按钮高 38=1 行，实际渲染 2 行）。
                // 同时多留 18px 保守量（比按钮真实文字区再窄 18px 量一次，取更高者），
                // 吸收 GDI 取整/字体 hinting 在临界宽度上的抖动 —— 宁可按钮高 4px，也不能裁字。
                panel.Controls.Add(b);
                int measureW = Math.Max(40, b.ClientSize.Width - 14);
                int labelH;
                using (var mg = b.CreateGraphics())
                {
                    int h1 = TextRenderer.MeasureText(mg, label, fontS,
                        new Size(measureW, 9999),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                    int h2 = TextRenderer.MeasureText(mg, label, fontS,
                        new Size(Math.Max(40, measureW - 12), 9999),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                    labelH = Math.Max(h1, h2);
                }
                // 记录每个选项的量算结果（用户复现时 popup.log 里能直接看到「量成几行 / 按钮多高」）
                try
                {
                    using (var ng = b.CreateGraphics())
                    {
                        PopupForm.LogPopup("QUIZOPT", string.Format(
                            "i={0} clientW={1} measureW={2} natW={3} labelH={4} bH={5} text={6}",
                            i, b.ClientSize.Width, measureW,
                            TextRenderer.MeasureText(ng, label, fontS).Width, labelH, Math.Max(38, labelH + 14),
                            label.Length > 40 ? label.Substring(0, 40) : label));
                    }
                }
                catch { }
                int bH = Math.Max(38, labelH + 14);
                b.Height = bH;
                int cIdx = i;
                b.Click += (s, e) =>
                {
                    if (answered) return;
                    answered = true;
                    // attempted counted by onAttempt callback
                    bool correct2 = (cIdx == q.Answer);

                    // 高亮：绿=正确，红=选错
                    foreach (var cb in choiceBtns)
                    {
                        int bi = choiceBtns.IndexOf(cb);
                        if (bi == q.Answer)
                        {
                            cb.Enabled = false;
                            cb.BackColor = Color.FromArgb(0, 100, 50);
                            cb.ForeColor = Color.FromArgb(0, 255, 136);
                        }
                        else if (bi == cIdx && !correct2)
                        {
                            cb.Enabled = false;
                            cb.BackColor = Color.FromArgb(100, 20, 40);
                            cb.ForeColor = Color.FromArgb(255, 51, 85);
                        }
                        else
                        {
                            cb.Enabled = false;
                        }
                    }

                    // 结果反馈
                    lblResult.Visible = true;
                    onAnswer(cIdx);
                    if (correct2)
                    {
                        lblResult.Text = "✓ 正确！";
                        lblResult.ForeColor = Color.FromArgb(0, 255, 136);
                    }
                    else
                    {
                        lblResult.Text = "✗ 正确答案是 " + (char)('A' + q.Answer) + " — 在上面短文里找找对应的部分";
                        lblResult.ForeColor = Color.FromArgb(255, 130, 100);
                    }

                    // 延迟进入下一题
                    var delay = new System.Windows.Forms.Timer { Interval = correct2 ? 1500 : 3500 };
                    delay.Tick += (s2, e2) => { delay.Stop(); delay.Dispose(); onNext(); };
                    delay.Start();
                };
                choiceBtns.Add(b);
                btnY += bH + 4;
            }

            // 诊断（2026-10-29）：把 DPI / 字体行高 / 每个选项的量得高与实际高写进 popup.log，
            // 万一还有「量 1 行画 2 行」的机器，日志能直接定位是 DC 的 DPI 不一致还是字体问题
            try
            {
                using (var dg = panel.CreateGraphics())
                {
                    PopupForm.LogPopup("QUIZ", string.Format(
                        "dpi={0} gfxDpi={1} fontH={2} fontPt={3} panelW={4} qH={5} contentH={6}",
                        panel.DeviceDpi, dg.DpiX, fontS.Height, fontS.Size, panel.ClientSize.Width, qH, btnY + 8));
                }
            }
            catch { }

            // 返回该题所需内容高（顶部8 + 题目 + 结果条 + 选项 + 底部8）
            return btnY + 8;
        }

        /// <summary>
        /// 把「逐题所选下标」序列化成 JSON（2026-10-28）：[{"i":1,"pick":2,"ans":0,"ok":false}, ...]
        /// i 从 1 开始（与仪表盘 Q1/Q2 编号一致）；只记录真正作答过的题。
        /// </summary>
        private static string BuildChoiceAnswersJson(List<int> picks, List<Model.Ai.EssayQuestion> questions)
        {
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var list = new List<object>();
                for (int i = 0; i < picks.Count; i++)
                {
                    int ans = (questions != null && i < questions.Count) ? questions[i].Answer : -1;
                    list.Add(new { i = i + 1, pick = picks[i], ans = ans, ok = picks[i] == ans });
                }
                return jss.Serialize(list);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("BuildChoiceAnswersJson: " + ex.Message); return "[]"; }
        }

        /// <summary>
        /// 把「逐空填写的词」序列化成 JSON（2026-10-28）：[{"i":1,"pick":"brick","ans":"brick","ok":true}, ...]
        /// i = 空号（从 1 开始）；pick 为 null/空串表示该空没填。
        /// </summary>
        private static string BuildWriteAnswersJson(string[] picks, string[] answers)
        {
            try
            {
                var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
                var list = new List<object>();
                if (picks != null)
                {
                    for (int i = 0; i < picks.Length; i++)
                    {
                        string p = picks[i] ?? "";
                        string a = (answers != null && i < answers.Length) ? (answers[i] ?? "") : "";
                        list.Add(new { i = i + 1, pick = p, ans = a, ok = p.Length > 0 && p == a });
                    }
                }
                return jss.Serialize(list);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("BuildWriteAnswersJson: " + ex.Message); return "[]"; }
        }

        /// <summary>测验结束摘要（2026-07-21）。</summary>
        private static void ShowQuizSummary(Panel panel, int correct, int attempted, Font font)
        {
            panel.Controls.Clear();
            string msg;
            Color msgColor;
            if (attempted == 0)
            {
                msg = "你跳过了测验，短文阅读已完成";
                msgColor = Color.FromArgb(160, 160, 180);
            }
            else if (correct == attempted)
            {
                msg = "全部正确！" + attempted + "/" + attempted + "  🎉";
                msgColor = Color.FromArgb(0, 255, 136);
            }
            else
            {
                msg = "阅读完成 — " + correct + "/" + attempted + " 题正确，字词掌握度已自动调整";
                msgColor = Color.FromArgb(255, 200, 100);
            }
            int mH = MeasureH(msg, font, panel.ClientSize.Width - 16);
            var lbl = new Label
            {
                Text = msg, AutoSize = false,
                Size = new Size(panel.ClientSize.Width - 16, mH),
                Location = new Point(8, (panel.ClientSize.Height - mH) / 2),
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = msgColor, Font = font,
                BackColor = Color.Transparent
            };
            panel.Controls.Add(lbl);
        }

        public static void ToggleVisibility()
        {
            if (_current == null || _current.IsDisposed) return;

            var state = _current.Tag as PopupState;
            if (_isHidden)
            {
                // 重新显示：恢复剩余时间
                if (state?.Timer != null && state.PausedRemainingMs > 0)
                {
                    // #155：TotalMs 必须跟着剩余时间走，否则每按一次 Alt+H 隐藏+恢复，超时都被重置回满
                    state.TotalMs = state.PausedRemainingMs;
                    state.Timer.Interval = state.PausedRemainingMs;
                    state.Timer.Start();
                    state.StartedAt = DateTime.Now;
                    state.PausedRemainingMs = -1;
                }
                _current.Show();
                _isHidden = false;
            }
            else
            {
                // 隐藏：停止 Timer，记录剩余时间
                if (state?.Timer != null)
                {
                    state.Timer.Stop();
                    int elapsed = (int)(DateTime.Now - state.StartedAt).TotalMilliseconds;
                    state.PausedRemainingMs = Math.Max(1000, state.TotalMs - elapsed);
                }
                _current.Hide();
                _isHidden = true;
            }
        }

        /// <summary>
        /// 重新显示当前被隐藏的弹窗（Alt+H 手动隐藏，或单词/测验弹窗超时自动收起）。
        /// 返回 true 表示确实恢复了被隐藏的弹窗；false 表示当前没有可恢复的弹窗。
        /// </summary>
        public static bool ResumeCurrentPopup()
        {
            if (_current == null || _current.IsDisposed) return false;
            if (!_isHidden) return false;   // 弹窗本来就在屏幕上，无需恢复
            ToggleVisibility();
            return true;
        }

        /// <summary>
        /// 关闭当前活跃弹窗（供外部 Stop 调用）
        /// </summary>
        public static void CloseCurrent()
        {
            if (_current != null && !_current.IsDisposed)
            {
                try { _current.Close(); } catch { }
            }
        }

        /// <summary>
        /// 惊喜复习弹窗 —— 3 选项 + 60 秒超时
        /// 与 ShowQuizPopup 结构相同但超时更短，样式略有区分
        /// </summary>
        public static void ShowSurpriseQuizPopup(string title, string question,
            string[] choices, Action<int> callback, int timeoutMs = TIMEOUT_SURPRISE)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                int formW = 500, padX = 20, padTop = 14;
                int cw = formW - padX * 2;

                // 预计算标题 + 题目高度
                int hTitle = string.IsNullOrEmpty(title) ? 0 :
                    TextRenderer.MeasureText(title, FONT_BTN,
                        new Size(cw, 9999),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                int hQuestion = string.IsNullOrEmpty(question) ? 0 :
                    TextRenderer.MeasureText(question, FONT_WORD,
                        new Size(cw, 9999),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;

                // 按钮区域：高度按文字实测自适应（长释义自动换行完整显示），最小 42px
                int btnGap = 8;
                int btnW = cw;
                int[] btnHs = new int[choices.Length];
                int btnAreaH = (choices.Length - 1) * btnGap;
                for (int i = 0; i < choices.Length; i++)
                {
                    int th = string.IsNullOrEmpty(choices[i]) ? 0 :
                        TextRenderer.MeasureText(choices[i], FONT_BTN,
                            new Size(btnW - 24, 9999),
                            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                    btnHs[i] = Math.Max(42, th + 14);
                    btnAreaH += btnHs[i];
                }

                int contentH = padTop
                    + (hTitle > 0 ? hTitle + 6 : 0)
                    + (hQuestion > 0 ? hQuestion + 14 : 0)
                    + btnAreaH
                    + 20;

                int formH = contentH;
                bool needsScroll = contentH > (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85);
                formH = Math.Min(formH, (int)(Screen.PrimaryScreen.WorkingArea.Height * 0.85));
                formH = Math.Max(formH, 180);

                var form = new PopupForm(formW, formH, "ToastFish");

                // 内容超出屏高时启用滚动，选项不会被截断
                if (needsScroll)
                {
                    form.AutoScroll = true;
                    form.AutoScrollMinSize = new Size(formW - SystemInformation.VerticalScrollBarWidth, contentH);
                }

                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                // #155：任何关闭路径只回调一次，且先回调再 Close()（Close 同步触发 FormClosed 的 finish(-1)）
                bool finished = false;
                Action<int> finish = rr => { if (finished) return; finished = true; callback(rr); };

                int y = padTop;

                // 标题（惊喜复习用偏暖色调区分）
                if (!string.IsNullOrEmpty(title))
                {
                    var tlbl = NewFixedLabel(title,
                        Color.FromArgb(255, 200, 100), FONT_BTN, padX, y, cw, hTitle);
                    form.Controls.Add(tlbl);
                    y += hTitle + 6;
                }

                // 题目正文（稍大字体突出显示）
                if (!string.IsNullOrEmpty(question))
                {
                    var qlbl = NewFixedLabel(question,
                        Color.White, FONT_WORD, padX, y, cw, hQuestion);
                    form.Controls.Add(qlbl);
                    y += hQuestion + 14;
                }

                // 选项按钮（垂直堆叠，高度自适应）
                for (int i = 0; i < choices.Length; i++)
                {
                    int idx = i;
                    var btn = new Button
                    {
                        Text = choices[i],
                        Location = new Point(padX, y),
                        Size = new Size(btnW, btnHs[i]),
                        BackColor = Color.FromArgb(51, 51, 51),
                        ForeColor = Color.White,
                        FlatStyle = FlatStyle.Flat,
                        Font = FONT_BTN,
                        TextAlign = ContentAlignment.MiddleLeft,
                        Padding = new Padding(12, 0, 0, 0),
                        TabStop = false,   // 不参与焦点，避免空格/回车误触（issue #1）
                        Tag = idx
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                    btn.MouseEnter += (s, e) =>
                    {
                        btn.BackColor = Color.FromArgb(80, 60, 30);
                    };
                    btn.MouseLeave += (s, e) =>
                    {
                        btn.BackColor = Color.FromArgb(51, 51, 51);
                    };
                    btn.Click += (s, e) => { MarkAnswered(form); finish(idx); form.Close(); };
                    form.Controls.Add(btn);
                    y += btnHs[i] + btnGap;
                }

                var timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                timer.Tick += (s, e) => { timer.Stop(); finish(-1); form.Close(); };
                timer.Start();
                // #155：惊喜复习窗是交互窗，缺 Interactive 会被 ShowMessage 当普通弹窗关掉，回调永不触发、_surpriseInProgress 永真
                form.Tag = new PopupState { Timer = timer, TotalMs = timeoutMs, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                form.FormClosed += (s, e) =>
                {
                    timer.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    if (!finished) finish(-1);
                    form.Dispose();
                };

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
            }));
        }

        /// <summary>
        /// 15选10 完形填空弹窗（2026-07-22 新增）。
        /// 短文含 10 个空，15 个候选词（10正确+5干扰），点词填入空位。
        /// callback(attempted << 16 | correct) —— 与 ShowEssayPopup 的测验回调签名一致。
        /// </summary>
        public static void ShowClozePopup(ClozeResult cloze, List<string> highlightWords,
            Action<int> callback, int timeoutMs = TIMEOUT_READING,
            Action<string> answersSink = null)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                var wa = Screen.PrimaryScreen.WorkingArea;
                int pad = 10;
                int cw = Math.Min(680, wa.Width - 40);
                int formW = cw;
                int passageW = cw - 2 * pad;

                // 字体
                var fontPassage = new Font("Microsoft YaHei UI", 12, FontStyle.Regular);
                var fontPassageB = new Font("Microsoft YaHei UI", 12, FontStyle.Bold);
                var fontWord = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);
                var fontSmall = new Font("Microsoft YaHei UI", 9, FontStyle.Regular);
                var fontTitle = new Font("Microsoft YaHei UI", 13, FontStyle.Bold);
                var fontCN = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);

                // 计算正确词数量（决定提交门槛）
                int correctWordCount = 0;
                for (int b = 0; b < 10; b++)
                    if (cloze.Candidates.Exists(c => c.Blank == b)) correctWordCount++;
                int minToSubmit = Math.Max(correctWordCount - 1, correctWordCount >= 6 ? 6 : correctWordCount);

                // === 提前声明闭包变量 ===
                RichTextBox rtb = null;
                Button submitBtn = null;
                Button translateBtn = null;
                Label subtitleLbl = null;
                RichTextBox translateLbl = null;   // 翻译区（RTB 支持内容超高时自身滚动）
                Label blankLabel = null; Label candLabel = null;
                TableLayoutPanel blankPanel = null; FlowLayoutPanel candPanel = null;
                int blankHintH = 0; int candHintH = 0;
                System.Windows.Forms.Timer clTimer = null;
                Button[] blankBtns = new Button[10];
                List<Button> candBtns = new List<Button>();
                var usedCandidates = new HashSet<int>();
                // 填空状态全交给 ClozeState（#122）：两个填空弹窗共用同一套「填入/撤销/判分」
                var st = new ClozeState(10);

                for (int b = 0; b < 10; b++)
                {
                    var c = cloze.Candidates.Find(x => x.Blank == b);
                    st.Correct[b] = c != null ? c.Word : null;
                }

                // 空位标记格式：{0}=填入的词，{1}=1-based 序号。
                // Build 与 Paint 共用同一套串（Trim 后就是搜索串），避免 #113 那种「写了却没高亮」。
                const string FMT_FILLED = " [{0}] ";
                const string FMT_SEL = " {{_{1}_}} ";
                const string FMT_EMPTY = " ___{1}___ ";

                string BuildPassage() => ClozeUi.BuildPassage(cloze.Text, st.Filled, st.Selected, FMT_FILLED, FMT_SEL, FMT_EMPTY);
                // 15选10 不按对错改色（提交后看空位按钮上的红/绿即可）
                void RenderPassage() => ClozeUi.PaintPassage(rtb, fontPassage, BuildPassage(), st, FMT_FILLED, FMT_SEL, FMT_EMPTY, markWrong: false);
                void RefreshBlankBtns() => ClozeUi.RefreshBlankButtons(blankBtns, st);

                void RefreshSubmitBtn()
                {
                    if (st.Submitted)
                    {
                        int corr = st.CountCorrect();
                        submitBtn.Text = corr + "/" + correctWordCount + " 正确  —  点击关闭";
                        submitBtn.BackColor = Color.FromArgb(0, 100, 70);
                        submitBtn.ForeColor = Color.FromArgb(180, 255, 200);
                        submitBtn.Enabled = true;
                    }
                    else if (st.FilledCount >= minToSubmit)
                    {
                        submitBtn.Text = "✓ 提交答案（已填 " + st.FilledCount + " / 需≥" + minToSubmit + "）";
                        submitBtn.BackColor = Color.FromArgb(0, 120, 80);
                        submitBtn.ForeColor = Color.FromArgb(200, 255, 220);
                        submitBtn.Enabled = true;
                    }
                    else
                    {
                        submitBtn.Text = "提交答案（已填 " + st.FilledCount + " / 需≥" + minToSubmit + "）";
                        submitBtn.BackColor = Color.FromArgb(60, 60, 60);
                        submitBtn.ForeColor = Color.FromArgb(140, 140, 140);
                        submitBtn.Enabled = false;
                    }
                }

                void UpdateSubtitle()
                {
                    subtitleLbl.Text = "已填: " + st.FilledCount + "/" + correctWordCount;
                    subtitleLbl.ForeColor = st.FilledCount >= minToSubmit
                        ? Color.FromArgb(0, 255, 136)
                        : Color.FromArgb(200, 180, 120);
                }

                void ClearSelection()
                {
                    st.Selected = -1;
                }

                // === 构建 UI ===
                int titleH = 32;
                blankHintH = MeasureH("空位（点选后→再点候选词填入；再点已填空位可撤销）：", fontSmall, passageW) + 3;
                candHintH = MeasureH("候选词（点选后→再点空位填入；也可先点空位→再点候选词）：", fontSmall, passageW) + 3;
                int blankBarH = 62;   // 5 列 × 2 行固定网格（#113：按钮只显示序号，填词后不再撑宽被裁）
                int candBarH = 130;
                int statusH = 28;
                int submitBtnH = 38;
                // 先建 RTB 给 BuildPassage 量文本用（后面 recreate）
                int passageMaxH = CapH() - titleH - pad - (blankHintH + 1 + blankBarH + 6 + candHintH + 1 + candBarH + 4 + statusH + 6 + submitBtnH) - pad;
                string passageText = BuildPassage();
                int passageRealH = MeasureH(passageText, fontPassage, passageW - 24) + 50;
                int passageH = Math.Min(passageRealH, passageMaxH);
                int formH = titleH + pad + passageH + 6 + blankHintH + 1 + blankBarH + 6 + candHintH + 1 + candBarH + 4 + statusH + 6 + submitBtnH + pad;
                Action ResizeForPassage = null;

                var form = new PopupForm(formW, formH, "ToastFish - 15选10 完形填空", back: Color.FromArgb(32, 32, 48), fore: Color.FromArgb(230, 230, 230));
                form.PlaceBottomRight();

                // #155：finish 守卫 —— 任何关闭路径只回调一次，且先回调再 Close()
                bool finished = false;
                Action<int> finish = rr => { if (finished) return; finished = true; callback(rr); };

                // 1. 标题
                int y = pad;
                form.Controls.Add(new Label
                {
                    Text = "15选10 完形填空  —  从下方候选词中选词填入短文空位",
                    Font = fontTitle,
                    ForeColor = Color.FromArgb(255, 200, 100),
                    AutoSize = true,
                    Location = new Point(pad, y)
                });
                y += titleH;

                // 2. 短文 RichTextBox
                rtb = new RichTextBox
                {
                    Location = new Point(pad, y),
                    Size = new Size(passageW, passageH),
                    Font = fontPassage,
                    ReadOnly = true,
                    BorderStyle = BorderStyle.None,
                    BackColor = Color.FromArgb(31, 31, 40),
                    ForeColor = Color.FromArgb(210, 210, 210),
                    ScrollBars = (passageRealH > passageMaxH) ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.None,
                    TabStop = false,
                    DetectUrls = false,
                    WordWrap = true
                };
                rtb.RightMargin = passageW - 24;
                form.Controls.Add(rtb);
                AttachWordLookup(rtb);   // 点击任意单词查有道词典（悬停变手型）
                y += passageH + 6;

                // 3. 空位导航条
                string blankHint = "空位（点选后→再点候选词填入；再点已填空位可撤销）：";
                blankHintH = MeasureH(blankHint, fontSmall, passageW) + 2;
                blankLabel = new Label
                {
                    Text = blankHint,
                    Font = fontSmall,
                    ForeColor = Color.FromArgb(160, 160, 160),
                    AutoSize = false,
                    Size = new Size(passageW, blankHintH),
                    Location = new Point(pad, y)
                };
                form.Controls.Add(blankLabel);
                y += blankHintH + 1;

                // 固定 5 列 × 2 行网格（#113）：FlowLayoutPanel + 定宽按钮在填入长单词后按钮变宽，
                // 超出面板的部分会被直接裁掉（WrapContents=false 且无滚动条），空位 6~10 就点不到了。
                blankPanel = new TableLayoutPanel
                {
                    Location = new Point(pad, y),
                    Size = new Size(passageW, blankBarH),
                    BackColor = Color.FromArgb(28, 28, 42),
                    ColumnCount = 5,
                    RowCount = 2,
                    Margin = new Padding(0),
                    Padding = new Padding(0)
                };
                for (int c = 0; c < 5; c++)
                    blankPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20f));
                blankPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
                blankPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
                for (int b = 0; b < 10; b++)
                {
                    int bi = b;
                    var btn = new Button
                    {
                        Text = (b + 1).ToString(),
                        Dock = DockStyle.Fill,
                        BackColor = Color.FromArgb(44, 44, 60),
                        ForeColor = Color.FromArgb(180, 180, 180),
                        FlatStyle = FlatStyle.Flat,
                        Font = fontSmall,
                        Margin = new Padding(2)
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 100);
                    btn.Click += (s2, e2) =>
                    {
                        if (st.Submitted) return;
                        if (st.Filled[bi] != null)
                        {
                            // 撤销填入 — 用存储索引定位
                            int cIdx2 = st.FilledCandIdx[bi];
                            string undo = st.Filled[bi];
                            st.Filled[bi] = null;
                            st.FilledCandIdx[bi] = -1;
                            st.FilledCount--;
                            if (cIdx2 >= 0 && cIdx2 < candBtns.Count && usedCandidates.Contains(cIdx2))
                            {
                                usedCandidates.Remove(cIdx2);
                                var cb = candBtns[cIdx2];
                                cb.BackColor = Color.FromArgb(44, 44, 64);
                                cb.ForeColor = Color.FromArgb(200, 220, 255);
                                cb.Enabled = true;
                            }
                            ClearSelection();
                        }
                        else
                        {
                            // 选中此空位
                            st.Selected = (st.Selected == bi) ? -1 : bi;
                        }
                        RenderPassage();
                        ResizeForPassage();
                        RefreshBlankBtns();
                        RefreshSubmitBtn();
                        UpdateSubtitle();
                    };
                    blankPanel.Controls.Add(btn, b % 5, b / 5);
                    blankBtns[b] = btn;
                }
                form.Controls.Add(blankPanel);
                y += blankBarH + 6;

                // 4. 候选词按钮
                string candHint = "候选词（点选后→再点空位填入；也可先点空位→再点候选词）：";
                candHintH = MeasureH(candHint, fontSmall, passageW) + 2;
                candLabel = new Label
                {
                    Text = candHint,
                    Font = fontSmall,
                    ForeColor = Color.FromArgb(160, 160, 160),
                    AutoSize = false,
                    Size = new Size(passageW, candHintH),
                    Location = new Point(pad, y)
                };
                form.Controls.Add(candLabel);
                y += candHintH + 1;

                candPanel = new FlowLayoutPanel
                {
                    Location = new Point(pad, y),
                    Size = new Size(passageW, candBarH),
                    AutoScroll = true,
                    BackColor = Color.FromArgb(28, 28, 42),
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true
                };
                for (int i = 0; i < cloze.Candidates.Count; i++)
                {
                    int ci = i;
                    string wrd = cloze.Candidates[i].Word;
                    int bw = Math.Max(68, TextRenderer.MeasureText(wrd, fontWord).Width + 16);
                    var btn = new Button
                    {
                        Text = wrd,
                        Size = new Size(bw, 34),
                        BackColor = Color.FromArgb(44, 44, 64),
                        ForeColor = Color.FromArgb(200, 220, 255),
                        FlatStyle = FlatStyle.Flat,
                        Font = fontWord,
                        Margin = new Padding(3)
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 120);
                    btn.Click += (s2, e2) =>
                    {
                        if (st.Submitted) return;
                        if (usedCandidates.Contains(ci)) return;

                        // 找到目标空位
                        int target = st.Selected;
                        if (target < 0 || st.Filled[target] != null)
                        {
                            // 无有效选中空位 → 找第一个未填的
                            target = -1;
                            for (int b = 0; b < 10; b++)
                            { if (st.Filled[b] == null) { target = b; break; } }
                        }
                        if (target < 0) return;

                        // 填空
                        st.Filled[target] = wrd;
                        st.FilledCandIdx[target] = ci;
                        usedCandidates.Add(ci);
                        btn.BackColor = Color.FromArgb(60, 60, 60);
                        btn.ForeColor = Color.FromArgb(100, 100, 100);
                        btn.Enabled = false;
                        st.FilledCount++;
                        ClearSelection();

                        RenderPassage();
                        ResizeForPassage();
                        RefreshBlankBtns();
                        RefreshSubmitBtn();
                        UpdateSubtitle();
                    };
                    candPanel.Controls.Add(btn);
                    candBtns.Add(btn);
                }
                form.Controls.Add(candPanel);
                y += candBarH + 4;

                // 5. 状态栏
                subtitleLbl = new Label
                {
                    Text = "已填: 0/" + correctWordCount,
                    Font = new Font("Microsoft YaHei UI", 10, FontStyle.Bold),
                    ForeColor = Color.FromArgb(200, 180, 120),
                    AutoSize = true,
                    Location = new Point(pad, y)
                };
                form.Controls.Add(subtitleLbl);

                translateBtn = new Button
                {
                    Text = "显示翻译",
                    Size = new Size(80, 24),
                    Location = new Point(passageW - 70, y - 2),
                    BackColor = Color.FromArgb(50, 50, 70),
                    ForeColor = Color.FromArgb(180, 180, 200),
                    FlatStyle = FlatStyle.Flat,
                    Font = fontSmall
                };
                translateBtn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 110);
                translateBtn.Click += (s2, e2) =>
                {
                    if (translateLbl == null)
                    {
                        // 翻译高度 = min(测量高, 75% 上界内可用区)；超限时翻译区自身滚动，保证不越出窗体底
                        int measured = TextRenderer.MeasureText(cloze.TextCN ?? "", fontCN,
                            new Size(passageW - 10, 9999),
                            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 10;
                        int available = CapH() - (submitBtn.Top + submitBtnH + 6 + pad);
                        int transH = Math.Max(60, Math.Min(measured, available));
                        translateLbl = new RichTextBox
                        {
                            Text = cloze.TextCN ?? "",
                            Font = fontCN,
                            ForeColor = Color.FromArgb(160, 160, 180),
                            BackColor = Color.FromArgb(32, 32, 48),
                            BorderStyle = BorderStyle.None,
                            ReadOnly = true,
                            DetectUrls = false,
                            ScrollBars = measured > available ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.None,
                            Size = new Size(passageW - 10, transH),
                            Location = new Point(pad, submitBtn.Top + submitBtnH + 6)
                        };
                        form.Controls.Add(translateLbl);
                        int newH = Math.Min(submitBtn.Top + submitBtnH + 6 + transH + pad, CapH());
                        form.Height = newH;
                        form.Top = Math.Max(0, wa.Bottom - newH - 20);
                    }
                    else
                    {
                        form.Controls.Remove(translateLbl);
                        translateLbl.Dispose();
                        translateLbl = null;
                        // 恢复到自适应高度
                        int newH = submitBtn.Top + submitBtnH + pad;
                        form.Height = Math.Min(newH, CapH());
                        form.Top = Math.Max(0, wa.Bottom - form.Height - 20);
                    }
                };
                form.Controls.Add(translateBtn);

                // 6. 提交按钮
                submitBtn = new Button
                {
                    Text = "提交答案（已填 0 / 需≥" + minToSubmit + "）",
                    Size = new Size(passageW, submitBtnH),
                    Location = new Point(pad, y + statusH + 6),
                    BackColor = Color.FromArgb(60, 60, 60),
                    ForeColor = Color.FromArgb(140, 140, 140),
                    FlatStyle = FlatStyle.Flat,
                    Font = new Font("Microsoft YaHei UI", 10, FontStyle.Bold),
                    Enabled = false
                };
                submitBtn.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 100);
                submitBtn.Click += (s2, e2) =>
                {
                    if (st.Submitted)
                    {
                        // 第二次点击 → 关闭（#155：先回调再关窗；attempted 用实际已填数，不是候选数）
                        int corr = st.CountCorrect();
                        clTimer?.Stop();
                        answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                        finish((st.FilledCount << 16) | corr);
                        form.Close();
                    }
                    else if (st.FilledCount >= minToSubmit)
                    {
                        // 提交 → 显示结果
                        st.Submitted = true;
                        st.Selected = -1;
                        // 禁用所有候选词按钮
                        foreach (var cb in candBtns) { cb.Enabled = false; }
                        // 显示得分
                        int corr = 0;
                        for (int b = 0; b < 10; b++)
                        {
                            int idx = st.FilledCandIdx[b];
                            if (idx >= 0 && idx < cloze.Candidates.Count && cloze.Candidates[idx].Blank == b)
                                corr++;
                        }
                        RenderPassage();
                        ResizeForPassage();
                        RefreshBlankBtns();
                        RefreshSubmitBtn();
                        UpdateSubtitle();
                        // 自动显示翻译（提交按钮下方）
                        if (translateLbl == null && !string.IsNullOrEmpty(cloze.TextCN))
                        {
                            int measured = TextRenderer.MeasureText(cloze.TextCN ?? "", fontCN,
                                new Size(passageW - 10, 9999),
                                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 10;
                            int available = CapH() - (submitBtn.Top + submitBtnH + 6 + pad);
                            int h = Math.Max(60, Math.Min(measured, available));
                            translateLbl = new RichTextBox
                            {
                                Text = cloze.TextCN ?? "",
                                Font = fontCN,
                                ForeColor = Color.FromArgb(160, 160, 180),
                                BackColor = Color.FromArgb(32, 32, 48),
                                BorderStyle = BorderStyle.None,
                                ReadOnly = true,
                                DetectUrls = false,
                                ScrollBars = measured > available ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.None,
                                Size = new Size(passageW - 10, h),
                                Location = new Point(pad, submitBtn.Top + submitBtnH + 8)
                            };
                            form.Controls.Add(translateLbl);
                            int newH = Math.Min(submitBtn.Top + submitBtnH + 6 + h + pad, CapH());
                            form.Height = newH;
                            form.Top = Math.Max(0, wa.Bottom - newH - 20);
                        }
                    }
                };
                form.Controls.Add(submitBtn);

                // 7. 初始渲染（先用初始 formH 渲染，ResizeForPassage 再精调）
                ResizeForPassage = () =>
                {
                    // 同步取真实渲染高（GetPositionFromCharIndex，需句柄已创建；ContentsResized 异步不可靠）
                    int realH = RealRtbHeight(rtb);
                    int useH = Math.Min(realH, passageMaxH);
                    rtb.Height = useH;
                    rtb.ScrollBars = (realH > passageMaxH) ? RichTextBoxScrollBars.Vertical : RichTextBoxScrollBars.None;
                    int ny = rtb.Top + useH + 6;
                    blankLabel.Top = ny;
                    blankPanel.Top = ny + blankHintH + 1;
                    candLabel.Top = blankPanel.Top + blankBarH + 6;
                    candPanel.Top = candLabel.Top + candHintH + 1;
                    subtitleLbl.Top = candPanel.Top + candBarH + 4;
                    translateBtn.Top = subtitleLbl.Top - 2;
                    submitBtn.Top = subtitleLbl.Top + statusH + 6;
                    // 窗体高度 = 提交按钮底；若翻译已显示，追加翻译高度（其高度已在创建时夹紧到 75% 内）
                    int bottomH = submitBtn.Top + submitBtnH + pad;
                    if (translateLbl != null)
                    {
                        translateLbl.Top = submitBtn.Top + submitBtnH + 6;
                        bottomH = submitBtn.Top + submitBtnH + 6 + translateLbl.Height + pad;
                    }
                    form.Height = Math.Min(bottomH, CapH());
                    form.Top = Math.Max(0, wa.Bottom - form.Height - 20);
                };
                // 前置句柄：ResizeForPassage 用 GetPositionFromCharIndex 同步取真高，必须先建句柄
                form.CreateControl();
                RenderPassage();
                ResizeForPassage();
                RefreshBlankBtns();
                RefreshSubmitBtn();

                // 8. 超时
                if (timeoutMs > 0)
                {
                    clTimer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                    clTimer.Tick += (s2, e2) =>
                    {
                        clTimer.Stop();
                        int corr = st.CountCorrect();
                        int att = st.FilledCount;
                        answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                        finish((att << 16) | corr);
                        form.Close();
                    };
                    clTimer.Start();
                }
                // #155：填空窗是交互窗，必须带 Interactive（否则 ShowMessage 顶掉它、等待方永久挂死）
                form.Tag = new PopupState { Timer = clTimer, TotalMs = timeoutMs, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                // 9. 清理
                form.FormClosed += (s2, e2) =>
                {
                    clTimer?.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    if (!finished) finish(-1);
                    form.Dispose();
                };

                _isHidden = false;
                _current = form;
                form.Show();
            }));
        }

        /// <summary>
        /// cloze4 选项位置重排（2026-11-09 #116）。
        /// 模型常把 20 个空的正确答案排出规律：EssayLog id 68/72/73/78/84 的 answer 序列是固定花纹
        /// （如 [2,0,3,1,0,2,1,3,...]、[0,3,1,2,...] 循环），id 99 更是 20 空里 16 个 D。
        /// 位置一旦有规律就等于泄题——不读文章、只按字母轮换也能全对。
        /// 做法：① 逐空把正确项换到「当前出现次数最少的字母位」，20 个空均摊成 5/5/5/5；
        ///       ② 其余三个干扰项再用随机置换打散，避免同一份数据的干扰项固定在同一位置。
        /// 正确项存的是**单词字符串**（correctWords[blank]），判分用字符串比对，所以只重排数组、不动判分。
        /// 种子取自短文内容 + 空位号：同一份数据每次打开顺序一致（可复现、便于回归），不同记录互不相同。
        /// </summary>
        internal static void ShuffleCloze4Options(string passage, Dictionary<int, string[]> blank2opt, string[] correctWords)
        {
            if (blank2opt == null || blank2opt.Count == 0) return;
            int[] slots = new int[4];
            foreach (int blank in blank2opt.Keys)
            {
                string[] arr = blank2opt[blank];
                if (arr == null || arr.Length < 2) continue;
                int seed = 17;
                unchecked
                {
                    seed = seed * 31 + blank;
                    string key = passage ?? "";
                    for (int i = 0; i < key.Length; i++) seed = seed * 31 + key[i];
                }
                var rnd = new Random(seed);

                // ① 正确项归位到当前最少被占用的字母位（并列时用随机数打散，避免总挑同一个）
                string correct = correctWords != null && blank >= 0 && blank < correctWords.Length
                    ? correctWords[blank] : null;
                int ci = correct == null ? -1 : Array.IndexOf(arr, correct);
                if (ci >= 0)
                {
                    // 在「当前最少被占用」的几个字母位里随机选一个——不能用固定顺序 argmin，
                    // 否则 20 个空会排出 A,D,C,B,A,D,C,B… 这种新周期，等于换个花样继续泄题。
                    int minVal = int.MaxValue;
                    var cand = new List<int>();
                    for (int s = 0; s < slots.Length; s++)
                    {
                        if (slots[s] < minVal) { minVal = slots[s]; cand.Clear(); cand.Add(s); }
                        else if (slots[s] == minVal) cand.Add(s);
                    }
                    int best = cand.Count > 0 ? cand[rnd.Next(cand.Count)] : -1;
                    if (best >= 0 && best < arr.Length && best != ci)
                    {
                        string tmp = arr[best]; arr[best] = arr[ci]; arr[ci] = tmp;
                        ci = best;
                    }
                    if (ci >= 0 && ci < slots.Length) slots[ci]++;
                    else ci = -1;   // 选项数不是 4 时只做打散、不参与均摊
                }

                // ② 干扰项打散（正确项所在位置 ci 固定不动）
                var others = new List<int>();
                for (int i = 0; i < arr.Length; i++) if (i != ci) others.Add(i);
                for (int i = others.Count - 1; i > 0; i--)
                {
                    int j = rnd.Next(i + 1);
                    int pa = others[i], pb = others[j];
                    string tmp2 = arr[pa]; arr[pa] = arr[pb]; arr[pb] = tmp2;
                }
            }
        }

        /// <summary>
        /// 考研英语 20空四选一 完形填空弹窗（2026-09-05）。
        /// 交互：点空位 → 底部显示该空的 4 个选项 → 点选项填入；全部填完（≥minToSubmit）提交计分。
        /// callback((attempted&lt;&lt;16) | correct)：attempted=已填数，correct=答对数。
        /// </summary>
        public static void ShowCloze4ChoicePopup(Cloze4Result cloze, List<string> highlightWords,
            Action<int> callback, int timeoutMs = TIMEOUT_READING,
            Action<string> answersSink = null)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                var wa = Screen.PrimaryScreen.WorkingArea;
                int pad = 10;
                int cw = Math.Min(680, wa.Width - 40);
                int formW = cw;
                int passageW = cw - 2 * pad;

                var fontPassage = new Font("Microsoft YaHei UI", 12, FontStyle.Regular);
                var fontPassageB = new Font("Microsoft YaHei UI", 12, FontStyle.Bold);
                var fontWord = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);
                var fontSmall = new Font("Microsoft YaHei UI", 9, FontStyle.Regular);
                var fontTitle = new Font("Microsoft YaHei UI", 13, FontStyle.Bold);
                var fontCN = new Font("Microsoft YaHei UI", 10, FontStyle.Regular);

                int blankCount = cloze.Questions.Count; // 实际有效空位数（≥15）
                int minToSubmit = Math.Max(blankCount - 5, 12);

                // === 提前声明闭包变量 ===
                RichTextBox rtb = null;
                Button submitBtn = null;
                Label subtitleLbl = null;
                Label blankLabel = null; Label optLabel = null;
                TableLayoutPanel blankPanel = null; TableLayoutPanel optPanel = null;
                int blankHintH = 0; int optHintH = 0;
                System.Windows.Forms.Timer clTimer = null;
                Button[] blankBtns = new Button[20];
                Button[] optBtns = new Button[4];
                var blank2opt = new Dictionary<int, string[]>();   // 空位下标(0~19) → 4 选项
                var st = new ClozeState(20);

                // 从 questions 提取 st.Correct + 选项（blank 1~20 → 下标 0~19）
                foreach (var q in cloze.Questions)
                {
                    int bi = q.Blank - 1;
                    if (bi < 0 || bi >= 20) continue;
                    if (q.Answer >= 0 && q.Answer < q.Options.Count)
                        st.Correct[bi] = q.Options[q.Answer];
                    blank2opt[bi] = q.Options.ToArray();
                }
                // 打乱每个空的选项顺序，消掉「正确答案按 A/B/C/D 轮换」这种位置泄题（#116）
                ShuffleCloze4Options(cloze.Text, blank2opt, st.Correct);

                const string FMT_FILLED = " 【{0}】 ";
                const string FMT_SEL = " 〔_{1}_〕 ";
                const string FMT_EMPTY = " ___{1}___ ";

                string BuildPassage() => ClozeUi.BuildPassage(cloze.Text, st.Filled, st.Selected, FMT_FILLED, FMT_SEL, FMT_EMPTY);
                // 提交后按对错上色，让用户直接在短文里看到填错的空
                void RenderPassage() => ClozeUi.PaintPassage(rtb, fontPassage, BuildPassage(), st, FMT_FILLED, FMT_SEL, FMT_EMPTY, markWrong: true);
                void RefreshBlankBtns() => ClozeUi.RefreshBlankButtons(blankBtns, st, b => blank2opt.ContainsKey(b));

                // 刷新选项区：显示当前选中空位的 4 个选项
                void RefreshOptions()
                {
                    string[] opts = (st.Selected >= 0 && blank2opt.ContainsKey(st.Selected)) ? blank2opt[st.Selected] : null;
                    for (int i = 0; i < 4; i++)
                    {
                        if (opts != null && i < opts.Length)
                        {
                            optBtns[i].Text = ((char)('A' + i)) + ". " + opts[i];
                            optBtns[i].Visible = true;
                            optBtns[i].Enabled = !st.Submitted;
                        }
                        else
                        {
                            optBtns[i].Visible = false;
                        }
                    }
                }

                void RefreshSubmitBtn()
                {
                    if (st.Submitted)
                    {
                        int corr = st.CountCorrect();
                        submitBtn.Text = "关闭（答对 " + corr + " / " + blankCount + "）";
                        submitBtn.BackColor = Color.FromArgb(70, 90, 60);
                        submitBtn.ForeColor = Color.FromArgb(220, 255, 220);
                        submitBtn.Enabled = true;
                    }
                    else if (st.FilledCount >= minToSubmit)
                    {
                        submitBtn.Text = "✓ 提交答案（已填 " + st.FilledCount + " / 需≥" + minToSubmit + "）";
                        submitBtn.BackColor = Color.FromArgb(80, 60, 30);
                        submitBtn.ForeColor = Color.FromArgb(255, 220, 140);
                        submitBtn.Enabled = true;
                    }
                    else
                    {
                        submitBtn.Text = "提交答案（已填 " + st.FilledCount + " / 需≥" + minToSubmit + "）";
                        submitBtn.BackColor = Color.FromArgb(60, 60, 60);
                        submitBtn.ForeColor = Color.FromArgb(140, 140, 140);
                        submitBtn.Enabled = false;
                    }
                }

                void UpdateSubtitle()
                {
                    subtitleLbl.Text = st.Submitted
                        ? "已完成 — 绿色=答对，红色=答错"
                        : "已填: " + st.FilledCount + " / " + blankCount;
                }

                // 布局常量（提前计算提示文本高度，避免 form 构造时引用未赋值的变量）
                blankHintH = MeasureH("空位（点击选中，再在下方选项中选择）：", fontSmall, passageW) + 2;
                optHintH = MeasureH("选项（A/B/C/D，点击即填入上方选中的空位）：", fontSmall, passageW) + 2;
                int titleH = MeasureH("20空四选一 完形填空", fontTitle, passageW) + 6;
                int blankBarH = 62;   // 10 列 × 2 行固定网格（按钮只有序号，永不换行、不出滚动条）
                int statusH = 26;
                int submitBtnH = 40;

                // 选项按钮 2 列 × 2 行（#113）：整行 1/4 宽时 "A. straightforward" 这类长单词放不下会被裁字，
                // 改成半宽 + 按全部 80 个选项里最高的行高定高，长选项换行显示完整文本。
                int optInnerW = Math.Max(60, passageW / 2 - 30);   // 扣边框/内边距再量，宁多给一行（同 #111）
                int optLabelH = 0;
                foreach (var kv in blank2opt)
                    foreach (var o in kv.Value)
                    {
                        string t0 = "A. " + o;
                        int h0 = MeasureH(t0, fontWord, optInnerW);
                        int h1 = MeasureH(t0, fontWord, Math.Max(40, optInnerW - 12));
                        if (h0 > optLabelH) optLabelH = h0;
                        if (h1 > optLabelH) optLabelH = h1;
                    }
                int optBtnH = Math.Max(36, optLabelH + 14);
                int optBarH = optBtnH * 2 + 8;   // 两行按钮 + 上下 margin

                int passageH = (int)(wa.Height * 0.42);   // 短文区占 42% 屏高（300 词短文足够，超限出滚动条）
                int fixedH = pad + titleH + 6 + blankHintH + 1 + blankBarH + 6 + optHintH + 1 + optBarH + 4 + statusH + 6 + submitBtnH + pad;
                int formH = Math.Min(fixedH + passageH, CapH());
                // 面板变高后从短文区让高（保底 150px），保证底部提交按钮永远在窗内
                if (fixedH + passageH > formH) passageH = Math.Max(150, passageH - (fixedH + passageH - formH));

                int y = pad;
                var form = new PopupForm(formW, formH, "ToastFish", back: Color.FromArgb(32, 32, 48), fore: Color.FromArgb(230, 230, 230));
                form.PlaceBottomRight();

                // #155：finish 守卫 —— 任何关闭路径只回调一次，且先回调再 Close()
                bool finished = false;
                Action<int> finish = rr => { if (finished) return; finished = true; callback(rr); };

                // 1. 标题
                form.Controls.Add(new Label
                {
                    Text = "20空四选一 完形填空  —  点击空位，从 A/B/C/D 中选择",
                    Font = fontTitle,
                    ForeColor = Color.FromArgb(255, 200, 100),
                    AutoSize = true,
                    Location = new Point(pad, y)
                });
                y += titleH;

                // 2. 短文 RichTextBox
                rtb = new RichTextBox
                {
                    Location = new Point(pad, y),
                    Size = new Size(passageW, passageH),
                    Font = fontPassage,
                    ReadOnly = true,
                    BorderStyle = BorderStyle.None,
                    BackColor = Color.FromArgb(31, 31, 40),
                    ForeColor = Color.FromArgb(210, 210, 210),
                    ScrollBars = RichTextBoxScrollBars.Vertical,
                    TabStop = false,
                    DetectUrls = false,
                    WordWrap = true
                };
                rtb.RightMargin = passageW - 24;
                form.Controls.Add(rtb);
                AttachWordLookup(rtb);
                y += passageH + 6;

                // 3. 空位导航条（20 个按钮）
                string blankHint = "空位（点击选中，再在下方选项中选择）：";
                blankLabel = new Label
                {
                    Text = blankHint,
                    Font = fontSmall,
                    ForeColor = Color.FromArgb(160, 160, 160),
                    AutoSize = false,
                    Size = new Size(passageW, blankHintH),
                    Location = new Point(pad, y)
                };
                form.Controls.Add(blankLabel);
                y += blankHintH + 1;

                blankPanel = new TableLayoutPanel
                {
                    Location = new Point(pad, y),
                    Size = new Size(passageW, blankBarH),
                    BackColor = Color.FromArgb(28, 28, 42),
                    ColumnCount = 10,
                    RowCount = 2,
                    Margin = new Padding(0),
                    Padding = new Padding(0),
                    AutoScroll = false
                };
                for (int c = 0; c < 10; c++)
                    blankPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10f));
                blankPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
                blankPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
                for (int b = 0; b < 20; b++)
                {
                    int bi = b;
                    var btn = new Button
                    {
                        Text = (b + 1).ToString(),
                        Dock = DockStyle.Fill,
                        BackColor = Color.FromArgb(44, 44, 60),
                        ForeColor = Color.FromArgb(180, 180, 180),
                        FlatStyle = FlatStyle.Flat,
                        Font = fontSmall,
                        Margin = new Padding(2)
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 100);
                    btn.Click += (s2, e2) =>
                    {
                        if (st.Submitted) return;
                        if (!blank2opt.ContainsKey(bi)) return;
                        // 选中/切换此空位
                        st.Selected = (st.Selected == bi) ? -1 : bi;
                        RenderPassage();
                        RefreshBlankBtns();
                        RefreshOptions();
                        UpdateSubtitle();
                    };
                    blankPanel.Controls.Add(btn, b % 10, b / 10);
                    blankBtns[b] = btn;
                }
                form.Controls.Add(blankPanel);
                y += blankBarH + 6;

                // 4. 选项区（4 个选项按钮，随选中空位变化）
                string optHint = "选项（A/B/C/D，点击即填入上方选中的空位）：";
                optLabel = new Label
                {
                    Text = optHint,
                    Font = fontSmall,
                    ForeColor = Color.FromArgb(160, 160, 160),
                    AutoSize = false,
                    Size = new Size(passageW, optHintH),
                    Location = new Point(pad, y)
                };
                form.Controls.Add(optLabel);
                y += optHintH + 1;

                optPanel = new TableLayoutPanel
                {
                    Location = new Point(pad, y),
                    Size = new Size(passageW, optBarH),
                    BackColor = Color.FromArgb(28, 28, 42),
                    ColumnCount = 2,
                    RowCount = 2,
                    Margin = new Padding(0),
                    Padding = new Padding(0)
                };
                optPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
                optPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
                optPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
                optPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
                for (int i = 0; i < 4; i++)
                {
                    int oi = i;
                    var btn = new Button
                    {
                        Text = "",
                        Dock = DockStyle.Fill,
                        BackColor = Color.FromArgb(44, 44, 64),
                        ForeColor = Color.FromArgb(200, 220, 255),
                        FlatStyle = FlatStyle.Flat,
                        Font = fontWord,
                        Margin = new Padding(3),
                        // 半宽按钮里长选项会折行，左对齐 + 内边距比默认居中好读（#113）
                        TextAlign = ContentAlignment.MiddleLeft,
                        Padding = new Padding(8, 0, 8, 0),
                        Visible = false
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 120);
                    btn.Click += (s2, e2) =>
                    {
                        if (st.Submitted) return;
                        if (st.Selected < 0 || !blank2opt.ContainsKey(st.Selected)) return;
                        string[] opts = blank2opt[st.Selected];
                        if (oi >= opts.Length) return;
                        if (st.Filled[st.Selected] == null) st.FilledCount++;
                        st.Filled[st.Selected] = opts[oi];
                        st.Selected = -1;
                        RenderPassage();
                        RefreshBlankBtns();
                        RefreshOptions();
                        RefreshSubmitBtn();
                        UpdateSubtitle();
                    };
                    optPanel.Controls.Add(btn, i % 2, i / 2);
                    optBtns[i] = btn;
                }
                form.Controls.Add(optPanel);
                y += optBarH + 4;

                // 5. 状态栏
                subtitleLbl = new Label
                {
                    Text = "已填: 0/" + blankCount,
                    Font = new Font("Microsoft YaHei UI", 10, FontStyle.Bold),
                    ForeColor = Color.FromArgb(200, 180, 120),
                    AutoSize = true,
                    Location = new Point(pad, y)
                };
                form.Controls.Add(subtitleLbl);

                // 6. 提交按钮
                submitBtn = new Button
                {
                    Text = "提交答案（已填 0 / 需≥" + minToSubmit + "）",
                    Size = new Size(passageW, submitBtnH),
                    Location = new Point(pad, y + statusH + 6),
                    BackColor = Color.FromArgb(60, 60, 60),
                    ForeColor = Color.FromArgb(140, 140, 140),
                    FlatStyle = FlatStyle.Flat,
                    Font = new Font("Microsoft YaHei UI", 10, FontStyle.Bold),
                    Enabled = false
                };
                submitBtn.FlatAppearance.BorderColor = Color.FromArgb(70, 70, 100);
                submitBtn.Click += (s2, e2) =>
                {
                    if (st.Submitted)
                    {
                        // #155：先回调再关窗
                        int corr = st.CountCorrect();
                        clTimer?.Stop();
                        answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                        finish((st.FilledCount << 16) | corr);
                        form.Close();
                    }
                    else if (st.FilledCount >= minToSubmit)
                    {
                        st.Submitted = true;
                        st.Selected = -1;
                        RefreshOptions();
                        RenderPassage();
                        RefreshBlankBtns();
                        RefreshSubmitBtn();
                        UpdateSubtitle();
                    }
                };
                form.Controls.Add(submitBtn);

                // 7. 初始渲染
                form.CreateControl();
                RenderPassage();
                RefreshBlankBtns();
                RefreshOptions();
                RefreshSubmitBtn();

                // 8. 超时
                if (timeoutMs > 0)
                {
                    clTimer = new System.Windows.Forms.Timer { Interval = timeoutMs };
                    clTimer.Tick += (s2, e2) =>
                    {
                        clTimer.Stop();
                        int corr = st.CountCorrect();
                        int att = st.FilledCount;
                        answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                        finish((att << 16) | corr);
                        form.Close();
                    };
                    clTimer.Start();
                }
                // #155：填空窗是交互窗，必须带 Interactive（否则 ShowMessage 顶掉它、等待方永久挂死）
                form.Tag = new PopupState { Timer = clTimer, TotalMs = timeoutMs, StartedAt = DateTime.Now, PausedRemainingMs = -1, Interactive = true };

                // 9. 清理
                form.FormClosed += (s2, e2) =>
                {
                    clTimer?.Dispose();
                    if (_current == form) _current = null;
                    _isHidden = false;
                    if (!finished) finish(-1);
                    form.Dispose();
                };

                _isHidden = false;
                _current = form;
                form.Show();
            }));
        }
    }

    /// <summary>
    /// 完形填空共享状态（#122）。两个填空弹窗（15选10 / 20空四选一）原本各自维护
    /// filledWords / correctWords / filledCandIdx / selBlank / submitted / filledCount 六个平行数组，
    /// 连「填了没有、对没对、填了几个」的判断都各写一遍。集中到这里后，判分只有一份实现。
    /// 布局仍留在各自的 Show* 方法里（两种弹窗的控件树差异太大，硬抽基类只会把布局搅乱）。
    /// </summary>
    internal sealed class ClozeState
    {
        public readonly int Count;
        public readonly string[] Filled;     // 每个空填进去的词（null = 未填）
        public readonly string[] Correct;    // 标准答案；null = 该空无答案（AI 少返回）
        public readonly int[] FilledCandIdx; // 15选10 专用：填入的候选词下标，-1 = 未填

        public int FilledCount;
        public int Selected = -1;            // 当前选中的空位下标，-1 = 未选
        public bool Submitted;

        public ClozeState(int count)
        {
            Count = count;
            Filled = new string[count];
            Correct = new string[count];
            FilledCandIdx = new int[count];
            for (int i = 0; i < count; i++) FilledCandIdx[i] = -1;
        }

        public bool IsFilled(int b) { return b >= 0 && b < Count && Filled[b] != null; }

        /// <summary>该空是否答对；未填 / 无标准答案都算错。</summary>
        public bool IsCorrect(int b) { return IsFilled(b) && Filled[b] == Correct[b]; }

        /// <summary>答对几个空（按词比对；15选10 提交按钮上的计数另按候选词归属算，见调用处）。</summary>
        public int CountCorrect()
        {
            int corr = 0;
            for (int b = 0; b < Count; b++) if (IsCorrect(b)) corr++;
            return corr;
        }
    }

    /// <summary>
    /// 完形填空的共享渲染（#122）。
    /// 一段短文里把 [N] 挖空 → 三种状态（未填 / 选中 / 已填），Build 与 Paint 必须用同一套标记串，
    /// 否则会出现「BuildPassage 写 【词】、RenderPassage 搜 ▶词◀」这种高亮永远不生效的 bug（#113）。
    /// 这里把标记格式当作参数成对传入，从结构上堵掉。
    /// </summary>
    internal static class ClozeUi
    {
        /// <summary>把 [1]..[N] 依次替换成「已填 / 选中 / 空位」三种可视化标记。</summary>
        public static string BuildPassage(string source, string[] filled, int selected,
            string filledFmt, string selFmt, string emptyFmt)
        {
            string t = source ?? "";
            int count = filled != null ? filled.Length : 0;
            // 逆序替换，避免 [10] 先被 [1] 匹配掉
            for (int i = count; i >= 1; i--)
            {
                string marker = "[" + i + "]";
                string repl;
                if (filled[i - 1] != null) repl = string.Format(filledFmt, filled[i - 1], i);
                else if (selected == i - 1) repl = string.Format(selFmt, "", i);
                else repl = string.Format(emptyFmt, "", i);
                int idx = t.IndexOf(marker);
                if (idx >= 0) t = t.Substring(0, idx) + repl + t.Substring(idx + marker.Length);
            }
            return t;
        }

        /// <summary>把整段文字写进 RTB 并给每个空位上色（markWrong=true 时提交后填错的空标红）。</summary>
        public static void PaintPassage(RichTextBox rtb, Font font, string fullText, ClozeState st,
            string filledFmt, string selFmt, string emptyFmt, bool markWrong)
        {
            if (rtb == null || st == null) return;
            rtb.SuspendLayout();
            rtb.Text = fullText;
            rtb.SelectAll();
            rtb.SelectionFont = font;
            rtb.SelectionColor = Color.FromArgb(210, 210, 210);

            for (int i = 0; i < st.Count; i++)
            {
                string search;
                Color clr;
                if (st.Filled[i] != null)
                {
                    search = string.Format(filledFmt, st.Filled[i], i + 1).Trim();
                    clr = (markWrong && st.Submitted && !st.IsCorrect(i))
                        ? Color.FromArgb(255, 80, 110)
                        : Color.FromArgb(0, 255, 136);
                }
                else if (st.Selected == i)
                {
                    search = string.Format(selFmt, "", i + 1).Trim();
                    clr = Color.FromArgb(255, 200, 100);
                }
                else
                {
                    search = string.Format(emptyFmt, "", i + 1).Trim();
                    clr = Color.FromArgb(255, 180, 60);
                }
                int pos = rtb.Text.IndexOf(search);
                if (pos >= 0)
                {
                    rtb.Select(pos, search.Length);
                    rtb.SelectionFont = font;
                    rtb.SelectionColor = clr;
                }
            }
            rtb.Select(0, 0);
            rtb.ResumeLayout();
        }

        /// <summary>
        /// 刷新空位按钮：只显示序号（带词会撑宽网格 → 溢出 / 出滚动条，见 #113）；
        /// 已填=绿（提交后按对错分红绿）、选中=金、未填=灰。visible 决定哪些空位可见（20空可能有缺号）。
        /// </summary>
        public static void RefreshBlankButtons(Button[] btns, ClozeState st, Func<int, bool> visible = null)
        {
            if (btns == null || st == null) return;
            for (int b = 0; b < st.Count && b < btns.Length; b++)
            {
                Button btn = btns[b];
                if (btn == null) continue;
                if (visible != null)
                {
                    bool v = visible(b);
                    if (btn.Visible != v) btn.Visible = v;
                    if (!v) continue;
                }
                btn.Text = (b + 1).ToString();
                if (st.Filled[b] != null)
                {
                    btn.BackColor = st.Submitted
                        ? (st.IsCorrect(b) ? Color.FromArgb(0, 90, 50) : Color.FromArgb(90, 20, 40))
                        : Color.FromArgb(0, 70, 50);
                    btn.ForeColor = st.Submitted
                        ? (st.IsCorrect(b) ? Color.FromArgb(0, 255, 136) : Color.FromArgb(255, 80, 110))
                        : Color.FromArgb(0, 255, 136);
                }
                else if (st.Selected == b && !st.Submitted)
                {
                    btn.BackColor = Color.FromArgb(80, 60, 20);
                    btn.ForeColor = Color.FromArgb(255, 200, 100);
                }
                else
                {
                    btn.BackColor = Color.FromArgb(44, 44, 60);
                    btn.ForeColor = Color.FromArgb(180, 180, 180);
                }
            }
        }
    }

    /// <summary>
    /// 不抢焦点的弹窗基类（2026-10-08）。
    ///
    /// 背景：此前所有弹窗都是直接 new Form + Show()。Windows 在显示新窗口时会把它设为
    /// 前台窗口，导致用户正在使用的程序（编辑器 / 浏览器 / 视频 / 游戏）被挤到后台，
    /// 打字或操作被硬生生打断。
    ///
    /// ShowWithoutActivation = true 时，WinForms 内部改用 ShowWindow(SW_SHOWNOACTIVATE)
    /// 显示窗口：弹窗照常 TopMost 恒显示在最上层、照常可点击，但不会成为前台窗口、
    /// 不夺取键盘焦点。
    ///
    /// ⚠️ 这里刻意【不设置】WS_EX_NOACTIVATE：
    /// WS_EX_NOACTIVATE 会让窗口永远无法激活，用户点击后回车 / ESC / Tab 焦点仍然无效；
    /// 而只覆写 ShowWithoutActivation，则「显示时绝不抢焦点，用户主动点击后仍可正常激活」，
    /// 既满足不打断使用的要求，又保留完整键盘语义（ShowWithButtons 依赖回车确认）。
    /// </summary>
    internal class NoActivateForm : Form
    {
        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }
    }

    /// <summary>
    /// #153 拼写题的「字母槽」：每个字母一格，未输入时是一条下划线，键入后下划线被字母替换。
    /// 全自绘 —— 用 Label 拼等宽下划线在 125%/150% 缩放下对不齐，退格还要重建整段文本。
    /// </summary>
    internal class SpellSlots : Control
    {
        public string Answer = "";
        private readonly StringBuilder _buf = new StringBuilder();

        public int Typed { get { return _buf.Length; } }
        public string InputText { get { return _buf.ToString(); } }

        public SpellSlots()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = PopupForm.DefaultBack;
        }

        public void Type(char c)
        {
            if (_buf.Length >= Answer.Length) return;
            _buf.Append(char.ToLowerInvariant(c));
        }

        public void Back()
        {
            if (_buf.Length > 0) _buf.Length--;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (string.IsNullOrEmpty(Answer)) return;

            int n = Answer.Length;
            int gap = n > 14 ? 4 : 6;
            int cell = (Width - gap * (n - 1)) / Math.Max(1, n);
            if (cell > 44) cell = 44;
            if (cell < 8) cell = 8;
            int total = cell * n + gap * (n - 1);
            int x0 = (Width - total) / 2;
            int lineY = Height - 16;

            float fs = cell * 0.62f;
            if (fs > 24f) fs = 24f;
            if (fs < 10f) fs = 10f;

            using (var font = new Font("Consolas", fs, FontStyle.Bold))
            using (var penEmpty = new Pen(Color.FromArgb(80, 80, 80), 2f))
            using (var penCur = new Pen(Color.FromArgb(90, 160, 220), 3f))
            {
                for (int i = 0; i < n; i++)
                {
                    int x = x0 + i * (cell + gap);
                    if (i < _buf.Length)
                    {
                        // 已输入的格子：下划线消失，只留字母（就是「每输一个字母少一条下划线」）
                        string ch = _buf[i].ToString();
                        SizeF sz = e.Graphics.MeasureString(ch, font);
                        e.Graphics.DrawString(ch, font, Brushes.White,
                            x + (cell - sz.Width) / 2f, lineY - sz.Height + 2);
                    }
                    else
                    {
                        var pen = (i == _buf.Length) ? penCur : penEmpty;
                        e.Graphics.DrawLine(pen, x, lineY, x + cell, lineY);
                    }
                }
            }
        }
    }


    /// <summary>
    /// 支持「划重点」的 RichTextBox（2026-10-29）。
    ///
    /// 只读正文上叠一层自绘下划线：
    ///   · 每次划线记录「字符区间 + 层号」，同一区间可反复叠多层，区间可部分重叠（错开显示）；
    ///   · 层号 = 与已有划线重叠者的最大层号 + 1；绘制时每层向下错开 3px 并换色；
    ///   · 右键擦掉覆盖该处的最上面一条。
    ///
    /// 为什么自绘：改动正文的 SelectionFont/SelectionColor 会把目标词的橙色加粗一起冲掉，
    /// 且 RichTextBox 没有「字体下划线 + 多层」能力。这里只在 WM_PAINT 之后用
    /// Graphics.FromHwnd 画线，正文格式一个字节都不动；位置来自 GetPositionFromCharIndex，
    /// 所以滚动、改尺寸、Alt 放大（ZoomFactor）都自动跟随。
    /// </summary>
    internal class MarkupRichTextBox : RichTextBox
    {
        internal class Mark
        {
            public int Start;
            public int End;      // 不含
            public int Layer;
            public Color Color;  // 创建时定色，删掉下层不会串色
        }

        private const int WM_PAINT = 0x000F;
        private const int WM_SIZE = 0x0005;
        private const int WM_HSCROLL = 0x0114;
        private const int WM_VSCROLL = 0x0115;
        private const int WM_MOUSEWHEEL = 0x020A;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool HideCaret(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowCaret(IntPtr hWnd);

        private static readonly Color[] Palette = new Color[]
        {
            Color.FromArgb(255, 206, 84),    // 琥珀
            Color.FromArgb(110, 205, 255),   // 天蓝
            Color.FromArgb(126, 240, 170),   // 薄荷
            Color.FromArgb(255, 148, 180),   // 珊瑚
            Color.FromArgb(196, 165, 255)    // 紫
        };

        private readonly List<Mark> _marks = new List<Mark>();
        private bool _dragging;
        private int _anchor = -1;
        private int _lineAdvance;        // RichEdit 实际行高（10.5pt 下约 26px，远大于 Font.Height=18）
        private float _lineAdvanceZoom; // 上面这个值是在哪个 ZoomFactor 下量的（Alt 放大后要重量）

        private bool _markupEnabled;

        /// <summary>划重点模式：拖动选中即划线，右键擦掉该处最上面一条。</summary>
        public bool MarkupEnabled
        {
            get { return _markupEnabled; }
            set
            {
                _markupEnabled = value;
                if (!value)
                {
                    SelectionLength = 0;
                    try { ShowCaret(Handle); } catch { }   // 退出划重点后恢复正常光标
                }
            }
        }

        public int MarkCount { get { return _marks.Count; } }

        public event EventHandler MarksChanged;

        /// <summary>加一条划线（start/length 为字符下标）；返回是否成功。</summary>
        public bool AddMark(int start, int length)
        {
            int total = TextLength;
            if (length <= 0 || total <= 0) return false;
            int s = Math.Max(0, Math.Min(start, total));
            int e = Math.Max(s, Math.Min(start + length, total));
            if (e - s <= 0) return false;

            int layer = 0;
            foreach (var m in _marks)
                if (m.Start < e && s < m.End) layer = Math.Max(layer, m.Layer + 1);

            _marks.Add(new Mark
            {
                Start = s, End = e, Layer = layer,
                Color = Palette[layer % Palette.Length]
            });
            Invalidate();
            RaiseChanged();
            return true;
        }

        /// <summary>擦掉覆盖该字符位置的最上面一条划线；返回是否擦到。</summary>
        public bool RemoveTopMarkAt(int charIndex)
        {
            Mark hit = null;
            foreach (var m in _marks)
            {
                if (charIndex < m.Start || charIndex >= m.End) continue;
                if (hit == null || m.Layer >= hit.Layer) hit = m;
            }
            if (hit == null) return false;
            _marks.Remove(hit);
            Invalidate();
            RaiseChanged();
            return true;
        }

        public void ClearMarks()
        {
            if (_marks.Count == 0) return;
            _marks.Clear();
            Invalidate();
            RaiseChanged();
        }

        private void RaiseChanged()
        {
            if (MarksChanged != null) MarksChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (MarkupEnabled)
            {
                if (e.Button == MouseButtons.Right)
                {
                    if (RemoveTopMarkAt(GetCharIndexFromPosition(e.Location))) return;   // 吃掉右键，不弹菜单
                }
                else if (e.Button == MouseButtons.Left)
                {
                    // 自己维护选区：弹窗不抢焦点，交给 RichEdit 默认拖选可能不显示高亮
                    _anchor = GetCharIndexFromPosition(e.Location);
                    _dragging = true;
                    SelectionStart = _anchor;
                    SelectionLength = 0;
                    HideSelection = false;
                    Cursor = Cursors.IBeam;
                    return;
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging)
            {
                int idx = GetCharIndexFromPosition(e.Location);
                int s = Math.Min(_anchor, idx);
                int en = Math.Min(TextLength, Math.Max(_anchor, idx));
                SelectionStart = Math.Max(0, s);
                SelectionLength = Math.Max(0, en - Math.Max(0, s));
                Cursor = Cursors.IBeam;
                return;
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_dragging)
            {
                _dragging = false;
                int len = SelectionLength;
                int start = SelectionStart;
                SelectionLength = 0;   // 清掉蓝色选区，划线立刻可见
                if (len > 0) AddMark(start, len);
                try { HideCaret(Handle); } catch { }   // 正文被点过就会有闪烁光标，划线后收掉
                return;
            }
            base.OnMouseUp(e);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (_marks.Count == 0) return;
            if (m.Msg == WM_PAINT) DrawMarks();
            else if (m.Msg == WM_VSCROLL || m.Msg == WM_HSCROLL || m.Msg == WM_MOUSEWHEEL || m.Msg == WM_SIZE)
                Invalidate();   // 滚动/改尺寸后按新位置重画
        }

        private void DrawMarks()
        {
            int total = TextLength;
            if (total <= 0) return;
            try
            {
                using (var g = Graphics.FromHwnd(Handle))
                {
                    float zoom = ZoomFactor <= 0 ? 1f : ZoomFactor;
                    int advance = LineAdvance(zoom);   // 行高：RichEdit 的行距，不是 Font.Height
                    int step = Math.Max(2, (int)Math.Round(3f * zoom));
                    const int maxLayer = 4;   // 超过 4 层不再继续下移，避免压到下一行

                    foreach (var mk in _marks)
                    {
                        int s = Math.Max(0, mk.Start);
                        int e = Math.Min(total, mk.End);
                        if (e <= s) continue;
                        int off = Math.Min(mk.Layer, maxLayer) * step;
                        int segStart = s;
                        int segY = GetPositionFromCharIndex(s).Y;
                        for (int i = s + 1; i <= e; i++)
                        {
                            bool last = (i == e);
                            int y = last ? segY : GetPositionFromCharIndex(i).Y;
                            if (last || y != segY)
                            {
                                // 划线落在基线下约 2px：行顶 + 行高 - 5
                                DrawSegment(g, mk.Color, segStart, i - 1, segY + advance - 5 + off, zoom);
                                segStart = i;
                                segY = y;
                            }
                        }
                    }
                }
            }
            catch
            {
                // 自绘失败不能影响弹窗本身
            }
        }

        /// <summary>RichEdit 的真实行高：用首两行的 Y 差测出来并缓存（行距与 Font.Height 差别很大）。</summary>
        private int LineAdvance(float zoom)
        {
            if (_lineAdvance > 0 && Math.Abs(_lineAdvanceZoom - zoom) < 0.01f) return _lineAdvance;
            int y0 = 0;
            bool got = false;
            int n = Math.Min(TextLength, 600);
            for (int i = 0; i < n; i++)
            {
                int yy = GetPositionFromCharIndex(i).Y;
                if (!got) { y0 = yy; got = true; }
                else if (yy != y0) { _lineAdvance = Math.Max(8, yy - y0); break; }
            }
            if (_lineAdvance <= 0) _lineAdvance = Math.Max(8, (int)Math.Round((Font.Height + 8) * zoom));   // 单行文本退路
            _lineAdvanceZoom = zoom;
            return _lineAdvance;
        }

        private void DrawSegment(Graphics g, Color color, int first, int last, int y, float zoom)
        {
            if (last < first) return;
            string text = Text;
            // 行尾空白不画（否则换行处的下划线会拖出一截）
            while (last > first && last < text.Length && char.IsWhiteSpace(text[last])) last--;
            Point p1 = GetPositionFromCharIndex(first);
            Point p2 = GetPositionFromCharIndex(last);
            int x1 = p1.X;
            int x2;
            int probe = last + 1;
            if (probe <= TextLength)
            {
                Point pn = GetPositionFromCharIndex(probe);
                x2 = (pn.Y == p2.Y && pn.X > p2.X) ? pn.X : p2.X + (int)Math.Round(7f * zoom);
            }
            else x2 = p2.X + (int)Math.Round(7f * zoom);
            if (x2 <= x1) x2 = x1 + 4;
            using (var pen = new Pen(color, Math.Max(1f, 1.6f * zoom)))
                g.DrawLine(pen, x1, y, x2, y);
        }
    }

    /// <summary>
    /// 所有 ToastFish 弹窗的基类（P1 重构，2026-10-08）。
    ///
    /// 把原先散在 11 个弹窗方法里的**横切样板**集中到一处：
    ///   · 外观：无边框 / 不占任务栏 / 置顶 / 手动定位 / 深色主题
    ///   · 定位：屏幕工作区右下角，含统一边距
    ///   · 生命周期：超时 Timer + PopupState、_current 注册与注销、FormClosed 统一清理
    ///   · 显示：ShowAsCurrent() 一次完成「注册 + 可选防空格回车 + 不抢焦点显示」
    ///
    /// 基类**只接管样板，不碰各弹窗的布局代码**（测量与摆放 label/button 仍在各自方法内）。
    /// 继承自 NoActivateForm —— 显示时用 SW_SHOWNOACTIVATE，不夺取前台焦点。
    /// </summary>
    internal class PopupForm : NoActivateForm
    {
        /// <summary>深色主题默认背景（原先 11 处各自硬编码）</summary>
        public static readonly Color DefaultBack = Color.FromArgb(31, 31, 31);
        /// <summary>默认前景色</summary>
        public static readonly Color DefaultFore = Color.White;
        /// <summary>默认右下角边距（避免与 Control.DefaultMargin 冲突）</summary>
        public const int DefaultEdge = 20;

        /// <summary>超时定时器（无时限时为 null；ALT+H 隐藏/恢复剩余时间要用）</summary>
        public System.Windows.Forms.Timer Timer { get; private set; }

        /// <summary>距屏幕工作区右下角的边距</summary>
        public int ScreenMargin { get; private set; }

        // ===== Alt 等比放大（2026-10-18 用户需求 Ctrl→Alt；按住 Alt 等比例放大 100%，松开还原）=====

        /// <summary>按住 Alt 时的放大倍数（2 = 放大 100%）</summary>
        public const float ZoomScale = 2f;
        /// <summary>
        /// Alt 需连续按住的时长。Alt 同时是答题热键（ALT+1~4）与 Alt+Tab 的修饰键，
        /// 阈值不能太小，否则快速连按答题 / 切窗口会顺手把弹窗放大。
        /// </summary>
        private const int ZoomHoldMs = 300;
        /// <summary>Alt 状态轮询间隔</summary>
        private const int ZoomPollMs = 80;

        // 基准尺寸在「第一次缩放那一刻」才记录：阅读/完形弹窗会在 Shown 里二次调整高度，
        // 用构造函数里的初始高度会导致还原时窗口变矮（实测 504 → 381）。
        private int _baseWidth;
        private int _baseHeight;
        private int _modHeldMs;
        private float _zoom = 1f;
        private Control[] _zoomControls;
        private Rectangle[] _zoomBounds;
        private Font[] _zoomFonts;
        private Padding[] _zoomPaddings;
        private int[] _zoomRightMargins;
        private Size _zoomAutoScroll;
        private System.Windows.Forms.Timer _zoomTimer;
        /// <summary>
        /// 「按住 Alt 放大」总开关：默认开启。弹窗右上角的小图标按钮切换它，
        /// 所有弹窗共享同一个选择（不是每张弹窗独立记一份，否则同一屏两个弹窗状态会打架）。
        /// </summary>
        public static bool ZoomEnabled = true;

        /// <summary>
        /// 本弹窗是否参与「按住 Alt 放大」。浮层（过关预览、短提示）必须为 false：
        /// 它们是挂在宿主窗口上的附属件，自己再放大一次就会和宿主叠在一起（#136 修订三）。
        /// </summary>
        private bool _zoomable = true;

        public bool Zoomable
        {
            get { return _zoomable; }
            set
            {
                _zoomable = value;
                if (_zoomToggle != null) _zoomToggle.Visible = value;
                if (!value && _zoom > 1f)
                {
                    try { ApplyZoom(1f); } catch { }
                }
            }
        }
        /// <summary>右上角的小图标（A+）：点击开关「按住 Alt 放大」</summary>
        private Label _zoomToggle;
        private ToolTip _zoomToggleTip;

        // ===== 弹窗启动日志（2026-10-18 新增）=====
        // 每张弹窗真正显示（ShowAsCurrent）时往 <exe>\Log\popup.log 追加一行，
        // 记录标题 / 尺寸 / 位置 / 超时 / 是否交互型 / 调用方方法。排「某个弹窗什么时候弹的、从哪弹的」时直接看这个文件。
        // 写日志的异常一律吞掉（磁盘满 / 只读目录 / 被占用都不能影响弹窗）。

        /// <summary>弹窗日志所在的相对目录（与 Excel 学习日志同在 Log\ 下）</summary>
        public const string PopupLogDir = "Log";
        /// <summary>弹窗日志文件名</summary>
        public const string PopupLogName = "popup.log";
        /// <summary>单个日志文件上限，超过就轮转成 popup.log.1（只留 1 份旧文件）</summary>
        private const long PopupLogMaxBytes = 2L * 1024 * 1024;
        private static readonly object PopupLogLock = new object();

        /// <summary>弹窗日志的绝对路径（&lt;exe 目录&gt;\Log\popup.log）</summary>
        public static string PopupLogPath
        {
            get { return Path.Combine(Path.Combine(PathHelper.ExeDir, PopupLogDir), PopupLogName); }
        }

        /// <summary>
        /// 向弹窗日志追加一行：<c>2026-10-18 14:40:01.123 [OPEN] ...</c>。
        /// 线程安全、自动建目录、超过 2MB 自动轮转；任何异常都静默忽略。
        /// </summary>
        public static void LogPopup(string tag, string message)
        {
            try
            {
                string dir = Path.Combine(PathHelper.ExeDir, PopupLogDir);
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, PopupLogName);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + tag + "] " + message + "\r\n";
                lock (PopupLogLock)
                {
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > PopupLogMaxBytes)
                        {
                            string old = path + ".1";
                            if (File.Exists(old)) File.Delete(old);
                            File.Move(path, old);
                        }
                    }
                    catch { }
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
            }
            catch { }
        }

        /// <summary>取调用方方法名（跳过 PopupForm 自己的日志/显示方法），便于知道是哪个弹窗弹的</summary>
        private static string CallerName()
        {
            try
            {
                var st = new System.Diagnostics.StackTrace(2, false);
                for (int i = 0; i < st.FrameCount; i++)
                {
                    var mi = st.GetFrame(i).GetMethod();
                    if (mi == null || mi.DeclaringType == null) continue;
                    string name = mi.Name;
                    if (name == "LogPopup" || name == "CallerName" || name == "ShowAsCurrent" || name == ".ctor") continue;
                    return mi.DeclaringType.Name + "." + name;
                }
            }
            catch { }
            return "?";
        }

        public PopupForm(int width, int height, string title = "ToastFish",
                         Color? back = null, Color? fore = null,
                         Font font = null, int margin = DefaultEdge)
        {
            Text = title;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Width = width;
            Height = height;
            BackColor = back ?? DefaultBack;
            ForeColor = fore ?? DefaultFore;
            if (font != null) Font = font;
            ScreenMargin = margin;

            DoubleBuffered = true;   // Alt 放大时整体重绘，减少闪烁

            // Alt 是全局键：弹窗不抢焦点（ShowWithoutActivation），KeyDown 收不到，
            // 所以用轮询 ModifierKeys（GetKeyState，与焦点无关）来判断。
            _zoomTimer = new System.Windows.Forms.Timer { Interval = ZoomPollMs };
            _zoomTimer.Tick += (s2, e2) => PollZoom();
            _zoomTimer.Start();
            CreateZoomToggle();
            Disposed += (s2, e2) =>
            {
                if (_zoomTimer != null) { _zoomTimer.Stop(); _zoomTimer.Dispose(); _zoomTimer = null; }
            };
        }

        /// <summary>定位到屏幕工作区右下角（原先 11 处各写 3 行的样板）</summary>
        public void PlaceBottomRight()
        {
            PlaceBottomRight(Screen.PrimaryScreen.WorkingArea);
        }

        /// <summary>用已取到的工作区矩形定位（避免重复取 Screen）</summary>
        public void PlaceBottomRight(Rectangle wa)
        {
            Left = wa.Right - Width - ScreenMargin;
            Top = wa.Bottom - Height - ScreenMargin;
        }

        /// <summary>
        /// 挂超时定时器；<paramref name="timeoutMs"/> &lt;= 0 表示无时限（不建 Timer）。
        /// 同时写入 PopupState，供 ALT+H 隐藏/恢复剩余时间使用。
        /// </summary>
        public void ArmTimer(int timeoutMs, Action onTimeout)
        {
            if (timeoutMs <= 0) return;
            var t = new System.Windows.Forms.Timer { Interval = timeoutMs };
            t.Tick += (s, e) => { t.Stop(); onTimeout(); };
            t.Start();
            Timer = t;
            Tag = new NotificationForm.PopupState
            {
                Timer = t,
                TotalMs = timeoutMs,
                StartedAt = DateTime.Now,
                PausedRemainingMs = -1
            };
        }

        /// <summary>
        /// 注册为「当前弹窗」并显示（不抢焦点），同时接管 FormClosed 统一清理：
        /// 额外清理 → Timer.Dispose → 注销 _current → 复位隐藏标志 → Dispose。
        /// </summary>
        public void ShowAsCurrent(bool suppressSpaceEnter = false, Action onClosed = null)
        {
            FormClosed += (s, e) =>
            {
                if (onClosed != null) { try { onClosed(); } catch { } }
                if (Timer != null) Timer.Dispose();
                if (NotificationForm.Current == this) NotificationForm.Current = null;
                NotificationForm.Hidden = false;
                Dispose();
            };

            if (suppressSpaceEnter) NotificationForm.SuppressSpaceEnterKeys(this);
            NotificationForm.Hidden = false;
            NotificationForm.Current = this;

            // 启动日志：真正显示时才写，此时尺寸/位置已经排布完毕
            var ps = Tag as NotificationForm.PopupState;
            LogPopup("OPEN",
                "caller=" + CallerName()
                + " title=\"" + Text + "\""
                + " size=" + Width + "x" + Height
                + " pos=" + Left + "," + Top
                + " timeout=" + (ps != null && ps.TotalMs > 0 ? ps.TotalMs + "ms" : "none")
                + " interactive=" + (ps != null ? ps.Interactive.ToString() : "unknown"));

            Show();
        }

        // ===== Alt 等比放大实现 =====

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        private const int WM_SETREDRAW = 0x000B;

        /// <summary>轮询 Alt 状态：连续按住超过 ZoomHoldMs 才放大，松开立刻还原</summary>
        private void PollZoom()
        {
            if (IsDisposed) return;
            if (!_zoomable)
            {
                _modHeldMs = 0;
                if (_zoom > 1f) ApplyZoom(1f);
                return;
            }
            if (!ZoomEnabled)
            {
                _modHeldMs = 0;
                if (_zoom > 1f) ApplyZoom(1f);
                return;
            }
            bool held = (Control.ModifierKeys & Keys.Alt) == Keys.Alt;
            if (!held)
            {
                _modHeldMs = 0;
                if (_zoom > 1f) ApplyZoom(1f);
                return;
            }
            _modHeldMs += ZoomPollMs;
            if (_modHeldMs >= ZoomHoldMs && _zoom < ZoomScale - 0.01f) ApplyZoom(ZoomScale);
        }

        /// <summary>右上角的小图标按钮：开关「按住 Alt 放大」（默认开启）</summary>
        private void CreateZoomToggle()
        {
            _zoomToggleTip = new ToolTip();
            _zoomToggle = new Label
            {
                AutoSize = false,
                Width = 26,
                Height = 18,
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                Text = "A+"
            };
            _zoomToggle.Click += (s2, e2) =>
            {
                ZoomEnabled = !ZoomEnabled;
                if (!ZoomEnabled && _zoom > 1f) ApplyZoom(1f);
                UpdateZoomToggleVisual();
            };
            _zoomToggle.Visible = _zoomable;   // 浮层不参与放大，也就不该显示这个开关
            Controls.Add(_zoomToggle);
            UpdateZoomToggleVisual();
            PlaceZoomToggle();
            _zoomToggle.BringToFront();

            Disposed += (s2, e2) =>
            {
                if (_zoomToggleTip != null) { _zoomToggleTip.Dispose(); _zoomToggleTip = null; }
            };
        }

        /// <summary>刷新小图标的颜色/划线/提示文字</summary>
        private void UpdateZoomToggleVisual()
        {
            if (_zoomToggle == null) return;
            _zoomToggle.ForeColor = ZoomEnabled ? Color.FromArgb(120, 220, 255) : Color.FromArgb(115, 115, 115);
            var f = _zoomToggle.Font;
            _zoomToggle.Font = new Font(f.FontFamily, f.Size,
                ZoomEnabled ? FontStyle.Bold : (FontStyle.Bold | FontStyle.Strikeout));
            if (_zoomToggleTip != null)
            {
                _zoomToggleTip.SetToolTip(_zoomToggle,
                    ZoomEnabled ? "按住 Alt 放大（点此关闭）" : "放大已关闭（点此开启）");
            }
        }

        /// <summary>把开关小图标贴到右上角（窗口缩放/改尺寸后都要重贴）</summary>
        private void PlaceZoomToggle()
        {
            if (_zoomToggle == null) return;
            _zoomToggle.Left = Math.Max(4, ClientSize.Width - _zoomToggle.Width - 5);
            _zoomToggle.Top = 2;
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            PlaceZoomToggle();
        }

        /// <summary>把整个弹窗按 s 倍等比缩放（窗口尺寸、每个子控件的坐标/尺寸/内边距/字体、RichTextBox 的 ZoomFactor 一起变）</summary>
        private void ApplyZoom(float target)
        {
            if (IsDisposed) return;
            float s = Math.Max(1f, target);
            if (Math.Abs(s - _zoom) < 0.01f) return;
            if (_zoomControls == null) CaptureZoomBase();

            // 放大后不能超出工作区（阅读/完形弹窗本来就接近满屏，硬放大会顶出屏幕）
            var wa = Screen.PrimaryScreen.WorkingArea;
            float fit = Math.Min(
                (wa.Width - ScreenMargin * 2f) / Math.Max(1, _baseWidth),
                (wa.Height - ScreenMargin * 2f) / Math.Max(1, _baseHeight));
            if (fit < s) s = Math.Max(1f, fit);
            if (Math.Abs(s - _zoom) < 0.01f) return;

            // 保持「相对右下角」的偏移量：提示消息叠在题目上方时 Top 有额外上移，缩放后要保留
            int dx = Left - (wa.Right - Width - ScreenMargin);
            int dy = Top - (wa.Bottom - Height - ScreenMargin);

            _zoom = s;
            try
            {
                for (int i = 0; i < _zoomControls.Length; i++)
                {
                    var c = _zoomControls[i];
                    if (c == null || c.IsDisposed) continue;

                    var rtb = c as RichTextBox;
                    if (rtb != null)
                    {
                        // RichTextBox 正文是按 SelectionFont 逐段设置的（目标词黄色加粗）。
                        // ⚠️ 千万不能给 RichTextBox 赋 Font —— 赋值会把整段正文重排成同一字体/颜色，
                        // 目标词高亮会全部丢失（实测 2x 下高亮消失）。
                        // 只有 ZoomFactor 能整体等比放大显示，同时把按像素计的 RightMargin 一起放大，
                        // 否则换行宽度仍是 1x、字变大了却提前折行。
                        // RightMargin 是「逻辑单位」，ZoomFactor 会一起放大它，
                        // 所以这里绝对不能乘 s —— 乘了会让换行宽度变成 2 倍再 2 倍，文字被窗口右边缘裁掉。
                        try { rtb.ZoomFactor = s; }
                        catch { }
                    }
                    else
                    {
                        var f = _zoomFonts[i];
                        if (f != null)
                        {
                            try { c.Font = new Font(f.FontFamily, f.Size * s, f.Style, f.Unit); }
                            catch { /* 字体不支持该字号时保持原样 */ }
                        }
                    }

                    var b = _zoomBounds[i];
                    c.Bounds = new Rectangle(
                        (int)Math.Round(b.X * s), (int)Math.Round(b.Y * s),
                        (int)Math.Round(b.Width * s), (int)Math.Round(b.Height * s));

                    var p = _zoomPaddings[i];
                    c.Padding = new Padding(
                        (int)Math.Round(p.Left * s), (int)Math.Round(p.Top * s),
                        (int)Math.Round(p.Right * s), (int)Math.Round(p.Bottom * s));
                }

                Width = (int)Math.Round(_baseWidth * s);
                Height = (int)Math.Round(_baseHeight * s);
                if (!_zoomAutoScroll.IsEmpty)
                {
                    AutoScrollMinSize = new Size(
                        (int)Math.Round(_zoomAutoScroll.Width * s),
                        (int)Math.Round(_zoomAutoScroll.Height * s));
                }

                Left = wa.Right - Width - ScreenMargin + dx;
                Top = wa.Bottom - Height - ScreenMargin + dy;
            }
            finally
            {
                ResumeLayout(true);
                PerformLayout();
                if (IsHandleCreated)
                {
                    TopMost = true;
                    BringToFront();
                }
                Invalidate(true);
                PlaceZoomToggle();
                if (_zoomToggle != null) _zoomToggle.BringToFront();
                NotificationForm.RepositionOverlays(this);   // 放大/还原都会改本窗几何，浮层跟着重新贴（#136 修订三）
            }
        }

        /// <summary>首次缩放前记录「原始 1 倍状态」，之后任何倍数都从这份基准重算，避免反复缩放累积误差</summary>
        private void CaptureZoomBase()
        {
            var cs = new System.Collections.Generic.List<Control>();
            var bs = new System.Collections.Generic.List<Rectangle>();
            var fs = new System.Collections.Generic.List<Font>();
            var ps = new System.Collections.Generic.List<Padding>();
            var rms = new System.Collections.Generic.List<int>();
            Action<Control> walk = null;
            walk = parent =>
            {
                foreach (Control c in parent.Controls)
                {
                    if (c == _zoomToggle) continue;   // 开关小图标不参与缩放，永远贴右上角
                    cs.Add(c);
                    bs.Add(c.Bounds);
                    fs.Add(c.Font);
                    ps.Add(c.Padding);
                    var rt = c as RichTextBox;
                    rms.Add(rt != null ? rt.RightMargin : 0);
                    if (c.Controls.Count > 0) walk(c);
                }
            };
            walk(this);
            _baseWidth = Width;
            _baseHeight = Height;
            _zoomControls = cs.ToArray();
            _zoomBounds = bs.ToArray();
            _zoomFonts = fs.ToArray();
            _zoomPaddings = ps.ToArray();
            _zoomRightMargins = rms.ToArray();
            _zoomAutoScroll = AutoScrollMinSize;
        }

        /// <summary>
        /// 布局即将变化时调用（#128）：先把放大还原到 1x，再丢掉缩放基准，
        /// 让下一次按住 Alt 放大按「新布局」重新 CaptureZoomBase()。
        ///
        /// 为什么必须这么做：基准是「放大那一刻」记下的控件 bounds。若在放大态下切到测验/精读，
        /// 新控件不在基准里，而松开 Alt 时 ApplyZoom(1f) 会把 rtb / bottomPanel 还原成阅读阶段的
        /// 旧尺寸（面板高度 70），选项被整个裁掉；新控件也没被缩回 1x，文字越过窗口右边缘。
        /// </summary>
        public void ResetZoomForLayout()
        {
            if (IsDisposed) return;
            if (_zoom > 1f)
            {
                try { ApplyZoom(1f); }
                catch { }
            }
            _zoom = 1f;
            _baseWidth = 0;
            _baseHeight = 0;
            _modHeldMs = 0;
            _zoomControls = null;
            _zoomBounds = null;
            _zoomFonts = null;
            _zoomPaddings = null;
            _zoomRightMargins = null;
            _zoomAutoScroll = Size.Empty;
        }

        /// <summary>切换窗口重绘（缩放时不闪）</summary>
        private bool SetRedraw(bool enabled)
        {
            if (!IsHandleCreated) return true;
            try
            {
                SendMessage(Handle, WM_SETREDRAW, enabled ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
            return enabled;
        }
    }
}
