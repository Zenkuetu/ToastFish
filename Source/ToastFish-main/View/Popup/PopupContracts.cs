using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

namespace ToastFish.View
{
    /// <summary>弹窗在通知体系中的所有权角色（只描述生命周期，不参与场景布局）。</summary>
    internal enum PopupRole
    {
        /// <summary>接管 _current 的宿主弹窗；关闭时清理 _current / _isHidden。</summary>
        Primary,
        /// <summary>浮在宿主上方的提示消息；不接管 _current，可被下一个交互窗收走。</summary>
        Overlay,
        /// <summary>答错预览浮层；不接管 _current，且不会被下一个弹窗的 CloseMessageOverlays 收走。</summary>
        Preview
    }

    /// <summary>完成回调相对于 Close() 的次序。Close() 同步触发 FormClosed，顺序必须先定好。</summary>
    internal enum PopupOrder
    {
        /// <summary>先回调（或先保留结果）再关窗，如阅读/惊喜/拼写/对话框。</summary>
        BeforeClose,
        /// <summary>先关窗再回调，如单词/测验：先让 Ownership 清零，再唤醒等待方。</summary>
        AfterClose
    }

    /// <summary>
    /// 一次性完成凭据：Reserve 原子地占住唯一结果（先于 Close），TryComplete/DeliverReserved
    /// 原子地保证 callback 最多执行一次。回调在锁外执行，不吞异常，也不在回调里持锁。
    /// </summary>
    internal sealed class PopupCompletion
    {
        private readonly object _gate = new object();
        private Action<int> _callback;
        private bool _reserved;
        private bool _delivered;
        private int _result;

        internal PopupCompletion(Action<int> callback)
        {
            _callback = callback;
        }

        internal bool IsReserved
        {
            get { lock (_gate) { return _reserved; } }
        }

        internal bool IsDelivered
        {
            get { lock (_gate) { return _delivered; } }
        }

        /// <summary>占住结果（第一个调用者生效）。不执行回调。</summary>
        internal bool Reserve(int result)
        {
            lock (_gate)
            {
                if (_reserved) return false;
                _reserved = true;
                _result = result;
                return true;
            }
        }

        /// <summary>占住结果（若尚未占住）并执行回调；只有第一次真正投递的调用返回 true。</summary>
        internal bool TryComplete(int result)
        {
            Action<int> cb;
            lock (_gate)
            {
                if (!_reserved)
                {
                    _reserved = true;
                    _result = result;
                }
                if (_delivered) return false;
                _delivered = true;
                cb = _callback;
                _callback = null;
            }
            if (cb != null) cb(_result);
            return true;
        }

        /// <summary>投递先前 Reserve 的结果；未占住或已投递时返回 false。</summary>
        internal bool DeliverReserved()
        {
            Action<int> cb;
            int result;
            lock (_gate)
            {
                if (!_reserved || _delivered) return false;
                _delivered = true;
                cb = _callback;
                _callback = null;
                result = _result;
            }
            if (cb != null) cb(result);
            return true;
        }
    }

    /// <summary>
    /// 一次弹窗展示的生命周期凭据：统一持有 completion、PopupState（Timer/隐藏恢复所需）、
    /// 归属角色，以及关闭时的家族清理项（取消计时器、解绑钩子等）。
    /// 只负责生命周期，不碰任何布局、文案或业务回调内部。
    /// </summary>
    internal sealed class PopupTicket
    {
        private static long _nextId;
        private readonly List<Action> _cleanups = new List<Action>();
        private readonly object _cleanupGate = new object();
        private bool _cleaned;
        private int _closeRequested;
        private bool _handoffPending;

        internal readonly long Id;
        internal Form Form { get; private set; }
        internal readonly PopupRole Role;
        internal readonly PopupOrder Order;
        internal readonly bool Interactive;
        internal readonly PopupCompletion Completion;
        internal readonly NotificationForm.PopupState State;

        internal PopupTicket(Form form, PopupRole role, PopupOrder order, Action<int> callback, bool interactive)
            : this(form, role, order, new PopupCompletion(callback), interactive)
        {
        }

        internal PopupTicket(Form form, PopupRole role, PopupOrder order, PopupCompletion completion, bool interactive)
        {
            if (form == null) throw new ArgumentNullException("form");
            if (completion == null) throw new ArgumentNullException("completion");
            Id = Interlocked.Increment(ref _nextId);
            Form = form;
            Role = role;
            Order = order;
            Interactive = interactive;
            Completion = completion;
            State = new NotificationForm.PopupState
            {
                Timer = null,
                TotalMs = 0,
                StartedAt = DateTime.Now,
                PausedRemainingMs = -1,
                Interactive = interactive,
                Answered = false,
                Ticket = this
            };
            form.VisibleChanged += OnTicketFormVisibleChanged;
        }

        // #161：全屏门卫可能把 Show 延后。只有 Form 真的由 WinForms 显示（VisibleChanged）
        // 才启动首次超时；仅创建隐藏句柄、等待中或 Alt+H 暂存都不消耗时限。
        private void OnTicketFormVisibleChanged(object sender, EventArgs e)
        {
            if (!ReferenceEquals(sender, Form)) return;
            var form = (Form)sender;
            if (form.IsDisposed || !form.Visible) return;
            StartCountdownIfShown();
        }

        /// <summary>可见后的共同入口（也由 Alt+H 恢复路径在 Show 后调用；幂等）。</summary>
        internal void StartCountdownIfShown()
        {
            var form = Form;
            if (form == null || form.IsDisposed || !form.Visible) return;
            var state = State;
            var timer = state.Timer;
            if (timer == null) return;
            // Alt+H 恢复时上一次计时已经把 CountdownStarted 置 true；恢复意图必须先消费，
            // 否则 Timer 永远不再启动。首次显示的 ResumeTimerOnDisplay 为 false。
            if (state.ResumeTimerOnDisplay)
            {
                state.ResumeTimerOnDisplay = false;
                state.CountdownStarted = true;
                state.PausedRemainingMs = -1;
                state.StartedAt = DateTime.Now;
                timer.Start();
                return;
            }
            if (state.CountdownStarted) return;
            state.CountdownStarted = true;
            state.PausedRemainingMs = -1;
            state.StartedAt = DateTime.Now;
            timer.Start();
        }

        internal bool IsReserved { get { return Completion.IsReserved; } }
        internal bool IsDelivered { get { return Completion.IsDelivered; } }

        /// <summary>登记关闭清理（LIFO 执行，幂等）。例如解绑 KeyFilter / HotKey 订阅或额外 Timer。</summary>
        internal void AddCleanup(Action action)
        {
            if (action == null) return;
            lock (_cleanupGate) { _cleanups.Add(action); }
        }

        internal void RunCleanups()
        {
            List<Action> copy;
            lock (_cleanupGate)
            {
                if (_cleaned) return;
                _cleaned = true;
                copy = new List<Action>(_cleanups);
                _cleanups.Clear();
            }

            // 先取消自动超时计时器，再反序执行家族资源清理（后登记先清理）。
            var timer = State.Timer;
            if (timer != null)
            {
                try { timer.Stop(); } catch { }
                try { timer.Dispose(); } catch { }
            }
            for (int i = copy.Count - 1; i >= 0; i--)
            {
                try { copy[i](); } catch { }
            }
        }

        /// <summary>武装自动超时（timeoutMs &lt;= 0 不建 Timer：阅读/短文无时限契约）。Tick 先停表再交给家族动作。</summary>
        internal void ArmTimeout(int timeoutMs, Action<PopupTicket> onTimeout)
        {
            if (timeoutMs <= 0 || onTimeout == null) return;
            var timer = new System.Windows.Forms.Timer { Interval = timeoutMs };
            State.Timer = timer;
            State.TotalMs = timeoutMs;
            State.PausedRemainingMs = -1;
            State.CountdownStarted = false;
            State.ResumeTimerOnDisplay = false;
            State.StartedAt = DateTime.Now;
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (Form.IsDisposed) return;
                onTimeout(this);
            };
            // #161：不可在这里 timer.Start()——弹窗可能因全屏被延后。
            // 真正可见后由 VisibleChanged 启动（已直接可见的旧调用也走同一入口）。
            StartCountdownIfShown();
        }

        /// <summary>单词/测验超时：停表并隐藏，但不完成、不关闭（保留 _current，Alt+H/Alt+Q 可恢复）。</summary>
        internal void HideWithoutCompleting()
        {
            var timer = State.Timer;
            if (timer != null) timer.Stop();
            if (Form.IsDisposed) return;
            Form.Hide();
            if (Role == PopupRole.Primary) NotificationForm.Hidden = true;
        }

        internal void MarkAnswered()
        {
            State.Answered = true;
        }

        /// <summary>本次 Close 是否为 Essay Phase1→Phase2 的阶段交接（关闭旧阶段但不完成回调）。</summary>
        internal bool ConsumeHandoffPending()
        {
            bool pending = _handoffPending;
            _handoffPending = false;
            return pending;
        }

        /// <summary>标记下一次 Close 为阶段交接：只释放旧阶段 Timer/订阅和窗体，不投递结果。</summary>
        internal void BeginHandoff()
        {
            _handoffPending = true;
        }

        /// <summary>
        /// 把同一 ticket（同一 PopupCompletion、同一 State）接到下一阶段的新窗体。
        /// 只是生命周期换绑：清掉旧阶段的计时器/清理项/关闭标记，不改布局和业务。
        /// </summary>
        internal void ContinueWith(Form newForm)
        {
            if (newForm == null) throw new ArgumentNullException("newForm");
            Form = newForm;
            _handoffPending = false;
            Interlocked.Exchange(ref _closeRequested, 0);
            lock (_cleanupGate) { _cleanups.Clear(); _cleaned = false; }
            State.Timer = null;
            State.TotalMs = 0;
            State.StartedAt = DateTime.Now;
            State.PausedRemainingMs = -1;
            State.CountdownStarted = false;
            State.ResumeTimerOnDisplay = false;
            State.Interactive = Interactive;
            State.Answered = false;
            State.Ticket = this;
            newForm.Tag = State;
            newForm.VisibleChanged += OnTicketFormVisibleChanged;
            newForm.FormClosed += (s, e) => NotificationForm.OnTicketFormClosed(this, newForm);
        }
        internal bool TryComplete(int result)
        {
            return Completion.TryComplete(result);
        }

        /// <summary>先回调再关窗（BeforeClose）。回调抛异常也保证继续关窗，异常照常向上抛。</summary>
        internal bool CompleteThenClose(int result)
        {
            bool first = false;
            try { first = Completion.TryComplete(result); }
            finally { Close(); }
            return first;
        }

        /// <summary>先原子占住结果、关窗（FormClosed 管线看到已占住则不做 -1 兜底），再投递结果。</summary>
        internal bool CloseThenComplete(int result)
        {
            bool reserved = Completion.Reserve(result);
            Close();
            if (!reserved) return false;
            return Completion.DeliverReserved();
        }

        /// <summary>幂等关窗；不直接完成回调（FormClosed 管线兜底 -1）。</summary>
        internal void Close()
        {
            if (Interlocked.Exchange(ref _closeRequested, 1) != 0) return;
            if (Form.IsDisposed) return;
            try { Form.Close(); } catch (ObjectDisposedException) { }
        }
    }
}
