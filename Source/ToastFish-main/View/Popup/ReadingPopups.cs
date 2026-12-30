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
                // P2：生命周期凭据统一管理一次性回调、超时与 FormClosed 兜底（见 PopupContracts.cs）
                // 先回调再关窗（BeforeClose）；重复点击/超时/外部关闭都只完成一次。
                var ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.BeforeClose, callback, true);
                btn.Click += (s, e) => ticket.CompleteThenClose(0);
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

                // 0 = 无时限，阅读材料不限时：不建 Timer。超时 → finish(-1) 再 Close。
                ticket.ArmTimeout(timeoutMs, t => t.CompleteThenClose(-1));
                // Ticket 的 PopupState（Timer/TotalMs/StartedAt/Interactive）已由 CreateTicket 建好。


                _isHidden = false;
                _current = form;
                form.Show();
                // 只重新置顶，不激活；初始按钮焦点也仅在 ToastFish 已在前台时才设置，
                // 否则不应从用户正在使用的程序抢走键盘焦点（点击后仍可正常使用）。
                form.ReassertTopMostWithoutActivation();
                PopupForm.FocusIfOwnProcessIsForeground(btn);
                // 排队一次显式 SWP_NOACTIVATE 置顶（原理见 ShowQuizPopup 处注释）
                form.BeginInvoke(new Action(() => form.ReassertTopMostWithoutActivation()));
            }));
        }
    }
}
