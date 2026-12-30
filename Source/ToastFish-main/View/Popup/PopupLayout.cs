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
    /// WinForms 通知弹窗（partial 拆分：生命周期/布局/各族实现见 Popup/*.cs）。
    /// </summary>
    public static partial class NotificationForm
    {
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
    }
}
