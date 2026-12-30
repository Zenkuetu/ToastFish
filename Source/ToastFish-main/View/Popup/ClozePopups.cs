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
                PopupTicket ticket = null;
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
                ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.BeforeClose, callback, true);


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
                        ticket.State.Timer?.Stop();
                        answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                        ticket.CompleteThenClose((st.FilledCount << 16) | corr);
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
                ticket.ArmTimeout(timeoutMs, t =>
                {
                    int corr = st.CountCorrect();
                    int att = st.FilledCount;
                    answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                    t.CompleteThenClose((att << 16) | corr);
                });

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
                PopupTicket ticket = null;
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
                ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.BeforeClose, callback, true);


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
                        ticket.State.Timer?.Stop();
                        answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                        ticket.CompleteThenClose((st.FilledCount << 16) | corr);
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
                ticket.ArmTimeout(timeoutMs, t =>
                {
                    int corr = st.CountCorrect();
                    int att = st.FilledCount;
                    answersSink?.Invoke(BuildWriteAnswersJson(st.Filled, st.Correct));
                    t.CompleteThenClose((att << 16) | corr);
                });

                _isHidden = false;
                _current = form;
                form.Show();
            }));
        }
    }
}
