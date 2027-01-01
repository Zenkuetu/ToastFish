using Microsoft.Toolkit.Uwp.Notifications;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using ToastFish.ViewModel;
using ToastFish.Resources;
using System.Windows.Forms;
using ToastFish.Model.SqliteControl;
using System.Threading;
using ToastFish.Model.Mp3;
using System.Diagnostics;
using ToastFish.Model.PushControl;
using ToastFish.Model.Log;
using System.Speech.Synthesis;
using ToastFish.Model.StartWithWindows;
using ToastFish.View;
using System.IO;
using System.Windows.Xps.Packaging;
using System.Windows.Input;

namespace ToastFish
{
    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {
        
        ToastFishModel Vm = new ToastFishModel();
        Select Se = new Select();
        PushWords pushWords = new PushWords();
        Thread thread = new Thread(new ParameterizedThreadStart(PushWords.Recitation));
        // #155：随机测试借用静态 Select.TABLE_NAME 跑题，结束后要还原，且不能把 Global.currentBookName 改掉
        private int _randomTestSeq;
        private volatile string _randomTestBaseTable;
        Dictionary<string, string> TablelDictionary = new Dictionary<string, string>(){
        {"CET4_1", "四级核心词汇"},{"CET4_3", "四级完整词汇"},{"CET6_1", "六级核心词汇"},
        {"CET6_3", "六级完整词汇"},{"GMAT_3", "GMAT词汇"},{"GRE_2", "GRE词汇"},
        {"IELTS_3", "IELTS词汇"},{"TOEFL_2", "TOEFL词汇"},{"SAT_2", "SAT词汇"},
        {"KaoYan_1", "考研必考词汇"},{"KaoYan_2", "考研完整词汇"},{"KaoYan_3", "考研词频词汇"},{"Level4_1", "专四真题高频词"},
        {"Level4luan_2", "专四核心词汇"},{"Level8_1", "专八真题高频词"},{"Level8luan_2", "专八核心词汇"},
        {"Goin", "顺序五十音"},{"StdJp_Mid", "标准日本语中级词汇"} };
       // private NotifyIcon _notifyIcon = null;
       //HotKey _hotKey0, _hotKey1, _hotKey2, _hotKey3, _hotKey4;
        public MainWindow()
        {
            // #142：单实例判定已前移到 App.OnStartup（互斥体），二次启动根本进不到这里 ——
            // 旧 Form_Load 扫进程名的位置太晚，那时数据库快照/备份已经跑过了
            InitializeComponent();
            PushWords.UIDispatcher = this.Dispatcher;
            DataContext = Vm;
            SetNotifyIcon();
            this.Visibility = Visibility.Hidden;
            Se.LoadGlobalConfig();
            // #145：短文练习热键必须在 ContextMenu() 之前注册 —— 菜单要显示「实际生效的那个组合」
            RegisterPracticeHotKey();
            ContextMenu();
            new HotKey(Key.Oem3, KeyModifier.Alt , OnHotKeyHandler);
            new HotKey(Key.D1, KeyModifier.Alt , OnHotKeyHandler);
            new HotKey(Key.D2, KeyModifier.Alt , OnHotKeyHandler);
            new HotKey(Key.D3, KeyModifier.Alt , OnHotKeyHandler);
            new HotKey(Key.D4, KeyModifier.Alt , OnHotKeyHandler);
            new HotKey(Key.Q, KeyModifier.Alt, OnHotKeyHandler);
            new HotKey(Key.H, KeyModifier.Alt, OnHotKeyHandler);  // ALT+H 隐藏/显示学习弹窗
            // #144 ALT+R 短文练习：注册已上移到 ContextMenu() 之前（#145 起带候选组合回退）

            // 谜之bug，如果不先播放一段音频，那么什么声音都播不出来。
            // 所以播个没声音的音频先。
            PlayMute();

            // #127：旧版把有道 type 参数写反了（「英式」缓存里是美音），启动时后台清掉这批缓存让它们重下
            ThreadPool.QueueUserWorkItem(_ => ToastFish.Model.Download.DownloadMp3.CleanupLegacyAccentCache());

            // #129：后台给当前词书补齐缺失的列（词组 phrase / phraseCN 等），
            // 让作者启动后就能直接在 inami.db 里补录，不必先学一轮把列"跑"出来
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { using (var se = new Select()) se.EnsureCurrentBookColumns(); }
                catch { /* 补列失败不能影响启动，真正加载词表时 SelectWordList 还会再试一次 */ }
            });

            // 启动惊喜复习后台监控
            SurpriseReviewManager.Start();

            // 启动后延迟静默检查 GitHub 更新：有新版才弹窗，其余情况完全静默（2026-10-15 新增）
            StartUpdateCheck(false);

            // #145：热键被占用时必须明说，否则用户只会觉得「按了没反应」
            if (_practiceKeyLabel.Length > 0 && _practiceKeyLabel != "Alt+R")
                NotificationForm.ShowMessage("短文练习",
                    "Alt+R 已被其他程序占用（常见是显卡/录屏/输入法工具的热键），短文练习改用 "
                    + _practiceKeyLabel + "；托盘菜单里也能直接打开。", 12000);
            else if (_practiceKeyLabel.Length == 0)
                NotificationForm.ShowMessage("短文练习",
                    "Alt+R 等候选组合都被其他程序占用了，短文练习请从托盘菜单打开。", 12000);
            //this.WindowState = (WindowState)FormWindowState.Minimized;
        }


        // #145：短文练习热键的实际生效组合（Alt+R 常被显卡/录屏/输入法工具占用，
        // RegisterHotKey 失败既不抛异常也不报错，表现就是「按了没反应」）
        private HotKey _practiceHotKey;
        private static string _practiceKeyLabel = "";

        /// <summary>按候选顺序注册短文练习热键，取第一个真正注册成功的组合。</summary>
        private void RegisterPracticeHotKey()
        {
            var candidates = new[]
            {
                new { K = Key.R, M = KeyModifier.Alt, Label = "Alt+R" },
                new { K = Key.R, M = KeyModifier.Alt | KeyModifier.Ctrl, Label = "Ctrl+Alt+R" },
                new { K = Key.P, M = KeyModifier.Alt, Label = "Alt+P" },
                new { K = Key.P, M = KeyModifier.Alt | KeyModifier.Ctrl, Label = "Ctrl+Alt+P" },
                new { K = Key.P, M = KeyModifier.Alt | KeyModifier.Shift, Label = "Alt+Shift+P" },
            };

            foreach (var c in candidates)
            {
                var hk = new HotKey(c.K, c.M, OnHotKeyHandler);
                if (!hk.Registered) continue;
                _practiceHotKey = hk;
                _practiceKeyLabel = c.Label;
                return;
            }
            _practiceKeyLabel = "";
        }

        private void OnHotKeyHandler(HotKey hotKey)
        {
            string key = hotKey.Key.ToString();
            Debug.WriteLine("key pressed:" + key);
            // #161：全屏期间弹窗只在等门卫，不能吞掉玩家在游戏里的 Alt+1..4 / S / R / P。
            // Q（开始或恢复）与 H（显式隐藏/恢复）仍由下面的状态机处理。
            if (key != "Q" && key != "H" && NotificationForm.IsCurrentPopupPendingDisplay)
                return;
            switch (key) 
            {
                case "Q":
                    Begin_Click(null, null);
                    break;
                case "D1":
                    PushWords.HotKeytObservable.raiseEvent("1");
                    break;
                case "D2":
                    PushWords.HotKeytObservable.raiseEvent("2");
                    break;
                case "D3":
                    PushWords.HotKeytObservable.raiseEvent("3");
                    break;
                case "D4":
                    PushWords.HotKeytObservable.raiseEvent("4");
                    break;
                case "Oem3":
                    PushWords.HotKeytObservable.raiseEvent("S");
                    break;
                case "R":
                case "P":   // #145：Alt+R 被占用时回退到 Ctrl+Alt+R 之外的 Alt+P 等组合
                    // #144：选题 + 生成全部在后台，热键回调里绝不能等 AI（#140）
                    Model.PushControl.PassagePractice.Begin();
                    break;
                case "H":
                    // #94（3.4.1）自愈：弹窗已经没了但这一轮还挂着，按 Alt+H 直接重开，
                    // 而不是像旧版那样什么都不做（只能重启软件）。
                    if (!NotificationForm.HasAnyLivePopup && PushWords.IsLearningActive)
                        Begin_Click(null, EventArgs.Empty);
                    else
                        NotificationForm.ToggleVisibility();
                    break;
                default:
                    break;
            }           
        }

        // #142：原 Form_Load()（Process.GetProcessesByName 判重 + MessageBox）已删除，
        // 判重改为 App.OnStartup 开头的命名互斥体，二次启动在碰数据库之前就退出


        private void SetNotifyIcon()
        {
            Vm.notifyIcon = new NotifyIcon();
            Vm.notifyIcon.Text = "ToastFish";
            System.Drawing.Icon icon = IconChika.chika16;

            Vm.notifyIcon.Icon = icon;
            Vm.notifyIcon.Visible = true;
            Vm.notifyIcon.DoubleClick += Begin_Click;
            //Vm.notifyIcon.DoubleClick += NotifyIconDoubleClick;
        }

        /// <summary>
        /// 预热音频设备（不播这一段，后面什么声音都播不出来）。
        /// #105：绝不能放在 UI 线程上 —— 某些声卡/驱动下 mciSendString("play media wait") 会永久阻塞，
        /// 把 UI 线程整个卡死（表现为托盘图标左右键都没反应、ALT+Q 热键失效、只能重启程序）。
        /// 这里丢到后台线程，卡住也只卡这一条线程，主界面/托盘/热键不受影响。
        /// </summary>
        public void PlayMute()
        {
            System.Threading.Thread th = new System.Threading.Thread(() =>
            {
                try
                {
                    MUSIC Temp = new MUSIC();
                    Temp.FileName = PathHelper.ExeDir + @"\Resources\mute.mp3";
                    Temp.play();
                }
                catch
                {
                    // 预热失败不影响任何功能，静默忽略
                }
            });
            th.IsBackground = true;
            th.Priority = System.Threading.ThreadPriority.BelowNormal;
            th.Start();
        }

        private void NotifyIconDoubleClick(object sender, EventArgs e)
        {
            this.Activate();
            this.WindowState = WindowState.Normal;
            this.ShowInTaskbar = true;
            this.Topmost = true;
            this.Show();
        }

         #region 托盘右键菜单

        // 菜单只在启动时构建一次。这里保留处理器需要读写的叶子引用，以及构建时创建一次的资源。
        // 书项和 AI 服务商项分别由显式列表统一管理勾选，不再依赖根/子菜单索引或已退场的父容器。
        private ContextMenuStrip _trayMenu;
        private System.Drawing.Font _trayBeginFont;
        private List<ToolStripMenuItem> _bookItems;
        private List<ToolStripMenuItem> _providerItems;
        private ToolStripMenuItem _beginItem;
        private ToolStripMenuItem _recallModeItem;
        private ToolStripMenuItem _autoPlayItem;
        private ToolStripMenuItem _autoLogItem;
        private ToolStripMenuItem _aiEssayItem;
        private ToolStripMenuItem _aiModelItem;
        private ToolStripMenuItem _testModeItem;
        private ToolStripMenuItem _autoStartItem;
        private ToolStripMenuItem AccentUS;
        private ToolStripMenuItem AccentUK;
        private ToolStripMenuItem SetAiKey;
        private ToolStripMenuItem ClearAiKey;
        private ToolStripMenuItem SetAiFastModel;
        private ToolStripMenuItem SetAiReasonModel;

        private static ToolStripMenuItem CreateTrayItem(string text, EventHandler onClick)
        {
            var item = new ToolStripMenuItem(text);
            item.Click += onClick;
            return item;
        }

        private static ToolStripSeparator CreateTraySeparator()
        {
            return new ToolStripSeparator();
        }

        private ToolStripMenuItem CreateBookItem(string text, string tableName)
        {
            var item = CreateTrayItem(text, SelectBook_Click);
            item.Tag = tableName;
            _bookItems.Add(item);
            return item;
        }

        /// <summary>菜单标签里的字面 &amp; 要写成 &amp;&amp;，否则会被 ToolStrip 当成访问键。</summary>
        private static string EscapeMenuText(string value)
        {
            return (value ?? "").Replace("&", "&&");
        }

        private static string FormatFastModelText()
        {
            return "快速模型名（" + EscapeMenuText(Model.Ai.AiConfig.Model) + "）…";
        }

        private static string FormatReasonModelText()
        {
            return "推理模型名（" + EscapeMenuText(Model.Ai.AiConfig.ReasonModel) + "）…";
        }

        private static string FormatSetAiKeyText()
        {
            return "设置 " + EscapeMenuText(Model.Ai.AiConfig.ProviderName) + " Key…";
        }

        private static string FormatClearAiKeyText()
        {
            return "清除 " + EscapeMenuText(Model.Ai.AiConfig.ProviderName) + " Key…";
        }

        private void RefreshAiProviderMenuText()
        {
            SetAiKey.Text = FormatSetAiKeyText();
            ClearAiKey.Text = FormatClearAiKeyText();
        }

        // 更新检查：启动后延迟多久开始静默检查 GitHub（毫秒）
        private const int UPDATE_CHECK_DELAY_MS = 15000;
        private new void ContextMenu()
        {
            var cms = new ContextMenuStrip();
            _trayMenu = cms;
            Vm.notifyIcon.ContextMenuStrip = cms;

            // 先读取已持久化的 AI 配置，让服务商勾选、Key 命令与模型名在首次展开前就是真实值。
            Model.Ai.AiConfig.Load();
            BuildTrayMenuLayout(cms);
            InitializeTrayMenuState();
        }

        /// <summary>
        /// 一次性创建菜单树并绑定原处理器：根 9 项 / 4 条分隔线，六个纯展开父项，最多两级。
        /// 原生 ToolStripMenuItem / ToolStripSeparator / 默认 renderer；只有开始学习使用派生粗体。
        /// 这里不执行命令；需要业务副作用的初始化留在 InitializeTrayMenuState。
        /// </summary>
        private void BuildTrayMenuLayout(ContextMenuStrip cms)
        {
            _bookItems = new List<ToolStripMenuItem>();
            _providerItems = new List<ToolStripMenuItem>();

            // ── 主行动：根首、唯一粗体、直达 ──
            _beginItem = CreateTrayItem("开始学习(&S)", Begin_Click);
            _trayBeginFont = new System.Drawing.Font(cms.Font, System.Drawing.FontStyle.Bold);
            _beginItem.Font = _trayBeginFont;

            // ── 内容、练习与成果 ──
            var selectBooks = new ToolStripMenuItem("选择词书(&B)");
            selectBooks.DropDownItems.AddRange(new ToolStripItem[]
            {
                CreateBookItem("四级核心词汇", "CET4_1"),
                CreateBookItem("四级完整词汇", "CET4_3"),
                CreateBookItem("六级核心词汇", "CET6_1"),
                CreateBookItem("六级完整词汇", "CET6_3"),
                CreateTraySeparator(),
                CreateBookItem("GMAT词汇", "GMAT_3"),
                CreateBookItem("GRE词汇", "GRE_2"),
                CreateBookItem("IELTS词汇", "IELTS_3"),
                CreateBookItem("TOEFL词汇", "TOEFL_2"),
                CreateBookItem("SAT词汇", "SAT_2"),
                CreateTraySeparator(),
                CreateBookItem("考研必考词汇", "KaoYan_1"),
                CreateBookItem("考研完整词汇", "KaoYan_2"),
                CreateBookItem("考研词频词汇", "KaoYan_3"),
                CreateTraySeparator(),
                CreateBookItem("专四真题高频词", "Level4_1"),
                CreateBookItem("专四核心词汇", "Level4luan_2"),
                CreateBookItem("专八真题高频词", "Level8_1"),
                CreateBookItem("专八核心词汇", "Level8luan_2"),
                CreateTraySeparator(),
                CreateBookItem("顺序五十音", "Goin"),
                CreateBookItem("标准日本语中级词汇", "StdJp_Mid"),
                CreateTraySeparator(),
                CreateTrayItem("导入单词并开始学习…", ImportWords_Click),
            });

            var practice = new ToolStripMenuItem("练习(&P)");
            // #145：热键被占用时的兜底入口。标题稳定，真实生效组合只显示在原生右对齐显示列。
            var practiceItem = CreateTrayItem("短文练习…",
                (s, e) => Model.PushControl.PassagePractice.Begin());
            practiceItem.ShortcutKeyDisplayString = _practiceKeyLabel.Length > 0 ? _practiceKeyLabel : null;
            practice.DropDownItems.AddRange(new ToolStripItem[]
            {
                practiceItem,
                CreateTraySeparator(),
                CreateTrayItem("随机单词测试", RandomWordTest_Click),
                CreateTrayItem("随机五十音测试", RandomGoinTest_Click),
                CreateTrayItem("随机日语单词测试", RandomJpWordTest_Click),
            });

            var dashboard = CreateTrayItem("学习报告(&R)", Dashboard_Click);

            // ── 我的学习方式：每轮偏好与联网 AI 凭证/模型分开 ──
            var preference = new ToolStripMenuItem("学习偏好(&F)");
            _recallModeItem = CreateTrayItem("两步记忆（先只看单词）", RecallMode_Click);
            _autoPlayItem = CreateTrayItem("自动播放", AutoPlay_Click);
            AccentUS = CreateTrayItem("美式发音与音标（US）", (s, e) => ApplyAccent(1));
            AccentUK = CreateTrayItem("英式发音与音标（UK）", (s, e) => ApplyAccent(2));
            _autoLogItem = CreateTrayItem("自动导出学习日志", AutoLog_Click);
            preference.DropDownItems.AddRange(new ToolStripItem[]
            {
                CreateTrayItem("每轮单词个数…", SetNumber_Click),
                _recallModeItem,
                _autoPlayItem,
                CreateTraySeparator(),
                AccentUS,
                AccentUK,
                CreateTraySeparator(),
                _autoLogItem,
            });

            var aiSettings = new ToolStripMenuItem("AI 设置(&A)");
            _aiEssayItem = CreateTrayItem("学后 AI 短文", AiEssay_Click);
            _aiModelItem = CreateTrayItem("AI 短文使用推理模型", AiModel_Click);
            _providerItems.Add(MakeProviderItem("DeepSeek", Model.Ai.AiConfig.ProviderDeepSeek));
            _providerItems.Add(MakeProviderItem("Kimi（开放平台）", Model.Ai.AiConfig.ProviderKimi));
            _providerItems.Add(MakeProviderItem("Kimi Code 订阅", Model.Ai.AiConfig.ProviderKimiCode));
            _providerItems.Add(MakeProviderItem("自定义（兼容 OpenAI）", Model.Ai.AiConfig.ProviderCustom));
            SetAiKey = CreateTrayItem(FormatSetAiKeyText(), AiKey_Click);
            ClearAiKey = CreateTrayItem(FormatClearAiKeyText(), ClearAiKey_Click);
            SetAiFastModel = MakeModelItem(FormatFastModelText(), false);
            SetAiReasonModel = MakeModelItem(FormatReasonModelText(), true);
            aiSettings.DropDownItems.AddRange(new ToolStripItem[]
            {
                _aiEssayItem,
                _aiModelItem,
                CreateTraySeparator(),
                _providerItems[0],
                _providerItems[1],
                _providerItems[2],
                _providerItems[3],
                CreateTraySeparator(),
                SetAiKey,
                ClearAiKey,
                CreateTraySeparator(),
                SetAiFastModel,
                SetAiReasonModel,
            });

            // ── 系统维护与帮助 ──
            var system = new ToolStripMenuItem("系统(&Y)");
            _autoStartItem = CreateTrayItem("开机自动启动", Start_Click);
            _testModeItem = CreateTrayItem("测试模式", TestMode_Click);
            system.DropDownItems.AddRange(new ToolStripItem[]
            {
                _autoStartItem,
                _testModeItem,
                CreateTraySeparator(),
                CreateTrayItem("检查更新…", CheckUpdate_Click),
                CreateTraySeparator(),
                CreateTrayItem("导出学习记录…", ExportLearningRecords_Click),
                CreateTrayItem("导入并合并学习记录…", ImportLearningRecords_Click),
                CreateTraySeparator(),
                CreateTrayItem("重置当前词书进度…", ResetLearingStatus_Click),
            });

            var help = new ToolStripMenuItem("帮助(&H)");
            help.DropDownItems.AddRange(new ToolStripItem[]
            {
                CreateTrayItem("快捷键说明", ShortCuts_Click),
                CreateTrayItem("使用说明", HowToUse_Click),
                CreateTraySeparator(),
                CreateTrayItem("官方网站", Site_Click),
                CreateTrayItem("Star!!（彩蛋）", OpenPdf_Click),
            });

            // ── 离开：根底独立动作 ──
            var exitItem = CreateTrayItem("退出 ToastFish(&X)", ExitApp_Click);

            cms.Items.AddRange(new ToolStripItem[]
            {
                _beginItem,
                CreateTraySeparator(),
                selectBooks,
                practice,
                dashboard,
                CreateTraySeparator(),
                preference,
                aiSettings,
                CreateTraySeparator(),
                system,
                help,
                CreateTraySeparator(),
                exitItem,
            });
        }

        /// <summary>
        /// 按原初始化时点设置勾选初值与开机自启迁移；书项仍用原 PerformClick 触发选择处理器。
        /// 只在 MainWindow 启动时调用，不在 Opening 刷新、查库或做新的 Enabled/Visible 判断。
        /// </summary>
        private void InitializeTrayMenuState()
        {
            AccentUS.Checked = Select.ENG_TYPE == 1;
            AccentUK.Checked = Select.ENG_TYPE == 2;
            _autoPlayItem.Checked = Select.AUTO_PLAY != 0;
            _recallModeItem.Checked = Select.RECALL_MODE != 0;
            _autoLogItem.Checked = Select.AUTO_LOG != 0;
            _aiEssayItem.Checked = (Model.Ai.AiConfig.ReadingMode == 1);
            _aiModelItem.Checked = (Model.Ai.AiConfig.ModelMode == 1);
            _testModeItem.Checked = PushWords.TestMode;
            _autoStartItem.Checked = AutoStartHelper.IsEnabled();

            // 首次迁移：旧版用启动文件夹快捷方式，自动迁移到注册表（原行为，不改动）
            string oldStartupLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "ToastFish.lnk");
            if (!_autoStartItem.Checked && File.Exists(oldStartupLnk))
            {
                AutoStartHelper.Enable();
                try { File.Delete(oldStartupLnk); } catch { }
                _autoStartItem.Checked = true;
            }

            // 保留原初始化语义：仅原英语 16 本与 Goin 会匹配并执行 SelectBook_Click。
            // StdJp_Mid 的初始化勾选缺省是原实现已有的基线缺陷，本轮不借重排修复。
            foreach (var bookItem in _bookItems)
            {
                string tableName = bookItem.Tag as string;
                if (ShouldSelectBookOnInit(tableName, Select.TABLE_NAME))
                {
                    bookItem.PerformClick();
                    break;
                }
            }
        }

        private static bool ShouldSelectBookOnInit(string tableName, string currentTableName)
        {
            return tableName != null && tableName != "StdJp_Mid" && tableName == currentTableName;
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_trayBeginFont != null)
            {
                _trayBeginFont.Dispose();
                _trayBeginFont = null;
            }
            base.OnClosed(e);
        }

        // ───────────── 更新检查（2026-10-15 新增）─────────────

        /// <summary>托盘「检查更新」：手动检查，无更新或检查失败时给一次性提示</summary>
        private void CheckUpdate_Click(object sender, EventArgs e)
        {
            StartUpdateCheck(true);
        }

        /// <summary>
        /// 检查 GitHub 是否有新版本。
        /// 2026-10-18（3.4.3）起改成「一键更新」：确认后**直接下载安装包 → 静默安装 → 自动重启**，不再跳浏览器。
        /// manual=false：启动后延迟 15 秒静默检查，无更新 / 检查失败 / 正在学习或已有弹窗时什么都不做；
        /// manual=true：用户点「检查更新」，无更新或失败时给一次性提示。
        /// 任何异常都在此吞掉——更新检查绝不能干扰学习主流程。
        /// </summary>
        private void StartUpdateCheck(bool manual)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (!manual) Thread.Sleep(UPDATE_CHECK_DELAY_MS);

                    Model.UpdateChecker.UpdateInfo info = Model.UpdateChecker.FetchLatest();
                    if (info == null)
                    {
                        if (manual) NotificationForm.ShowMessage("检查更新", "检查失败，请稍后再试");
                        return;
                    }
                    if (!Model.UpdateChecker.IsNewer(info))
                    {
                        if (manual) NotificationForm.ShowMessage("检查更新",
                            "当前已是最新版本 v" + Model.UpdateChecker.CurrentVersionString);
                        return;
                    }

                    // 自动检查时避开学习进行中 / 已有弹窗，避免抢屏或误关当前弹窗
                    if (!manual && (PushWords.IsLearningActive || NotificationForm.Current != null)) return;

                    bool hasAsset = info.HasAsset;
                    string prompt = "发现新版本 " + info.Tag + "（当前 v" + Model.UpdateChecker.CurrentVersionString + "）。";
                    prompt += hasAsset
                        ? "是否立即更新？\n确认后会直接下载并安装，装完自动重启 ToastFish。"
                        : "是否前往 GitHub 下载？";

                    var task = NotificationForm.ShowWithButtons("检查更新", prompt,
                        hasAsset ? new[] { "立即更新", "稍后再说" } : new[] { "前往下载", "稍后再说" },
                        NotificationForm.TIMEOUT_DIALOG);
                    // #161：确认框的时限只在真正可见后启动，不能在这里用墙鐘超时留下无人接收的弹窗。
                    if (task.Result != 0) return;

                    if (!hasAsset)
                    {
                        // Release 里没有安装包附件 → 退回旧行为，打开浏览器
                        try { Process.Start(info.Url); } catch { }
                        return;
                    }

                    RunOneClickUpdate(info);
                }
                catch (Exception ex)
                {
                    try { PopupForm.LogPopup("UPDATE", "检查更新异常：" + ex.Message); } catch { }
                }
            });
        }

        /// <summary>
        /// 一键更新（#104 / 3.4.3）：下载安装包 → 写一个「等本进程退出后静默安装并重启」的 PowerShell 脚本 → 关闭自己。
        /// 失败时弹窗说明原因，并提供「前往下载页」手动兜底。整段跑在后台线程，绝不阻塞 UI。
        /// </summary>
        private void RunOneClickUpdate(Model.UpdateChecker.UpdateInfo info)
        {
            string workDir = Path.Combine(Path.GetTempPath(), "ToastFishUpdate");
            string fileName = string.IsNullOrEmpty(info.AssetName) ? "ToastFish-Setup.exe" : info.AssetName;
            string setupPath = Path.Combine(workDir, fileName);

            try
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, true);   // 清掉上一次的残留
            }
            catch { }
            try { Directory.CreateDirectory(workDir); }
            catch (Exception ex)
            {
                ShowUpdateFailed(info, "无法创建临时目录：" + ex.Message);
                return;
            }

            var popup = NotificationForm.ShowProgressPopup("更新 ToastFish",
                "正在连接更新服务器…（" + info.Tag + "）");

            Model.UpdateDownloader.Result result = null;
            try
            {
                result = Model.UpdateDownloader.Download(info.AssetUrl, info.AssetApiUrl, setupPath,
                    (done, total, text) =>
                    {
                        int pct = total > 0 ? (int)(done * 100 / total) : -1;
                        popup.Report(pct, text);
                    },
                    null);
            }
            catch (Exception ex)
            {
                result = new Model.UpdateDownloader.Result { Ok = false, Error = ex.Message };
            }

            popup.Close();

            if (result == null || !result.Ok)
            {
                string reason = result == null ? "未知错误" : result.Error;
                ShowUpdateFailed(info, reason);
                return;
            }

            try
            {
                // 落点与重启目标只有一个来源：当前真正运行的 exe。不能读卸载注册表或猜 LOCALAPPDATA。
                string exePath = Model.UpdateDownloader.GetRunningExecutablePath();
                string installDir = Path.GetDirectoryName(exePath);
                if (!Model.UpdateDownloader.HasExpectedFileVersion(setupPath, info.Version))
                {
                    ShowUpdateFailed(info, "下载的安装包文件版本与待更新版本 " + info.Version + " 不符，未启动安装");
                    return;
                }
                string logPath = Path.Combine(workDir, "install.log");
                string scriptPath = Path.Combine(workDir, "apply_update.ps1");
                string backupDir = Path.Combine(Path.GetTempPath(), "ToastFishUpdateBackup",
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N"));
                string statusPath = Path.Combine(workDir, "apply-result.txt");
                int ownerPid;
                using (Process current = Process.GetCurrentProcess()) ownerPid = current.Id;

                string script = Model.UpdateDownloader.BuildApplyScript(setupPath, exePath, logPath, info.Version,
                    backupDir, statusPath, ownerPid);
                File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(true));   // 带 BOM：PowerShell 才按 UTF-8 解析中文路径

                var psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = workDir
                };
                Process launcher = Process.Start(psi);
                if (launcher == null) throw new InvalidOperationException("无法启动更新安装脚本");
                try { PopupForm.LogPopup("UPDATE", "一键更新开始：" + info.Tag + " setup=" + setupPath + " exe=" + exePath + " backup=" + backupDir); } catch { }

                // 脚本只等待/结束上述 ownerPid、校验快照后安装；这里主动退出，让安装包能覆盖 ToastFish.exe
                var dispatcher = PushWords.UIDispatcher;
                if (dispatcher != null) dispatcher.BeginInvoke(new Action(() =>
                {
                    try { System.Windows.Application.Current.Shutdown(); } catch { }
                }));
            }
            catch (Exception ex)
            {
                ShowUpdateFailed(info, "启动安装程序失败：" + ex.Message);
            }
        }

        /// <summary>更新失败的统一提示：说明原因 + 提供「前往下载页」手动兜底</summary>
        private void ShowUpdateFailed(Model.UpdateChecker.UpdateInfo info, string reason)
        {
            try { PopupForm.LogPopup("UPDATE", "更新失败：" + reason); } catch { }
            string msg = "更新失败：" + reason + "\n\n可以稍后重试，或前往 GitHub 手动下载。";
            try
            {
                var t = NotificationForm.ShowWithButtons("更新失败", msg, new[] { "前往下载页", "关闭" }, 60000);
                if (t.Result == 0)
                {
                    try { Process.Start(info.Url); } catch { }
                }
            }
            catch { }
        }

        // #140：Alt+Q 整条链路都跑在 UI 线程（HotKey.cs:71-89 用 ComponentDispatcher 消息过滤器同步回调），
        // 旧版在这里 Thread.Sleep 最多 6+3 秒等上一轮退出 —— 连按 Alt+Q 会把界面和鼠标冻成一片，
        // 而且被卡住的短文线程和新起的这一轮叠着跑（听到读音、冒出单词窗）。现在热键回调只做即时判断，
        // 真正的「中断 + 等待 + 重启」丢后台线程，重启完成再回 UI 线程。
        private static int _restarting;                        // 0 = 空闲，1 = 正在中断重启
        private static readonly object _roundStartLock = new object();
        private static DateTime _lastRoundStart = DateTime.MinValue;

        private void Begin_Click(object sender, EventArgs e)
        {
            // 惊喜复习进行中时不允许开始学习，避免热键冲突
            if (SurpriseReviewManager.IsSurpriseInProgress)
                return;

            if (PushWords.IsLearningActive)
            {
                // 弹窗被 Alt+H 隐藏 / 超时收起 → 重新显示，继续这一轮
                if (NotificationForm.ResumeCurrentPopup())
                    return;

                // #94（3.4.1）自愈：弹窗其实已经没了 → 后台中断这一轮，收尾完自动开新一轮。
                // #140：等待绝不能放在 UI 线程上做。
                if (!NotificationForm.HasAnyLivePopup)
                {
                    AbortAndRestartInBackground();
                    return;
                }

                // 弹窗还活着（单词窗 / 短文窗 / 测验窗）→ 用户正看着它，只给一句提示，绝不动这张窗
                if (NotificationForm.EssayPopupActive)
                    NotificationForm.ShowMessage("ToastFish", "学后短文正在进行，按 Alt+1 继续阅读 / 开始测验");
                else
                    NotificationForm.ShowMessage("ToastFish", "本轮复习仍在进行中，请稍候…");
                return;
            }

            // 同步导出/导入或惊喜/另一轮已持有写入门时，不排队新一轮，也不消耗 2 秒防抖窗口。
            if (ToastFish.Model.Sync.LearningRecordSync.IsBusy) return;
            StartRoundInBackground();
        }

        /// <summary>#140：把「中断上一轮 + 等线程收尾 + Abort」挪出 UI 线程，连按只用第一次生效。</summary>
        private void AbortAndRestartInBackground()
        {
            if (Interlocked.CompareExchange(ref _restarting, 1, 0) != 0)
                return;

            NotificationForm.ShowMessage("ToastFish", "上一轮已中断，正在重新开始…");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    PushWords.RequestAbortRound();
                    for (int i = 0; i < 60 && PushWords.IsLearningActive; i++)
                        Thread.Sleep(100);

                    // 等了 6 秒还没收尾：旧线程已经不在了（异常退出 / 卡在别的等待里，例如被顶掉的短文窗），
                    // 强行复位标志，否则用户永远开不了新一轮。RoundAbort 仍为 true，残留线程醒来会立刻退出。
                    if (PushWords.IsLearningActive)
                        PushWords.IsLearningActive = false;

                    try { thread.Abort(); } catch { }
                }
                catch (Exception ex) { Debug.WriteLine("#140 中断上一轮失败: " + ex.Message); }
                finally { Interlocked.Exchange(ref _restarting, 0); }

                // 回 UI 线程按正常路径开新一轮
                try { Dispatcher.BeginInvoke(new Action(() => Begin_Click(null, EventArgs.Empty))); }
                catch { }
            });
        }

        /// <summary>#140：起新一轮也挪出 UI 线程（要等旧线程 Abort 完成，最多 3 秒）。</summary>
        private void StartRoundInBackground()
        {
            lock (_roundStartLock)
            {
                // 连按 Alt+Q 时不让多轮叠在一起
                if ((DateTime.Now - _lastRoundStart).TotalMilliseconds < 2000) return;
                _lastRoundStart = DateTime.Now;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { StartRound(); }
                catch (Exception ex) { Debug.WriteLine("#140 开始新一轮失败: " + ex.Message); }
            });
        }

        private void StartRound()
        {
            PushWords.RoundAbort = false;   // #94：新一轮开始前清掉上一轮的中断标记

            if (!System.IO.Directory.Exists("Log"))
                System.IO.Directory.CreateDirectory("Log");

            var state = thread.ThreadState;
            WordType Words = new WordType();
            Words.Number = Select.WORD_NUMBER;

            // #94：旧版是 while (状态 != Aborted) 无限等。线程如果早已正常结束（Stopped），
            // Abort() 是空操作、状态永远不会变成 Aborted → 这里会永久卡住。
            if (state == System.Threading.ThreadState.WaitSleepJoin || state == System.Threading.ThreadState.Stopped)
            {
                try { thread.Abort(); } catch { }
                for (int i = 0; i < 30; i++)
                {
                    var ts = thread.ThreadState;
                    if (ts == System.Threading.ThreadState.Aborted || ts == System.Threading.ThreadState.Stopped)
                        break;
                    Thread.Sleep(100);
                }
            }

            thread = CreateRoundThread();
            thread.Start(Words);
        }

        private static Thread CreateRoundThread()
        {
            if (Select.TABLE_NAME == "Goin")
                return new Thread(new ParameterizedThreadStart(PushGoinWords.OrderGoin));
            if (Select.TABLE_NAME == "StdJp_Mid")
                return new Thread(new ParameterizedThreadStart(PushJpWords.Recitation));
            return new Thread(new ParameterizedThreadStart(PushWords.RecitationSM2));
        }

        private void SetNumber_Click(object sender, EventArgs e)
        {
            Thread thread = new Thread(new ThreadStart(pushWords.SetWordNumber));
            thread.Start();
        }

        /// <summary>
        /// 切换读音口音（#125）：1 = 美式，2 = 英式。
        /// 这一个值同时决定弹窗里的音标（usPhone / ukPhone）和发音音频（有道 dictvoice 的 type=1 / type=2，
        /// 缓存文件名带 _us / _uk 后缀所以两套音频互不覆盖），并写回 Global.EngType，重启后保持。
        /// </summary>
        private void ApplyAccent(int engType)
        {
            if (engType != 1 && engType != 2) return;
            Select.ENG_TYPE = engType;
            try
            {
                using (Select temp = new Select())
                {
                    temp.UpdateGlobalConfig();
                }
            }
            catch (Exception ex)
            {
                // 存不进去也要先把本次会话切过来，下次启动再回退到旧值
                ToastBridge.ShowMessage("ToastFish", "口音没记住：" + ex.Message, 4000);
                return;
            }
            AccentUS.Checked = engType == 1;
            AccentUK.Checked = engType == 2;
            ToastBridge.ShowMessage("ToastFish",
                engType == 1 ? "已切换为美式发音（音标也一起切）" : "已切换为英式发音（音标也一起切）", 3000);
        }


        

        /// <summary>
        /// #136 两步记忆开关：开 = 先只显示单词+音标，按 1/2 才展开释义（默认）；关 = 回到一次显示全部信息。
        /// 立即生效（pushCard 每次取卡片时读 Select.RECALL_MODE），并写回 Global.recallMode。
        /// </summary>
        private void RecallMode_Click(object sender, EventArgs e)
        {
            Select.RECALL_MODE = (Select.RECALL_MODE != 0) ? 0 : 1;
            var item = sender as ToolStripMenuItem;
            if (item != null) item.Checked = Select.RECALL_MODE != 0;
            try
            {
                using (Select temp = new Select())
                {
                    temp.UpdateGlobalConfig();
                }
            }
            catch (Exception ex)
            {
                // 存不进去也要先把本次会话切过来，下次启动再回退到旧值
                ToastBridge.ShowMessage("ToastFish", "两步记忆设置没记住：" + ex.Message, 4000);
                return;
            }
            ToastBridge.ShowMessage("ToastFish",
                Select.RECALL_MODE != 0
                    ? "已开启两步记忆：先只看单词，按 Alt+1/2 才看释义"
                    : "已关闭两步记忆：弹窗一次显示全部信息",
                3500);
        }

        private void ImportWords_Click(object sender, EventArgs e)
        {
            OpenFileDialog Dialog = new OpenFileDialog();
            Dialog.Filter = "xlsx files (*.xlsx)|*.xlsx|xls files (*.xls)|*.xls";
            if (Dialog.ShowDialog() == System.Windows.Forms.DialogResult.Cancel)
            {
                return;
            }
            String FileName = Dialog.FileName;
            CreateLog Log = new CreateLog();
            WordType Words = new WordType();
            Words.Number = Select.WORD_NUMBER;
            object lstObj = Log.ImportExcel(FileName);
            string typeObj = lstObj.ToString();
            string typeWord= typeof(List<Word>).ToString();
            string typeJpWord = typeof(List<JpWord>).ToString();
            string typeCustWord = typeof(List<CustomizeWord>).ToString();
            try
            {
                if (typeObj == typeWord)
                {
                    Words.WordList = (List<Word>)lstObj;
                    Select.TABLE_NAME = "GRE_2";
                }
                else if (typeObj == typeJpWord)
                {
                    Words.JpWordList = (List<JpWord>)lstObj;
                    Select.TABLE_NAME = "StdJp_Mid";
                }
                else if (typeObj == typeCustWord)
                {
                    Words.CustWordList = (List<CustomizeWord>)lstObj;
                    Select.TABLE_NAME = "自定义";
                }
                else
                {
                    System.Windows.Forms.MessageBox.Show("导入文件出错！");
                    return;
                }
            }
            catch {
                System.Windows.Forms.MessageBox.Show("导入文件出错！");
                return;
            }
            
            if (!Directory.Exists("Log")){
                System.IO.Directory.CreateDirectory("Log");
            }
            

            var state = thread.ThreadState;

            if (state == System.Threading.ThreadState.WaitSleepJoin || state == System.Threading.ThreadState.Stopped)
            {
                // #94：旧版是 while (状态 != Aborted) 无限等。线程如果早已正常结束（Stopped），
                // Abort() 是空操作、状态永远不会变成 Aborted → 这里会永久卡住。
                try { thread.Abort(); } catch { }
                for (int i = 0; i < 30; i++)
                {
                    var ts = thread.ThreadState;
                    if (ts == System.Threading.ThreadState.Aborted || ts == System.Threading.ThreadState.Stopped)
                        break;
                    Thread.Sleep(100);
                }
                if (Select.TABLE_NAME == "Goin")
                    thread = new Thread(new ParameterizedThreadStart(PushGoinWords.OrderGoin));
                else if (Select.TABLE_NAME == "StdJp_Mid")
                    thread = new Thread(new ParameterizedThreadStart(PushJpWords.Recitation));
                //else if (Select.TABLE_NAME == "自定义英语")
                //    thread = new Thread(new ParameterizedThreadStart(PushWords.Recitation));
                else if (Select.TABLE_NAME == "自定义")
                    thread = new Thread(new ParameterizedThreadStart(PushCustomizeWords.Recitation));
                else
                    thread = new Thread(new ParameterizedThreadStart(PushWords.Recitation));

                thread.Start(Words);
            }
            else
            {
                if (Select.TABLE_NAME == "Goin")
                    thread = new Thread(new ParameterizedThreadStart(PushGoinWords.OrderGoin));
                else if (Select.TABLE_NAME == "StdJp_Mid")
                    thread = new Thread(new ParameterizedThreadStart(PushJpWords.Recitation));
                //else if (Select.TABLE_NAME == "自定义英语")
                //    thread = new Thread(new ParameterizedThreadStart(PushWords.Recitation));
                else if (Select.TABLE_NAME == "自定义")
                    thread = new Thread(new ParameterizedThreadStart(PushCustomizeWords.Recitation));
                else
                    thread = new Thread(new ParameterizedThreadStart(PushWords.Recitation));

                thread.Start(Words);
            }
        }

        private void SelectBook_Click(object sender, EventArgs e)
        {
            ToolStripMenuItem curitem = sender as ToolStripMenuItem;
            // 只改扁平书项列表的勾选态；不依赖菜单挂接顺序、根索引或父项文本。
            if (curitem != null && _bookItems != null)
            {
                foreach (var bookItem in _bookItems)
                    bookItem.Checked = false;
            }
            curitem.Checked = true;
           // (sender as ToolStripMenuItem).Checked = !(sender as ToolStripMenuItem).Checked;
            string TempName = "";
            if (sender.ToString() == "四级核心词汇")
                TempName = "CET4_1";
            else if (sender.ToString() == "四级完整词汇")
                TempName = "CET4_3";
            else if (sender.ToString() == "六级核心词汇")
                TempName = "CET6_1";
            else if (sender.ToString() == "六级完整词汇")
                TempName = "CET6_3";
            else if (sender.ToString() == "GMAT词汇")
                TempName = "GMAT_3";
            else if (sender.ToString() == "GRE词汇")
                TempName = "GRE_2";
            else if (sender.ToString() == "IELTS词汇")
                TempName = "IELTS_3";
            else if (sender.ToString() == "TOEFL词汇")
                TempName = "TOEFL_2";
            else if (sender.ToString() == "SAT词汇")
                TempName = "SAT_2";
            else if (sender.ToString() == "考研必考词汇")
                TempName = "KaoYan_1";
            else if (sender.ToString() == "考研完整词汇")
                TempName = "KaoYan_2";
            else if (sender.ToString() == "考研词频词汇")
                TempName = "KaoYan_3";
            else if (sender.ToString() == "专四真题高频词")
                TempName = "Level4_1";
            else if (sender.ToString() == "专四核心词汇")
                TempName = "Level4luan_2";
            else if (sender.ToString() == "专八真题高频词")
                TempName = "Level8_1";
            else if (sender.ToString() == "专八核心词汇")
                TempName = "Level8luan_2";
            else if (sender.ToString() == "顺序五十音")
                TempName = "Goin";
            else if (sender.ToString() == "标准日本语中级词汇")
            {
                TempName = "StdJp_Mid";
                bool Flag = false;
                SpeechSynthesizer synth = new SpeechSynthesizer();
                foreach (InstalledVoice voice in synth.GetInstalledVoices())
                {
                    VoiceInfo info = voice.VoiceInfo;
                    if (info.Culture.IetfLanguageTag == "ja-JP")
                        Flag = true;
                }
                if(Flag == false)
                    System.Windows.Forms.MessageBox.Show("检测到您未安装日语语音包，请去“设置”->“时间和语言”->“语音”->“添加语音”中安装日本语，以免影响正常使用。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (sender.ToString() == "随机五十音测试")
                TempName = "Goin";
            // 切换词库 → 清空 AI 短文累积（累积的 wordRank 属于旧词库，切换后无意义，2026-09-16）
            if (Select.TABLE_NAME != TempName) Select.ClearPendingEssayWords();
            Select.TABLE_NAME = TempName;
            // #155：用户手动切库时，放弃随机测试的「结束后还原」逻辑
            _randomTestBaseTable = null;
            Interlocked.Increment(ref _randomTestSeq);
            Se.UpdateBookName(TempName);
            Se.UpdateTableCount();
            // 切库后提示「这些词你在别的词书学过」，选是则共享掌握度（#117）
            OfferCrossBookProgress(TempName);
            //if (sender.ToString() == "顺序五十音")
            //{
            //     int Progress = Se.GetGoinProgress();
            //     PushWords.PushMessage("当前词库：" + sender.ToString() + "\n当前进度：" + Progress.ToString() + "/104");
            // }
            // else
            //{
            List<int> res = Se.SelectCount();
                pushWords.PushMessage("当前词库：" + sender.ToString() + "\n当前进度：" + res[0].ToString() + "/" + res[1].ToString());
           // }
        }

        /// <summary>
        /// 切换词书后，若本表还有词在别的英语词书里已学过，提示是否共享掌握度（#117）。
        /// 只做提示，不自动改数据；选「标记为已会」才把 SM2 参数从源表复制过来。
        /// </summary>
        private async void OfferCrossBookProgress(string table)
        {
            try
            {
                if (PushWords.TestMode) return;
                if (table != "Goin" && table != "StdJp_Mid")
                {
                    List<string> words = await System.Threading.Tasks.Task.Run(() =>
                    {
                        using (var sel = new Select()) return sel.GetCrossBookLearnedWords(table);
                    });
                    // 少于 10 个不值得打扰（零星重叠多半是同一词的变体）
                    if (words == null || words.Count < 10) return;

                    // #119：timeoutMs = 0 → 弹窗永久停留，直到用户点「标记为已会」或「先不用」。
                    // 旧版给 60000，60 秒后自己消失（返回 -1），用户会以为提示被吞了。
                    int choice = await NotificationForm.ShowWithButtons(
                        "跨词书进度",
                        "这本词书里有 " + words.Count + " 个词你在其他词书已经学过，要标记为已掌握吗？标了就不必重学一遍。",
                        new string[] { "标记为已会", "先不用" },
                        0);
                    if (choice != 0) return;

                    int marked = await System.Threading.Tasks.Task.Run(() =>
                    {
                        using (var sel = new Select()) return sel.MarkWordsFromOtherBooks(words);
                    });
                    Se.SyncCountTable();
                    Se.UpdateTableCount();
                    List<int> res2 = Se.SelectCount();
                    ToastBridge.ShowMessage("ToastFish", "已标记 " + marked + " 个词为已掌握", 4000);
                    pushWords.PushMessage("当前词库：" + TablelDictionary[table] +
                        "\n当前进度：" + res2[0].ToString() + "/" + res2[1].ToString());
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfferCrossBookProgress: " + ex.Message);
            }
        }

        // #155：随机测试统一入口。测试期间临时改 Select.TABLE_NAME，结束后还原成测试前的词书；
        // 绝不改 Global.currentBookName（否则一次随机测试会把用户当前词书永久改掉）。
        private void StartRandomTestThread(string targetTable, ParameterizedThreadStart start)
        {
            // 不改 TABLE_NAME、不建线程；真正的学习入口仍会自行取同一个非重入门。
            if (ToastFish.Model.Sync.LearningRecordSync.IsBusy) return;
            if (_randomTestBaseTable == null)
                _randomTestBaseTable = Select.TABLE_NAME;
            string baseTable = _randomTestBaseTable;
            int seq = Interlocked.Increment(ref _randomTestSeq);
            Select.TABLE_NAME = targetTable;
            object arg = Select.WORD_NUMBER;
            thread = new Thread(o =>
            {
                try
                {
                    start(o);
                }
                finally
                {
                    if (Thread.VolatileRead(ref _randomTestSeq) == seq)
                    {
                        if (Select.TABLE_NAME == targetTable)
                            Select.TABLE_NAME = baseTable;
                        _randomTestBaseTable = null;
                    }
                }
            });
            thread.Start(arg);
        }

        private void AbortRunningTestThread()
        {
            var state = thread.ThreadState;
            if (state == System.Threading.ThreadState.WaitSleepJoin || state == System.Threading.ThreadState.Stopped)
            {
                // #94：旧版是 while (状态 != Aborted) 无限等。线程如果早已正常结束（Stopped），
                // Abort() 是空操作、状态永远不会变成 Aborted → 这里会永久卡住。
                try { thread.Abort(); } catch { }
                for (int i = 0; i < 30; i++)
                {
                    var ts = thread.ThreadState;
                    if (ts == System.Threading.ThreadState.Aborted || ts == System.Threading.ThreadState.Stopped)
                        break;
                    Thread.Sleep(100);
                }
            }
        }

        private void RandomWordTest_Click(object sender, EventArgs e)
        {
            if (ToastFish.Model.Sync.LearningRecordSync.IsBusy) return;
            AbortRunningTestThread();
            // 当前是日语/五十音时，英语随机测试借用 GRE_2；否则就在当前英语词书上测
            string target = (Select.TABLE_NAME == "StdJp_Mid" || Select.TABLE_NAME == "Goin") ? "GRE_2" : Select.TABLE_NAME;
            StartRandomTestThread(target, new ParameterizedThreadStart(pushWords.UnorderWord));
        }

        private void RandomGoinTest_Click(object sender, EventArgs e)
        {
            if (ToastFish.Model.Sync.LearningRecordSync.IsBusy) return;
            AbortRunningTestThread();
            StartRandomTestThread("Goin", new ParameterizedThreadStart(PushGoinWords.UnorderGoin));
        }

        private void RandomJpWordTest_Click(object sender, EventArgs e)
        {
            if (ToastFish.Model.Sync.LearningRecordSync.IsBusy) return;
            AbortRunningTestThread();
            StartRandomTestThread("StdJp_Mid", new ParameterizedThreadStart(PushJpWords.UnorderWord));
        }

        private bool _learningRecordsBusy;
        private ToastFish.Model.Sync.LearningRecordSync.ExclusiveOperationToken _learningRecordsOperationToken;

        // 整个文件选择/确认/结果提示期间只持有一个显式令牌。先取非重入门，再显示任何模态提示。
        private bool TryEnterLearningRecordsSync()
        {
            var operation = ToastFish.Model.Sync.LearningRecordSync.TryBeginExclusiveOperation();
            if (operation == null)
            {
                System.Windows.Forms.MessageBox.Show("学习、惊喜复习或另一项学习记录操作正在进行，请稍后再试。", "ToastFish 学习记录", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            bool accepted = false;
            try
            {
                if (_learningRecordsBusy)
                {
                    System.Windows.Forms.MessageBox.Show("学习记录导出/导入正在进行，请稍候。", "ToastFish", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return false;
                }
                if (PushWords.IsLearningActive || NotificationForm.HasAnyLivePopup || SurpriseReviewManager.IsSurpriseInProgress)
                {
                    System.Windows.Forms.MessageBox.Show("请先结束当前学习、测验或短文（包括等待作答的弹窗），再导出或导入学习记录。", "ToastFish 学习记录", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return false;
                }
                _learningRecordsOperationToken = operation;
                _learningRecordsBusy = true;
                accepted = true;
                return true;
            }
            finally
            {
                if (!accepted) ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
            }
        }

        private void ExitLearningRecordsSync()
        {
            var operation = _learningRecordsOperationToken;
            _learningRecordsOperationToken = null;
            if (operation == null) throw new InvalidOperationException("学习记录同步没有可释放的作用域令牌。");
            ToastFish.Model.Sync.LearningRecordSync.ReleaseExclusiveOperation(operation);
            _learningRecordsBusy = false;
        }

        private void ExportLearningRecords_Click(object sender, EventArgs e)
        {
            if (!TryEnterLearningRecordsSync()) return;
            try
            {
                using (var dialog = new System.Windows.Forms.SaveFileDialog())
                {
                    dialog.Title = "导出 ToastFish 学习记录";
                    dialog.Filter = "ToastFish 学习记录 (*.toastfishsync)|*.toastfishsync|所有文件 (*.*)|*.*";
                    dialog.DefaultExt = "toastfishsync";
                    dialog.AddExtension = true;
                    dialog.OverwritePrompt = true;
                    dialog.FileName = "ToastFish-学习记录-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".toastfishsync";
                    if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                    var report = ToastFish.Model.Sync.LearningRecordSync.ExportCurrent(dialog.FileName, _learningRecordsOperationToken);
                    string skipped = string.IsNullOrEmpty(report.SkippedTables) ? "" : "\n跳过不支持的表：" + report.SkippedTables + "（不导入、不猜测）。";
                    System.Windows.Forms.MessageBox.Show(
                        "已导出学习记录包。\n保存位置：" + report.OutputPath +
                        "\n内容：词进度 " + report.Words + " 条、日贡献 " + report.StudyLog + " 条、AI 短文记录 " + report.Essays + " 条" + skipped +
                        "\n文件大小：" + report.Bytes + " 字节\nSHA-256：" + report.Sha256 +
                        "\n\n此包只含学习记录，不含 AI Key、接口配置或日志。可复制到另一台电脑导入合并。",
                        "ToastFish 导出成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                System.Windows.Forms.MessageBox.Show("导出失败，原数据库未被替换：\n" + ex.Message, "ToastFish 导出失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { ExitLearningRecordsSync(); }
        }

        private void ImportLearningRecords_Click(object sender, EventArgs e)
        {
            if (!TryEnterLearningRecordsSync()) return;
            try
            {
                using (var dialog = new System.Windows.Forms.OpenFileDialog())
                {
                    dialog.Title = "导入并合并 ToastFish 学习记录";
                    dialog.Filter = "ToastFish 学习记录 (*.toastfishsync)|*.toastfishsync|所有文件 (*.*)|*.*";
                    dialog.CheckFileExists = true;
                    dialog.Multiselect = false;
                    if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                    string selected = dialog.FileName;
                    if (System.Windows.Forms.MessageBox.Show(
                        "将校验并合并此学习记录包中的词进度、日贡献和 AI 短文记录。\n每台电脑保留各自较新的学习事实，重复导入不会重复计数；不改 Global 学习偏好、AI 设置/Key 或日志。\n\n导入前会先结算本机尚未记账的成绩，并在持有数据库写锁时用 SQLite Online Backup API 生成一致的单文件快照（含已提交的 WAL 内容），再只读校验 integrity_check。任何校验或写入失败都回滚，原学习数据不变。\n\n恢复快照时先退出程序，用备份目录中的 inami.db 覆盖运行库，并删除运行库旁旧的 inami.db-wal 和 inami.db-shm（单文件快照不包含本次导入）。合并后可退出再打开程序以重新载入学习状态。继续吗？",
                        "确认导入并合并", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != System.Windows.Forms.DialogResult.Yes) return;
                    var report = ToastFish.Model.Sync.LearningRecordSync.ImportCurrent(selected, _learningRecordsOperationToken);
                    string backup = string.Join("\n  ", (report.BackupFiles ?? new List<string>()).ToArray());
                    System.Windows.Forms.MessageBox.Show(
                        "学习记录已合并并提交。\n本次采用：词进度 " + report.WordsApplied + " 条（较旧跳过 " + report.WordsSkippedOld + "）；日贡献 " + report.StudyApplied + " 条（较旧跳过 " + report.StudySkippedOld + "）；AI 短文 " + report.EssaysApplied + " 条（较旧跳过 " + report.EssaysSkippedOld + "）；另先结算本机待记账 " + report.LocalWordsSettled + " 词。" +
                        "\n\n导入前一致快照目录：" + report.BackupDirectory + "\n单文件恢复物：\n  " + backup +
                        "\n\n恢复时先退出程序，用该 inami.db 覆盖运行库并删除运行库旁旧的 -wal/-shm；此快照不含本次导入。请退出并重新打开 ToastFish 后再开始下一轮学习；备份不会自动回写。当前过程中未启动学习、未调用 AI，也未改动配置或日志。",
                        "ToastFish 导入完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                System.Windows.Forms.MessageBox.Show("导入未完成，数据库事务已回滚：\n" + ex.Message, "ToastFish 导入失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { ExitLearningRecordsSync(); }
        }

        public void ResetLearingStatus_Click(object sender, EventArgs e)
        {
           string TableName;
           bool isok= TablelDictionary.TryGetValue(Select.TABLE_NAME, out TableName);
            if (!isok) {
                return;
            }
            
            DialogResult result = System.Windows.Forms.MessageBox.Show(
            $"是否要重置“{TableName}”的学习进度?", $"进度重置：{Select.TABLE_NAME}",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result==System.Windows.Forms.DialogResult.Yes)
            {
               
                try {
                    Se.ResetTableCount();
                    pushWords.PushMessage($"重置{TableName}完成！");
                    //System.Windows.Forms.MessageBox.Show($"重置{TableName}完成！");

                }
                catch {
                    pushWords.PushMessage($"重置{TableName}出错！");
                   // System.Windows.Forms.MessageBox.Show($"重置{TableName}出错！");
                }                
            }
            //this.Se. 
        }
        private void ShortCuts_Click(object sender, EventArgs e)
        {
            System.Windows.Forms.MessageBox.Show(
                "Alt+Q     开始一轮学习（再按一次暂停 / 恢复）" + "\n" +
                "Alt+1     没印象（Again）" + "\n" +
                "Alt+2     模糊（Hard）" + "\n" +
                "Alt+3     记住（Good）" + "\n" +
                "Alt+4     牢记（Easy）" + "\n" +
                "Alt+~     重播当前单词发音" + "\n" +
                "Alt+H     显示 / 隐藏当前弹窗" + "\n" +
                "按住 Alt   把当前弹窗等比放大一倍（松开还原）" + "\n\n" +
                "不想用键盘时，直接点击弹窗上的按钮也一样。" + "\n" +
                "弹窗右上角的 A+ 小图标可以关掉「按住 Alt 放大」。",
                "ToastFish 快捷键");
        }

        private void AutoPlay_Click(object sender, EventArgs e)
        {
            //sender as ToolStripMenuItem).Checked = !(sender as ToolStripMenuItem).Checked;
            if (Select.AUTO_PLAY == 0)
            {
                Select.AUTO_PLAY = 1;
                (sender as ToolStripMenuItem).Checked = true;
            }               
            else
            {
                Select.AUTO_PLAY = 0;
                (sender as ToolStripMenuItem).Checked = false;
            }
            Se.UpdateGlobalConfig();
        }

        /// <summary>学后阅读模式切换：例句串读 ↔ AI 短文（首次开启时若无 Key 先引导输入）</summary>
        private void AiEssay_Click(object sender, EventArgs e)
        {
            var item = sender as ToolStripMenuItem;
            if (Model.Ai.AiConfig.ReadingMode == 1)
            {
                Model.Ai.AiConfig.ReadingMode = 0;
                item.Checked = false;
                NotificationForm.ShowMessage("ToastFish", "学后阅读已切换为：例句串读");
            }
            else
            {
                if (string.IsNullOrEmpty(Model.Ai.AiConfig.ApiKey) && !PromptAiKey())
                {
                    NotificationForm.ShowMessage("ToastFish", "未设置 API Key，保持例句串读模式");
                    return;
                }
                Model.Ai.AiConfig.ReadingMode = 1;
                item.Checked = true;
                NotificationForm.ShowMessage("ToastFish", "学后阅读已切换为：AI 短文（生成失败时自动回退例句串读）");
            }
            Model.Ai.AiConfig.Save();
        }

        /// <summary>AI 模型切换：快速（flash，秒级）↔ 推理（pro 深度思考，约1~2分钟，不限字数质量更高）</summary>
        private void AiModel_Click(object sender, EventArgs e)
        {
            var item = sender as ToolStripMenuItem;
            if (Model.Ai.AiConfig.ModelMode == 1)
            {
                Model.Ai.AiConfig.ModelMode = 0;
                item.Checked = false;
                NotificationForm.ShowMessage("ToastFish", "AI 短文已切换为：快速模型（" + Model.Ai.AiConfig.Model + "，秒级生成）");
            }
            else
            {
                Model.Ai.AiConfig.ModelMode = 1;
                item.Checked = true;
                NotificationForm.ShowMessage("ToastFish", "AI 短文已切换为：推理模型（" + Model.Ai.AiConfig.ReasonModel + "，深度思考约1~2分钟，不限字数）");
            }
            Model.Ai.AiConfig.Save();
        }

        private void AiKey_Click(object sender, EventArgs e)
        {
            if (PromptAiKey())
                NotificationForm.ShowMessage("ToastFish", Model.Ai.AiConfig.ProviderName + " API Key 已保存");
        }

        /// <summary>#155：清除当前服务商的 API Key（原先只能覆盖，无法清空）。</summary>
        private void ClearAiKey_Click(object sender, EventArgs e)
        {
            string name = Model.Ai.AiConfig.ProviderName;
            if (string.IsNullOrEmpty(Model.Ai.AiConfig.ApiKey))
            {
                NotificationForm.ShowMessage("ToastFish", name + " 还没有设置 API Key");
                return;
            }
            System.Windows.Forms.DialogResult r = System.Windows.Forms.MessageBox.Show(
                "确定清除 " + name + " 的 API Key 吗？清除后该服务商需要重新填写 Key 才能使用 AI 短文。",
                "ToastFish - 清除 API Key", System.Windows.Forms.MessageBoxButtons.YesNo, System.Windows.Forms.MessageBoxIcon.Question);
            if (r != System.Windows.Forms.DialogResult.Yes) return;
            Model.Ai.AiConfig.ApiKey = "";
            Model.Ai.AiConfig.Save();
            NotificationForm.ShowMessage("ToastFish", name + " API Key 已清除");
        }

        /// <summary>测试模式切换：学完自动恢复数据库，不影响真实学习记录。</summary>
        private void TestMode_Click(object sender, EventArgs e)
        {
            var item = sender as ToolStripMenuItem;
            item.Checked = !item.Checked;
            PushWords.TestMode = item.Checked;
            string msg = item.Checked
                ? "测试模式已开启 — 本轮学习数据将在结束后自动恢复，不会保存"
                : "测试模式已关闭 — 恢复正常记录";
            NotificationForm.ShowMessage("ToastFish", msg);
        }

        /// <summary>构造一个「设置 AI 模型名」子菜单项，Tag 标记是快速模型还是推理模型。</summary>
        private System.Windows.Forms.ToolStripMenuItem MakeModelItem(string text, bool reason)
        {
            var item = new System.Windows.Forms.ToolStripMenuItem();
            item.Text = text;
            item.Tag = reason;
            item.Click += new EventHandler(AiModelName_Click);
            return item;
        }

        /// <summary>修改当前服务商的快速/推理模型名。填的是 Model ID（如 kimi-k2.6 / k3-256k），改动按服务商分别记忆。</summary>
        private void AiModelName_Click(object sender, EventArgs e)
        {
            var item = sender as System.Windows.Forms.ToolStripMenuItem;
            if (item == null) return;
            bool reason = item.Tag is bool && (bool)item.Tag;
            string title = reason ? "推理模型名" : "快速模型名";
            string current = reason ? Model.Ai.AiConfig.ReasonModel : Model.Ai.AiConfig.Model;
            string input = Microsoft.VisualBasic.Interaction.InputBox(
                "请输入 " + Model.Ai.AiConfig.ProviderName + " 的" + title
                + "（填 Model ID，例如 kimi-k2.6 / k3-256k / deepseek-v4-pro）：\n当前：" + current,
                "ToastFish - AI 模型名", current);
            if (string.IsNullOrWhiteSpace(input)) return;
            if (reason) Model.Ai.AiConfig.ReasonModel = input.Trim();
            else Model.Ai.AiConfig.Model = input.Trim();
            Model.Ai.AiConfig.Save();
            RefreshAiModelMenuText();
            NotificationForm.ShowMessage("ToastFish",
                Model.Ai.AiConfig.ProviderName + " 的" + title + "已设置为：" + input.Trim());
        }

        /// <summary>同步 AI 设置内两片模型名直叶的当前值、转义与省略号。</summary>
        private void RefreshAiModelMenuText()
        {
            SetAiFastModel.Text = FormatFastModelText();
            SetAiReasonModel.Text = FormatReasonModelText();
        }

        /// <summary>构造 AI 设置内一个服务商直叶，Tag 保存服务商编号。</summary>
        private System.Windows.Forms.ToolStripMenuItem MakeProviderItem(string text, int provider)
        {
            var item = new System.Windows.Forms.ToolStripMenuItem();
            item.Text = text;
            item.Tag = provider;
            item.Checked = (Model.Ai.AiConfig.Provider == provider);
            item.Click += new EventHandler(AiProvider_Click);
            return item;
        }

        /// <summary>切换 AI 服务商：套用预设端点与模型；自定义服务商则逐个询问地址与模型名。</summary>
        private void AiProvider_Click(object sender, EventArgs e)
        {
            var item = sender as System.Windows.Forms.ToolStripMenuItem;
            if (item == null || item.Tag == null) return;
            int provider = (int)item.Tag;

            // 必须先切换、再询问：切换会把该服务商上次填过的端点/模型还原出来，
            // 作为输入框的默认值；顺序颠倒会导致自定义预填上一个服务商的地址
            Model.Ai.AiConfig.ApplyProvider(provider);

            if (provider == Model.Ai.AiConfig.ProviderCustom)
            {
                // 自定义：输入框默认值 = 该服务商上次填过的值，留空或取消即保持不变
                string url = Microsoft.VisualBasic.Interaction.InputBox(
                    "接口地址（OpenAI 兼容，结尾的 /v1 要带上）：", "AI 服务商 - 自定义", Model.Ai.AiConfig.BaseUrl);
                if (!string.IsNullOrWhiteSpace(url)) Model.Ai.AiConfig.BaseUrl = url.Trim();
                string fast = Microsoft.VisualBasic.Interaction.InputBox(
                    "快速模型名（默认用它，要求响应快）：", "AI 服务商 - 自定义", Model.Ai.AiConfig.Model);
                if (!string.IsNullOrWhiteSpace(fast)) Model.Ai.AiConfig.Model = fast.Trim();
                string reasoning = Microsoft.VisualBasic.Interaction.InputBox(
                    "推理模型名（勾选「AI短文用推理模型」时用它）：", "AI 服务商 - 自定义", Model.Ai.AiConfig.ReasonModel);
                if (!string.IsNullOrWhiteSpace(reasoning)) Model.Ai.AiConfig.ReasonModel = reasoning.Trim();
                Model.Ai.AiConfig.Save();
            }

            // 勾选态与菜单文字同步
            foreach (var providerItem in _providerItems)
                providerItem.Checked = ((int)providerItem.Tag == provider);
            RefreshAiProviderMenuText();
            RefreshAiModelMenuText();

            if (string.IsNullOrWhiteSpace(Model.Ai.AiConfig.ApiKey))
            {
                // 该服务商还没存过 Key，直接引导输入
                if (PromptAiKey())
                    NotificationForm.ShowMessage("ToastFish", Model.Ai.AiConfig.ProviderName + " API Key 已保存");
                return;
            }
            NotificationForm.ShowMessage("ToastFish", "AI 服务商已切换为：" + Model.Ai.AiConfig.ProviderName
                + "\n模型：" + Model.Ai.AiConfig.Model);
        }

        /// <summary>弹输入框设置当前服务商的 API Key，成功保存返回 true</summary>
        private bool PromptAiKey()
        {
            string hint;
            switch (Model.Ai.AiConfig.Provider)
            {
                case Model.Ai.AiConfig.ProviderKimi:
                    hint = "请输入 Kimi 开放平台 API Key：\n获取地址：https://platform.kimi.com/console/api-keys";
                    break;
                case Model.Ai.AiConfig.ProviderKimiCode:
                    hint = "请输入 Kimi Code 订阅 API Key：\n获取地址：https://www.kimi.com/code/console\n（订阅 Key 与开放平台 Key 不通用，混用会 401）";
                    break;
                case Model.Ai.AiConfig.ProviderCustom:
                    hint = "请输入自定义服务商的 API Key：\n（接口地址与模型名由「AI 服务商」菜单设置）";
                    break;
                default:
                    hint = "请输入 DeepSeek API Key（sk- 开头）：\n获取地址：https://platform.deepseek.com";
                    break;
            }
            string input = Microsoft.VisualBasic.Interaction.InputBox(
                hint, "ToastFish - AI 短文设置", Model.Ai.AiConfig.ApiKey);
            if (string.IsNullOrWhiteSpace(input))
                return false;
            Model.Ai.AiConfig.ApiKey = input.Trim();
            Model.Ai.AiConfig.Save();
            return true;
        }

        private void AutoLog_Click(object sender, EventArgs e)
        {
            //(sender as ToolStripMenuItem).Checked = !(sender as ToolStripMenuItem).Checked;
            if (Select.AUTO_LOG == 0)
            {
                Select.AUTO_LOG = 1;
                (sender as ToolStripMenuItem).Checked = true;
            }
            else
            {
                Select.AUTO_LOG = 0;
                (sender as ToolStripMenuItem).Checked = false;
            }
            Se.UpdateGlobalConfig();
        }

        private void HowToUse_Click(object sender, EventArgs e)
        {
            OpenWithBrowser(PathHelper.ExeDir + @"\Resources\使用说明.html");
        }
        private void Dashboard_Click(object sender, EventArgs e)
        {
            // 先重新生成仪表盘，反映当前词库的最新进度（2026-09-05）。
            // 否则切换词库后打开会显示旧的 dashboard.html（仍是上一个词库的数据）。
            // #155：生成最多要等 3 个候选解释器 × 15 秒，不能卡在 UI 线程（否则托盘/热键整片无响应）。
            System.Threading.Tasks.Task.Run(() =>
            {
                PushWords.RefreshDashboard(15000);
                Dispatcher.BeginInvoke(new Action(OpenDashboardFile));
            });
        }

        /// <summary>#155：仪表盘生成完成后回到 UI 线程打开（或提示失败）。</summary>
        private void OpenDashboardFile()
        {
            string dashboardPath = System.IO.Path.Combine(
                System.AppDomain.CurrentDomain.BaseDirectory,
                "Resources", "dashboard.html");
            if (System.IO.File.Exists(dashboardPath))
            {
                OpenWithBrowser(dashboardPath);
                return;
            }

            // issue #2：旧版这里只有 if(Exists) 没有 else —— 新电脑没有 Python 时
            // 用户只看到一个转圈的鼠标指针，完全不知道发生了什么。现在明确告知。
            string scriptPath = System.IO.Path.Combine(
                System.AppDomain.CurrentDomain.BaseDirectory,
                "Resources", "generate_dashboard.py");
            System.Windows.Forms.MessageBox.Show(
                "学习仪表盘生成失败，无法打开。\n\n" +
                "仪表盘需要 Python 3 才能把学习记录渲染成网页，本机没有找到可用的 Python 运行时。\n\n" +
                "解决办法：安装 Python 3（https://www.python.org/downloads/ ，安装时务必勾选 " +
                "\"Add python.exe to PATH\"），然后重新点击本菜单。\n\n" +
                "生成脚本：" + scriptPath,
                "学习报告", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Warning);
        }
        private void OpenWithBrowser(string path)
        {
            // 显式指定浏览器：Edge → Chrome → cmd/start 兜底
            // 不用 Process.Start(path) 因为它依赖系统默认 .html 关联，可能未设置
            string[][] browsers = new string[][] {
                new string[] { "msedge", "\"" + path + "\"" },
                new string[] { "chrome", "\"" + path + "\"" },
            };
            foreach (var b in browsers)
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(b[0], b[1])
                    {
                        UseShellExecute = true
                    };
                    System.Diagnostics.Process.Start(psi);
                    return;
                }
                catch { }
            }
            // 最后兜底：cmd /c start，Windows 自行处理
            try
            {
                System.Diagnostics.Process.Start("cmd", "/c start \"\" \"" + path + "\"");
            }
            catch (System.Exception ex)
            {
                System.Windows.Forms.MessageBox.Show(
                    "无法打开浏览器。请手动打开：\n" + path + "\n\n错误：" + ex.Message,
                    "学习报告", System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Warning);
            }
        }
        private void Site_Click(object sender, EventArgs e)
        {
            System.Diagnostics.Process.Start("https://lab.magiconch.com/toast-fish/");
        }
        private void OpenPdf_Click(object sender, EventArgs e)
        {
            OpenWithBrowser(PathHelper.ExeDir + @"\Resources\Star.pdf");
        }
        private void ExitApp_Click(object sender, EventArgs e)
        {
            // 停止惊喜复习监控
            SurpriseReviewManager.Stop();

            // 退出收尾：统计本次学习分数 + 写入 StudyLog（2026-09-16 修复）
            // 此前这里直接 Environment.Exit(0)，会绕过 Application.OnExit，导致
            // App.OnExit 中的 PostLearnApply()/LogStudySession() 从不执行，
            // StudyLog 表长期无记录（仪表盘统计缺数据）。与 App.OnExit 逻辑保持一致。
            try
            {
                var result = Select.PostLearnApply();
                if (result.TotalWords > 0)
                {
                    string exeDir = PathHelper.ExeDir;
                    using (var db = new System.Data.SQLite.SQLiteConnection(
                        $"Data Source={System.IO.Path.Combine(exeDir, "Resources", "inami.db")};Version=3"))
                    {
                        db.Open();
                        Model.StudyLog.StudyLogManager.LogStudySession(db, Select.TABLE_NAME,
                            result.TotalWords, result.EasyCount, result.GoodCount,
                            result.HardCount, result.AgainCount);
                    }
                }
            }
            catch { }

            // ToastNotificationManagerCompat.History.Clear();
            Environment.Exit(0);
        }

        private void Start_Click(object sender, EventArgs e)
        {
            bool newState = !(sender as ToolStripMenuItem).Checked;
            (sender as ToolStripMenuItem).Checked = newState;

            if (newState)
            {
                AutoStartHelper.Enable();
                // 同时清理旧的启动文件夹快捷方式（迁移到注册表方式）
                string oldLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "ToastFish.lnk");
                try { if (File.Exists(oldLnk)) File.Delete(oldLnk); } catch { }
            }
            else
            {
                AutoStartHelper.Disable();
            }
        }
        #endregion
    }
}
