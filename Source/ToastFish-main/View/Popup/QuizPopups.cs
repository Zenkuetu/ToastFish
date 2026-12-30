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

                // P2：先关窗再回调 idx（AfterClose）；ticket 统一管理一次性完成、超时隐藏与关闭兜底。
                var ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.AfterClose, callback, true);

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
                    btn.Click += (s, e) => { ticket.MarkAnswered(); ticket.CloseThenComplete(idx); };
                    form.Controls.Add(btn);
                    y += btnHs[i] + btnGap;
                }

                // 超时不再关闭弹窗：隐藏并保留 _current，Alt+Q/Alt+H 可恢复（不完成、不关闭）。
                ticket.ArmTimeout(timeoutMs, t => t.HideWithoutCompleting());

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
                form.ReassertTopMostWithoutActivation();
                // 关闭前一个弹窗时激活权会异步转交给其他窗口（如视频小窗），可能在 BringToFront
                // 之后才发生并把该窗口抬到上面；排队一次置顶重申，在激活转交完成后执行
                form.BeginInvoke(new Action(() => form.ReassertTopMostWithoutActivation()));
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
            public PopupTicket Ticket;  // P2：一次性完成/先回调后关窗/清理钥匙过滤器由 ticket 统一管理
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

        /// <summary>收尾：先回调再关窗（BeforeClose，ticket 已原子占住结果，Close 不再触发 -1 兜底）。</summary>
        private static void FinishSpell(SpellSession s, Form form, int result)
        {
            if (s == null || s.Done) return;
            s.Done = true;
            if (ReferenceEquals(_spell, s)) _spell = null;
            Model.PushControl.InputMonitor.KeyFilter = null;
            // 保留原拼写族语义：回调异常不向上冒（关窗由 ticket 的 finally 保证）。
            try { s.Ticket.CompleteThenClose(result); } catch { }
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

                // P2：拼写会话挂 ticket。先回调再关窗；Esc/跳过/超时/外部关闭都只完成一次。
                var session = new SpellSession { Slots = slots, Answer = answer };
                var ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.BeforeClose, callback, true);
                session.Ticket = ticket;
                _spell = session;
                // 关闭清理（LIFO）：作废会话、解绑全局按键过滤器，然后才允许 FormClosed 的 -1 兜底回调。
                ticket.AddCleanup(() =>
                {
                    session.Done = true;
                    if (ReferenceEquals(_spell, session)) _spell = null;
                    Model.PushControl.InputMonitor.KeyFilter = null;
                });
                btnSkip.Click += (s, e) => FinishSpell(session, form, -1);

                ticket.ArmTimeout(timeoutMs, t => FinishSpell(session, form, -1));

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
                form.ReassertTopMostWithoutActivation();
                form.BeginInvoke(new Action(() => form.ReassertTopMostWithoutActivation()));

                // 必须放在 Show 之后：SpellKeyFilter 要求弹窗已可见才开始吞键
                Model.PushControl.InputMonitor.KeyFilter = SpellKeyFilter;
            }));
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

                // P2：先回调再关窗（BeforeClose，保持原惊喜族行为）；一次性完成由 ticket 保证。
                var ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.BeforeClose, callback, true);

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
                    btn.Click += (s, e) => { ticket.MarkAnswered(); ticket.CompleteThenClose(idx); };
                    form.Controls.Add(btn);
                    y += btnHs[i] + btnGap;
                }

                // 超时：先回调 -1 再关窗；交互窗标记 Interactive=true 防止被普通提示关掉。
                ticket.ArmTimeout(timeoutMs, t => t.CompleteThenClose(-1));

                _isHidden = false;
                _current = form;
                SuppressSpaceEnterKeys(form);
                form.Show();
            }));
        }
    }
}
