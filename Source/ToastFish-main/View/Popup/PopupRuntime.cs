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
            public bool CountdownStarted;  // #161：Timer 是否已随真实首次显示启动（延后等待期不计时）
            public bool ResumeTimerOnDisplay; // #161：Alt+H 恢复排定，等真正可见再起表
            public bool Interactive;       // #94：是否"正在等用户按键"的弹窗（单词 / 测验）
            public bool Answered;          // #94：用户已经作答，可以安全关闭了
            public PopupTicket Ticket;     // P2：本次展示的生命周期凭据（PopupContracts.cs）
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

        // #161：Show 已被调用但全屏门卫尚未真正显示。等待中的弹窗仍是活弹窗（AwaitAnswer/HasAnyLivePopup），
        // 但不能接收游戏的按键，也不能被 Alt+Q 当成「已在屏幕、没有可恢复项」。
        internal static bool IsCurrentPopupPendingDisplay
        {
            get
            {
                var f = _current as NoActivateForm;
                return f != null && !f.IsDisposed && f.IsWaitingForFullscreenExit;
            }
        }

        // 只有用户真正看得见的当前弹窗才接受答案类按键。手动 Alt+H 隐藏、全屏延后期均为 false。
        internal static bool IsCurrentPopupVisibleForInput
        {
            get
            {
                var f = _current;
                if (f == null || f.IsDisposed || _isHidden || !f.Visible) return false;
                var gated = f as NoActivateForm;
                return gated == null || !gated.IsShowPending;
            }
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
        /// <summary>
        /// P2：所有 ticket 化弹窗共用的生命周期入口。
        /// 建立 Tag=PopupState（供 Alt+H 暂停/恢复）并挂唯一 FormClosed 管线：
        /// 先清计时器/家族资源 → 未占住结果时兜底回调 -1 → 按角色清理 _current/_isHidden/overlay/preview 所有权 → Dispose。
        /// </summary>
        internal static PopupTicket CreateTicket(Form form, PopupRole role, PopupOrder order, Action<int> callback, bool interactive)
        {
            return CreateTicketWithCompletion(form, role, order, new PopupCompletion(callback), interactive);
        }

        /// <summary>与 CreateTicket 相同，但使用调用方共享的一次性完成凭据（Essay Phase1/2 同一逻辑弹窗）。</summary>
        internal static PopupTicket CreateTicketWithCompletion(Form form, PopupRole role, PopupOrder order, PopupCompletion completion, bool interactive)
        {
            if (form == null) throw new ArgumentNullException("form");
            var ticket = new PopupTicket(form, role, order, completion, interactive);
            form.Tag = ticket.State;
            form.FormClosed += (s, e) => OnTicketFormClosed(ticket, form);
            return ticket;
        }

        internal static void OnTicketFormClosed(PopupTicket ticket, Form form)
        {
            ticket.RunCleanups();
            bool handoff = ticket.ConsumeHandoffPending();
            try
            {
                // FormClosed 兜底：用户/系统关窗而未作答时仅首次回调 -1。
                // 若结果已被 Reserve（CloseThenComplete/CompleteThenClose），这里不再投递。
                // 阶段交接关闭旧窗：同一 ticket 马上接到 Phase2，不算用户取消。
                if (!handoff && !ticket.Completion.IsReserved) ticket.TryComplete(-1);
            }
            finally
            {
                if (ticket.Role == PopupRole.Primary)
                {
                    bool wasCurrent = ReferenceEquals(_current, form);
                    if (wasCurrent) _current = null;
                    _isHidden = false;
                    // 仅当关闭的正是当前短文宿主时复位；若回调已同步打开下一个短文窗，不误清它的标志。
                    if (wasCurrent) EssayPopupActive = false;
                }
                _overlayForms.Remove(form);
                _previewForms.Remove(form);
                try { form.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        // #140：连按 Alt+Q 时同一条提示会一层层叠在弹窗上方，这里做个 1.5 秒去重
        private static string _lastMsgText;
        private static DateTime _lastMsgAt = DateTime.MinValue;
        private static readonly object _msgLock = new object();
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
                    state.PausedRemainingMs = -1;
                    // #161：先把恢复意图登记给 ticket；Show 可能又一次被全屏门卫延后。
                    // Timer.Start/StartedAt 只在真正 Visible 时发生，不在这里提前计时。
                    state.ResumeTimerOnDisplay = true;
                }
                _current.Show();
                state?.Ticket?.StartCountdownIfShown();
                _isHidden = false;
            }
            else
            {
                // 隐藏：停止 Timer，记录剩余时间
                var gateForm = _current as NoActivateForm;
                bool pendingBeforeFirstDisplay = gateForm != null && gateForm.IsShowPending;
                bool fullscreenSuspended = gateForm != null && gateForm.IsFullscreenSuspended;
                if (state?.Timer != null)
                {
                    if (fullscreenSuspended)
                    {
                        // 自动让出时已停表并保存剩余时间；这里只把「自动恢复」改成用户手动隐藏，
                        // 不再按 StartedAt 二次重算（那会覆盖暂停值并把时限拉长）。
                        state.Timer.Stop();
                    }
                    else
                    {
                        state.Timer.Stop();
                        if (pendingBeforeFirstDisplay)
                        {
                            // #161：等待全屏期间没有 StartedAt 可算，Save 的 TotalMs 就是下次可用的时限
                            // （首次显示为原始 timeout；已恢复过则为上次暂停的 PausedRemainingMs）。
                            state.PausedRemainingMs = state.TotalMs;
                            state.CountdownStarted = false;
                            state.ResumeTimerOnDisplay = false;
                        }
                        else
                        {
                            int elapsed = (int)(DateTime.Now - state.StartedAt).TotalMilliseconds;
                            state.PausedRemainingMs = Math.Max(1000, state.TotalMs - elapsed);
                        }
                    }
                }
                // Visible 已为 false 的等待窗，Hide setter 可能不再调用 SetVisibleCore(false)，
                // 必须显式撤掉仍在游走的门卫；保留 _current 供 Alt+H/Alt+Q 恢复。
                if (gateForm != null && (pendingBeforeFirstDisplay || fullscreenSuspended))
                    gateForm.CancelDeferredShow();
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
            if (_isHidden)
            {
                ToggleVisibility();
                return true;
            }
            // 初次 Show 已被门卫延后：它本来就在等待自动显示，不是「没有可恢复弹窗」。
            return IsCurrentPopupPendingDisplay;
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
    }
}
