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

            // 一次展示（含 Phase1→Phase2）只认一个完成凭据；阶段切换不触发结果。
            var completion = new PopupCompletion(callback);
            dispatcher.BeginInvoke(new Action(() =>
            {
                // === Phase 1：阅读前信息页（2026-07-21） ===
                if (essayWords != null && essayWords.Count > 0)
                {
                    ShowEssayInfoPage(essayEN, essayCN, highlightWords, essayWords, questions, completion, timeoutMs, answersSink,
                        longSentences, translations);
                    return;
                }

                // 无 Word 列表（回退）：直接进入 Phase 2；#155 必须把 questions 传下去，
                // 否则 Alt+R 短文练习（essayWords=null）永远没有测验
                ShowEssayContent(essayEN, essayCN, highlightWords, questions, completion, timeoutMs, answersSink,
                    longSentences, translations, titleOverride);
            }));
        }

        /// <summary>Phase 1：阅读前信息页，展示词数统计和预计时间。</summary>
        private static void ShowEssayInfoPage(string essayEN, string essayCN,
            List<string> highlightWords, List<ToastFish.Model.SqliteControl.Word> essayWords,
            List<Model.Ai.EssayQuestion> questions,
            PopupCompletion completion, int timeoutMs, Action<string> answersSink = null,
            List<Model.Ai.LongSentence> longSentences = null,
            List<Model.Ai.TransItem> translations = null)
        {
            // 关闭上一个弹窗（测验弹窗等）
            CloseMessageOverlays();
            _current?.Close();
            _current?.Dispose();

            // #140：被顶掉/被外部关闭时也要放行学习线程；完成凭据由 ticket 保证只投递一次。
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
            // Phase1 只完成交互；进入 Phase2 时同一 ticket 换绑到新窗体，不提前发结果。
            var ticket = CreateTicketWithCompletion(form, PopupRole.Primary, PopupOrder.BeforeClose, completion, true);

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
                ticket.BeginHandoff();
                form.Close();
                ShowEssayContent(essayEN, essayCN, highlightWords, questions, completion, timeoutMs, answersSink,
                    longSentences, translations, continueTicket: ticket);
            };
            btn.Click += (s, e) => enterPhase2();
            form.Controls.Add(btn);

            // 监听全局 ALT+1 热键（复用 HotKeytObservable）
            IDisposable hotkeySub = null;
            try
            {
                hotkeySub = Model.PushControl.PushWords.HotKeytObservable.Subscribe(
                    key => { if (form.Visible && key == "1") enterPhase2(); });
            }
            catch { }
            if (hotkeySub != null) ticket.AddCleanup(() => hotkeySub.Dispose());

            // #140：等用户按 Alt+1 的常驻交互窗（Interactive=true）。
            // 到点先关窗，再由 FormClosed 兜底回调 -1（保持旧时序）；进入 Phase2 的交接关闭不发结果。
            ticket.ArmTimeout(timeoutMs, t => { t.Close(); });

            EssayPopupActive = true;
            _isHidden = false;
            _current = form;
            form.Show();
            form.ReassertTopMostWithoutActivation();
            PopupForm.FocusIfOwnProcessIsForeground(btn);
            form.BeginInvoke(new Action(() => form.ReassertTopMostWithoutActivation()));
        }

        /// <summary>Phase 2：短文阅读 + 内嵌测验（2026-07-21 重构）。</summary>
        private static void ShowEssayContent(string essayEN, string essayCN,
            List<string> highlightWords, List<Model.Ai.EssayQuestion> questions,
            PopupCompletion completion, int timeoutMs, Action<string> answersSink = null,
            List<Model.Ai.LongSentence> longSentences = null,
            List<Model.Ai.TransItem> translations = null,
            string titleOverride = null, PopupTicket continueTicket = null)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { completion.TryComplete(-1); return; }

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

                // Phase1→Phase2：同一 ticket（同一完成凭据、同一 State）换绑到新窗体；直接进入时新建 ticket。
                PopupTicket ticket;
                if (continueTicket != null)
                {
                    continueTicket.ContinueWith(form);
                    ticket = continueTicket;
                }
                else
                {
                    ticket = CreateTicketWithCompletion(form, PopupRole.Primary, PopupOrder.BeforeClose, completion, true);
                }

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
                    PopupForm.FocusIfOwnProcessIsForeground(btnMarkup);   // 仅本程序已在前台时切换焦点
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
                    // #151：先完成再关窗 —— ticket 已占住真实结果，FormClosed 的 -1 兜底不会覆盖
                    if (!hasQuiz) { ticket.CompleteThenClose(0); return; }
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
                                // #151：先完成再关窗（一次性凭据保证真实成绩不会被 FormClosed 的 -1 覆盖）
                                ticket.CompleteThenClose((ac << 16) | cc);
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
                    key => { if (form.Visible && key == "1") startQuiz(); }); } catch { }
                if (quizHotkey != null) ticket.AddCleanup(() => quizHotkey.Dispose());

                // #140：短文窗必须标记成交互弹窗（CreateTicket / ContinueWith 已设 Interactive=true）。
                // 超时管理：到点先 answersSink 抓取当前已作答快照，再按真实分数完成并关窗。
                ticket.ArmTimeout(timeoutMs, t =>
                {
                    answersSink?.Invoke(BuildChoiceAnswersJson(picks, questions));
                    t.CompleteThenClose((attemptedCnt << 16) | correctCnt);
                });
                EssayPopupActive = true;

                // Shown 时句柄已建、内容已渲染，按真实高度做一次最终布局校正
                form.Shown += (s, e) =>
                {
                    if (!readingArranged) { readingArranged = true; ArrangeReadingStage(); }
                };

                _isHidden = false;
                _current = form;
                form.Show();
                form.ReassertTopMostWithoutActivation();
                PopupForm.FocusIfOwnProcessIsForeground(btnQuiz);
                form.BeginInvoke(new Action(() => form.ReassertTopMostWithoutActivation()));
            }));
        }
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
    }
}
