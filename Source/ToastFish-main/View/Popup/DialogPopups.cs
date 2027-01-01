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
        /// 非阻塞显示交互式弹窗（纯文本版 — 向后兼容）
        /// </summary>
        public static void ShowWithButtonsAsync(string title, string message,
            string[] buttonLabels, Action<int> callback, int timeoutMs = TIMEOUT_DIALOG)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) { callback(-1); return; }

            dispatcher.BeginInvoke(new Action(() =>
            {
                // 清理和创建窗口逻辑同上，用 Async 路径不再详述
                // 此方法已废弃，保留仅为兼容
                callback(-1);
            }));
        }
        public static void ShowMessage(string title, string message, int autoDismissMs = TIMEOUT_MSG)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) return;

            lock (_msgLock)
            {
                if (message == _lastMsgText && (DateTime.Now - _lastMsgAt).TotalMilliseconds < 1500) return;
                _lastMsgText = message;
                _lastMsgAt = DateTime.Now;
            }

            dispatcher.BeginInvoke(new Action(() =>
            {
                // #94（3.4.1）：正在等用户按键的单词/测验弹窗不能被提示消息顶掉。
                // 旧行为是无条件 Close + Dispose，等待热键的线程从此永远等不到回调，
                // 整轮复习卡死（IsLearningActive 永远是 true），ALT+Q / ALT+H 全部失效、只能重启软件。
                // 现在改成叠在上方的一层浮层，并且不接管 _current，原弹窗继续等按键。
                bool overlay = IsLiveInteractiveUnanswered();
                if (!overlay)
                {
                    CloseMessageOverlays();
                    _current?.Close();
                    _current?.Dispose();
                }

                var form = new PopupForm(420, 160, title, font: new Font("Microsoft YaHei UI", 12), margin: 16);

                // 定位：普通提示在右下角；浮层提示吊在答题弹窗上方（绝不压住题目/选项）
                var wa = Screen.PrimaryScreen.WorkingArea;
                if (overlay)
                {
                    PlaceOverlay(form, wa);
                }
                else
                {
                    form.PlaceBottomRight(wa);
                }

                var titleLabel = new Label
                {
                    Text = title,
                    ForeColor = Color.FromArgb(136, 136, 136),
                    Font = new Font("Microsoft YaHei UI", 9),
                    Location = new Point(16, 12),
                    AutoSize = true
                };
                form.Controls.Add(titleLabel);

                var bodyLabel = new Label
                {
                    Text = message,
                    ForeColor = Color.White,
                    Font = new Font("Microsoft YaHei UI", 13),
                    Location = new Point(16, 32),
                    MaximumSize = new Size(380, 0),
                    AutoSize = true
                };
                form.Controls.Add(bodyLabel);

                // P2：普通提示 Primary；答题期提示 Overlay（不接管 _current、可被下个交互窗收走）。
                // 都标 Interactive=false；自动消失只关窗，不投递任何业务回调。
                var ticket = CreateTicket(form, overlay ? PopupRole.Overlay : PopupRole.Primary,
                    PopupOrder.BeforeClose, null, false);
                ticket.ArmTimeout(autoDismissMs, t => t.Close());

                if (!overlay)
                {
                    _isHidden = false;
                    _current = form;
                }
                else
                {
                    _overlayForms.Add(form);
                }
                form.Show();
            }));
        }
        // ── #104（3.4.3）：下载进度浮层 ──
        /// <summary>
        /// 下载新版本时显示的进度浮层。它**不接管 _current、也不关闭任何弹窗**，只作为 overlay 存在：
        /// 学习轮次进行中手动点「检查更新」也不会打断正在答题的弹窗。
        /// Report / Close 可以从后台线程调用（内部切回 UI 线程）。
        /// </summary>
        public sealed class ProgressPopup
        {
            private readonly Form _form;
            private readonly Label _label;
            private readonly ProgressBar _bar;
            private volatile bool _closed;

            internal ProgressPopup(Form form, Label label, ProgressBar bar)
            {
                _form = form;
                _label = label;
                _bar = bar;
            }

            /// <summary>更新进度；percent &lt; 0 表示总长度未知（进度条走跑马灯）</summary>
            public void Report(int percent, string text)
            {
                if (_closed || _form == null) return;
                var dispatcher = Model.PushControl.PushWords.UIDispatcher;
                if (dispatcher == null) return;
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || _form.IsDisposed) return;
                    try
                    {
                        if (percent < 0)
                        {
                            if (_bar.Style != ProgressBarStyle.Marquee) _bar.Style = ProgressBarStyle.Marquee;
                        }
                        else
                        {
                            if (_bar.Style != ProgressBarStyle.Continuous) _bar.Style = ProgressBarStyle.Continuous;
                            int v = percent > 100 ? 100 : percent;
                            _bar.Value = v < 0 ? 0 : v;
                        }
                        _label.Text = text ?? "";
                    }
                    catch { }
                }));
            }

            /// <summary>关闭浮层（幂等，可从任意线程调用）</summary>
            public void Close()
            {
                if (_closed) return;
                _closed = true;
                var dispatcher = Model.PushControl.PushWords.UIDispatcher;
                if (dispatcher == null)
                {
                    try { if (_form != null) _form.Close(); } catch { }
                    return;
                }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_form == null) return;
                        _overlayForms.Remove(_form);
                        _form.Close();
                    }
                    catch { }
                }));
            }
        }

        /// <summary>
        /// 显示「正在下载更新」的进度浮层，返回可更新的句柄。没有 UI 线程时返回空句柄（不会崩）。
        /// </summary>
        public static ProgressPopup ShowProgressPopup(string title, string initialText)
        {
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) return new ProgressPopup(null, null, null);

            ProgressPopup result = null;
            dispatcher.Invoke(new Action(() =>
            {
                CloseMessageOverlays();   // 先收掉还在飘的提示，避免三层叠在一起
                var form = new PopupForm(460, 154, title, font: new Font("Microsoft YaHei UI", 12), margin: 16);

                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                var titleLabel = new Label
                {
                    Text = title,
                    ForeColor = Color.FromArgb(136, 136, 136),
                    Font = new Font("Microsoft YaHei UI", 9),
                    Location = new Point(16, 12),
                    AutoSize = true
                };
                form.Controls.Add(titleLabel);

                var textLabel = new Label
                {
                    Text = initialText ?? "",
                    ForeColor = Color.White,
                    Font = new Font("Microsoft YaHei UI", 11),
                    Location = new Point(16, 36),
                    MaximumSize = new Size(420, 44),
                    AutoSize = false,
                    Size = new Size(420, 44)
                };
                form.Controls.Add(textLabel);

                var bar = new ProgressBar
                {
                    Location = new Point(16, 96),
                    Size = new Size(420, 14),
                    Minimum = 0,
                    Maximum = 100,
                    Value = 0,
                    Style = ProgressBarStyle.Marquee   // 总长度未知时先走跑马灯
                };
                form.Controls.Add(bar);

                // P2：进度浮层只作 Overlay：不接管 _current、无回调、无自动超时；关闭清理统一走 ticket。
                CreateTicket(form, PopupRole.Overlay, PopupOrder.BeforeClose, null, false);
                _overlayForms.Add(form);   // 只当 overlay：绝不接管 _current
                form.Show();

                result = new ProgressPopup(form, textLabel, bar);
            }));

            return result != null ? result : new ProgressPopup(null, null, null);
        }

        public static Task<int> ShowWithButtons(string title, string message,
            string[] buttonLabels, int timeoutMs = TIMEOUT_DIALOG, bool vertical = false)
        {
            var tcs = new TaskCompletionSource<int>();
            var dispatcher = Model.PushControl.PushWords.UIDispatcher;
            if (dispatcher == null) return Task.FromResult(-1);

            dispatcher.BeginInvoke(new Action(() =>
            {
                CloseMessageOverlays();
                _current?.Close();
                _current?.Dispose();

                // #120：全部按真实文本量高/量宽。
                // 旧版写死 440×200、正文 MaximumSize(400,60)、按钮 95×30 →
                // 3 行正文被 60px 砍掉最后一行（「标了就不必重学一遍。」只剩「标了就不」），
                // 10pt 的「标记为已会」在 95px 里放不下，被截成「标记为已」。
                const int PadX = 16;
                const int BtnH = 30;
                const int BtnGap = 10;

                var titleFont = new Font("Microsoft YaHei UI", 9);
                var bodyFont = new Font("Microsoft YaHei UI", 13);
                var btnFont = new Font("Microsoft YaHei UI", 10);

                // 1) 先量按钮：文字宽 + 左右内边距，最少 96
                var btnW = new int[buttonLabels.Length];
                int rowW = 0, maxBtnW = 0;
                for (int i = 0; i < buttonLabels.Length; i++)
                {
                    btnW[i] = Math.Max(96, TextRenderer.MeasureText(buttonLabels[i], btnFont).Width + 30);
                    rowW += btnW[i];
                    if (btnW[i] > maxBtnW) maxBtnW = btnW[i];
                }
                rowW += BtnGap * Math.Max(0, buttonLabels.Length - 1);

                // 2) 窗体宽度：默认 440，按钮排不下就加宽（竖排时只需容下最宽的那个按钮）
                int formW = vertical
                    ? Math.Max(460, maxBtnW + PadX * 2)
                    : Math.Max(440, rowW + PadX * 2);
                int contentW = formW - PadX * 2;

                // 3) 再量正文高度（AutoSize=false + 显式尺寸，才能真正把整段画出来）
                int titleH = TextRenderer.MeasureText(title, titleFont, new Size(contentW, 9999),
                    TextFormatFlags.WordBreak).Height;
                int bodyH = TextRenderer.MeasureText(message, bodyFont, new Size(contentW, 9999),
                    TextFormatFlags.WordBreak).Height + 4;   // 4px 余量：Label 与 MeasureText 的行高取整不同

                int titleTop = 10;
                int bodyTop = titleTop + titleH + 6;
                int btnY = bodyTop + bodyH + 18;
                // #144：竖排选题（Alt+R 短文练习）——一行一个按钮、占满内容宽度，
                // 比横排 5 个窄按钮好点，也不会被 96px 最小宽截断标签。
                int btnHeight = vertical ? 40 : BtnH;
                int btnVGap = vertical ? 8 : BtnGap;
                int formH = vertical
                    ? btnY + buttonLabels.Length * (btnHeight + btnVGap) - btnVGap + 16
                    : btnY + BtnH + 16;

                var form = new PopupForm(formW, formH, title, font: bodyFont, margin: 16);

                var wa = Screen.PrimaryScreen.WorkingArea;
                form.PlaceBottomRight(wa);

                var titleLabel = new Label
                {
                    Text = title,
                    ForeColor = Color.FromArgb(136, 136, 136),
                    Font = titleFont,
                    Location = new Point(PadX, titleTop),
                    Size = new Size(contentW, titleH),
                    AutoSize = false
                };
                form.Controls.Add(titleLabel);

                var bodyLabel = new Label
                {
                    Text = message,
                    ForeColor = Color.White,
                    Font = bodyFont,
                    Location = new Point(PadX, bodyTop),
                    Size = new Size(contentW, bodyH),
                    AutoSize = false
                };
                form.Controls.Add(bodyLabel);

                // P2：BeforeClose（先投递 TCS 再关窗）；点击/热键/超时/外部关闭竞争时只有首次结果生效。
                var ticket = CreateTicket(form, PopupRole.Primary, PopupOrder.BeforeClose,
                    r => tcs.TrySetResult(r), true);

                // Buttons（右对齐；宽度按文字量，绝不截断）
                int btnX = formW - PadX - rowW;
                for (int i = 0; i < buttonLabels.Length; i++)
                {
                    int idx = i;
                    var btn = new Button
                    {
                        Text = buttonLabels[i],
                        Location = new Point(vertical ? PadX : btnX, vertical ? btnY + i * (btnHeight + btnVGap) : btnY),
                        Size = new Size(vertical ? contentW : btnW[i], btnHeight),
                        BackColor = Color.FromArgb(51, 51, 51),
                        ForeColor = Color.White,
                        FlatStyle = FlatStyle.Flat,
                        Font = btnFont,
                        Tag = idx
                    };
                    btn.FlatAppearance.BorderColor = Color.FromArgb(85, 85, 85);
                    btn.Click += (s, e) => ticket.CompleteThenClose((int)((Button)s).Tag);
                    form.Controls.Add(btn);
                    btnX += btnW[i] + BtnGap;
                }

                // timeoutMs <= 0 = 永久停留，只等用户点按钮（或按 ESC 关）；ArmTimeout 对 <=0 不建 Timer。
                // Interactive=true：等待用户选择的弹窗不得被普通提示消息顶掉。
                ticket.ArmTimeout(timeoutMs, t => t.CompleteThenClose(-1));

                // 快捷键：复用全局热键 ALT+1/2/3/4 → 按钮 0/1/2/3（2026-09-01 新增）
                IDisposable hotkeySub = null;
                try
                {
                    hotkeySub = Model.PushControl.PushWords.HotKeytObservable.Subscribe(key =>
                    {
                        // #161：按钮窗可能仍在全屏延后期或被 Alt+H 收起；游戏里的 Alt+1..4 不算选择。
                        if (!form.Visible) return;
                        int sel = -1;
                        if (key == "1") sel = 0;
                        else if (key == "2") sel = 1;
                        else if (key == "3") sel = 2;
                        else if (key == "4") sel = 3;
                        if (sel >= 0 && sel < buttonLabels.Length)
                        {
                            ticket.CompleteThenClose(sel);
                        }
                    });
                }
                catch { }

                // #119：无论被谁关掉（点按钮 / ESC / 被后一个弹窗顶掉），都要让等待方拿到结果，
                // 否则 await ShowWithButtons 会永远挂起 —— 无超时路径下尤其明显。
                // P2：关闭管线已统一；这里只登记解绑热键订阅（在 -1 兜底投递前执行）。
                ticket.AddCleanup(() => hotkeySub?.Dispose());

                _isHidden = false;
                _current = form;
                form.Show();
            }));
            return tcs.Task;
        }
    }
}
