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

                // P2：先关窗（FormClosed 清理 _current）再回调 idx（AfterClose）；AfterClose 下 Close 触发兜底不会先投递。
                var ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.AfterClose, callback, true);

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
                    btn.Click += (s, e) => { ticket.MarkAnswered(); ticket.CloseThenComplete(idx); };
                    form.Controls.Add(btn);
                }

                // 超时不再关闭弹窗：隐藏并保留 _current，Alt+Q/Alt+H 可恢复（不完成、不关闭）。
                ticket.ArmTimeout(timeoutMs, t => t.HideWithoutCompleting());

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
            }));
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

                // P2：角色按是否挂在宿主上方区分（Preview 不接管 _current 且不随消息清理；Primary 接管）。
                // 纯展示无回调；3 秒到点只关窗，其余清理交给统一 FormClosed 管线。
                var ticket = CreateTicket(form, aboveCurrent ? PopupRole.Preview : PopupRole.Primary,
                    PopupOrder.BeforeClose, null, false);
                ticket.ArmTimeout(timeoutMs, t => t.Close());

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
    }
}
