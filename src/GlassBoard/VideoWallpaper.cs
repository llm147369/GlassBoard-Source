using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace GlassBoard;

// 自定义视频动态壁纸：
// HwndSource 原生 WS_CHILD 窗口（跨进程挂到桌面壁纸 WorkerW 层：图标之下、壁纸之上），
// RootVisual 内嵌 MediaElement 循环播放，与系统静态壁纸互不干扰。
// 说明：WPF 顶层窗口 SetParent 到跨进程 WorkerW 后会被 WPF 自动拉回顶层（GetParent 归零，
// 引发每 2 秒 reattach 死循环）；WinForms Form 宿主则因无 WinForms 消息泵导致 WMP 内核
// 卡在 Opening（MediaOpened 永不触发、白屏）。HwndSource 是 WPF 体系内唯一能原生创建
// WS_CHILD 的宿主：消息由 WPF Dispatcher 派送，MediaElement 正常播放、跨进程挂载稳定。
// 玻璃捕获（Dock/灵动岛）经 GlassCapture 直接打印本窗口拿视频帧，无需特殊适配。
public static class VideoWallpaper
{
	private static VideoWindow window;

	private static bool attached;
	private static VideoWindow pausedForGameMode; // 游戏模式暂停中的窗口（判重/幂等）

	private static double currentVolume = 100.0;

	private static bool currentMuted;

	private static System.Windows.Threading.DispatcherTimer watchdog;

	private static IntPtr fgHook;

	// 前台切换钩子回调需保持强引用，防止委托被 GC 回收后回调崩溃
	private static readonly Native.WinEventDelegate CoverFgProc = OnCoverForeground;

	// 前台变化去抖：关闭窗口的过渡态会连续触发前台变化，延迟 400ms 等前台稳定后再评估
	private static System.Windows.Threading.DispatcherTimer coverDebounce;
	private static int kickedCount;
	private static int wallScanCounter;
	private static Action<string> lastStatus;

	public static bool IsActive
	{
		get
		{
			try
			{
				return attached && window != null && !window.IsDisposed;
			}
			catch
			{
				return false;
			}
		}
	}

	public static string CurrentPath { get; private set; }

	// 启动/切换视频壁纸。status 回调（播放器线程经 Dispatcher 回 UI 线程）用于回报加载结果。
	public static void Start(string path, double volume, bool muted, Action<string> status = null)
	{
		Stop();
		lastStatus = status;
		if (string.IsNullOrEmpty(path) || !File.Exists(path))
		{
			return;
		}
				if (IsWallpaperEngineRunning())
		{
			// Wallpaper Engine 持续清理壁纸 WorkerW 内的外来窗口（每帧移出/销毁），
			// 同时运行会导致视频壁纸无法稳定显示——互斥并给出明确提示。
			// 判定以 WorkerW 里的壁纸窗口为准：仅后台服务/残留进程不会误报。
			Store.Trace("VIDEOWALL blocked by Wallpaper Engine");
			PostStatus(status, "检测到 Wallpaper Engine 的壁纸正在运行：两者会争夺壁纸层，请在 WPE 中停止壁纸（托盘图标退出）后再开启。");
			return;
		}
		// Win10/精简系统常见：未装 WebView2 运行时。提前探测并给出明确指引，
		// 避免只报"启动失败、查看日志"而日志里又找不到对应条目。
				// 只认独立 WebView2 Runtime 的注册表与文件。新版 loader 的 GetAvailableBrowserVersionString()
		// 会通过 channel search 把已安装的 Edge 浏览器借用为内核，无 Runtime 时不报错，用户收不到指引；
		// 此处直查注册表，保证无独立 Runtime（如 Win7 / 精简系统）时明确弹窗提示下载链接。
		string wv2pv = null;
		try { using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}")) wv2pv = k?.GetValue("pv") as string; } catch { }
		if (string.IsNullOrEmpty(wv2pv)) { try { using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}")) wv2pv = k?.GetValue("pv") as string; } catch { } }
		if (string.IsNullOrEmpty(wv2pv)) { try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}")) wv2pv = k?.GetValue("pv") as string; } catch { } }
		string wv2exe = null;
		if (!string.IsNullOrEmpty(wv2pv)) wv2exe = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "EdgeWebView", "Application", wv2pv, "msedgewebview2.exe");
		if (string.IsNullOrEmpty(wv2pv) || !System.IO.File.Exists(wv2exe))
		{
			Store.Trace("VIDEOWALL runtime missing: pv=" + (wv2pv ?? "<null>"));
			Store.LogError("VIDEOWALL runtime missing: pv=" + (wv2pv ?? "<null>"));
			PostStatus(status, "未检测到 WebView2 运行时（Win10 未安装时为常见原因），请到 https://developer.microsoft.com/microsoft-edge/webview2/ 下载安装后重启应用。");
			return;
		}
		try
		{
			if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
			{
				return;
			}
					// 超分辨率代理：缓存命中直接播代理；否则后台探测分辨率并按需转码（原片兜底播放）
		string playPath = path;
		string cachedProxy = ProxyPathFor(path);
		if (!string.IsNullOrEmpty(cachedProxy) && File.Exists(cachedProxy) && new FileInfo(cachedProxy).Length > 0)
		{
			playPath = cachedProxy;
			Store.Trace("VIDEOWALL using cached proxy: " + cachedProxy);
		}
		else
		{
			ThreadPool.QueueUserWorkItem(delegate
			{
				ProbeAndMaybeProxy(path);
			});
		}
		EnsureProxyPoll();
window = new VideoWindow();
			CurrentPath = path;
			currentVolume = Math.Max(0.0, Math.Min(100.0, volume));
			currentMuted = muted;
			window.Load(playPath, currentVolume, currentMuted, FindWallWorkerW(), status);
			// Load 内部失败会调用 Stop() 把 window 置空（异步 void 的同步段直接抛），
			// 此处必须复查，否则继续解引用 null 产生 NullReferenceException。
			if (window == null || window.IsDisposed || !window.IsHandleCreated)
			{
				return;
			}
			AttachToDesktop(window);
			attached = true;
			EnsureWatchdog();
			if (GameModeRules.Active)
			{
				PauseForGameMode(); // 游戏模式下启动（设置页开启/切片）：直接进暂停态
			}
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL start failed: " + ex.GetType().FullName + " " + ex.Message);
			Store.LogError("VIDEOWALL start failed: " + ex.GetType().FullName + " " + ex.Message);
			try
			{
				if (window != null)
				{
					window.Close();
				}
			}
			catch
			{
			}
			window = null;
			CurrentPath = null;
			PostStatus(status, "动态壁纸启动失败，详见配置目录 session.log 与 error.log。");
		}
	}

	public static void Stop()
	{
		attached = false;
		lastStatus = null;
		if (window != null)
		{
			try
			{
				// 退出前先把 WebView2 窗口从 explorer 的 WorkerW/Progman 摘离再销毁：
				// 跨进程父子销毁消息不再压给 explorer，explorer 忙碌时也不阻塞 UI 线程
				try
				{
					if (window.IsHandleCreated)
					{
						SetParent(window.Handle, IntPtr.Zero);
					}
				}
				catch
				{
				}
				window.Close();
			}
			catch
			{
			}
			window = null;
		}
		pausedForGameMode = null;
		CurrentPath = null;
	}

	// 游戏模式全静默：暂停视频壁纸（隐藏窗口停渲染 + v.pause() 停解码 + 预览帧/看门狗停）。
	public static void PauseForGameMode()
	{
		try
		{
			if (pausedForGameMode != null && !pausedForGameMode.IsDisposed && ReferenceEquals(pausedForGameMode, window))
			{
				return; // 已暂停（自动模式每 350ms 重入，幂等）
			}
			pausedForGameMode = window;
			if (window == null || window.IsDisposed)
			{
				return;
			}
						//  壁纸窗口：隐藏 WebView2 会触发 Chromium CalculateNativeWinOcclusion 停合成（黑屏）并给显卡驱动加压，改由 PausePlayback 停止渲染
			window.PausePlayback(); // 看门狗不停：遮挡计时与 30 秒释放由 EvaluateCover 接管
			Store.Trace("VIDEOWALL pause for game mode");
		}
		catch
		{
		}
	}

	public static void ResumeFromGameMode()
	{
		try
		{
			if (pausedForGameMode == null)
			{
				return;
			}
			VideoWindow w = pausedForGameMode;
			pausedForGameMode = null;
			if (w.IsDisposed || !ReferenceEquals(w, window))
			{
				return; // 暂停期间已换片/关闭：不恢复旧窗口
			}
						w.ResumePlayback();
			if (watchdog != null && attached)
			{
				watchdog.Start();
			}
			Store.Trace("VIDEOWALL resume from game mode");
		}
		catch
		{
		}
	}

	// 其他壁纸软件（Folia 等）接管壁纸层时主动让位：发状态消息后停止播放。
	private static void YieldToExternal(string message)
	{
		try
		{
			if (lastStatus != null)
			{
				Action<string> cb = lastStatus;
				PostStatus(cb, message);
			}
		}
		catch
		{
		}
		Stop();
	}

	public static void SetVolume(double volume, bool muted)
	{
		if (window != null)
		{
			window.SetVolume(Math.Max(0.0, Math.Min(100.0, volume)), muted);
		}
	}

	// 玻璃捕获用：返回视频壁纸窗口句柄（未激活时 IntPtr.Zero）
	internal static IntPtr CaptureHandle()
	{
		try
		{
			if (!attached || window == null || window.IsDisposed || !window.IsHandleCreated)
			{
				return IntPtr.Zero;
			}
			return window.Handle;
		}
		catch
		{
			return IntPtr.Zero;
		}
	}

	// 玻璃捕获用：视频窗口激活时取 WebView2 预览帧副本；无帧/过期返回 null，
	// 调用方回退独立 STA 线程的 PrintWindow。
	internal static Bitmap PreviewFrame(IntPtr hwnd)
	{
		try
		{
			if (!attached || window == null || hwnd == IntPtr.Zero || window.Handle != hwnd)
			{
				return null;
			}
			return window.TakePreviewSnapshot();
		}
		catch
		{
			return null;
		}
	}

	private static void PostStatus(Action<string> status, string msg)
	{
		if (status == null)
		{
			try
			{
				if (System.Windows.Application.Current != null)
				{
					// 无回调（托盘/右键/开机恢复等入口）：弹提示 + 一键跳转下载
					var r = System.Windows.MessageBox.Show(
						msg + "\n\n是否现在打开 WebView2 运行时下载页？",
						"视频壁纸",
						System.Windows.MessageBoxButton.YesNo,
						System.Windows.MessageBoxImage.Warning);
					if (r == System.Windows.MessageBoxResult.Yes)
					{
						try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true }); } catch { }
					}
				}
			}
			catch { }
			return;
		}
		try
		{
			if (System.Windows.Application.Current != null)
			{
				System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(delegate { status(msg); }));
			}
			else
			{
				status(msg);
			}
		}
		catch
		{
		}
	}

		// —— 遮挡感知：全屏/最大化/锁屏/电池时暂停解码，持续遮挡 30 秒释放 WebView2 ——
	internal static DateTime coveredSince = DateTime.MinValue;
	private static IntPtr lastCovFg;
	private static bool lastCovResult;
	private static bool covLogInit;

	internal static bool SessionLocked;

	private struct MONITORINFO
	{
		public int Size;

		public RECT Monitor;

		public RECT Work;

		public uint Flags;
	}

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern bool IsZoomed(IntPtr window);

	[DllImport("user32.dll")]
	private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

	[DllImport("wtsapi32.dll")]
	internal static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

	[DllImport("wtsapi32.dll")]
	internal static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

	// 综合遮挡判定：游戏模式 / 锁屏 / 电池供电 / 前台窗口盖满其显示器工作区（全屏或最大化）
	public static bool CoveredNow
	{
		get
		{
			try
			{
				if (GameModeRules.Active || SessionLocked)
				{
					return true;
				}
				if (System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Offline)
				{
					return true;
				}
				return CoveredByForeground();
			}
			catch
			{
				return false;
			}
		}
	}

	private static bool CoveredByForeground()
	{
		try
		{
			IntPtr fg = GetForegroundWindow();
			if (fg == IntPtr.Zero)
			{
				return false;
			}
			if (window != null && window.IsHandleCreated && fg == window.Handle)
			{
				return false;
			}
			var cn = new System.Text.StringBuilder(256);
			GetClassName(fg, cn, 256);
			string cls = cn.ToString();
			if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
			{
				return false;
			}
			// 有效性豁免：关闭过渡中的窗口（正在销毁或已不可见）判断 IsWindow/IsWindowVisible，
			// 任一为 false 就不算覆盖，杜绝对关闭过渡态/幽灵窗口的假阳性暂停
			if (!IsWindow(fg) || !IsWindowVisible(fg))
			{
				return false;
			}
			// 透明穿透窗口不算覆盖：如歌词悬浮层（WS_EX_TRANSPARENT），用户看不到它，
			// 前台落在它身上不代表有东西遮住壁纸，不应暂停
			if ((GetWindowLong(fg, -20) & 0x20) != 0)
			{
				return false;
			}
			// 最大化窗口不算覆盖：任务栏自动隐藏时最大化会盖满整个显示器，
			// 用 WS_MAXIMIZE 与真正全屏（独占/无边框）区分，符合「最大化不暂停」预期
			if (IsZoomed(fg))
			{
				return false;
			}
			RECT r;
			if (!GetWindowRect(fg, out r))
			{
				return false;
			}
			MONITORINFO mi = new MONITORINFO
			{
				Size = Marshal.SizeOf(typeof(MONITORINFO))
			};
			IntPtr mon = MonitorFromWindow(fg, 2u);
			if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi))
			{
				return false;
			}
			// 覆盖判定以整个显示器为准：最大化窗口只盖住工作区（不含任务栏），
			// 只有真正全屏（独占/无边框，盖满整个显示器）才暂停壁纸。
		bool result = r.Left <= mi.Monitor.Left && r.Top <= mi.Monitor.Top && r.Right >= mi.Monitor.Right && r.Bottom >= mi.Monitor.Bottom;
		// 定位日志：仅当前台句柄或判定结果变化时输出一次（否则 2 秒轮询会刷屏）
		if (!covLogInit || fg != lastCovFg || result != lastCovResult)
		{
			covLogInit = true;
			lastCovFg = fg;
			lastCovResult = result;
			Store.Trace("VIDEOWALL coverdec fg=0x" + fg.ToInt64().ToString("X") + " cls=" + cls + " rect=(" + r.Left + "," + r.Top + ")-(" + r.Right + "," + r.Bottom + ") mon=(" + mi.Monitor.Left + "," + mi.Monitor.Top + ")-(" + mi.Monitor.Right + "," + mi.Monitor.Bottom + ") -> " + result);
		}
		return result;
		}
		catch
		{
			return false;
		}
	}

	// 每 2 秒看门狗驱动 + 锁屏事件即时驱动：被盖暂停 → 30 秒释放 → 恢复重建续播
	internal static void EvaluateCover()
	{
		try
		{
			if (window == null || window.IsDisposed || Program.Exiting)
			{
				return;
			}
			bool covered = CoveredNow;
			if (covered)
			{
				if (coveredSince == DateTime.MinValue)
				{
					coveredSince = DateTime.UtcNow;
					bool whyGame = false;
					bool whyLock = false;
					bool whyBattery = false;
					try
					{
						whyGame = GameModeRules.Active;
						whyLock = SessionLocked;
						whyBattery = System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Offline;
					}
					catch
					{
					}
					Store.Trace("VIDEOWALL covered: pause playback why: game=" + whyGame + " lock=" + whyLock + " battery=" + whyBattery + " fgcover=" + CoveredByForeground() + " fg=0x" + GetForegroundWindow().ToInt64().ToString("X"));
				}
				if (!window.WebReleased)
				{
					window.PausePlayback();
					if (DateTime.UtcNow - coveredSince >= TimeSpan.FromSeconds(30.0))
					{
						Store.Trace("VIDEOWALL covered 30s: release webview2");
						window.ReleaseForCover();
					}
				}
			}
			else
			{
				if (coveredSince != DateTime.MinValue || window.WebReleased)
				{
					coveredSince = DateTime.MinValue;
					if (window.WebReleased)
					{
						Store.Trace("VIDEOWALL uncovered: rebuild webview2 fg=0x" + GetForegroundWindow().ToInt64().ToString("X"));
						window.RebuildFromCover();
					}
					else
					{
						Store.Trace("VIDEOWALL uncovered: resume playback fg=0x" + GetForegroundWindow().ToInt64().ToString("X"));
						window.ResumePlayback();
					}
				}
			}
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL cover eval error: " + ex.GetType().Name + " " + ex.Message);
		}
	}

	// 前台窗口变化即时触发覆盖评估：关闭/最小化全屏应用后不用等 2 秒轮询
	private static void OnCoverForeground(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
	{
		try
		{
			if (evt == 3u && idObject == 0)
			{
				// 去抖：停止后重启，400ms 内没有新的前台变化才真正评估一次
				if (coverDebounce == null)
				{
					coverDebounce = new System.Windows.Threading.DispatcherTimer
					{
						Interval = TimeSpan.FromMilliseconds(400.0)
					};
					coverDebounce.Tick += delegate
					{
						try
						{
							coverDebounce.Stop();
							EvaluateCover();
						}
						catch
						{
						}
					};
				}
				coverDebounce.Stop();
				coverDebounce.Start();
			}
		}
		catch
		{
		}
	}

	// —— 超分辨率代理：>屏幕分辨率的视频用 FFmpeg 转屏幕尺寸 H.264，播代理不播原片 ——
	private static string cachedFfmpeg;

	private static int ffmpegMissing; // 0 未探测 1 可用 -1 不可用

	private static System.Diagnostics.Process proxyProc;

	private static string proxyOutPath;

	private static string pendingSwitchProxy;

	private static Timer proxyPoll;

	private static string FindFfmpeg()
	{
		if (ffmpegMissing != 0)
		{
			return ffmpegMissing > 0 ? cachedFfmpeg : null;
		}
		string local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
		string[] cands = {
			System.IO.Path.Combine(local, "Programs", "ffmpeg", "ffmpeg.exe"),
			System.IO.Path.Combine(local, "Microsoft", "WindowsApps", "ffmpeg.exe"),
			System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"),
		};
		foreach (string c in cands)
		{
			if (File.Exists(c))
			{
				cachedFfmpeg = c;
				ffmpegMissing = 1;
				return c;
			}
		}
		ffmpegMissing = -1;
		return null;
	}

	private static string ProxyKey(string path)
	{
		try
		{
			FileInfo fi = new FileInfo(path);
			int sw = GetSystemMetrics(0);
			int sh = GetSystemMetrics(1);
			string raw = path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + sw + "x" + sh;
			using (System.Security.Cryptography.SHA1 sha = System.Security.Cryptography.SHA1.Create())
			{
				byte[] b = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(raw));
				return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
			}
		}
		catch
		{
			return null;
		}
	}

	private static string ProxyPathFor(string path)
	{
		string key = ProxyKey(path);
		return key == null ? null : System.IO.Path.Combine(Store.Folder, "VideoProxy", key + ".mp4");
	}

	// 后台探测分辨率并转码；转码期间窗口继续播原片，就绪后由轮询无缝切换
	private static void ProbeAndMaybeProxy(string path)
	{
		try
		{
			string ff = FindFfmpeg();
			if (ff == null)
			{
				Store.Trace("VIDEOWALL proxy skip: ffmpeg not found");
				return;
			}
			if (proxyProc != null)
			{
				try
				{
					if (!proxyProc.HasExited)
					{
						return; // 已有转码在跑，跳过
					}
				}
				catch
				{
				}
				proxyProc = null;
			}
			int sw = GetSystemMetrics(0);
			int sh = GetSystemMetrics(1);
			var psi = new System.Diagnostics.ProcessStartInfo
			{
				FileName = ff,
				Arguments = "-hide_banner -i \"" + path + "\"",
				UseShellExecute = false,
				RedirectStandardError = true,
				RedirectStandardOutput = true,
				CreateNoWindow = true,
			};
			string err;
			using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
			{
				err = p.StandardError.ReadToEnd();
				p.WaitForExit();
			}
			var m = System.Text.RegularExpressions.Regex.Match(err, @"Video:[^\r\n]*?(\d{3,5})x(\d{3,5})");
			if (!m.Success)
			{
				Store.Trace("VIDEOWALL proxy skip: resolution unknown");
				return;
			}
			int w = int.Parse(m.Groups[1].Value);
			int h = int.Parse(m.Groups[2].Value);
			if (w <= sw && h <= sh)
			{
				Store.Trace("VIDEOWALL proxy skip: " + w + "x" + h + " within screen");
				return;
			}
			double scale = Math.Min((double)sw / w, (double)sh / h);
			int tw = Math.Max(2, (int)(w * scale) / 2 * 2);
			int th = Math.Max(2, (int)(h * scale) / 2 * 2);
			string outp = ProxyPathFor(path);
			if (outp == null)
			{
				return;
			}
			if (File.Exists(outp) && new FileInfo(outp).Length > 0)
			{
				Store.Trace("VIDEOWALL proxy cached: " + outp);
				TrySwitchProxy(outp);
				return;
			}
			System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outp));
			proxyOutPath = outp;
			string args = "-y -hide_banner -loglevel error -i \"" + path + "\" -vf scale=" + tw + ":" + th + " -c:v libx264 -preset veryfast -crf 23 -an -movflags +faststart \"" + outp + "\"";
			proxyProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
			{
				FileName = ff,
				Arguments = args,
				UseShellExecute = false,
				CreateNoWindow = true,
			});
			Store.Trace("VIDEOWALL proxy transcoding " + w + "x" + h + " -> " + tw + "x" + th);
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL proxy error: " + ex.GetType().Name + " " + ex.Message);
		}
	}

	private static void TrySwitchProxy(string proxy)
	{
		try
		{
			if (window == null || window.IsDisposed)
			{
				return;
			}
			if (!window.WebReady || window.WebReleased)
			{
				pendingSwitchProxy = proxy;
				Store.Trace("VIDEOWALL proxy switch queued");
				return;
			}
			if (System.Windows.Application.Current != null)
			{
				System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(delegate
				{
					if (window != null && !window.IsDisposed && !window.WebReleased)
					{
						window.SwitchToProxy(proxy);
					}
				}));
			}
			else
			{
				window.SwitchToProxy(proxy);
			}
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL proxy switch dispatch error: " + ex.GetType().Name);
		}
	}

	internal static void FlushPendingProxy()
	{
		try
		{
			if (string.IsNullOrEmpty(pendingSwitchProxy))
			{
				return;
			}
			string orig = CurrentPath;
			if (!string.IsNullOrEmpty(orig))
			{
				string expect = ProxyPathFor(orig);
				if (!string.Equals(expect, pendingSwitchProxy, StringComparison.OrdinalIgnoreCase))
				{
					pendingSwitchProxy = null;
					return;
				}
			}
			string p = pendingSwitchProxy;
			pendingSwitchProxy = null;
			TrySwitchProxy(p);
		}
		catch
		{
		}
	}

	private static void EnsureProxyPoll()
	{
		if (proxyPoll != null)
		{
			return;
		}
		proxyPoll = new Timer(delegate
		{
			try
			{
				if (proxyProc == null)
				{
					return;
				}
				if (!proxyProc.HasExited)
				{
					return;
				}
				proxyProc.Dispose();
				proxyProc = null;
				string outp = proxyOutPath;
				proxyOutPath = null;
				bool ok = !string.IsNullOrEmpty(outp) && File.Exists(outp) && new FileInfo(outp).Length > 0;
				Store.Trace("VIDEOWALL proxy done ok=" + ok + " " + outp);
				if (ok)
				{
					TrySwitchProxy(outp);
				}
			}
			catch (Exception ex)
			{
				Store.Trace("VIDEOWALL proxy poll error: " + ex.GetType().Name);
			}
		}, null, TimeSpan.FromSeconds(2.0), TimeSpan.FromSeconds(2.0));
	}
private static bool IsWallpaperEngineRunning()
	{
		// 只有 WPE 的壁纸窗口真正挂在 WorkerW 里才算"接管壁纸层"。
		// wallpaperservice64/32 是常驻服务（开机自启、退出 WPE 后仍在），
		// wallpaper64.exe 退出后也可能残留——进程存在不等于壁纸被接管，按窗口证据判定。
		try
		{
			IntPtr wall = FindWallWorkerW();
			if (wall == IntPtr.Zero)
			{
				return false;
			}
			bool found = false;
			System.Text.StringBuilder clsBuf = new System.Text.StringBuilder(128);
			EnumChildWindows(wall, delegate (IntPtr h, IntPtr lp)
			{
				clsBuf.Clear();
				if (GetClassName(h, clsBuf, 128) > 0)
				{
					string cls = clsBuf.ToString();
					if (cls.IndexOf("WPEDesktop", StringComparison.OrdinalIgnoreCase) >= 0
						|| cls.IndexOf("WallpaperEngine", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						found = true;
						return false;
					}
				}
				return true;
			}, IntPtr.Zero);
			return found;
		}
		catch
		{
		}
		return false;
	}

	// 保活看护：Wallpaper Engine 等动态壁纸软件启动/重启时会清理 WorkerW 内的外来窗口
	// （SetParent 移出或直接销毁）。每 2 秒校验窗口句柄与挂载层级：被移出则重挂并置顶，
	// 被销毁则按原路径/音量/静音重建；Wallpaper Engine 启动后主动让位（互斥）。
	private static DateTime probeDue = DateTime.MinValue;

	private static void EnsureWatchdog()
	{
		if (watchdog != null)
		{
			return;
		}
		watchdog = new System.Windows.Threading.DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(2.0)
		};
		if (fgHook == IntPtr.Zero)
		{
			try
			{
				// EVENT_SYSTEM_FOREGROUND=3，WINEVENT_OUTOFCONTEXT=0：回调投递到本 UI 线程
				fgHook = Native.SetWinEventHook(3u, 3u, IntPtr.Zero, CoverFgProc, 0u, 0u, 0u);
			}
			catch
			{
			}
		}
		watchdog.Tick += delegate
		{
			try
			{
				if (window == null || Program.Exiting)
				{
					return;
				}
				EvaluateCover();
				if (GameModeRules.Active)
				{
					return;
				}
				if (IsWallpaperEngineRunning())
				{
					Store.Trace("VIDEOWALL yield to Wallpaper Engine");
					YieldToExternal("检测到 Wallpaper Engine 正在运行，动态壁纸已暂停。");
					Stop();
					return;
				}
				IntPtr hwnd = window.IsHandleCreated ? window.Handle : IntPtr.Zero;
				if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
				{
					// 窗口被外部销毁（其他壁纸软件接管壁纸层时常见）：连续多次则主动让位
					kickedCount++;
					if (kickedCount >= 3)
					{
						kickedCount = 0;
						Store.Trace("VIDEOWALL yield to external wallpaper host");
						YieldToExternal("检测到其他壁纸软件接管了壁纸层，动态壁纸已暂停。");
						Stop();
						return;
					}
					string path = CurrentPath;
					double vol = currentVolume;
					bool muted = currentMuted;
					Stop();
					if (!string.IsNullOrEmpty(path) && File.Exists(path))
					{
						Store.Trace("VIDEOWALL watchdog rebuild");
						Start(path, vol, muted);
					}
					return;
				}
				if (probeDue != DateTime.MinValue && DateTime.UtcNow > probeDue)
				{
					// 挂载 3 秒后的延迟探针：此时 WebView2 子窗口已就绪，能看出最终渲染层级
					probeDue = DateTime.MinValue;
					ProbePoint("late", hwnd);
				}
				IntPtr anchor = FindWallWorkerW();
				if (anchor == IntPtr.Zero)
				{
					return;
				}
				if (GetParent(hwnd) != anchor)
				{
					kickedCount++;
					Store.Trace("VIDEOWALL watchdog reattach");
					AttachToWorkerW(hwnd);
				}
				else
				{
					if (kickedCount > 0)
					{
						kickedCount--;
					}
					if (!IsWindowVisible(hwnd))
					{
						ShowWindow(hwnd, 8);
					}
				}
			}
			catch (Exception ex)
			{
				Store.Trace("VIDEOWALL watchdog error: " + ex.GetType().Name);
				// 句柄访问异常通常意味着窗口已被外部销毁：按原配置重建
				try
				{
					if (window != null)
					{
						string path = CurrentPath;
						double vol = currentVolume;
						bool muted = currentMuted;
						Stop();
						if (!string.IsNullOrEmpty(path) && File.Exists(path))
						{
							Start(path, vol, muted);
						}
					}
				}
				catch
				{
				}
			}
		};
		watchdog.Start();
	}

	private static bool HasDefViewDeep(IntPtr h)
	{
		// EnumChildWindows 会枚举全部后代（不止直接子窗口），跨容器也能找到 DefView
		bool found = false;
		EnumChildWindows(h, delegate (IntPtr c, IntPtr lp)
		{
			if (found)
			{
				return false;
			}
			var cn = new System.Text.StringBuilder(64);
			GetClassName(c, cn, 64);
			if (cn.ToString() == "SHELLDLL_DefView")
			{
				found = true;
				return false;
			}
			return true;
		}, IntPtr.Zero);
		return found;
	}

	// 桌面窗口树扫描（诊断用）：pc[]=Progman 子窗口（自顶向下 z 序），tw[]=相关顶层窗口；
	// v=可见 h=隐藏 dv=含 DefView 直接子窗口 dvD=深度含 DefView。
	private static void WallScan(System.Text.StringBuilder sb)
	{
		IntPtr progman = FindWindow("Progman", null);
		sb.Append("pm=" + progman);
		if (progman != IntPtr.Zero)
		{
			int i = 0;
			EnumChildWindows(progman, delegate (IntPtr h, IntPtr lp)
			{
				var cn = new System.Text.StringBuilder(64);
				GetClassName(h, cn, 64);
				string cls = cn.ToString();
				sb.Append(" pc[" + i + "]=" + h + ":" + cls + (IsWindowVisible(h) ? ":v" : ":h")
					+ (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero ? ":dv" : "")
					+ (HasDefViewDeep(h) ? ":dvD" : ""));
				i++;
				return true;
			}, IntPtr.Zero);
		}
		int j = 0;
		EnumWindows(delegate (IntPtr h, IntPtr lp)
		{
			var cn = new System.Text.StringBuilder(64);
			GetClassName(h, cn, 64);
			string cls = cn.ToString();
			if (cls == "WorkerW" || cls == "Progman" || cls.IndexOf("DefView", System.StringComparison.OrdinalIgnoreCase) >= 0)
			{
				sb.Append(" tw[" + j + "]=" + h + ":" + cls + (IsWindowVisible(h) ? ":v" : ":h")
					+ (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero ? ":dv" : "")
					+ (cls == "WorkerW" && HasDefViewDeep(h) ? ":dvD" : ""));
			}
			j++;
			return true;
		}, IntPtr.Zero);
	}

	private static IntPtr FindWallWorkerW()
	{
		var sb = new System.Text.StringBuilder();
		WallScan(sb);
		wallScanCounter++;
		if ((wallScanCounter % 15) == 0)
		{
			Store.Trace("VIDEOWALL wallscan " + sb);
		}
		IntPtr progman = FindWindow("Progman", null);
		// FIX: prefer a WorkerW WITHOUT DefView (the 0x052C-generated layer sits below the icon
		// layer and above the wallpaper paint): video is visible through the icon layer while
		// desktop right-click still lands on SHELLDLL_DefView. A WorkerW WITH DefView is only a
		// fallback (video goes under DefView -> hidden, but right-click keeps working).
		if (progman != IntPtr.Zero)
		{
			IntPtr clean = IntPtr.Zero;
			IntPtr dirty = IntPtr.Zero;
			EnumChildWindows(progman, delegate (IntPtr h, IntPtr lp)
			{
				var cn = new System.Text.StringBuilder(64);
				GetClassName(h, cn, 64);
				if (cn.ToString() != "WorkerW")
				{
					return true;
				}
				if (HasDefViewDeep(h))
				{
					if (dirty == IntPtr.Zero)
					{
						dirty = h;
					}
				}
				else if (clean == IntPtr.Zero)
				{
					clean = h;
				}
				return true;
			}, IntPtr.Zero);
			if (clean == IntPtr.Zero)
			{
				// no clean layer yet: ask explorer to create the standard wallpaper worker
				SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out IntPtr _);
				EnumChildWindows(progman, delegate (IntPtr h, IntPtr lp)
				{
					var cn = new System.Text.StringBuilder(64);
					GetClassName(h, cn, 64);
					if (cn.ToString() == "WorkerW" && !HasDefViewDeep(h))
					{
						clean = h;
						return false;
					}
					return true;
				}, IntPtr.Zero);
			}
			if (clean != IntPtr.Zero)
			{
				return clean;
			}
			if (dirty != IntPtr.Zero)
			{
				return dirty;
			}
		}
		// fallback for shells without Progman: prefer a visible WorkerW without DefView
		IntPtr withDef = IntPtr.Zero;
		IntPtr lastVis = IntPtr.Zero;
		IntPtr cleanTop = IntPtr.Zero;
		EnumWindows(delegate (IntPtr h, IntPtr lp)
		{
			var cn = new System.Text.StringBuilder(64);
			GetClassName(h, cn, 64);
			if (cn.ToString() != "WorkerW")
			{
				return true;
			}
			if (IsWindowVisible(h))
			{
				lastVis = h;
				if (!HasDefViewDeep(h) && cleanTop == IntPtr.Zero)
				{
					cleanTop = h;
				}
			}
			if (withDef == IntPtr.Zero && HasDefViewDeep(h))
			{
				withDef = h;
			}
			return true;
		}, IntPtr.Zero);
		return cleanTop != IntPtr.Zero ? cleanTop : (withDef != IntPtr.Zero ? withDef : lastVis);
	}

	// 命中探针（诊断用）：对屏幕若干点做 WindowFromPoint，看最上面的窗口是谁。
	// M=点中命中的是我们自己的视频窗口（或其子窗口），X=被别的窗口盖住。
	private static void ProbePoint(string tag, IntPtr videoHwnd)
	{
		try
		{
			int cx = GetSystemMetrics(0);
			int cy = GetSystemMetrics(1);
			var sb = new System.Text.StringBuilder();
			int[,] pts = { { cx / 2, cy / 2 }, { 100, 100 }, { cx / 2, cy / 2 - 200 } };
			for (int i = 0; i < pts.GetLength(0); i++)
			{
				POINT pt;
				pt.X = pts[i, 0];
				pt.Y = pts[i, 1];
				IntPtr at = WindowFromPoint(pt);
				if (at == IntPtr.Zero)
				{
					if (sb.Length > 0)
					{
						sb.Append(" | ");
					}
					sb.Append("(" + pt.X + "," + pt.Y + ")=0");
					continue;
				}
				var cn = new System.Text.StringBuilder(64);
				GetClassName(at, cn, 64);
				uint pid = 0;
				GetWindowThreadProcessId(at, out pid);
				string pn = "?";
				try
				{
					pn = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
				}
				catch
				{
				}
				bool mine = false;
				IntPtr walk = at;
				int depth = 0;
				while (walk != IntPtr.Zero && depth < 12)
				{
					if (walk == videoHwnd)
					{
						mine = true;
						break;
					}
					walk = GetParent(walk);
					depth++;
				}
				if (sb.Length > 0)
				{
					sb.Append(" | ");
				}
				sb.Append("(" + pt.X + "," + pt.Y + ")=" + at + ":" + cn + ":pid" + pid + ":" + pn + (mine ? ":M" : ":X"));
			}
			Store.Trace("VIDEOWALL probe " + tag + " " + sb);
		}
		catch
		{
		}
	}

	// 找 wall 下「含 DefView 的那个直接子窗口」。SetWindowPos 要求 hwndInsertAfter 与
	// hwnd 同父：DefView 若在更深层级，沿 GetParent 回溯到 wall 的直接子窗口。
	private static IntPtr FindDefViewSibling(IntPtr wall)
	{
		IntPtr after = FindWindowEx(wall, IntPtr.Zero, "SHELLDLL_DefView", null);
		if (after != IntPtr.Zero)
		{
			return after;
		}
		IntPtr dv = IntPtr.Zero;
		EnumChildWindows(wall, delegate (IntPtr h, IntPtr lp)
		{
			if (dv != IntPtr.Zero)
			{
				return false;
			}
			var cn = new System.Text.StringBuilder(64);
			GetClassName(h, cn, 64);
			if (cn.ToString() == "SHELLDLL_DefView")
			{
				dv = h;
				return false;
			}
			return true;
		}, IntPtr.Zero);
		while (dv != IntPtr.Zero && GetParent(dv) != wall)
		{
			dv = GetParent(dv);
		}
		return dv;
	}

	// 挂载到壁纸 WorkerW 层（图标之下、壁纸之上）：
	// 关键：WS_POPUP 样式的窗口被 SetParent 到 WorkerW 后，Win10/11 桌面窗口树会
	// 在数百毫秒内把它拉回顶层（GetParent 归零），导致每 2 秒 reattach 死循环。
	// 必须同时把样式转为 WS_CHILD（去掉 WS_POPUP）才能稳定挂载。
	private static void AttachToWorkerW(IntPtr hwnd)
	{
		if (hwnd == IntPtr.Zero)
		{
			return;
		}
		ProbePoint("pre", hwnd);
		IntPtr wall = FindWallWorkerW();
		bool bottom = false;
		if (wall == IntPtr.Zero)
		{
			// Win10 精简/自定义 shell 可能没有 WorkerW（或 0x052C 创建失败）。
			// 兜底挂到 Progman 本身并排到 DefView（图标层）之下：视频在壁纸上、
			// 图标之下，效果等效；不可再创建 WS_CHILD 顶层窗口（CreateWindowEx 会
			// 直接失败报「无法创建最上层子窗口」）。
			wall = FindWindow("Progman", null);
			bottom = true;
		}
		if (wall == IntPtr.Zero)
		{
			return;
		}
		SetParent(hwnd, wall);
		SetWindowLong(hwnd, -16, (GetWindowLong(hwnd, -16) & 0x7FFFFFFF) | 0x40000000); // 去 WS_POPUP 加 WS_CHILD
		ShowWindow(hwnd, 8);
		// z 序排位：wall 若含图标层（DefView，直接或深层），把视频排到其直接子窗口
		// 之后=图标之下、壁纸绘制之上——既盖过壁纸层内其它窗口，又不遮图标。
		IntPtr after = FindDefViewSibling(wall);
		uint zflags = 0x0004u; // SWP_NOZORDER：不动 z 序（SetParent 已置顶）
		if (after != IntPtr.Zero || bottom)
		{
			if (after == IntPtr.Zero)
			{
				after = (IntPtr)1; // HWND_BOTTOM
			}
			zflags = 0u; // 真正执行 z 序调整（排在 DefView 直接子窗口之后）
		}
		SetWindowPos(hwnd, after, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | zflags);
		int cloaked = -1;
		try
		{
			DwmGetWindowAttribute(hwnd, 14, out cloaked, 4); // DWMWA_CLOAKED
		}
		catch
		{
		}
		Store.Trace("VIDEOWALL placed parent=" + GetParent(hwnd) + " after=" + after + " zflags=" + zflags + " cloaked=" + cloaked);
		ProbePoint("post", hwnd);
		probeDue = DateTime.UtcNow.AddSeconds(3.0);
	}

	private static void AttachToDesktop(VideoWindow w)
	{
		IntPtr hwnd = w.Handle;
		if (hwnd == IntPtr.Zero)
		{
			return;
		}
		AttachToWorkerW(hwnd);
		RECT r;
		GetWindowRect(hwnd, out r);
		Store.Trace("VIDEOWALL attach hwnd=" + hwnd + " parent=" + GetParent(hwnd) + " vis=" + IsWindowVisible(hwnd) +
			" rect=(" + r.Left + "," + r.Top + ")-(" + r.Right + "," + r.Bottom + ") style=0x" + GetWindowLong(hwnd, -16).ToString("X8"));
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct RECT
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct POINT
	{
		public int X;

		public int Y;
	}

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(IntPtr h, out RECT r);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	internal static extern IntPtr FindWindow(string cls, string title);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);

	[DllImport("user32.dll")]
	internal static extern IntPtr SetParent(IntPtr child, IntPtr parent);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool MoveWindow(IntPtr hWnd, int x, int y, int cx, int cy, bool repaint);

	[DllImport("user32.dll")]
	internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

	[DllImport("user32.dll")]
	private static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

	[DllImport("user32.dll")]
	private static extern bool IsWindow(IntPtr h);

	[DllImport("user32.dll")]
	private static extern IntPtr GetParent(IntPtr h);

	[DllImport("user32.dll")]
	private static extern bool ShowWindow(IntPtr h, int cmd);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr h);

	[DllImport("user32.dll")]
	private static extern int GetWindowLong(IntPtr h, int index);

	[DllImport("user32.dll")]
	private static extern int SetWindowLong(IntPtr h, int index, int value);

	[DllImport("user32.dll")]
	private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr lp);

	[DllImport("user32.dll")]
	private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lp);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr h, System.Text.StringBuilder sb, int max);

	[DllImport("user32.dll")]
	internal static extern int GetSystemMetrics(int nIndex);

	[DllImport("user32.dll")]
	private static extern IntPtr WindowFromPoint(POINT pt);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

	[DllImport("dwmapi.dll")]
	private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);

	private delegate bool EnumChildProc(IntPtr h, IntPtr lp);

	private delegate bool EnumWindowsProc(IntPtr h, IntPtr lp);

	// 点击壁纸层窗口时，WM_MOUSEACTIVATE 会被 WorkerW 转发到被点击的最深子窗口
	// （Chrome_RenderWidgetHostHWND 等，跨进程、不经我们的 HwndSource hook），这些窗口
	// 默认返回 MA_ACTIVATE → WorkerW 被激活 → 系统为壁纸链 SetFocus 失败 → 默认提示音。
	// 给链上所有 Chromium/宿主窗口补 WS_EX_NOACTIVATE：激活在源头被拒绝，无焦点转移无声音。
	internal static void SilenceChromiumChain(IntPtr root)
	{
		try
		{
			WalkSilence(root, 0);
		}
		catch
		{
		}
	}

	private static void WalkSilence(IntPtr parent, int depth)
	{
		if (depth > 8)
		{
			return;
		}
		EnumChildWindows(parent, delegate (IntPtr h, IntPtr lp)
		{
			var cn = new System.Text.StringBuilder(64);
			GetClassName(h, cn, 64);
			string c = cn.ToString();
			if (c.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) || c.StartsWith("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal) || c.StartsWith("WindowsForms10", StringComparison.Ordinal) || c.StartsWith("Intermediate D3D", StringComparison.Ordinal))
			{
				int ex = GetWindowLong(h, -20);
				if ((ex & 0x08000000) == 0)
				{
					SetWindowLong(h, -20, ex | 0x08000000);
				}
			}
			WalkSilence(h, depth + 1);
			return true;
		}, IntPtr.Zero);
	}
}

// 视频壁纸窗口：WinForms 无边框全屏、不抢焦点、不占任务栏，
// ElementHost 内嵌 MediaElement（UniformToFill）循环播放。
// 视频壁纸窗口：HwndSource 原生子窗口（WS_CHILD 直接创建，跨进程 WorkerW 稳定挂载），
// RootVisual 内嵌 MediaElement（UniformToFill）循环播放。
// 说明：WPF 顶层 Window 与 WinForms Form 挂载 WorkerW 均有缺陷（WPF 拉回顶层 /
// WinForms 无消息泵导致 WMP 内核卡 Opening），HwndSource 是 WPF 体系内唯一
// 能原生创建 WS_CHILD 的宿主——消息由 WPF Dispatcher 派送，MediaElement 正常播放。
// 视频壁纸窗口：HwndSource 原生子窗口（WS_CHILD 直接创建，跨进程 WorkerW 稳定挂载）。
// 播放内核用 WebView2（Chromium 硬解）而非 MediaElement——本机 WPF MediaElement 全链路
// 卡 Opening（连 WAV 都不触发 MediaOpened，普通窗口/PS/net10 环境均复现，系统级故障），
// WMP COM 内核却正常；WebView2 走独立渲染进程，绕开 WPF 媒体管线。
public class VideoWindow
{
	private HwndSource source;

	private Microsoft.Web.WebView2.WinForms.WebView2 web;

	private Action<string> status;

	private bool stopped;

	private double volume = 1.0;

	private bool muted;

	// CapturePreviewAsync 预览帧缓存：后台每 400ms 从 WebView2 合成器抓一帧 JPEG，
	// 供 GlassCapture 玻璃捕获用（PrintWindow 对 Chromium 窗口走 WM_PRINT 同步
	// 软渲染，会把 UI 线程卡住数秒）。窗口自产自销，Close 时清空。
	private static readonly object previewLock = new object();

	private static Bitmap cachedPreview;

	private static long cachedPreviewTick;

	private static int previewBusy;

	private Timer previewTimer;

	private Microsoft.Web.WebView2.Core.CoreWebView2 core;
	private bool webReleased; // 长时间遮挡后 WebView2 已释放（窗口+静态帧保留）
	private bool rebuildBusy; // 遮挡恢复重建中（单飞）
	private DateTime lastRebuildTry = DateTime.MinValue; // 重建失败限频
	private double coverPosition; // 释放时记录的播放位置（续播）
	private Bitmap coverFrame; // 释放前的最后一帧（静态底）
	private System.Windows.Forms.PictureBox coverBox; // 静态帧宿主
	private string loadedPath; // 当前实际加载的视频（原片或代理）
	private string loadedDir; // 当前视频目录（虚拟主机映射）
	private string loadedFile; // 当前视频文件名
	private int winW; // 窗口物理宽
	private int winH; // 窗口物理高
	private Microsoft.Web.WebView2.Core.CoreWebView2Environment savedEnv; // 重建复用环境
	public bool IsDisposed
	{
		get
		{
			try
			{
				return source == null || source.IsDisposed;
			}
			catch
			{
				return true;
			}
		}
	}

	public bool IsHandleCreated
	{
		get
		{
			try
			{
				return source != null && source.Handle != IntPtr.Zero;
			}
			catch
			{
				return false;
			}
		}
	}

	public IntPtr Handle
	{
		get
		{
			try
			{
				if (source == null || source.IsDisposed)
				{
					return IntPtr.Zero;
				}
				return source.Handle;
			}
			catch
			{
				return IntPtr.Zero;
			}
		}
	}

	public async void Load(string path, double volumePct, bool mutedFlag, IntPtr wall, Action<string> status, double startPos = 0.0)
	{
		this.status = status;
		this.volume = Math.Max(0.0, Math.Min(1.0, volumePct / 100.0));
		this.muted = mutedFlag;
			loadedPath = path;
			loadedDir = System.IO.Path.GetDirectoryName(path);
			loadedFile = System.IO.Path.GetFileName(path);		try
		{
			// WM_MOUSEACTIVATE 由 WorkerW 逐层转发给被点击的子窗口；返回 MA_NOACTIVATE
			// 阻止整条链（含 WorkerW）激活——点击视频壁纸不抢焦点、无系统提示音。
			IntPtr MouseActivateHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
			{
				if (msg == 0x0021)
				{
					handled = true;
					return (IntPtr)3;
				}
				if (msg == 0x02B1)
				{
					int ev = wParam.ToInt32();
					if (ev == 0x7 || ev == 0x8)
					{
						VideoWallpaper.SessionLocked = ev == 0x7;
						try
						{
							System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(new Action(VideoWallpaper.EvaluateCover));
						}
						catch
						{
						}
					}
				}
				return IntPtr.Zero;
			}
			// 用 GetSystemMetrics 取虚拟屏物理像素（76/77/78/79），不要用 WPF SystemParameters.VirtualScreen*：
			// 后者返回 DIP，在 125%/150% 缩放下与 HwndSource/MoveWindow 期望的物理像素不一致，
			// 窗口会被缩到左上角且盖不满全屏。
			Rect vs = new Rect(VideoWallpaper.GetSystemMetrics(76), VideoWallpaper.GetSystemMetrics(77), VideoWallpaper.GetSystemMetrics(78), VideoWallpaper.GetSystemMetrics(79));
			winW = (int)vs.Width;
			winH = (int)vs.Height;			IntPtr parent = wall;
			if (parent == IntPtr.Zero)
			{
				// Win10 精简/自定义 shell 无 WorkerW：直接挂 Progman（AttachToWorkerW 会排到图标层之下）。
				parent = VideoWallpaper.FindWindow("Progman", null);
			}
			if (parent == IntPtr.Zero)
			{
				Store.Trace("VIDEOWALL no desktop host window");
				DispatcherSafe(status, "未找到桌面壁纸层（Progman/WorkerW 缺失），无法创建视频壁纸窗口。");
				VideoWallpaper.Stop();
				return;
			}
			HwndSourceParameters p = new HwndSourceParameters("GlassBoardVideoWallpaper")
			{
				PositionX = (int)vs.Left,
				PositionY = (int)vs.Top,
				Width = (int)vs.Width,
				Height = (int)vs.Height,
				ParentWindow = parent,
				WindowStyle = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000,
				// WS_EX_NOACTIVATE：点击壁纸层窗口时拦截 WM_MOUSEACTIVATE 冒泡，防止
				// WorkerW 被激活后 SetFocus 找不到焦点窗口而触发系统提示音。
				ExtendedWindowStyle = 0x08000000
			};
			source = new HwndSource(p);
			source.AddHook(MouseActivateHook);
			try
			{
				VideoWallpaper.WTSRegisterSessionNotification(source.Handle, 0);
			}
			catch
			{
			}
			// WebView2 控件不经过 WPF 视觉树（airspace 合成在 WS_CHILD WorkerW 链下会黑屏），
			// 直接 CreateControl 后把控件句柄挂到裸窗口句柄下，纯 Win32 父子链。
			web = new Microsoft.Web.WebView2.WinForms.WebView2
			{
				DefaultBackgroundColor = System.Drawing.Color.Black
			};
			web.CreateControl();
			VideoWallpaper.SetParent(web.Handle, source.Handle);
			VideoWallpaper.MoveWindow(web.Handle, 0, 0, (int)vs.Width, (int)vs.Height, true);
			web.Visible = true;

			// 挂 WorkerW 的窗口链处于桌面 z 序底层，Chromium 的遮挡检测会把渲染进程当后台
			// 处理暂停合成（黑屏）。禁用原生遮挡计算/后台化/节流；保留 GPU 合成——
			// 软件渲染会把每帧位图 blit 到 UI 线程（2560×1440 全屏），持续占用 Dispatcher，
			// 导致全局低级鼠标钩子超时被系统摘除（大面板点击外部收不起来的根因）。
			// 开关双保险：官方 API（CoreWebView2EnvironmentOptions.AdditionalBrowserArguments）
			// 每次 CreateAsync 都显式传入、保证打进浏览器进程命令行——仅设环境变量
			// WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS 在浏览器进程复用时不会重新读取
			//（issue #21 实测开关完全没进命令行、遮挡合成被停、视频只有首帧）；
			// 环境变量保留给老版本运行时/其他进程兜底。同一 user data folder 换了参数时
			// WebView2 会自己重启浏览器进程应用新开关，属预期行为。
			const string browserArgs = "--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-background-timer-throttling";
			try
			{
				System.Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", browserArgs);
			}
			catch
			{
			}

			Store.Trace("VIDEOWALL env init...");
			Microsoft.Web.WebView2.Core.CoreWebView2EnvironmentOptions envOptions =
				new Microsoft.Web.WebView2.Core.CoreWebView2EnvironmentOptions
				{
					AdditionalBrowserArguments = browserArgs
				};
			System.Threading.Tasks.Task<Microsoft.Web.WebView2.Core.CoreWebView2Environment> envTask =
				Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, System.IO.Path.Combine(Store.Folder, "WebView2"), envOptions);
			if (await System.Threading.Tasks.Task.WhenAny(envTask, System.Threading.Tasks.Task.Delay(20000)) != envTask)
			{
				Store.Trace("VIDEOWALL env init timeout");
				DispatcherSafe(status, "WebView2 初始化超时：运行时可能刚安装未重启电脑，请重启电脑后再开启动态壁纸。");
				VideoWallpaper.Stop();
				return;
			}
			var env = await envTask;
			savedEnv = env;			if (stopped)
			{
				return;
			}
			Store.Trace("VIDEOWALL env ok");
			System.Threading.Tasks.Task ensureTask = web.EnsureCoreWebView2Async(env);
			if (await System.Threading.Tasks.Task.WhenAny(ensureTask, System.Threading.Tasks.Task.Delay(20000)) != ensureTask)
			{
				Store.Trace("VIDEOWALL ensure timeout");
				DispatcherSafe(status, "WebView2 初始化超时：运行时可能刚安装未重启电脑，请重启电脑后再开启动态壁纸。");
				VideoWallpaper.Stop();
				return;
			}
			await ensureTask;
			if (stopped)
			{
				return;
			}
			Store.Trace("VIDEOWALL ensure ok");
			core = web.CoreWebView2;
			web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
			web.CoreWebView2.Settings.IsStatusBarEnabled = false;
			web.CoreWebView2.Settings.IsZoomControlEnabled = false;
			web.CoreWebView2.WebMessageReceived += OnWebMessage;			web.CoreWebView2.SetVirtualHostNameToFolderMapping("vw.local", loadedDir, Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
			string videoUrl = "https://vw.local/" + Uri.EscapeDataString(loadedFile);
			string html = BuildHtml(videoUrl, startPos);
			Store.Trace("VIDEOWALL loading(webview2): " + path);
			web.CoreWebView2.NavigateToString(html);
			// 预览帧循环（玻璃捕获用）：2 秒后开始，每 400ms 抓一帧合成结果进缓存；
			// 合成被停的故障机上也能拿到解码帧。
			previewTimer = new Timer(delegate { TryCapturePreview(); }, null, TimeSpan.FromSeconds(2.0), TimeSpan.FromMilliseconds(400.0));
			// 渲染进程窗口（Chrome_RenderWidgetHostHWND）异步创建，先静音一次，之后
			// 每 2 秒补扫最多 30 秒（15 轮），防止 Chromium 重建窗口后样式回退。
			// 补扫放后台线程：SilenceChromiumChain 对每个 Chromium 子窗口做跨进程
			// Get/SetWindowLong，同步发消息在 UI 线程上积累成卡顿；样式最迟在
			// 30 秒内稳定，之后无需再扫。
			System.Threading.ThreadPool.QueueUserWorkItem(delegate
			{
				try
				{
					VideoWallpaper.SilenceChromiumChain(source.Handle);
				}
				catch
				{
				}
			});
			int silenceRounds = 0;
			System.Threading.Timer silencer = null;
			silencer = new System.Threading.Timer(delegate
			{
				try
				{
					if (stopped || source == null)
					{
						silencer.Dispose();
						return;
					}
					if (GameModeRules.Active)
					{
						return; // 游戏模式静默：补扫暂停，退出后继续
					}
					silenceRounds++;
					if (silenceRounds > 15)
					{
						silencer.Dispose();
						return;
					}
					VideoWallpaper.SilenceChromiumChain(source.Handle);
				}
				catch
				{
					try
					{
						silencer.Dispose();
					}
					catch
					{
					}
				}
			}, null, System.TimeSpan.FromSeconds(2.0), System.TimeSpan.FromSeconds(2.0));
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL load failed: " + ex.GetType().FullName + " " + ex.Message);
			Store.LogError("VIDEOWALL load failed: " + ex.GetType().FullName + " " + ex.Message);
			if (status != null)
			{
				Action<string> cb = status;
				DispatcherSafe(cb, "动态壁纸启动失败，详见配置目录 session.log 与 error.log。");
			}
			VideoWallpaper.Stop();
		}
	}

	// 后台抓一帧 WebView2 合成结果进缓存。CapturePreviewAsync 走浏览器进程合成器
	//（不经过 WM_PRINT/DWM 呈现），被遮挡/未呈现也能出帧；JPEG 编解码快，
	// 400ms 一拍约占 1/20 单核。busy 锁防拍帧任务堆积。
	private async void TryCapturePreview()
	{
		if (Interlocked.Exchange(ref previewBusy, 1) != 0)
		{
			return;
		}
		try
		{
			Microsoft.Web.WebView2.Core.CoreWebView2 c = core;
			if (c == null || stopped || source == null || GameModeRules.Active)
			{
				return;
			}
			await System.Threading.Tasks.Task.Run(async delegate
			{
				try
				{
					using (MemoryStream ms = new MemoryStream())
					{
						await c.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
						ms.Position = 0;
						using (System.Drawing.Bitmap img = (System.Drawing.Bitmap)System.Drawing.Image.FromStream(ms))
						{
							Bitmap copy = new Bitmap(img);
							lock (previewLock)
							{
								Bitmap old = cachedPreview;
								cachedPreview = copy;
								cachedPreviewTick = Environment.TickCount;
								old?.Dispose();
							}
						}
					}
				}
				catch
				{
				}
			});
		}
		finally
		{
			Interlocked.Exchange(ref previewBusy, 0);
		}
	}

	// 取 1.5 秒内最新预览帧的副本；无帧/过期返回 null（调用方回退 PrintWindow）。
	internal Bitmap TakePreviewSnapshot()
	{
		lock (previewLock)
		{
			if (cachedPreview == null)
			{
				return null;
			}
			long age = Environment.TickCount - cachedPreviewTick;
			if (age < 0 || age > 1500)
			{
				return null;
			}
			return (Bitmap)cachedPreview.Clone();
		}
	}

	private void DispatcherSafe(Action<string> cb, string msg)
	{
		try
		{
			if (System.Windows.Application.Current != null)
			{
				System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(delegate { cb(msg); }));
			}
			else
			{
				cb(msg);
			}
		}
		catch
		{
		}
	}

	// 游戏模式：暂停/恢复 WebView2 播放与预览帧抓取（不重启、不重载文件，从暂停处继续）。
	public void PausePlayback()
	{
		try
		{
			if (webReleased || core == null || stopped)
			{
				return;
			}
			if (previewTimer != null)
			{
				previewTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
			}
			core.ExecuteScriptAsync("try{var v=document.getElementById('v');if(v){v.pause();}}catch(e){}");
		}
		catch
		{
		}
	}
public void ResumePlayback()
	{
		try
		{
			if (webReleased)
			{
				RebuildFromCover();
				return;
			}
			if (core == null || stopped)
			{
				return;
			}
			if (VideoWallpaper.CoveredNow)
			{
				return; // 仍被遮挡：等待 EvaluateCover 在真正可见时恢复
			}
			if (previewTimer != null)
			{
				previewTimer.Change(TimeSpan.FromMilliseconds(400.0), TimeSpan.FromMilliseconds(400.0));
			}
			core.ExecuteScriptAsync("try{var v=document.getElementById('v');if(v){v.play();}}catch(e){}");
		}
		catch
		{
		}
	}
	internal bool WebReleased
	{
		get
		{
			return webReleased;
		}
	}

	internal bool WebReady
	{
		get
		{
			return core != null && !stopped;
		}
	}

	private static string BuildHtml(string videoUrl, double startPos)
	{
		// 原生 loop 循环（Chromium 内部优化，接缝无 seek 停顿）；ended 仅作兜底。
		// startPos：遮挡重建/代理切换时的续播位置（onloadeddata 里 seek）。
		string pos = startPos.ToString(System.Globalization.CultureInfo.InvariantCulture);
		return "<html style='margin:0;background:#000'><body style='margin:0;overflow:hidden'>" +
			"<video id='v' src='" + videoUrl + "' loop playsinline preload='auto' style='width:100vw;height:100vh;object-fit:cover'></video>" +
			"<script>var v=document.getElementById('v');v.muted=true;var startPos=" + pos + ";" +
			"v.onerror=function(){window.chrome.webview.postMessage('error:'+(v.error?(v.error.code||0):0));};" +
			"v.onloadeddata=function(){if(startPos>1){try{v.currentTime=startPos;}catch(e){}}window.chrome.webview.postMessage('ready');};" +
			"var reported=false;v.onplaying=function(){if(!reported){reported=true;window.chrome.webview.postMessage('playing');}};" +
			"v.addEventListener('ended',function(){try{v.currentTime=0;v.play();}catch(e){}});" +
			"var p=v.play();if(p&&p.catch){p.catch(function(e){window.chrome.webview.postMessage('playfail:'+e.name);});}</script></body></html>";
	}

	private void OnWebMessage(object s, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
	{
		if (stopped)
		{
			return;
		}
		string msg = null;
		try
		{
			msg = e.TryGetWebMessageAsString();
		}
		catch
		{
			msg = e.WebMessageAsJson;
		}
		if (string.IsNullOrEmpty(msg))
		{
			return;
		}
		if (msg.StartsWith("error", StringComparison.Ordinal))
		{
			Store.Trace("VIDEOWALL decode error: " + msg);
			if (status != null)
			{
				Action<string> cb = status;
				DispatcherSafe(cb, "视频无法解码：请换一个 MP4/H.264 编码的视频文件。");
			}
			VideoWallpaper.Stop();
		}
		else if (msg == "ready")
		{
			Store.Trace("VIDEOWALL opened ok(webview2): " + loadedPath);
			if (status != null)
			{
				Action<string> cb = status;
				DispatcherSafe(cb, "动态壁纸已启用。");
			}
			if (webReleased)
			{
				// 遮挡重建完成：撤静态帧、恢复可见、复位标志
				webReleased = false;
				try
				{
					if (coverBox != null)
					{
						coverBox.Visible = false;
						coverBox.Dispose();
					}
				}
				catch
				{
				}
				coverBox = null;
				try
				{
					coverFrame?.Dispose();
				}
				catch
				{
				}
				coverFrame = null;
				try
				{
					web.Visible = true;
				}
				catch
				{
				}
				Store.Trace("VIDEOWALL cover rebuild ready pos=" + coverPosition);
			}
			ApplyVolume();
			VideoWallpaper.FlushPendingProxy();
			if (VideoWallpaper.CoveredNow)
			{
				VideoWallpaper.coveredSince = DateTime.UtcNow; // 标记暂停态，供 EvaluateCover 恢复分支自动续播
				PausePlayback(); // 加载完成时已被遮挡（游戏模式/全屏/锁屏/电池）：压住自动播放
			}
		}
		else if (msg == "playing" || msg.StartsWith("playfail", StringComparison.Ordinal))
		{
			Store.Trace("VIDEOWALL playback state: " + msg);
		}
	}

	// 长时间遮挡：释放 WebView2（内存+显存），窗口保留并以最后一帧静态显示
	public async void ReleaseForCover()
	{
		try
		{
			if (webReleased || core == null || stopped)
			{
				return;
			}
			double pos = 0.0;
			try
			{
				string j = await core.ExecuteScriptAsync("try{var v=document.getElementById('v');v?v.currentTime:0;}catch(e){0;}");
				if (!string.IsNullOrEmpty(j))
				{
					double.TryParse(j.Trim().Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out pos);
				}
			}
			catch
			{
			}
			coverPosition = pos;
			if (cachedPreview == null)
			{
				try
				{
					using (System.IO.MemoryStream ms = new System.IO.MemoryStream())
					{
						await core.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
						ms.Position = 0;
						using (System.Drawing.Bitmap img = (System.Drawing.Bitmap)System.Drawing.Image.FromStream(ms))
						{
							lock (previewLock)
							{
								cachedPreview = new Bitmap(img);
								cachedPreviewTick = Environment.TickCount;
							}
						}
					}
				}
				catch
				{
				}
			}
			lock (previewLock)
			{
				try
				{
					coverFrame?.Dispose();
				}
				catch
				{
				}
				coverFrame = cachedPreview == null ? null : new Bitmap(cachedPreview);
			}
						if (previewTimer != null)
			{
				previewTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
			}
			try
			{
				web.Visible = false;
			}
			catch
			{
			}
			try
			{
				web.Dispose();
			}
			catch
			{
			}
			web = null;
			core = null;
			webReleased = true;
			try
			{
				if (source != null && !source.IsDisposed && coverFrame != null)
				{
					coverBox = new System.Windows.Forms.PictureBox
					{
						Image = (Bitmap)coverFrame.Clone(),
						SizeMode = System.Windows.Forms.PictureBoxSizeMode.StretchImage,
						Dock = System.Windows.Forms.DockStyle.Fill,
						BackColor = System.Drawing.Color.Black,
					};
					coverBox.CreateControl();
					VideoWallpaper.SetParent(coverBox.Handle, source.Handle);
					VideoWallpaper.MoveWindow(coverBox.Handle, 0, 0, winW, winH, true);
					coverBox.Visible = true;
				}
			}
			catch
			{
			}
			Store.Trace("VIDEOWALL cover release ok pos=" + coverPosition + " frame=" + (coverFrame != null));
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL cover release error: " + ex.GetType().Name + " " + ex.Message);
		}
	}

	// 遮挡结束：重建 WebView2，从释放位置续播；失败保留静态帧，10 秒后限频重试
	public async void RebuildFromCover()
	{
		if (!webReleased || rebuildBusy)
		{
			return;
		}
		if (lastRebuildTry != DateTime.MinValue && DateTime.UtcNow - lastRebuildTry < TimeSpan.FromSeconds(10.0))
		{
			return;
		}
		lastRebuildTry = DateTime.UtcNow;
		rebuildBusy = true;
		try
		{
			Store.Trace("VIDEOWALL cover rebuild begin pos=" + coverPosition);
			try
			{
				if (coverBox != null && !coverBox.IsDisposed && coverBox.Visible)
				{
					VideoWallpaper.SetWindowPos(coverBox.Handle, new IntPtr(1), 0, 0, 0, 0, 0x0013);
				}
			}
			catch
			{
			}
			try
			{
				web?.Dispose();
			}
			catch
			{
			}
			web = null;
			Microsoft.Web.WebView2.Core.CoreWebView2Environment env = savedEnv;
			if (env == null)
			{
				Store.Trace("VIDEOWALL cover rebuild no env");
				return;
			}
			web = new Microsoft.Web.WebView2.WinForms.WebView2
			{
				DefaultBackgroundColor = System.Drawing.Color.Black
			};
			web.CreateControl();
			VideoWallpaper.SetParent(web.Handle, source.Handle);
			VideoWallpaper.MoveWindow(web.Handle, 0, 0, winW, winH, true);
			web.Visible = true; // visible init: hidden WebView2 never fires page events; coverBox pinned under web (no Chromium occlusion)
			System.Threading.Tasks.Task ensureTask = web.EnsureCoreWebView2Async(env);
			if (await System.Threading.Tasks.Task.WhenAny(ensureTask, System.Threading.Tasks.Task.Delay(20000)) != ensureTask)
			{
				Store.Trace("VIDEOWALL cover rebuild ensure timeout");
				return;
			}
			await ensureTask;
			if (stopped)
			{
				return;
			}
			core = web.CoreWebView2;
			if (coverBox != null)
			{
				coverBox.Visible = false;
			}
			Store.Trace("VIDEOWALL cover rebuild core ready");
			web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
			web.CoreWebView2.Settings.IsStatusBarEnabled = false;
			web.CoreWebView2.Settings.IsZoomControlEnabled = false;
			web.CoreWebView2.WebMessageReceived += OnWebMessage;
			web.CoreWebView2.SetVirtualHostNameToFolderMapping("vw.local", loadedDir, Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
			string videoUrl = "https://vw.local/" + Uri.EscapeDataString(loadedFile);
			Store.Trace("VIDEOWALL cover rebuild loading: " + loadedFile);
			web.CoreWebView2.NavigateToString(BuildHtml(videoUrl, coverPosition));
			previewTimer = new Timer(delegate
			{
				TryCapturePreview();
			}, null, TimeSpan.FromSeconds(2.0), TimeSpan.FromMilliseconds(400.0));
			System.Threading.ThreadPool.QueueUserWorkItem(delegate
			{
				try
				{
					VideoWallpaper.SilenceChromiumChain(source.Handle);
				}
				catch
				{
				}
			});
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL cover rebuild failed: " + ex.GetType().Name + " " + ex.Message);
		}
		finally
		{
			rebuildBusy = false;
		}
	}

	// 代理就绪：记录位置 → 切源到代理 → 从原处继续（全 NavigateToString，避免 src 热切换兼容问题）
	public async void SwitchToProxy(string newPath)
	{
		try
		{
			if (core == null || stopped || webReleased)
			{
				return;
			}
			if (string.Equals(loadedPath, newPath, StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
			double pos = 0.0;
			try
			{
				string j = await core.ExecuteScriptAsync("try{var v=document.getElementById('v');v?v.currentTime:0;}catch(e){0;}");
				if (!string.IsNullOrEmpty(j))
				{
					double.TryParse(j.Trim().Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out pos);
				}
			}
			catch
			{
			}
			loadedPath = newPath;
			loadedDir = System.IO.Path.GetDirectoryName(newPath);
			loadedFile = System.IO.Path.GetFileName(newPath);
			core.SetVirtualHostNameToFolderMapping("vw.local", loadedDir, Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
			core.NavigateToString(BuildHtml("https://vw.local/" + Uri.EscapeDataString(loadedFile), pos));
			Store.Trace("VIDEOWALL switched to proxy: " + newPath + " pos=" + pos);
		}
		catch (Exception ex)
		{
			Store.Trace("VIDEOWALL proxy switch error: " + ex.GetType().Name + " " + ex.Message);
		}
	}
public void Close()
	{
		stopped = true;
		try
		{
			if (source != null && !source.IsDisposed && source.Handle != IntPtr.Zero)
			{
				VideoWallpaper.WTSUnRegisterSessionNotification(source.Handle);
			}
		}
		catch
		{
		}
		try
		{
			coverBox?.Dispose();
		}
		catch
		{
		}
		coverBox = null;
		try
		{
			coverFrame?.Dispose();
		}
		catch
		{
		}
		coverFrame = null;		try
		{
			if (previewTimer != null)
			{
				previewTimer.Dispose();
			}
			previewTimer = null;
		}
		catch
		{
		}
		lock (previewLock)
		{
			cachedPreview?.Dispose();
			cachedPreview = null;
			cachedPreviewTick = 0;
		}
		try
		{
			if (web != null)
			{
				web.Dispose();
			}
		}
		catch
		{
		}
		try
		{
			if (source != null)
			{
				source.Dispose();
			}
		}
		catch
		{
		}
		source = null;
		web = null;
	}

	public void SetVolume(double volumePct, bool mutedFlag)
	{
		volume = Math.Max(0.0, Math.Min(1.0, volumePct / 100.0));
		muted = mutedFlag;
		ApplyVolume();
	}

	private void ApplyVolume()
	{
		try
		{
			if (web == null || web.CoreWebView2 == null || stopped)
			{
				return;
			}
			string vol = volume.ToString(System.Globalization.CultureInfo.InvariantCulture);
			string playSuffix = GameModeRules.Active ? ";" : ";v.play();"; // 游戏模式：只设音量不恢复播放
			web.CoreWebView2.ExecuteScriptAsync("try{var v=document.getElementById('v');if(v){v.volume=" + vol + ";v.muted=" + (muted ? "true" : "false") + playSuffix + "}}catch(e){}");
		}
		catch
		{
		}
	}
}
