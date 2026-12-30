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
        /// 英译汉「整段翻译」弹窗（2026-11-19 / #146，英语二 Part C 形态）。
        /// 一段英文 + 一个输入框 + 一次 AI 评分；交卷后原地换成「得分 / 命中 / 漏译 / 总评 / 参考译文」。
        /// callback((attempted &lt;&lt; 16) | correct)：交卷则 attempted=1，得分 ≥6 记 correct=1；直接关掉回 -1。
        /// </summary>
        internal static void ShowTransPassagePopup(string title, Model.Ai.TransPassage trans,
            List<string> highlightWords, Action<int> callback, Action<string> answersSink, int timeoutMs = 0)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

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
                var ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.BeforeClose, callback, true);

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
                    ticket.CompleteThenClose((1 << 16) | (sc >= 6 ? 1 : 0));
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
                                PopupForm.FocusIfOwnProcessIsForeground(btnClose);
                            }));
                        }
                        catch { }
                    });
                };

                // 超时与 FormClosed 由 PopupTicket 统一管理（先回调再 Close；关闭兜底 -1）
                ticket.ArmTimeout(timeoutMs, t => t.CompleteThenClose(-1));

                _isHidden = false;
                _current = form;
                form.Show();
                form.ReassertTopMostWithoutActivation();
                // 不抢外部程序的焦点；用户点击输入框后由 WinForms 正常激活并聚焦。
                PopupForm.FocusIfOwnProcessIsForeground(txtInput);
                form.BeginInvoke(new Action(() => form.ReassertTopMostWithoutActivation()));
            }));
        }

        /// <summary>整段英译汉「最近一次得分」：关闭按钮要拿它算 attempted/correct。</summary>
        private static double _transLastScore = -1;
    }
}
