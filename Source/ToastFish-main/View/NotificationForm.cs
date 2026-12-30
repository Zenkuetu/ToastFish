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
    /// WinForms 通知弹窗（兼容门面）。实现按族拆分在 View/Popup/*.cs，
    /// 外部入口/常量/类型名保持不变（partial，同 namespace）。
    /// </summary>
    public static partial class NotificationForm
    {
    }
}
