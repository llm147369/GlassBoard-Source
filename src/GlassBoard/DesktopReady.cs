using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GlassBoard;

// 开机自启增强（方案 A）：桌面壁纸就绪检测 + 系统壁纸变更监听。
// 开机早期 explorer 尚未写入壁纸注册表项，WallpaperSource 文件直读失败，
// 玻璃底图停留在旧值（首次启动则是纯色底）。这里做两件事：
// 1) 开机模式下后台退避探测壁纸就绪，就绪后刷新全部玻璃窗口底图；
// 2) 常驻监听系统壁纸变更（UserPreferenceChanged Desktop 类别），用户换壁纸
//    后所有玻璃窗口自动跟随重烘（此前只有程序内壁纸设置页会触发刷新）。
// 安全约束（吸取关机崩溃教训）：SystemEvents 回调在广播线程执行，本类回调
// 只投递 Dispatcher，绝不触碰 COM / UI 对象。
public static class DesktopReady
{
	private static Controller controller;

	private static volatile bool started;

	private static Timer readyTimer;

	private static int readyRetries;

	private static DispatcherTimer preferenceDebounce;

	private static void StartInternal(Controller c)
	{
		controller = c;
		SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
		if (Program.StartupMode)
		{
			// 开机：2 秒后开始退避探测（让登录风暴先落地）。
			readyTimer = new Timer(delegate { PollReady(); }, null, 2000, Timeout.Infinite);
		}
	}

	// 非启动关键路径调用（CompleteDeferredStartup 内），失败不影响主流程。
	public static void Start(Controller c)
	{
		if (started)
		{
			return;
		}
		started = true;
		try
		{
			StartInternal(c);
			Store.Trace("START phase=desktop-ready ms=" + (Environment.TickCount - Program.ProcessStartTick));
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	private static void PollReady()
	{
		try
		{
			if (Program.Exiting)
			{
				return;
			}
			if (WallpaperSource.ProbeReady())
			{
				Store.Trace("WALLPAPER ready retry=" + readyRetries + " ms=" + (Environment.TickCount - Program.ProcessStartTick));
				readyRetries = 0;
				BeginRefreshAll();
				return;
			}
			readyRetries++;
			// 3s → 6s → 12s → 24s → 48s → 60s 封顶；超过 10 次放弃（桌面环境异常）。
			if (readyRetries > 10)
			{
				Store.Trace("WALLPAPER ready gave up retries=10");
				return;
			}
			int delayMs = Math.Min(60000, 3000 << Math.Min(readyRetries - 1, 5));
			readyTimer?.Change(delayMs, Timeout.Infinite);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 广播线程回调：零 COM 零 UI，只投递。
	private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
	{
		if (e.Category != UserPreferenceCategory.Desktop && e.Category != UserPreferenceCategory.VisualStyle && e.Category != UserPreferenceCategory.Color)
		{
			return;
		}
		Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(QueuePreferenceRefresh));
	}

	private static void QueuePreferenceRefresh()
	{
		try
		{
			if (preferenceDebounce == null)
			{
				preferenceDebounce = new DispatcherTimer(DispatcherPriority.Background)
				{
					Interval = TimeSpan.FromMilliseconds(800.0)
				};
				preferenceDebounce.Tick += delegate
				{
					preferenceDebounce.Stop();
					RefreshAllWindows();
				};
			}
			preferenceDebounce.Stop();
			preferenceDebounce.Start();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	private static void BeginRefreshAll()
	{
		Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshAllWindows));
	}

	// UI 线程：刷新所有可见玻璃窗口的底图（Dock/面板/组件/控制中心）。
	private static void RefreshAllWindows()
	{
		try
		{
			foreach (Window window in Application.Current.Windows)
			{
				if (window is GlassWindow glass && glass.IsVisible)
				{
					glass.RefreshBackdropFromSystem();
				}
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}
}
