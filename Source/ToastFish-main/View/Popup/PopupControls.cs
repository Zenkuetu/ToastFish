using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ToastFish.Model.Ai;
using ToastFish.Model.SqliteControl;

namespace ToastFish.View
{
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
    /// ⚠️ WinForms 的托管 TopMost 属性会在显示时用会激活窗口的 SetWindowPos，
    /// 它会覆盖 ShowWithoutActivation 的保护（实测首个弹窗仍会变成前台）。
    /// 因此置顶必须统一走下面的 ReassertTopMostWithoutActivation（SWP_NOACTIVATE），
    /// 构造函数/拆出的弹窗代码里都不得给窗体赋值 TopMost = true / BringToFront。
    /// </summary>
    internal class NoActivateForm : Form
    {
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOOWNERZORDER = 0x0200;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        // #161：全屏门卫把「调用方要求显示」与「窗口真的可见」分开。等待期间窗口保持隐藏，
        // 不占置顶带、不激活、不启动倒计时；每 200ms 在 UI 线程复询。
        // 已显示的窗若随后进入全屏（先开学习、再启动游戏）同样主动让出屏幕并暂停倒计时，
        // 直到脱离全屏再回原状态；不能只在首次 Show 时检查一次。
        private const int ShowGatePollMs = 200;
        private System.Windows.Forms.Timer _showGateTimer;
        private bool _showPending;
        private bool _fullscreenSuspended;

        internal bool IsShowPending { get { return _showPending; } }
        internal bool IsFullscreenSuspended { get { return _fullscreenSuspended; } }
        internal bool IsWaitingForFullscreenExit { get { return _showPending || _fullscreenSuspended; } }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        /// <summary>
        /// 所有弹窗的显示/再次显示（Alt+H）都经过这里。ShowWithoutActivation
        /// 负责用 SW_SHOWNOACTIVATE 显示，之后立即用 SWP_NOACTIVATE 设回置顶带；
        /// 句柄已提前创建时，显示前也先置顶，避免先以普通层级闪一下。
        /// 不设置 WS_EX_NOACTIVATE：它会永久禁止激活，破坏输入框与回车/ESC 语义。
        /// </summary>
        protected override void SetVisibleCore(bool value)
        {
            if (!value)
            {
                CancelDeferredShow();
                base.SetVisibleCore(false);
                return;
            }

            // 已经真正可见时的重复 SetVisibleCore 只维持旧语义，不因游戏此刻全屏而反向隐藏它。
            if (Visible)
            {
                base.SetVisibleCore(true);
                ReassertTopMostWithoutActivation();
                EnsureGateMonitor();
                return;
            }

            if (FullscreenPopupGate.ShouldDefer())
            {
                DeferShowUntilAllowed();
                return;
            }

            CancelDeferredShow();
            base.SetVisibleCore(true);
            ReassertTopMostWithoutActivation();
            EnsureGateMonitor();
        }

        private void EnsureGateMonitor()
        {
            if (!IsHandleCreated) CreateHandle();
            if (_showGateTimer == null)
            {
                _showGateTimer = new System.Windows.Forms.Timer { Interval = ShowGatePollMs };
                _showGateTimer.Tick += OnShowGateTick;
            }
            if (!_showGateTimer.Enabled) _showGateTimer.Start();
        }

        /// <summary>暂不交给 WinForms 显示：仅建隐藏句柄以便 Close/FormClosed 仍走统一生命周期。</summary>
        private void DeferShowUntilAllowed()
        {
            _showPending = true;
            EnsureGateMonitor();
        }

        private void OnShowGateTick(object sender, EventArgs e)
        {
            if (IsDisposed)
            {
                if (_showGateTimer != null) _showGateTimer.Stop();
                return;
            }
            bool blocked = FullscreenPopupGate.ShouldDefer();
            if (_showPending)
            {
                if (blocked) return;
                // 真正走一次正常的显示入口；base 会触发 VisibleChanged，超时表从那一刻才开始。
                // 计时器不在这里停：显示之后还要继续看守「先弹窗、后进全屏」。
                _showPending = false;
                base.SetVisibleCore(true);
                ReassertTopMostWithoutActivation();
                return;
            }
            if (_fullscreenSuspended)
            {
                if (blocked) return;
                ResumeAfterFullscreen();
                return;
            }
            if (Visible)
            {
                if (blocked) SuspendForFullscreen();
                return;
            }
            // 用户 Alt+H 收起或正常关闭：CancelDeferredShow 已撤去所有等待状态，无需轮询。
            if (_showGateTimer != null) _showGateTimer.Stop();
        }

        // 把已经真正可见的窗暂时从桌面撤下。不关闭、不投递结果、不重置剩余时限。
        private void SuspendForFullscreen()
        {
            if (_fullscreenSuspended || !Visible) return;
            var st = Tag as NotificationForm.PopupState;
            if (st != null && st.Timer != null && st.Timer.Enabled)
            {
                int elapsed = (int)(DateTime.Now - st.StartedAt).TotalMilliseconds;
                st.PausedRemainingMs = Math.Max(1000, st.TotalMs - elapsed);
                st.Timer.Stop();
            }
            _fullscreenSuspended = true;
            base.SetVisibleCore(false);   // 走内部让出，不调用 CancelDeferredShow / 不取消监视
        }

        private void ResumeAfterFullscreen()
        {
            _fullscreenSuspended = false;
            var st = Tag as NotificationForm.PopupState;
            if (st != null && st.Timer != null && st.PausedRemainingMs > 0)
            {
                st.TotalMs = st.PausedRemainingMs;
                st.Timer.Interval = st.PausedRemainingMs;
                st.PausedRemainingMs = -1;
                st.ResumeTimerOnDisplay = true;   // VisibleChanged 消费并恢复计时
            }
            base.SetVisibleCore(true);
            ReassertTopMostWithoutActivation();
        }

        // 供 Alt+H 在 Show 已被延后（Visible 仍 false）或已因全屏自动让出时撤销等待，
        // 不能依赖 Hide 是否触发 setter。手动隐藏后不自动恢复，必须由用户 Alt+H/Alt+Q 恢复。
        internal void CancelDeferredShow()
        {
            _showPending = false;
            _fullscreenSuspended = false;
            if (_showGateTimer != null) _showGateTimer.Stop();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _showGateTimer != null)
            {
                _showGateTimer.Stop();
                _showGateTimer.Dispose();
                _showGateTimer = null;
            }
            _showPending = false;
            _fullscreenSuspended = false;
            base.Dispose(disposing);
        }

        /// <summary>
        /// 只在必要时把本窗重新放回置顶带顶部，绝不激活窗口。
        /// WinForms 的托管 TopMost/BringToFront、Control.Focus 都会激活窗口，
        /// 不能用于显示时置顶或异步重申置顶。这里显式使用 SWP_NOACTIVATE。
        /// </summary>
        internal void ReassertTopMostWithoutActivation()
        {
            // 延后显示期间也没有资格进入 Z 序：只创建了隐藏句柄，绝不把置顶带压到全屏游戏之上。
            // 已自动让出或 Alt+H 隐藏的窗，排队到期的重申也不能把它重新抬回 Z 序。
            if (IsDisposed || !IsHandleCreated || !Visible || _showPending || _fullscreenSuspended) return;
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }

        /// <summary>
        /// 弹窗里的控件焦点只允许在当前已激活窗口本来就是弹窗时设置。
        /// WinForms 的 Focus() 会调用 SetFocus：即使窗体是 SW_SHOWNOACTIVATE 显示的，
        /// 对未激活窗体里的控件调用它仍可把该窗体转为活动窗口，从其他程序抢走焦点。
        /// 显示后、异步内容到达后都应使用此入口；若前台是别的程序甚至 WPF 设置窗，就保持原位，
        /// 等用户主动点击控件后由系统正常激活（不常驻 WS_EX_NOACTIVATE，键盘交互不受影响）。
        /// </summary>
        internal static void FocusIfOwnProcessIsForeground(Control control)
        {
            if (control == null || control.IsDisposed || !control.CanFocus) return;
            Form form = control.FindForm();
            if (form == null || form.IsDisposed || !form.Visible) return;
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return;
            // FromHandle 对外进程或非 WinForms 的 WPF 窗口返回 null；只放行本窗
            // 或被替换的前一个 WinForms 弹窗（阅读→测验的连续切换仍需移交焦点）。
            if (foreground != form.Handle && !(Control.FromHandle(foreground) is NoActivateForm)) return;
            control.Focus();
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
    ///   · 生命周期由 PopupTicket 统一管理（超时 Timer + PopupState、_current 注册与注销、FormClosed 清理）；
    ///     本类保留外观、定位与 Alt 放大，不再另挂 FormClosed / Timer。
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
                    if (name == "LogPopup" || name == "CallerName" || name == ".ctor") continue;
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
            // 不赋值 TopMost：WinForms 会以激活窗口的 SetWindowPos 实现它，
            // 从而绕过 ShowWithoutActivation；置顶统一由 NoActivateForm.SetVisibleCore 设置。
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

        // ===== Alt 等比放大实现 =====

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        private const int WM_SETREDRAW = 0x000B;

        /// <summary>轮询 Alt 状态：连续按住超过 ZoomHoldMs 才放大，松开立刻还原</summary>
        private void PollZoom()
        {
            if (IsDisposed) return;
            // 等待全屏退出时不要因用户按着 Alt（包括 Alt+H/Q）提前缩放或碰 Z 序。
            if (!Visible)
            {
                _modHeldMs = 0;
                return;
            }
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
                    ReassertTopMostWithoutActivation();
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
