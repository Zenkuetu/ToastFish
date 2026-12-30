using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Globalization;
using System.Text;

namespace ToastFish.Model
{
    /// <summary>
    /// 一键更新的下载器（2026-10-18 新增，#104 / 3.4.3）。
    /// 只负责「把安装包拉到本地」，不碰 UI；进度和失败原因通过回调 / 返回值交给调用方。
    /// 失败一律转成中文可读文案（用户看到的是「无法连接更新服务器」而不是「基础连接已经关闭」）。
    /// </summary>
    public static class UpdateDownloader
    {
        /// <summary>下载结果</summary>
        public class Result
        {
            public bool Ok;          // 是否成功
            public string Error;     // 失败原因（中文，可直接展示给用户）
            public string Path;      // 成功时的本地安装包路径
            public bool Canceled;    // 是否被用户取消
        }

        /// <summary>进度回调：已下载字节 / 总字节（&lt;=0 表示未知）/ 现成的一行文案</summary>
        public delegate void ProgressHandler(long done, long total, string text);

        /// <summary>
        /// 下载安装包。先走浏览器直链，失败再走资产 API 备用通道（两个域名不同，国内网络常常只有一个通）。
        /// </summary>
        /// <param name="url">首选地址（browser_download_url）</param>
        /// <param name="fallbackUrl">备用地址（资产 API url），可为空</param>
        /// <param name="destPath">保存到本地的完整路径</param>
        /// <param name="progress">进度回调，可为 null</param>
        /// <param name="canceled">返回 true 表示用户取消，可为 null</param>
        public static Result Download(string url, string fallbackUrl, string destPath,
            ProgressHandler progress, Func<bool> canceled)
        {
            Result first = TryDownload(url, destPath, progress, canceled, false);
            if (first.Ok || first.Canceled) return first;

            if (!string.IsNullOrEmpty(fallbackUrl))
            {
                if (progress != null) progress(0, 0, "直连失败，改用备用通道…");
                Result second = TryDownload(fallbackUrl, destPath, progress, canceled, true);
                if (second.Ok || second.Canceled) return second;
                second.Error = second.Error + "\n（直连：" + first.Error + "）";
                return second;
            }
            return first;
        }

        private static Result TryDownload(string url, string destPath, ProgressHandler progress,
            Func<bool> canceled, bool useApiAccept)
        {
            if (string.IsNullOrEmpty(url))
                return new Result { Ok = false, Error = "没有找到安装包下载地址" };

            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
            catch { }

            FileStream fs = null;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "ToastFish-Updater";
                req.Accept = useApiAccept ? "application/octet-stream" : "application/octet-stream";
                req.Timeout = 20000;              // 连接超时
                req.ReadWriteTimeout = 60000;     // 单次读取超时（大文件慢速网络留余量）
                req.AllowAutoRedirect = true;     // github.com → objects.githubusercontent.com
                req.KeepAlive = false;
                req.AutomaticDecompression = DecompressionMethods.None;

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    long total = resp.ContentLength;
                    Stream src = resp.GetResponseStream();
                    fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
                    byte[] buf = new byte[81920];
                    long done = 0;
                    Stopwatch sw = Stopwatch.StartNew();
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (canceled != null && canceled())
                            return new Result { Ok = false, Canceled = true, Error = "已取消" };
                        fs.Write(buf, 0, n);
                        done += n;
                        if (sw.ElapsedMilliseconds >= 200)
                        {
                            sw.Restart();
                            if (progress != null) progress(done, total, Describe(done, total));
                        }
                    }
                    fs.Flush();
                    fs.Dispose();
                    fs = null;

                    if (total > 0 && done != total)
                        return new Result { Ok = false, Error = "下载不完整（" + done + "/" + total + " 字节）" };

                    if (progress != null) progress(done, total > 0 ? total : done, "下载完成");
                    return new Result { Ok = true, Path = destPath };
                }
            }
            catch (Exception ex)
            {
                try { if (fs != null) fs.Dispose(); } catch { }
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                return new Result { Ok = false, Error = Describe(ex) };
            }
        }

        /// <summary>组装进度文案：已下载 12.3 / 33.7 MB（36%）</summary>
        private static string Describe(long done, long total)
        {
            double mb = done / 1048576.0;
            if (total <= 0) return "已下载 " + mb.ToString("0.0") + " MB";
            double tmb = total / 1048576.0;
            int pct = (int)(done * 100 / total);
            if (pct > 100) pct = 100;
            return "已下载 " + mb.ToString("0.0") + " / " + tmb.ToString("0.0") + " MB（" + pct + "%）";
        }

        /// <summary>把网络异常翻译成用户看得懂的中文（不要直接抛英文异常信息）</summary>
        private static string Describe(Exception ex)
        {
            var we = ex as WebException;
            if (we != null)
            {
                switch (we.Status)
                {
                    case WebExceptionStatus.NameResolutionFailure:
                        return "域名解析失败（DNS），请检查网络";
                    case WebExceptionStatus.ConnectFailure:
                        return "无法连接更新服务器（github.com），请检查网络或代理";
                    case WebExceptionStatus.Timeout:
                        return "连接更新服务器超时，请稍后重试";
                    case WebExceptionStatus.TrustFailure:
                        return "HTTPS 证书校验失败（可能有代理或安全软件拦截）";
                    case WebExceptionStatus.ReceiveFailure:
                    case WebExceptionStatus.ConnectionClosed:
                    case WebExceptionStatus.KeepAliveFailure:
                        return "下载过程中连接中断";
                    case WebExceptionStatus.ProtocolError:
                        var resp = we.Response as HttpWebResponse;
                        if (resp != null)
                            return "服务器返回 " + (int)resp.StatusCode + " " + resp.StatusDescription;
                        break;
                }
                return "网络错误：" + we.Status;
            }

            var io = ex as IOException;
            if (io != null) return "写入文件失败：" + io.Message;
            return ex.Message;
        }

        /// <summary>
        /// 当前真正运行的程序路径（用于更新落点与重启目标，不能读注册表或猜默认目录）。
        /// </summary>
        public static string GetRunningExecutablePath()
        {
            using (Process process = Process.GetCurrentProcess())
            {
                string path;
                try { path = process.MainModule.FileName; }
                catch (Exception ex) { throw new InvalidOperationException("无法确定正在运行的 ToastFish.exe 路径：" + ex.Message, ex); }
                if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("无法确定正在运行的 ToastFish.exe 路径");
                return Path.GetFullPath(path);
            }
        }

        /// <summary>把文件版本归一为四段（3.6.1 与 3.6.1.0 等价，Revision 缺省为 0）。</summary>
        public static Version NormalizeFileVersion(Version version)
        {
            if (version == null) throw new ArgumentNullException("version");
            return new Version(Math.Max(0, version.Major), Math.Max(0, version.Minor),
                Math.Max(0, version.Build), Math.Max(0, version.Revision));
        }

        /// <summary>只按 PE 文件版本核对，不把安装包命名或更新接口返回的版本当作校验结果。</summary>
        public static bool HasExpectedFileVersion(string path, Version expectedVersion)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || expectedVersion == null || !File.Exists(path)) return false;
                string text = FileVersionInfo.GetVersionInfo(path).FileVersion;
                Version actual;
                if (string.IsNullOrWhiteSpace(text) || !Version.TryParse(text.Trim(), out actual)) return false;
                return NormalizeFileVersion(actual).Equals(NormalizeFileVersion(expectedVersion));
            }
            catch { return false; }
        }

        /// <summary>兼容旧调用：从本次下载的安装包读取版本；备份放独立目录，不随下次下载被清理。</summary>
        public static string BuildApplyScript(string setupPath, string exePath, string logPath)
        {
            string fullSetup = RequireFullPath(setupPath, "setupPath");
            string fullLog = RequireFullPath(logPath, "logPath");
            if (!File.Exists(fullSetup)) throw new FileNotFoundException("下载的安装包不存在", fullSetup);
            Version expected;
            try
            {
                string text = FileVersionInfo.GetVersionInfo(fullSetup).FileVersion;
                if (string.IsNullOrWhiteSpace(text) || !Version.TryParse(text.Trim(), out expected))
                    throw new InvalidOperationException("无法读取安装包的 PE 文件版本");
                expected = NormalizeFileVersion(expected);
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception ex) { throw new InvalidOperationException("无法读取安装包的 PE 文件版本：" + ex.Message, ex); }
            string backupDir = Path.Combine(Path.GetTempPath(), "ToastFishUpdateBackup",
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            string statusPath = Path.Combine(Path.GetDirectoryName(fullLog), "apply-result.txt");
            int ownerPid;
            using (Process process = Process.GetCurrentProcess()) ownerPid = process.Id;
            return BuildApplyScript(fullSetup, exePath, fullLog, expected, backupDir, statusPath, ownerPid);
        }

        /// <summary>
        /// 生成「等本进程退出 → 快照已有数据库 → 原目录静默安装 → 验证 exe/数据库 → 只重启已验证目标」的脚本。
        /// 安装路径只取本进程实际 exe 目录；任何失败均写 FAILED、非零退出，且绝不拉起旧 exe。
        /// 已有 inami.db 只读取做快照，绝不覆盖、删除或恢复；备份保留在独立目录供手动处理。
        /// </summary>
        public static string BuildApplyScript(string setupPath, string exePath, string logPath, Version expectedVersion,
            string backupDir, string statusPath, int ownerPid)
        {
            string setupFull = RequireFullPath(setupPath, "setupPath");
            string exeFull = RequireFullPath(exePath, "exePath");
            string logFull = RequireFullPath(logPath, "logPath");
            string backupFull = RequireFullPath(backupDir, "backupDir");
            string statusFull = RequireFullPath(statusPath, "statusPath");
            if (expectedVersion == null) throw new ArgumentNullException("expectedVersion");
            if (ownerPid <= 0) throw new ArgumentOutOfRangeException("ownerPid");
            if (!string.Equals(Path.GetFileName(exeFull), "ToastFish.exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("运行程序必须是 ToastFish.exe，拒绝猜测安装或重启位置", "exePath");
            string installDir = Path.GetDirectoryName(exeFull);
            if (string.IsNullOrEmpty(installDir) || string.Equals(installDir, Path.GetPathRoot(exeFull), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("不支持安装在磁盘根目录", "exePath");
            if (IsSameOrUnder(backupFull, installDir))
                throw new ArgumentException("数据库备份目录必须与安装目录隔离", "backupDir");
            string expected = NormalizeFileVersion(expectedVersion).ToString(4);
            string installArgument = "/DIR=\"" + installDir + "\"";
            string logArgument = "/LOG=\"" + logFull + "\"";

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("$exePath = " + Quote(exeFull));
            sb.AppendLine("$installDir = " + Quote(installDir));
            sb.AppendLine("$setupPath = " + Quote(setupFull));
            sb.AppendLine("$logPath = " + Quote(logFull));
            sb.AppendLine("$backupDir = " + Quote(backupFull));
            sb.AppendLine("$statusPath = " + Quote(statusFull));
            sb.AppendLine("$expectedVersion = " + Quote(expected));
            sb.AppendLine("$ownerPid = " + ownerPid.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("$script:stage = 'start'");
            sb.AppendLine("function Write-ApplyStatus([string]$state, [string]$message) {");
            sb.AppendLine("  try {");
            sb.AppendLine("    $line = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ') + ' ' + $state + ' ' + $message");
            sb.AppendLine("    [IO.File]::AppendAllText($statusPath, $line + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))");
            sb.AppendLine("  } catch { }");
            sb.AppendLine("}");
            sb.AppendLine("function Test-ExpectedFileVersion([string]$path) {");
            sb.AppendLine("  try {");
            sb.AppendLine("    if (-not [IO.File]::Exists($path)) { return $false }");
            sb.AppendLine("    $text = [Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion");
            sb.AppendLine("    if ([string]::IsNullOrWhiteSpace($text)) { return $false }");
            sb.AppendLine("    $actual = $null");
            sb.AppendLine("    if (-not [Version]::TryParse($text.Trim(), [ref]$actual)) { return $false }");
            sb.AppendLine("    if ($actual.Build -lt 0 -or $actual.Revision -lt 0) { $actual = [Version]::new($actual.Major, $actual.Minor, [Math]::Max(0, $actual.Build), [Math]::Max(0, $actual.Revision)) }");
            sb.AppendLine("    return ($actual.ToString() -eq $expectedVersion)");
            sb.AppendLine("  } catch { return $false }");
            sb.AppendLine("}");
            sb.AppendLine("function Get-FileSha256([string]$path) {");
            sb.AppendLine("  $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)");
            sb.AppendLine("  try {");
            sb.AppendLine("    $sha = [Security.Cryptography.SHA256]::Create()");
            sb.AppendLine("    try {");
            sb.AppendLine("      $bytes = $sha.ComputeHash($stream)");
            sb.AppendLine("      return ([BitConverter]::ToString($bytes)).Replace('-', '')");
            sb.AppendLine("    } finally { $sha.Dispose() }");
            sb.AppendLine("  } finally { $stream.Dispose() }");
            sb.AppendLine("}");
            sb.AppendLine("function Stop-UpdateOwner {");
            sb.AppendLine("  if ($ownerPid -le 0) { throw '无效的更新发起进程 ID' }");
            sb.AppendLine("  $owner = Get-Process -Id $ownerPid -ErrorAction SilentlyContinue");
            sb.AppendLine("  if ($null -eq $owner) { Write-ApplyStatus 'OWNER_EXITED' '更新发起进程已退出'; return }");
            sb.AppendLine("  $exited = $false");
            sb.AppendLine("  try { $exited = $owner.WaitForExit(10000) } catch { $exited = $owner.HasExited }");
            sb.AppendLine("  if (-not $exited) {");
            sb.AppendLine("    $ownerPath = $null");
            sb.AppendLine("    try { $ownerPath = [IO.Path]::GetFullPath($owner.MainModule.FileName) } catch { }");
            sb.AppendLine("    if (-not ($ownerPath -and [String]::Equals($ownerPath, $exePath, [StringComparison]::OrdinalIgnoreCase))) { throw '等待更新发起进程退出超时，且无法确认其可执行文件路径；未结束任何进程' }");
            sb.AppendLine("    try { $owner.Kill() } catch { if (-not $owner.HasExited) { Stop-Process -Id $ownerPid -Force -ErrorAction Stop } }");
            sb.AppendLine("    if (-not $owner.WaitForExit(10000)) { throw '无法结束仍在运行的更新发起进程' }");
            sb.AppendLine("  }");
            sb.AppendLine("  Start-Sleep -Milliseconds 500");
            sb.AppendLine("  Write-ApplyStatus 'OWNER_STOPPED' ('PID=' + $ownerPid)");
            sb.AppendLine("}");
            sb.AppendLine("try {");
            sb.AppendLine("  Write-ApplyStatus 'START' ('pid=' + $ownerPid + ' expected=' + $expectedVersion)");
            sb.AppendLine("  $script:stage = 'precheck'");
            sb.AppendLine("  if (-not [IO.File]::Exists($setupPath)) { throw '下载的安装包不存在' }");
            sb.AppendLine("  if (-not (Test-ExpectedFileVersion $setupPath)) { throw ('下载的安装包版本不符，期望 ' + $expectedVersion) }");
            sb.AppendLine("  if (-not [IO.Directory]::Exists($installDir)) { throw '当前运行程序目录不存在' }");
            sb.AppendLine("  $expectedExePath = [IO.Path]::Combine($installDir, 'ToastFish.exe')");
            sb.AppendLine("  if (-not [String]::Equals($exePath, $expectedExePath, [StringComparison]::OrdinalIgnoreCase)) { throw '运行程序路径与安装重启目标不一致' }");
            sb.AppendLine("  if (-not [IO.File]::Exists($exePath)) { throw '当前运行程序路径不存在，无法确认更新落点' }");
            sb.AppendLine("  if ([IO.File]::Exists($backupDir) -or [IO.Directory]::Exists($backupDir)) { throw '数据库备份目录已存在，拒绝混用旧快照' }");
            sb.AppendLine("  $logDir = [IO.Path]::GetDirectoryName($logPath)");
            sb.AppendLine("  if (-not [IO.Directory]::Exists($logDir)) { throw '安装日志目录不存在' }");
            sb.AppendLine("  $script:stage = 'stop-owner'");
            sb.AppendLine("  Stop-UpdateOwner");
            sb.AppendLine("  $script:stage = 'snapshot'");
            sb.AppendLine("  $resourcesDir = [IO.Path]::Combine($installDir, 'Resources')");
            sb.AppendLine("  $dbSource = [IO.Path]::Combine($resourcesDir, 'inami.db')");
            sb.AppendLine("  if (-not [IO.File]::Exists($dbSource)) { throw '已有 inami.db 不存在，拒绝更新后拉起空库' }");
            sb.AppendLine("  if ((Get-Item -LiteralPath $dbSource -ErrorAction Stop).Length -le 0) { throw '已有 inami.db 为 0 字节，拒绝更新后拉起空库' }");
            sb.AppendLine("  [void][IO.Directory]::CreateDirectory($backupDir)");
            sb.AppendLine("  $dbNames = @('inami.db', 'inami.db-wal', 'inami.db-shm')");
            sb.AppendLine("  $before = @{}");
            sb.AppendLine("  foreach ($name in $dbNames) {");
            sb.AppendLine("    $source = [IO.Path]::Combine($resourcesDir, $name)");
            sb.AppendLine("    $entry = @{ Source = $source; Existed = $false; Hash = $null; Length = 0L; Backup = $null }");
            sb.AppendLine("    if ([IO.File]::Exists($source)) {");
            sb.AppendLine("      $copy = [IO.Path]::Combine($backupDir, $name)");
            sb.AppendLine("      [IO.File]::Copy($source, $copy, $false)");
            sb.AppendLine("      $sourceHash = Get-FileSha256 $source");
            sb.AppendLine("      $backupHash = Get-FileSha256 $copy");
            sb.AppendLine("      if (-not [String]::Equals($sourceHash, $backupHash, [StringComparison]::Ordinal)) { throw ('数据库快照与源文件不一致：' + $name) }");
            sb.AppendLine("      $entry.Existed = $true; $entry.Hash = $sourceHash; $entry.Backup = $copy; $entry.Length = (Get-Item -LiteralPath $copy -ErrorAction Stop).Length");
            sb.AppendLine("      Write-ApplyStatus 'DB_SNAPSHOT' ($name + ' length=' + $entry.Length + ' sha256=' + $entry.Hash + ' backup=' + $copy)");
            sb.AppendLine("    }");
            sb.AppendLine("    $before[$name] = $entry");
            sb.AppendLine("  }");
            sb.AppendLine("  $script:stage = 'install'");
            sb.AppendLine("  $installArgs = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', " + Quote(installArgument) + ", " + Quote(logArgument) + ")");
            sb.AppendLine("  $install = Start-Process -FilePath $setupPath -ArgumentList $installArgs -Wait -PassThru -ErrorAction Stop");
            sb.AppendLine("  if ($null -eq $install) { throw '安装程序未返回进程结果' }");
            sb.AppendLine("  $exitCode = $install.ExitCode");
            sb.AppendLine("  Write-ApplyStatus 'INSTALL_EXIT' ('code=' + $exitCode)");
            sb.AppendLine("  if ($exitCode -ne 0) { throw ('安装程序失败，退出码 ' + $exitCode) }");
            sb.AppendLine("  $script:stage = 'verify-database'");
            sb.AppendLine("  foreach ($name in $dbNames) {");
            sb.AppendLine("    $entry = $before[$name]");
            sb.AppendLine("    $exists = [IO.File]::Exists($entry.Source)");
            sb.AppendLine("    if ($exists -ne $entry.Existed) { throw ('已有数据库文件集合变化：' + $name + '；快照=' + $backupDir) }");
            sb.AppendLine("    if (-not $exists) { continue }");
            sb.AppendLine("    $afterHash = Get-FileSha256 $entry.Source");
            sb.AppendLine("    $afterLength = (Get-Item -LiteralPath $entry.Source -ErrorAction Stop).Length");
            sb.AppendLine("    if ($afterLength -ne $entry.Length -or -not [String]::Equals($afterHash, $entry.Hash, [StringComparison]::Ordinal)) { throw ('已有数据库被安装器改写：' + $name + '；更新前快照=' + $backupDir) }");
            sb.AppendLine("    $backupHash = Get-FileSha256 $entry.Backup");
            sb.AppendLine("    if (-not [String]::Equals($backupHash, $entry.Hash, [StringComparison]::Ordinal)) { throw ('数据库备份校验失败：' + $entry.Backup) }");
            sb.AppendLine("    Write-ApplyStatus 'DB_IDENTITY_OK' ($name + ' sha256=' + $afterHash)");
            sb.AppendLine("  }");
            sb.AppendLine("  $script:stage = 'verify-target'");
            sb.AppendLine("  if (-not [IO.File]::Exists($exePath)) { throw '安装完成后目标 ToastFish.exe 不存在' }");
            sb.AppendLine("  if (-not (Test-ExpectedFileVersion $exePath)) { throw ('安装后目标 ToastFish.exe 文件版本不符，期望 ' + $expectedVersion) }");
            sb.AppendLine("  Write-ApplyStatus 'TARGET_VERSION_OK' ('path=' + $exePath + ' version=' + $expectedVersion)");
            sb.AppendLine("  $script:stage = 'launch'");
            sb.AppendLine("  [void](Start-Process -FilePath $exePath -PassThru -ErrorAction Stop)");
            sb.AppendLine("  Write-ApplyStatus 'SUCCESS' ('launched=' + $exePath)");
            sb.AppendLine("  exit 0");
            sb.AppendLine("} catch {");
            sb.AppendLine("  Write-ApplyStatus 'FAILED' ($script:stage + ': ' + $_.Exception.Message)");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static string RequireFullPath(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("路径不能为空", paramName);
            if (value.IndexOfAny(new[] { '\0', '\r', '\n', '\"' }) >= 0)
                throw new ArgumentException("路径包含不支持的控制字符或引号", paramName);
            return Path.GetFullPath(value);
        }

        private static bool IsSameOrUnder(string child, string directory)
        {
            string c = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string d = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return c.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>PowerShell 单引号字符串字面量（单引号内部的两个单引号转义）</summary>
        private static string Quote(string s)
        {
            string t = s == null ? "" : s.Replace("'", "''");
            return "'" + t + "'";
        }
    }
}
