using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace GlassBoard;

// 显示桌面（Win+D）守护：Windows 显示桌面时 explorer 把 Progman（桌面窗口）提升到
// Z 序的普通窗口层顶部（topmost 层之下），所有非置顶窗口被它盖住——dock（默认非置顶）
// 与桌面组件（默认非置顶）就是这样"消失"的；灵动岛因 Topmost=true 天然免疫。
// 状态机：
//   idle   → 任一注册窗口的 Z 序位于 Progman 之下（被桌面盖住）→ raised：全部临时置顶
//   raised → 所有注册窗口连续 3 tick 不再被桌面盖住（或桌面确认回底）→ idle：全部复位
// 150ms 轮询，开销仅数次 GetWindow。
public static class DesktopCoverGuard
{
	private static readonly List<(Window win, Action<bool> apply)> Windows = new();

	private static DispatcherTimer timer;

	private static bool raised;

	// raised 复位的连续稳定 tick 数：置顶解除后窗口可能立刻又被桌面盖住（振荡），
	// 需要连续几拍都确认"不再被盖"才真正复位。
	private static int relaxTicks;

	public static void Track(Window win, Action<bool> apply)
	{
		// 注意：这里绝不 EnsureHandle——强制创建窗口句柄会把 SourceInitialized
		// 提前到调用方构造器内部触发，导致构造器后半段挂上的 SourceInitialized
		// 订阅（如 DockWindow 的全局热键注册）永远错过事件。
		Windows.Add((win, apply));
		win.Closed += (object s, EventArgs e) =>
		{
			Windows.RemoveAll(p => ReferenceEquals(p.win, win));
			if (Windows.Count == 0 && timer != null)
			{
				timer.Stop();
				timer = null;
			}
		};
		if (timer == null)
		{
			timer = new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(150.0)
			};
			timer.Tick += delegate
			{
				if (GameModeRules.Active)
				{
					// 游戏模式全静默：停 150ms 轮询；先复位 raise 状态，避免退出后窗口滞留置顶
					if (raised)
					{
						raised = false;
						relaxTicks = 0;
						for (int i = 0; i < Windows.Count; i++)
						{
							Windows[i].apply(false);
						}
					}
					return;
				}
				bool wasRaised = raised;
				if (!raised)
				{
					for (int i = 0; i < Windows.Count; i++)
					{
						Window win = Windows[i].win;
						if (win.IsVisible && CoveredByDesktop(new WindowInteropHelper(win).Handle))
						{
							raised = true;
							Store.Trace("COVERGUARD raised=true");
							break;
						}
					}
				}
				else
				{
					// 复位判定：所有注册的可见窗口都不再被 Progman 盖住。
					// 不用 DesktopRelaxed 单独判定——用户有最小化窗口时它们 vis=1 且排在
					// Progman 之下，DesktopRelaxed 会永远返回 false，导致 raised 卡死、
					// 所有窗口被每 150ms 强制置顶（"组件一直置顶"反馈的根因）。
					// 用"不再被盖"为主判定 + 3 tick 稳定期防振荡；DesktopRelaxed 为真
					// 时立即复位（快速路径，桌面确认已回底）。
					bool anyCovered = false;
					for (int i = 0; i < Windows.Count; i++)
					{
						Window win = Windows[i].win;
						if (win.IsVisible && CoveredByDesktop(new WindowInteropHelper(win).Handle))
						{
							anyCovered = true;
							break;
						}
					}
					if (!anyCovered)
					{
						relaxTicks++;
						if (relaxTicks >= 3 || DesktopRelaxed())
						{
							raised = false;
							relaxTicks = 0;
							Store.Trace("COVERGUARD raised=false");
						}
					}
					else
					{
						relaxTicks = 0;
					}
				}
				// 只在 raised 状态翻转的瞬间 apply 一次——状态稳定时重复 SetWindowPos
				// 每 150ms 对全部窗口制造无效的重排/渲染压力（WM_TIMER 100-199 桶大头来源）。
				if (raised != wasRaised)
				{
					for (int i = 0; i < Windows.Count; i++)
					{
						Windows[i].apply(raised);
					}
				}
			};
			timer.Start();
		}
	}

	// 窗口是否位于 Progman 之下（向上 64 步内遇到 Progman = 被桌面窗口盖住）
	private static bool CoveredByDesktop(IntPtr hwnd)
	{
		IntPtr prog = FindWindow("Progman", null);
		if (prog == IntPtr.Zero || hwnd == IntPtr.Zero)
		{
			return false;
		}
		IntPtr w = hwnd;
		for (int i = 0; i < 64; i++)
		{
			w = GetWindow(w, 3u); // GW_HWNDPREV：朝 Z 序顶部方向
			if (w == IntPtr.Zero)
			{
				return false;
			}
			if (w == prog)
			{
				return true;
			}
		}
		return false;
	}

	// 桌面是否已回底：Progman 向下 64 步内不存在"可见的非本进程非系统窗口"。
	// 显示桌面期间被最小化的普通窗口仍 vis=1 且排在 Progman 之下，故能区分
	// "桌面抬升中"（false）与"已恢复/未抬升"（true）。
	private static bool DesktopRelaxed()
	{
		IntPtr prog = FindWindow("Progman", null);
		if (prog == IntPtr.Zero)
		{
			return true;
		}
		uint selfPid = GetCurrentProcessId();
		IntPtr w = prog;
		for (int i = 0; i < 64; i++)
		{
			w = GetWindow(w, 2u); // GW_HWNDNEXT：朝 Z 序底部方向
			if (w == IntPtr.Zero)
			{
				return true;
			}
			if (!IsWindowVisible(w))
			{
				continue;
			}
			if (IsSystemClass(w))
			{
				continue;
			}
			uint pid;
			GetWindowThreadProcessId(w, out pid);
			if (pid == selfPid)
			{
				continue;
			}
			return false;
		}
		return true;
	}

	private static bool IsSystemClass(IntPtr w)
	{
		StringBuilder cls = new StringBuilder(64);
		GetClassName(w, cls, 64);
		string c = cls.ToString();
		return c == "WorkerW" || c == "Progman" || c == "tooltips_class32" || c == "IME" || c == "MSCTFIME UI" || c == "CiceroUIWndFrame" || c == "ForegroundStaging" || c == "Windows.UI.Core.CoreWindow" || c == "Windows.UI.Composition.DesktopWindowContentBridge" || c == "TopLevelWindowForOverflowXamlIsland" || c == "Shell_TrayWnd" || c == "NotifyIconOverflowWindow" || c.StartsWith("WindowsForms10.") || c == "GDI+ Hook Window Class" || c.StartsWith(".NET-BroadcastEventWindow");
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern IntPtr FindWindow(string cls, string title);

	[DllImport("user32.dll")]
	private static extern IntPtr GetWindow(IntPtr h, uint cmd);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr h);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr h, StringBuilder sb, int n);

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

	[DllImport("kernel32.dll")]
	private static extern uint GetCurrentProcessId();
}
