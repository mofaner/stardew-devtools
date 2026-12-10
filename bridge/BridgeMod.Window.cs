using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewValley;

namespace SdvDevBridge
{
    public sealed partial class ModEntry
    {
        private bool _hiddenBackgroundWindow;

        #region 3. 同桌面可见会话自重启 (`self_restart`) 与无打扰后台隐藏模式 (`--background`)

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO_RESTART
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION_RESTART
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO_RESTART lpStartupInfo,
            out PROCESS_INFORMATION_RESTART lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT_WIN lpRect);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT_WIN lpRect);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetThreadDesktop(uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT_WIN
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        /// <summary>
        /// 由当前可见桌面中的游戏进程自己在退出前拉起过渡宿主脚本，等待旧进程彻底退出释放 DLL 文件锁后原子替换目录并启动新实例。
        ///
        /// 【当初为什么要写这个功能及为什么用暂存交换】：
        /// 1. 解决跨桌面可见性：AI 终端跑在沙盒桌面，由玩家可见桌面 (`Winsta0\Default`) 中的旧游戏进程自己派生子进程，新窗口才能留在可见桌面；
        /// 2. 解决 Windows DLL 文件锁：旧进程存活时正锁着 `Mods/` 或 `isolated-mods/` 下的 `.dll`，不能直接 `Directory.Delete`！
        ///    因此 CLI 先把新版文件写入无锁的 `.staging` 旁路目录，再由本方法拉起 PowerShell 脚本执行 `Wait-Process -Id <oldPid>`，
        ///    等旧进程完全退出释放全部文件句柄后再覆盖目标目录启动新 SMAPI；
        /// 3. 防抢焦点：设置 `SW_SHOWNOACTIVATE` + 原版 `SDL2.dll` 支持的 `SDL_WINDOW_NO_ACTIVATION_WHEN_SHOWN=1`，刷新画面不打断打字。
        /// </summary>
        private JObject HandleSelfRestart(JObject req)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return new JObject { ["ok"] = false, ["error"] = "self_restart is only supported on Windows." };

            string smapiExe = req.Value<string>("smapiExe") ?? Path.Combine(Constants.GamePath, "StardewModdingAPI.exe");
            string gamePath = req.Value<string>("gamePath") ?? Constants.GamePath;
            string? modsPath = req.Value<string>("modsPath");
            string? stagingDir = req.Value<string>("stagingDir");
            string? swapTargetDir = req.Value<string>("swapTargetDir");
            string? swapMode = req.Value<string>("swapMode"); // "replace_dir" | "merge_subdirs"
            string? autoLoadSave = req.Value<string>("autoLoadSave");
            string? clientExe = req.Value<string>("clientExe");
            string? pwshExe = req.Value<string>("pwshExe");
            bool background = req.Value<bool?>("background") == true;
            bool hideConsole = req.Value<bool?>("hideConsole") ?? _hideConsoleOnly;
            bool noFocus = req.Value<bool?>("noFocus") ?? true;
            int myPid = Process.GetCurrentProcess().Id;

            try
            {
                const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
                const uint CREATE_NEW_CONSOLE = 0x00000010;
                const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
                const int STARTF_USESHOWWINDOW = 0x00000001;
                const short SW_SHOWNORMAL = 1;
                const short SW_SHOWNOACTIVATE = 4;
                const short SW_HIDE = 0;

                // 优先使用现代 pwsh.exe，若目标机器未安装 PowerShell 7 则回退至系统自带的 Windows PowerShell 5.1 (powershell.exe)
                string? shellExe = (!string.IsNullOrWhiteSpace(pwshExe) && File.Exists(pwshExe))
                    ? pwshExe!
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");

                if (!File.Exists(shellExe))
                    return new JObject { ["ok"] = false, ["error"] = "Neither pwsh.exe nor powershell.exe found for lock-safe self_restart." };

                // 生成带 UTF-8 BOM 的自清理重启跳板脚本（先等旧 PID 退出释放 DLL 锁，再执行目录替换并拉起新 SMAPI）
                string helperPs1 = Path.Combine(Path.GetTempPath(), $"sdv-self-restart-{Guid.NewGuid():N}.ps1");
                var ps = new StringBuilder();
                ps.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
                if (!string.IsNullOrWhiteSpace(clientExe) && File.Exists(clientExe))
                    ps.AppendLine($"& '{EscapePsSingle(clientExe!)}' --init-console");
                ps.AppendLine("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8");
                ps.AppendLine($"Wait-Process -Id {myPid} -Timeout 15 -ErrorAction SilentlyContinue");

                if (!string.IsNullOrWhiteSpace(stagingDir) && !string.IsNullOrWhiteSpace(swapTargetDir))
                {
                    string escStage = EscapePsSingle(stagingDir!);
                    string escTarget = EscapePsSingle(swapTargetDir!);
                    if (string.Equals(swapMode, "replace_dir", StringComparison.OrdinalIgnoreCase))
                    {
                        // 物理防误删红线：桥接层只允许对 sdv-dev 专属沙盒根目录（~/.local/share/sdv-dev/）下的目录执行整目录 replace_dir，
                        // 严禁对任何用户 `--mods-path`（如自定义多模组目录或正式 `<GamePath>\Mods\`）执行整目录递归删除！
                        string safeDataRoot = Path.GetFullPath(Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            ".local", "share", "sdv-dev")).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                        string fullSwapTarget = Path.GetFullPath(swapTargetDir!).TrimEnd('\\', '/');
                        string realGameMods = Path.GetFullPath(Path.Combine(gamePath, "Mods")).TrimEnd('\\', '/');
                        if (!fullSwapTarget.StartsWith(safeDataRoot, StringComparison.OrdinalIgnoreCase) ||
                            fullSwapTarget.Equals(realGameMods, StringComparison.OrdinalIgnoreCase))
                        {
                            return new JObject
                            {
                                ["ok"] = false,
                                ["error"] = $"SAFETY BLOCK: Bridge refused destructive `replace_dir` on non-sandbox directory `{fullSwapTarget}`."
                            };
                        }

                        ps.AppendLine($"$stage = '{escStage}'; $target = '{escTarget}'");
                        ps.AppendLine("if (Test-Path -LiteralPath $stage) {");
                        ps.AppendLine("  for ($i = 0; $i -lt 25; $i++) {");
                        ps.AppendLine("    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue }");
                        ps.AppendLine("    if (-not (Test-Path -LiteralPath $target)) { break }");
                        ps.AppendLine("    Start-Sleep -Milliseconds 120");
                        ps.AppendLine("  }");
                        ps.AppendLine("  Move-Item -LiteralPath $stage -Destination $target -Force -ErrorAction SilentlyContinue");
                        ps.AppendLine("}");
                    }
                    else if (string.Equals(swapMode, "merge_subdirs", StringComparison.OrdinalIgnoreCase))
                    {
                        ps.AppendLine($"$stage = '{escStage}'; $target = '{escTarget}'");
                        ps.AppendLine("if (Test-Path -LiteralPath $stage) {");
                        ps.AppendLine("  for ($i = 0; $i -lt 25; $i++) {");
                        ps.AppendLine("    $okCopy = $true");
                        ps.AppendLine("    Get-ChildItem -LiteralPath $stage -Directory | ForEach-Object {");
                        ps.AppendLine("      $dstSub = Join-Path $target $_.Name");
                        ps.AppendLine("      if (Test-Path -LiteralPath $dstSub) { Remove-Item -LiteralPath $dstSub -Recurse -Force -ErrorAction SilentlyContinue }");
                        ps.AppendLine("      Copy-Item -LiteralPath $_.FullName -Destination $dstSub -Recurse -Force -ErrorAction SilentlyContinue");
                        ps.AppendLine("      if (-not $?) { $okCopy = $false }");
                        ps.AppendLine("    }");
                        ps.AppendLine("    if ($okCopy) { break }");
                        ps.AppendLine("    Start-Sleep -Milliseconds 120");
                        ps.AppendLine("  }");
                        ps.AppendLine("  Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue");
                        ps.AppendLine("}");
                    }
                }

                ps.AppendLine("Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue");
                ps.AppendLine("$ErrorActionPreference = 'Continue'");
                ps.Append($"& '{EscapePsSingle(smapiExe)}'");
                if (!string.IsNullOrWhiteSpace(modsPath))
                {
                    string cleanMods = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsPath!));
                    ps.Append($" --mods-path '{EscapePsSingle(cleanMods)}'");
                }
                ps.AppendLine();

                File.WriteAllText(helperPs1, ps.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                var cmdLine = new StringBuilder();
                cmdLine.Append(QuoteWinArg(shellExe))
                       .Append(" -NoLogo -NoProfile -ExecutionPolicy Bypass -File ")
                       .Append(QuoteWinArg(helperPs1));

                var envDict = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (DictionaryEntry de in Environment.GetEnvironmentVariables())
                {
                    string? k = de.Key?.ToString();
                    string? v = de.Value?.ToString();
                    if (!string.IsNullOrEmpty(k) && v != null)
                        envDict[k!] = v;
                }
                envDict["SDV_DEV_AUTOMATION"] = "1";
                envDict["SDL_VIDEO_MINIMIZE_ON_FOCUS_LOSS"] = "0";
                if (noFocus || background)
                    envDict["SDL_WINDOW_NO_ACTIVATION_WHEN_SHOWN"] = "1";
                else
                    envDict.Remove("SDL_WINDOW_NO_ACTIVATION_WHEN_SHOWN");

                if (background)
                    envDict["SDV_DEV_BACKGROUND"] = "1";
                else
                    envDict.Remove("SDV_DEV_BACKGROUND");

                if (hideConsole)
                    envDict["SDV_DEV_HIDE_CONSOLE"] = "1";
                else
                    envDict.Remove("SDV_DEV_HIDE_CONSOLE");

                if (!string.IsNullOrWhiteSpace(autoLoadSave))
                    envDict["SDV_DEV_AUTOLOAD_SAVE"] = autoLoadSave!;
                else
                    envDict.Remove("SDV_DEV_AUTOLOAD_SAVE");

                var envSb = new StringBuilder();
                foreach (var kv in envDict)
                    envSb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
                envSb.Append('\0');
                byte[] envBytes = Encoding.Unicode.GetBytes(envSb.ToString());

                IntPtr envPtr = Marshal.AllocHGlobal(envBytes.Length);
                int childPid;
                try
                {
                    Marshal.Copy(envBytes, 0, envPtr, envBytes.Length);
                    var si = new STARTUPINFO_RESTART
                    {
                        cb = Marshal.SizeOf<STARTUPINFO_RESTART>(),
                        dwFlags = STARTF_USESHOWWINDOW,
                        wShowWindow = (background || hideConsole) ? SW_HIDE : (noFocus ? SW_SHOWNOACTIVATE : SW_SHOWNORMAL)
                    };

                    const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
                    const int ERROR_ACCESS_DENIED = 5;
                    uint baseFlags = CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_CONSOLE | CREATE_NEW_PROCESS_GROUP;
                    string rawCmdLine = cmdLine.ToString();

                    bool created = CreateProcessW(
                        shellExe,
                        cmdLine,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        false,
                        baseFlags | CREATE_BREAKAWAY_FROM_JOB,
                        envPtr,
                        gamePath,
                        ref si,
                        out var pi);

                    if (!created && Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED)
                    {
                        cmdLine = new StringBuilder(rawCmdLine);
                        created = CreateProcessW(
                            shellExe,
                            cmdLine,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            false,
                            baseFlags,
                            envPtr,
                            gamePath,
                            ref si,
                            out pi);
                    }

                    if (!created)
                    {
                        try { File.Delete(helperPs1); } catch { }
                        return new JObject { ["ok"] = false, ["error"] = $"CreateProcessW failed in self_restart (err={Marshal.GetLastWin32Error()})." };
                    }

                    childPid = pi.dwProcessId;
                    if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                    if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                }
                finally
                {
                    Marshal.FreeHGlobal(envPtr);
                }

                Game1.quit = true;
                return new JObject
                {
                    ["ok"] = true,
                    ["restartedFromPid"] = myPid,
                    ["spawnedHostPid"] = childPid,
                    ["background"] = background,
                    ["noFocus"] = noFocus
                };
            }
            catch (Exception ex)
            {
                return new JObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }

        /// <summary>
        /// 统一执行启动期与运行期窗口可见性策略（覆盖前台正常窗口、`--no-console` 只显示游戏画面不弹控制台、`--background` 全离屏隐藏）：
        ///
        /// 【当初为什么要统一收口窗口控制并增加 `window_control`】：
        /// 1. 之前 AI 在隐藏宿主终端里启动前台窗口时，若父进程 `STARTUPINFO` 为隐藏且未主动对 `SDL_app` 调 `ShowWindow`，会导致 `MainWindowHandle == 0` 隐身；
        /// 2. 玩家希望实机看画面时经常“只想看星露谷游戏画面、不想桌面上多弹一个黑乎乎的 SMAPI 控制台窗口”（`--no-console`）；
        /// 3. 运行中途想在“后台静默跑测试”和“切回桌面肉眼看效果”之间秒切（`sdv-dev window --show | --background | --hide-console`），无需重启游戏！
        /// </summary>
        private bool _startupDisplayOverridesApplied;
        private bool _startupWindowPosApplied;

        private void ApplyStartupWindowPolicy()
        {
            if (Environment.GetEnvironmentVariable("SDV_DEV_BACKGROUND") == "1")
                _hiddenBackgroundWindow = true;

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            if (!_startupDisplayOverridesApplied && Game1.options != null && Game1.game1 != null)
            {
                string? envWinMode = Environment.GetEnvironmentVariable("SDV_DEV_WINDOW_MODE");
                string? envMax = Environment.GetEnvironmentVariable("SDV_DEV_MAXIMIZE");
                string? envVsync = Environment.GetEnvironmentVariable("SDV_DEV_VSYNC");
                string? envSize = Environment.GetEnvironmentVariable("SDV_DEV_WINDOW_SIZE");

                if (!string.IsNullOrWhiteSpace(envWinMode) || !string.IsNullOrWhiteSpace(envMax) ||
                    !string.IsNullOrWhiteSpace(envVsync) || !string.IsNullOrWhiteSpace(envSize))
                {
                    _startupDisplayOverridesApplied = true;
                    bool? parsedVsync = null;
                    if (!string.IsNullOrWhiteSpace(envVsync))
                    {
                        string v = envVsync!.Trim().ToLowerInvariant();
                        parsedVsync = v == "1" || v == "true" || v == "on";
                    }
                    int? reqW = null, reqH = null;
                    if (!string.IsNullOrWhiteSpace(envSize))
                    {
                        var parts = envSize!.Split(new[] { 'x', 'X', ',' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 2 && int.TryParse(parts[0], out int pw) && int.TryParse(parts[1], out int ph))
                        {
                            reqW = pw;
                            reqH = ph;
                        }
                    }
                    bool reqMax = envMax == "1" || string.Equals(envMax, "true", StringComparison.OrdinalIgnoreCase);
                    ApplyDisplayModeMaximizeAndVsync(envWinMode, reqMax, parsedVsync, reqW, reqH, preserveStartupPrefsFile: true);
                }
            }

            if (_hiddenBackgroundWindow)
            {
                if (!_explicitIdleTimeoutConfigured && _idleTimeoutMinutes <= 0)
                    _idleTimeoutMinutes = 25;
                ApplyBackgroundWindowModeIfRequested();
                return;
            }

            try
            {
                const int SW_HIDE = 0;
                const int SW_SHOWNORMAL = 1;
                const int SW_SHOWNOACTIVATE = 4;
                const uint SWP_NOSIZE = 0x0001;
                const uint SWP_NOZORDER = 0x0004;
                const uint SWP_NOACTIVATE = 0x0010;

                IntPtr conHwnd = GetConsoleWindow();
                if (_hideConsoleOnly && conHwnd != IntPtr.Zero)
                {
                    ShowWindow(conHwnd, SW_HIDE);
                }

                IntPtr sdlHwnd = FindCurrentProcessSdlWindow();
                if (sdlHwnd != IntPtr.Zero)
                {
                    if (!IsWindowVisible(sdlHwnd))
                    {
                        ShowWindow(sdlHwnd, _launchNoFocus ? SW_SHOWNOACTIVATE : SW_SHOWNORMAL);
                    }

                    if (!IsZoomed(sdlHwnd) && GetWindowRect(sdlHwnd, out var rect) && (rect.Left < -10000 || rect.Top < -10000))
                    {
                        SetWindowPos(sdlHwnd, IntPtr.Zero, 80, 60, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    }

                    // 可见模式多进程 LAN 联机时，支持通过 `SDV_DEV_WINDOW_POS=X,Y` 自动错开客机窗口位置避免完全重叠遮挡
                    if (!_startupWindowPosApplied && !IsZoomed(sdlHwnd))
                    {
                        string? posEnv = Environment.GetEnvironmentVariable("SDV_DEV_WINDOW_POS");
                        if (!string.IsNullOrWhiteSpace(posEnv))
                        {
                            var parts = posEnv!.Split(new[] { ',', 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out int px) && int.TryParse(parts[1].Trim(), out int py))
                            {
                                _startupWindowPosApplied = true;
                                SetWindowPos(sdlHwnd, IntPtr.Zero, px, py, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void ApplyBackgroundWindowModeIfRequested()
        {
            if (! _hiddenBackgroundWindow && Environment.GetEnvironmentVariable("SDV_DEV_BACKGROUND") != "1")
                return;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            _hiddenBackgroundWindow = true;
            try
            {
                const int SW_HIDE = 0;
                const uint SWP_NOSIZE = 0x0001;
                const uint SWP_NOZORDER = 0x0004;
                const uint SWP_NOACTIVATE = 0x0010;

                IntPtr conHwnd = GetConsoleWindow();
                if (conHwnd != IntPtr.Zero)
                    ShowWindow(conHwnd, SW_HIDE);

                IntPtr sdlHwnd = FindCurrentProcessSdlWindow();
                if (sdlHwnd != IntPtr.Zero)
                {
                    SetWindowPos(sdlHwnd, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
            }
            catch { }
        }

        private JObject HandleWindowControl(JObject req)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return new JObject { ["ok"] = false, ["error"] = "window_control is only supported on Windows." };

            string? visibility = req.Value<string>("visibility")?.Trim().ToLowerInvariant();
            string? rawMode = req.Value<string>("windowMode")?.Trim().ToLowerInvariant();

            bool maximize = req.Value<bool?>("maximize") == true;
            bool? vsyncOpt = req.Value<bool?>("vsync");
            int? reqWidth = req.Value<int?>("width");
            int? reqHeight = req.Value<int?>("height");
            bool? hideConsoleOpt = req.Value<bool?>("hideConsole");
            bool focus = req.Value<bool?>("focus") == true;

            const int SW_HIDE = 0;
            const int SW_SHOWNORMAL = 1;
            const int SW_SHOWNOACTIVATE = 4;
            const uint SWP_NOSIZE = 0x0001;
            const uint SWP_NOZORDER = 0x0004;
            const uint SWP_NOACTIVATE = 0x0010;
            const uint SWP_SHOWWINDOW = 0x0040;

            if (hideConsoleOpt.HasValue)
            {
                _hideConsoleOnly = hideConsoleOpt.Value;
                Environment.SetEnvironmentVariable("SDV_DEV_HIDE_CONSOLE", _hideConsoleOnly ? "1" : null);
            }

            IntPtr conHwnd = GetConsoleWindow();
            IntPtr sdlHwnd = FindCurrentProcessSdlWindow();

            if (visibility == "background")
            {
                _hiddenBackgroundWindow = true;
                Environment.SetEnvironmentVariable("SDV_DEV_BACKGROUND", "1");
                if (conHwnd != IntPtr.Zero)
                    ShowWindow(conHwnd, SW_HIDE);
                if (sdlHwnd != IntPtr.Zero)
                    SetWindowPos(sdlHwnd, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            // 单传 `--focus` 时也必须进入可见与聚焦分支（若当前窗口隐藏在后台则顺带拉回可见桌面），防止 `window --focus` 成为空操作
            else if (visibility == "show" || maximize || focus || !string.IsNullOrEmpty(rawMode) || reqWidth.HasValue)
            {
                if (visibility == "show" || maximize || focus || rawMode == "fullscreen" || rawMode == "borderless")
                {
                    _hiddenBackgroundWindow = false;
                    Environment.SetEnvironmentVariable("SDV_DEV_BACKGROUND", null);
                }

                if (!_hiddenBackgroundWindow)
                {
                    if (conHwnd != IntPtr.Zero)
                        ShowWindow(conHwnd, _hideConsoleOnly ? SW_HIDE : SW_SHOWNOACTIVATE);

                    if (sdlHwnd != IntPtr.Zero)
                    {
                        if (!maximize)
                            ShowWindow(sdlHwnd, focus ? SW_SHOWNORMAL : SW_SHOWNOACTIVATE);
                        if (!IsZoomed(sdlHwnd) && GetWindowRect(sdlHwnd, out var rect) && (rect.Left < -10000 || rect.Top < -10000))
                        {
                            SetWindowPos(sdlHwnd, IntPtr.Zero, 80, 60, 0, 0, SWP_NOSIZE | (focus ? 0u : SWP_NOZORDER | SWP_NOACTIVATE) | SWP_SHOWWINDOW);
                        }
                        if (focus)
                            SetForegroundWindow(sdlHwnd);
                    }
                }
            }
            else if (hideConsoleOpt.HasValue && conHwnd != IntPtr.Zero)
            {
                Environment.SetEnvironmentVariable("SDV_DEV_HIDE_CONSOLE", _hideConsoleOnly ? "1" : null);
                if (!_hiddenBackgroundWindow)
                    ShowWindow(conHwnd, _hideConsoleOnly ? SW_HIDE : SW_SHOWNOACTIVATE);
            }

            if (!string.IsNullOrEmpty(rawMode) || maximize || vsyncOpt.HasValue || (reqWidth.HasValue && reqHeight.HasValue))
            {
                ApplyDisplayModeMaximizeAndVsync(rawMode, maximize, vsyncOpt, reqWidth, reqHeight, preserveStartupPrefsFile: true);
                if (focus)
                {
                    sdlHwnd = FindCurrentProcessSdlWindow();
                    if (sdlHwnd != IntPtr.Zero)
                        SetForegroundWindow(sdlHwnd);
                }
                if (_hiddenBackgroundWindow)
                    ApplyBackgroundWindowModeIfRequested();
            }

            var state = InspectCurrentWindowState();
            state["ok"] = true;
            state["backgroundMode"] = _hiddenBackgroundWindow;
            state["hideConsole"] = _hideConsoleOnly;
            return state;
        }

        /// <summary>
        /// 在主线程同一帧内原子同步窗口模式（有边框/无边框/独占全屏）、工作区最大化 (`SW_MAXIMIZE`)、分辨率与垂直同步 (`VSync`)，
        /// 同时自动备份并还原 `%APPDATA%\StardewValley\startup_preferences`，避免自动化压测污染玩家个人启动偏好！
        /// </summary>
        private void ApplyDisplayModeMaximizeAndVsync(
            string? requestedMode,
            bool maximize,
            bool? vsyncOpt,
            int? reqWidth,
            int? reqHeight,
            bool preserveStartupPrefsFile)
        {
            if (Game1.options == null || Game1.game1 == null)
                return;

            const int SW_MAXIMIZE = 3;
            const int SW_RESTORE = 9;

            string prefsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "StardewValley",
                "startup_preferences");
            byte[]? origPrefsBytes = null;
            bool hadOrigPrefs = false;
            if (preserveStartupPrefsFile)
            {
                try
                {
                    if (File.Exists(prefsPath))
                    {
                        origPrefsBytes = File.ReadAllBytes(prefsPath);
                        hadOrigPrefs = true;
                    }
                }
                catch { }
            }

            try
            {
                // 若请求有边框工作区最大化 (`--maximize`) 且未显式指定模式，而当前正处于无边框/全屏，先自动退回有边框窗口模式以保留标题栏与系统任务栏
                string? normMode = requestedMode?.Trim().ToLowerInvariant();
                if (maximize && string.IsNullOrEmpty(normMode))
                {
                    bool curBorderless = Game1.options.isCurrentlyWindowedBorderless();
                    bool curFullscreen = !curBorderless && (Game1.graphics?.IsFullScreen == true);
                    if (curBorderless || curFullscreen)
                        normMode = "windowed";
                }

                if (!string.IsNullOrEmpty(normMode))
                {
                    switch (normMode)
                    {
                        case "windowed":
                            Game1.options.setWindowedOption("Windowed");
                            break;
                        case "borderless":
                            Game1.options.setWindowedOption("Windowed Borderless");
                            break;
                        case "fullscreen":
                            Game1.options.setWindowedOption("Fullscreen");
                            break;
                    }
                }

                if (vsyncOpt.HasValue)
                {
                    Game1.options.vsyncEnabled = vsyncOpt.Value;
                    var runnerGdm = TryGetRunnerGraphicsDeviceManager();
                    if (runnerGdm != null)
                        runnerGdm.SynchronizeWithVerticalRetrace = vsyncOpt.Value;
                    if (Game1.graphics != null)
                        Game1.graphics.SynchronizeWithVerticalRetrace = vsyncOpt.Value;
                }

                IntPtr sdlHwnd = FindCurrentProcessSdlWindow();

                if (maximize && !_hiddenBackgroundWindow && sdlHwnd != IntPtr.Zero)
                {
                    ShowWindow(sdlHwnd, SW_MAXIMIZE);
                    int cw = Game1.graphics?.PreferredBackBufferWidth ?? 1280;
                    int ch = Game1.graphics?.PreferredBackBufferHeight ?? 720;
                    if (GetClientRect(sdlHwnd, out var cr) && (cr.Right - cr.Left) >= 640 && (cr.Bottom - cr.Top) >= 480)
                    {
                        cw = cr.Right - cr.Left;
                        ch = cr.Bottom - cr.Top;
                    }

                    Game1.options.preferredResolutionX = cw;
                    Game1.options.preferredResolutionY = ch;
                    ApplyBackBufferAndRebuildScreens(cw, ch);

                    // `graphics.ApplyChanges()` 在部分 SDL2 驱动下可能将窗口重置回普通状态，复核一次确保维持工作区最大化
                    sdlHwnd = FindCurrentProcessSdlWindow();
                    if (sdlHwnd != IntPtr.Zero && !IsZoomed(sdlHwnd))
                    {
                        ShowWindow(sdlHwnd, SW_MAXIMIZE);
                        if (GetClientRect(sdlHwnd, out var cr2) && (cr2.Right - cr2.Left) >= 640 && (cr2.Bottom - cr2.Top) >= 480 &&
                            ((cr2.Right - cr2.Left) != cw || (cr2.Bottom - cr2.Top) != ch))
                        {
                            Game1.game1.Window_ClientSizeChanged(null!, EventArgs.Empty);
                        }
                    }
                }
                else if (reqWidth.HasValue && reqHeight.HasValue)
                {
                    if (sdlHwnd != IntPtr.Zero && IsZoomed(sdlHwnd))
                        ShowWindow(sdlHwnd, SW_RESTORE);

                    int w = Math.Max(1280, reqWidth.Value);
                    int h = Math.Max(720, reqHeight.Value);
                    Game1.options.preferredResolutionX = w;
                    Game1.options.preferredResolutionY = h;
                    ApplyBackBufferAndRebuildScreens(w, h);
                }
                else if (vsyncOpt.HasValue || !string.IsNullOrEmpty(normMode))
                {
                    var (curW, curH) = GetMainWindowBackBufferSize();
                    ApplyBackBufferAndRebuildScreens(curW, curH);
                }
            }
            finally
            {
                if (preserveStartupPrefsFile && hadOrigPrefs && origPrefsBytes != null)
                {
                    try { File.WriteAllBytes(prefsPath, origPrefsBytes); } catch { }
                }
            }
        }

        private static GraphicsDeviceManager? TryGetRunnerGraphicsDeviceManager()
        {
            if (GameRunner.instance != null)
            {
                const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                if (typeof(GameRunner).GetField("graphics", Flags)?.GetValue(GameRunner.instance) is GraphicsDeviceManager gdmField)
                    return gdmField;
                if (typeof(GameRunner).GetProperty("graphics", Flags)?.GetValue(GameRunner.instance) is GraphicsDeviceManager gdmProp)
                    return gdmProp;
            }
            return Game1.graphics;
        }

        private static void ApplyBackBufferAndRebuildScreens(int width, int height)
        {
            if (GameRunner.instance != null && GameRunner.instance.gameInstances != null && GameRunner.instance.gameInstances.Count > 0)
            {
                var runnerGdm = TryGetRunnerGraphicsDeviceManager();
                if (runnerGdm != null && Game1.options != null)
                    runnerGdm.SynchronizeWithVerticalRetrace = Game1.options.vsyncEnabled;
                if (Game1.graphics != null && Game1.options != null)
                    Game1.graphics.SynchronizeWithVerticalRetrace = Game1.options.vsyncEnabled;

                GameRunner.instance.ExecuteForInstances(inst =>
                {
                    inst.SetWindowSize(width, height);
                });
            }
            else if (Game1.game1 != null)
            {
                Game1.game1.SetWindowSize(width, height);
            }
        }

        internal static void GetDisplayModeAndVsyncSnapshot(
            out string windowMode,
            out bool vsyncEnabled,
            out bool isFixedTimeStep,
            out bool isWindowActive)
        {
            var runnerGdm = TryGetRunnerGraphicsDeviceManager();
            bool isBorderless = Game1.options != null && Game1.options.isCurrentlyWindowedBorderless();
            bool isFullscreen = !isBorderless && ((runnerGdm?.IsFullScreen ?? Game1.graphics?.IsFullScreen) == true);
            windowMode = isBorderless ? "Borderless" : (isFullscreen ? "Fullscreen" : "Windowed");

            bool optVsync = Game1.options?.vsyncEnabled ?? true;
            vsyncEnabled = runnerGdm != null
                ? runnerGdm.SynchronizeWithVerticalRetrace
                : (Game1.graphics != null ? Game1.graphics.SynchronizeWithVerticalRetrace : optVsync);

            isFixedTimeStep = GameRunner.instance?.IsFixedTimeStep ?? Game1.game1?.IsFixedTimeStep ?? true;
            isWindowActive = (Game1.game1?.IsActive ?? false) || (GameRunner.instance?.IsActive ?? false);
        }

        private static IntPtr FindCurrentProcessSdlWindow()
        {
            IntPtr found = IntPtr.Zero;
            uint myPid = (uint)Process.GetCurrentProcess().Id;
            EnumWindows((hWnd, _) =>
            {
                GetWindowThreadProcessId(hWnd, out uint winPid);
                if (winPid != myPid)
                    return true;

                var cls = new StringBuilder(64);
                GetClassNameW(hWnd, cls, 64);
                if (cls.ToString().Equals("SDL_app", StringComparison.Ordinal))
                {
                    found = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static JObject InspectCurrentWindowState()
        {
            var res = new JObject();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return res;

            try
            {
                IntPtr sdlHwnd = FindCurrentProcessSdlWindow();
                IntPtr conHwnd = GetConsoleWindow();
                bool sdlVisibleFlag = sdlHwnd != IntPtr.Zero && IsWindowVisible(sdlHwnd);
                bool onScreenCoords = false;
                string? boundsStr = null;

                if (sdlHwnd != IntPtr.Zero && GetWindowRect(sdlHwnd, out var r))
                {
                    int w = r.Right - r.Left;
                    int h = r.Bottom - r.Top;
                    boundsStr = $"{r.Left},{r.Top} ({w}x{h})";
                    onScreenCoords = r.Left > -10000 && r.Top > -10000 && w > 0 && h > 0;
                }

                string? desktopName = null;
                IntPtr hDesk = GetThreadDesktop(GetCurrentThreadId());
                if (hDesk != IntPtr.Zero)
                {
                    var sb = new StringBuilder(128);
                    if (GetUserObjectInformationW(hDesk, 2 /* UOI_NAME */, sb, sb.Capacity * 2, out _))
                        desktopName = sb.ToString();
                }

                bool onInteractiveDesktop = string.IsNullOrEmpty(desktopName) ||
                    string.Equals(desktopName, "Default", StringComparison.OrdinalIgnoreCase);

                GetDisplayModeAndVsyncSnapshot(out string winMode, out bool vsyncOn, out bool fixedStep, out bool winActive);
                string? clientSizeStr = null;
                GraphicsDevice? gd = Game1.graphics?.GraphicsDevice;
                if (gd != null)
                {
                    clientSizeStr = $"{gd.PresentationParameters.BackBufferWidth}x{gd.PresentationParameters.BackBufferHeight}";
                }
                else if (sdlHwnd != IntPtr.Zero && GetClientRect(sdlHwnd, out var cr) && cr.Right > cr.Left)
                {
                    clientSizeStr = $"{cr.Right - cr.Left}x{cr.Bottom - cr.Top}";
                }

                res["sdlHwnd"] = sdlHwnd != IntPtr.Zero ? $"0x{sdlHwnd.ToInt64():X}" : null;
                res["windowVisible"] = sdlVisibleFlag && onScreenCoords && onInteractiveDesktop;
                res["consoleVisible"] = conHwnd != IntPtr.Zero && IsWindowVisible(conHwnd) && onInteractiveDesktop;
                res["windowMode"] = winMode;
                res["windowMaximized"] = sdlHwnd != IntPtr.Zero && IsZoomed(sdlHwnd);
                res["vsyncEnabled"] = vsyncOn;
                res["isFixedTimeStep"] = fixedStep;
                res["isWindowActive"] = winActive;
                res["clientSize"] = clientSizeStr;
                res["screenBuffer"] = Game1.game1?.screen != null && !Game1.game1.screen.IsDisposed
                    ? $"{Game1.game1.screen.Width}x{Game1.game1.screen.Height}"
                    : null;
                res["windowBounds"] = boundsStr;
                res["desktopName"] = desktopName;
                res["onInteractiveDesktop"] = onInteractiveDesktop;
            }
            catch { }
            return res;
        }

        private static string EscapePsSingle(string s) => s.Replace("'", "''");

        private static string QuoteWinArg(string arg)
        {
            if (string.IsNullOrEmpty(arg))
                return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '\"' }) < 0)
                return arg;
            return "\"" + arg.Replace("\"", "\\\"") + "\"";
        }

        #endregion
    }
}
