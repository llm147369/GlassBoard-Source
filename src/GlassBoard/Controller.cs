using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GlassBoard;

// 灵动岛启用守卫：启用后 1.5 秒内到达的“关闭”请求视为误触（点击反馈滞后/动画期间的重复点击），
// 直接忽略并保持启用。修复“点启用 → 闪一下 → 又被点掉 → 岛消失”的故障循环。
internal static class IslandEnableGuard
{
	private const int QuickDisableMs = 1500;
	private static DateTime lastEnableUtc = DateTime.MinValue;

	public static void NoteEnable()
	{
		lastEnableUtc = DateTime.UtcNow;
	}

	public static bool RejectQuickDisable()
	{
		return (DateTime.UtcNow - lastEnableUtc).TotalMilliseconds < QuickDisableMs;
	}
}

public class Controller
{
	private sealed class ColorOwner : System.Windows.Forms.IWin32Window
	{
		public IntPtr Handle { get; private set; }

		public ColorOwner(Window w)
		{
			Handle = new WindowInteropHelper(w).Handle;
		}
	}

	public Preferences Prefs;

	public DockWindow Dock;

	public BoardWindow Board;

	// 灵动岛窗口实例（IslandHub 未启动或窗口已关闭时为 null）
	public IslandWindow Island => islandHub?.Window;

	public NotifyIcon Tray;

	private bool importing;

	public bool ShuttingDown;

	private readonly bool persistConfiguration;

	private bool settingsOpen;

	private Window settingsWindow;

	private System.Windows.Controls.TabControl settingsTabs;

	private bool removalMigrated;

	private bool glassSuppressed;

	private bool postInit;

	private DispatcherTimer gameModeDebounce;
	private bool gameModePending;
	private int gameModePendingTick;
	private readonly int bootTick = Environment.TickCount;

	private readonly BoardEditHistory editHistory = new BoardEditHistory();

	private WidgetManager widgets;

	// 灵动岛：协调器（延迟到 CompleteDeferredStartup 创建）
	private IslandHub islandHub;

	public ControlCenterWindow ControlCenter;

	public bool CanUndoRemoval => editHistory.CanUndo;

	public bool GlassSuppressed => glassSuppressed;

	private static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version;

	public bool CanRedoBoard => editHistory.CanRedo;

	public string UndoLabel => editHistory.UndoLabel;

	// 供灵动岛复用的音乐引擎（WidgetManager 拥有；不新建轮询）
	public MusicEngine Music
	{
		get
		{
			if (widgets != null)
			{
				return widgets.Music;
			}
			return null;
		}
	}

	// 供灵动岛复用的天气引擎（WidgetManager 拥有；不新建轮询）
	public WeatherEngine Weather
	{
		get
		{
			if (widgets != null)
			{
				return widgets.Weather;
			}
			return null;
		}
	}

	// 供灵动岛复用的随手记（WidgetManager 拥有；不新建轮询）
	public NotesRepository Notes
	{
		get
		{
			if (widgets != null)
			{
				return widgets.Notes;
			}
			return null;
		}
	}

	public bool MusicVisible
	{
		get
		{
			if (widgets != null)
			{
				return widgets.MusicVisible;
			}
			return false;
		}
	}

	// 音乐引擎是否仍被需要：桌面音乐组件开启，或灵动岛收起条/音乐页任一开启。
	// WidgetManager 只在“谁都不需要”时才销毁引擎，否则灵动岛会被连带停掉。
	public bool MusicNeeded
	{
		get
		{
			bool islandNeeds = false;
			if (Prefs.Island != null)
			{
				islandNeeds = Prefs.Island.Enabled && (Prefs.Island.ShowMusic || Prefs.Island.ShowMusicPage);
			}
			return Prefs.Widgets.Music || Prefs.Widgets.Visualizer || islandNeeds;
		}
	}

	// WidgetManager 重建/销毁音乐引擎后调用，让灵动岛重新绑定当前实例。
	public void ReattachMusic()
	{
		if (islandHub != null && widgets != null)
		{
			islandHub.AttachMusic(widgets.Music);
		}
	}

	public bool UiBusy
	{
		get
		{
			if (!settingsOpen)
			{
				return Board != null && Board.ModalBusy;
			}
			return true;
		}
	}

	private Window OwnerWindow
	{
		get
		{
			if (Board == null || !Board.IsVisible)
			{
				return Dock;
			}
			return Board;
		}
	}

	public string WidgetStatus
	{
		get
		{
			if (widgets != null)
			{
				return widgets.LastError;
			}
			return "";
		}
	}

	public Controller()
		: this(desktop: true)
	{
	}

	internal Controller(bool desktop)
	{
		persistConfiguration = desktop;
		if (!desktop)
		{
			Prefs = new Preferences();
			Board = new BoardWindow(this);
			Dock = new DockWindow(this);
			return;
		}
		Prefs = Store.Load();
		Polish.AccentIndex = Prefs.Dock.Accent;
		// 旧版 Apple 玻璃（无 LiveBlur 字段）升级：补全实时模糊等新参数。
		// 旧配置反序列化后 LiveBlur=false，不迁移则"选中 Apple 却只有普通透明"。
		UpgradeAppleMaterial(Prefs.GlobalStyle?.Material);
		UpgradeAppleMaterial(Prefs.Dock?.Material);
		UpgradeAppleMaterial(Prefs.BoardMaterial);
		UpgradeAppleMaterial(Prefs.Widgets?.Material);
		Store.Trace("START phase=prefs ms=" + (Environment.TickCount - Program.ProcessStartTick));
		// 关机/注销时窗口被系统销毁会触发 Closed 事件；标记正在退出，防止组件被误判为"用户关闭"而全部禁用
		SystemEvents.SessionEnding += (object s, SessionEndingEventArgs e) =>
		{
			Program.Exiting = true;
			ShuttingDown = true;
			// 本回调跑在 SystemEvents 的广播线程上（.NET-BroadcastEventWindow 消息泵）。
			// 关机阶段系统已开始拆 RPC/COM：此线程上任何 COM/SystemEvents 订阅操作都可能
			// 抛 c0020001 且无法兜底（未处理异常弹窗 = 用户看到的崩溃）。
			// 因此这里只做零 COM 的两件事：置退出标志（各轮询循环自检退出）+ 唤醒阻塞的泵线程。
			try { RunningWindows.ShutdownTrayListener(); } catch { }
			try { PanelDismissGuard.Shutdown(); } catch { }
			// 其余引擎停机全部转投 UI 线程执行（Dispatcher 处理器有完整 try/catch 兜底）。
			try { System.Windows.Application.Current?.Dispatcher?.BeginInvoke((Action)ShutdownEngines); } catch { }
		};
		if (!string.IsNullOrEmpty(Store.RecoveryMessage))
		{
			System.Windows.MessageBox.Show(Store.RecoveryMessage, "GlassBoard-Source 配置恢复");
		}
		if (Prefs.Removed.Count > 0 || Prefs.RemovedIdentities.Count > 0)
		{
			MigrateRemovalIdentities();
		}
		// Board（应用面板）延迟到 Dispatcher 空闲后创建：开机首帧只需要 Dock，
		// 面板窗口构造（模板/材质/图标面板，~100-150ms）不必压在启动关键路径上。
		Dock = new DockWindow(this);
		Store.Trace("START phase=windows ms=" + (Environment.TickCount - Program.ProcessStartTick));
		try
		{
			// 渲染环境诊断：后台采集一次 OS/渲染层级/显示器 DPI/GPU（WMI 较慢，不阻塞启动）
			System.Threading.Tasks.Task.Run((Action)RenderDiagnostics.DumpOnce);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		// 桌面文件监听延后到 CompleteDeferredStartup（Board 面板就绪后）再启动，
		// 其回调会刷新面板，不能在面板创建前触发。见 CompleteDeferredStartup。
		EnsureSystemEntries();
		ApplyShellPreferences();
		try
		{
			// 开机恢复用户设置的壁纸（文件已被移动/删除时保持现状，不打扰）。
			// 放在后台线程：explorer 设置大图需要转码，主线程执行会拖慢启动。
			Prefs.Wallpaper?.Normalize();
			if (Prefs.Wallpaper != null && Prefs.Wallpaper.Enabled && (Prefs.Wallpaper.AutoRestore ?? true) && !string.IsNullOrEmpty(Prefs.Wallpaper.Path) && File.Exists(Prefs.Wallpaper.Path))
			{
				string wallpaperPath = Prefs.Wallpaper.Path;
				int wallpaperStyle = Prefs.Wallpaper.Style;
				System.Threading.Tasks.Task.Run(delegate
				{
					try
					{
						WallpaperCore.Apply(wallpaperPath, wallpaperStyle);
						Store.Trace("START phase=wallpaper ms=" + (Environment.TickCount - Program.ProcessStartTick));
					}
					catch (Exception ex)
					{
						Store.Log(ex);
					}
				});
			}
			// 开机恢复视频动态壁纸（启用且文件仍在时启动播放器）
			if (Prefs.Wallpaper != null && Prefs.Wallpaper.VideoEnabled && !string.IsNullOrEmpty(Prefs.Wallpaper.VideoPath) && File.Exists(Prefs.Wallpaper.VideoPath))
			{
				string videoPath = Prefs.Wallpaper.VideoPath;
				double videoVolume = Prefs.Wallpaper.VideoVolume;
				bool videoMuted = Prefs.Wallpaper.VideoMuted;
				VideoWallpaper.Start(videoPath, videoVolume, videoMuted);
				Store.Trace("START phase=videowallpaper ms=" + (Environment.TickCount - Program.ProcessStartTick));
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		// 桌面图标与桌面右键菜单状态同步：右键切换「显示桌面图标」时，以系统实际状态为准
		// 更新偏好与设置界面开关；维护循环常驻监听（2 秒间隔，仅读注册表，开销可忽略）。
		DesktopVisibility.ExternalIconsChange = (bool hidden) =>
		{
			try
			{
				if (Prefs.HideDesktopIcons != hidden)
				{
					Prefs.HideDesktopIcons = hidden;
					Save();
					Board?.SetStatus(hidden ? "已同步：桌面图标在右键菜单中被隐藏" : "已同步：桌面图标在右键菜单中被显示");
				}
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
		};
		DesktopVisibility.StartWatch();
		Store.Trace("START phase=shell ms=" + (Environment.TickCount - Program.ProcessStartTick));
		ApplyGlobalStyle();
		// 启动顺序：Dock 窗口在构造器前段（205 行）已用旧 Prefs 创建，
		// 统一值在这里才覆盖 —— 补一次材质应用让玻璃背景按统一模糊/材质重烘焙。
		Dock.SetMaterial(Prefs.Dock.Material);
		Store.Trace("START phase=style ms=" + (Environment.TickCount - Program.ProcessStartTick));
		DispatcherTimer memoryTrimTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(90)
		};
		memoryTrimTimer.Tick += delegate
		{
			try
			{
				if (!UiBusy && !Board.IsVisible && ControlCenter == null && settingsWindow == null && (Dock.ContextMenu == null || !Dock.ContextMenu.IsOpen) && !GameModeRules.Active)
				{
					GC.Collect(2, GCCollectionMode.Optimized, false);
					Native.TrimWorkingSet();
				}
			}
			catch (Exception ex2)
			{
				Store.Log(ex2);
			}
		};
		memoryTrimTimer.Start();
		glassSuppressed = Prefs.GameMode || (Prefs.AutoGameMode && FullscreenState.Active());
		Tray = new NotifyIcon
		{
			Text = "GlassBoard-Source v" + CurrentVersion + " · 玻璃启动台",
			Icon = SystemIcons.Application,
			Visible = true
		};
		// 托盘图标提取（Icon.ExtractAssociatedIcon 冷提取 ~200ms）移出启动关键路径：
		// 先挂系统默认图标，后台提取完成后回 UI 线程替换。
		Task.Run(delegate
		{
			try
			{
				Icon ico = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
				if (ico != null)
				{
					Dock.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
					{
						try
						{
							Icon old = Tray.Icon;
							Tray.Icon = ico;
							if (old != null && old != SystemIcons.Application)
							{
								old.Dispose();
							}
						}
						catch (Exception ex)
						{
							Store.Log(ex);
						}
					}));
				}
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
		});
		RefreshTrayMenu();
		Store.Trace("START phase=tray ms=" + (Environment.TickCount - Program.ProcessStartTick));
		Tray.DoubleClick += (object s, EventArgs e) =>
		{
			Toggle(force: true);
		};
		// 先完成 Dock 的首帧显示。更新检查、通知监听、桌面同步与组件恢复都放到
		// Dispatcher 空闲时执行，避免把开机启动的首个可见画面压在非关键初始化后面。
		Dock.Refresh();
		if (!GlassSuppressed)
		{
			Dock.Show();
		}
		Dock.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(CompleteDeferredStartup));
	}

	private void CompleteDeferredStartup()
	{
		try
		{
			// 面板窗口在空闲期创建（启动关键路径已省去它的构造开销）。
			Board = new BoardWindow(this);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		try
		{
			// 桌面监听同样后置：其回调会刷新面板，必须等 Board 就绪。
			DesktopWatcher.Start(this);
			Store.Trace("START phase=watcher ms=" + (Environment.TickCount - Program.ProcessStartTick));
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		try
		{
			// 壁纸就绪检测 + 系统壁纸变更监听（开机自启增强）：开机早期壁纸注册表项
			// 未就绪时退避重试，就绪后重烘全部玻璃窗口；换系统壁纸自动跟随。
			DesktopReady.Start(this);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		if (Program.StartupMode)
		{
			// 开机自启：非关键服务（更新检查/通知监听/组件/灵动岛/桌面同步/图标预热）
			// 延后到 Dispatcher 空闲时执行——首帧渲染完成后立刻开始（多数机器 1-2 秒内），
			// 比固定 2 秒盲等更贴合开机登录风暴；极端机器兜底 10 秒强制启动。
			bool bootDone = false;
			DispatcherTimer bootFallback = new DispatcherTimer
			{
				Interval = TimeSpan.FromSeconds(10.0)
			};
			bootFallback.Tick += delegate
			{
				bootFallback.Stop();
				if (bootDone)
				{
					return;
				}
				bootDone = true;
				CompleteDeferredServices();
			};
			bootFallback.Start();
			Dock.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
			{
				if (bootDone)
				{
					return;
				}
				bootDone = true;
				bootFallback.Stop();
				CompleteDeferredServices();
			}));
			return;
		}
		CompleteDeferredServices();
	}

	private void CompleteDeferredServices()
	{
		try
		{
			TryAutoUpdate();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		try
		{
			// 应用通知红点：监听系统通知（Win10/11）。无权限或系统不支持时功能自动停用并记日志。
			NotificationCenter.Start(this);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		try
		{
			// 微信专用通知检测（通知气泡 WinEvent Hook），与系统通知监听互补，互不干扰。
			WeChatNotifier.Start(this);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		try
		{
			// 聊天软件消息气泡实时读取（微信/QQ/钉钉/飞书/Telegram 等），推送到灵动岛通知。
			// 文字只进内存通知列表，绝不写日志。
			ChatPopupReader.Start();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		Store.Trace("START phase=services ms=" + (Environment.TickCount - Program.ProcessStartTick));
		if (Prefs.HotkeyMigrationConflict)
		{
			Tray.ShowBalloonTip(4500, "快捷键升级提示", "原有组合与 Ctrl+Alt+H 冲突，已保留原设置并关闭新增项。可在设置中录制新组合。", ToolTipIcon.Info);
			Save();
		}
		RefreshWidgets();
		try
		{
			// 灵动岛：独立的窗口与协调器；音乐复用 WidgetManager 的 MusicEngine。
			islandHub = new IslandHub(this);
			islandHub.Start();
			if (widgets != null && widgets.Music != null)
			{
				islandHub.AttachMusic(widgets.Music);
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex); // 灵动岛失败不影响 Dock/主界面
		}
		if (!Prefs.Imported)
		{
			Toggle(force: true);
			Import();
		}
		else
		{
			// 已导入过的老用户：每次启动补收桌面新增的文件夹/图片/文档（已存在的跳过，已移除的不再加回）。
			// 桌面枚举是 UI 线程上的毫秒级重活，开机时降到 Background 优先级执行，让 Dock 交互先就绪。
			Dock.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(SyncDesktop));
		}
		postInit = true;
		ApplyGameMode();
		WarmIconCache();
	}

	// —— 图标缓存预热：大面板首次打开慢，是因为几十个磁贴的图标解码/提取全部堆在
	// 首次打开的那一瞬间。现在把与面板完全相同的图标管线（MediaThumb.TileIcon）整批
	// 交给 IconPipeline 后台线程提取，填满内存+磁盘缓存，完全不占用 UI 线程。
	private void WarmIconCache()
	{
		try
		{
			List<Entry> list = new List<Entry>();
			foreach (Entry a in Prefs.Apps)
			{
				if (a != null && !list.Any((Entry e) => string.Equals(e.Path, a.Path, StringComparison.OrdinalIgnoreCase)))
				{
					list.Add(a);
				}
			}
			if (list.Count == 0)
			{
				return;
			}
			Store.Trace("WARM icons start n=" + list.Count);
			IconPipeline.Warm(list, Prefs.Dock.ShowShortcutOverlays);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	private string Shortcut(int id)
	{
		return HotkeyRules.Label(Prefs.Hotkeys.First((HotkeySetting k) => k.ActionId == id));
	}

	// 开机启动后自动应用用户保存的桌面开关状态（隐藏任务栏 / 隐藏桌面图标 / 任务栏自动隐藏）
	private void ApplyShellPreferences()
	{
		try
		{
			if (Prefs.HideTaskbar)
			{
				try
				{
					if (TaskbarAutoHide.Enabled)
					{
						TaskbarAutoHide.Set(enabled: false);
					}
				}
				catch (Exception ex)
				{
					Store.Log(ex);
				}
				DesktopVisibility.SetHidden(taskbar: true, hide: true);
			}
			else if (Prefs.AutoHideTaskbar)
			{
				DesktopVisibility.SetHidden(taskbar: true, hide: false);
				TaskbarAutoHide.Set(enabled: true);
			}
			else if (DesktopVisibility.IsHidden(taskbar: true) == true)
			{
				// 自愈：配置两个开关都已关闭，但任务栏窗口仍处于强制隐藏状态
				// （上次会话被强杀/崩溃时退出清理未执行，SW_HIDE 残留）。
				// Windows 原生自动隐藏收起时窗口仍可见（仅移出屏幕），IsHidden 为 false，
				// 不会误触发。
				DesktopVisibility.SetHidden(taskbar: true, hide: false);
			}
			if (Prefs.HideDesktopIcons)
			{
				DesktopVisibility.SetHidden(taskbar: false, hide: true);
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	public void RefreshTrayMenu()
	{
		ContextMenuStrip contextMenuStrip = Tray.ContextMenuStrip;
		ContextMenuStrip contextMenuStrip2 = new ContextMenuStrip();
		contextMenuStrip2.Items.Add("打开应用面板   " + Shortcut(1), null, (object s, EventArgs e) =>
		{
			Toggle(force: true);
		});
		contextMenuStrip2.Items.Add(Prefs.GameMode ? "退出游戏模式" : "进入游戏模式", null, (object s, EventArgs e) =>
		{
			SetGameMode(!Prefs.GameMode);
		});
		if (Prefs.AutoGameMode)
		{
			contextMenuStrip2.Items.Add("暂停自动游戏模式", null, (object s, EventArgs e) =>
			{
				Prefs.AutoGameMode = false;
				Prefs.GameMode = false;
				if (Prefs.GameModeRevealTaskbar)
				{
					RestoreTaskbarAfterGameMode();
				}
				Save();
				ApplyGameMode();
				RefreshTrayMenu();
			});
		}
		contextMenuStrip2.Items.Add("添加软件   " + Shortcut(4), null, (object s, EventArgs e) =>
		{
			AddFromAnywhere();
		});
		contextMenuStrip2.Items.Add("导入开始菜单应用", null, (object s, EventArgs e) =>
		{
			Import();
		});
		contextMenuStrip2.Items.Add("外观与快捷键   " + Shortcut(5), null, (object s, EventArgs e) =>
		{
			Settings();
		});
		contextMenuStrip2.Items.Add("隐藏 / 显示任务栏   " + Shortcut(2), null, (object s, EventArgs e) =>
		{
			ShellAction(1);
		});
		contextMenuStrip2.Items.Add("隐藏 / 显示桌面图标   " + Shortcut(3), null, (object s, EventArgs e) =>
		{
			ShellAction(2);
		});
		contextMenuStrip2.Items.Add("恢复任务栏与桌面图标   " + Shortcut(6), null, (object s, EventArgs e) =>
		{
			ShellAction(3);
		});
		contextMenuStrip2.Items.Add("Windows 任务栏自动隐藏   " + Shortcut(7), null, (object s, EventArgs e) =>
		{
			ToggleTaskbarAutoHide();
		});
		contextMenuStrip2.Items.Add("备忘录记事板", null, (object s, EventArgs e) =>
		{
			ShowNotes();
		});
		contextMenuStrip2.Items.Add("组件布局", null, (object s, EventArgs e) =>
		{
			ConfigureWidgets();
		});
		contextMenuStrip2.Items.Add("恢复并开启全部组件", null, (object s, EventArgs e) =>
		{
			RecoverWidgets();
		});
		contextMenuStrip2.Items.Add("灵动岛  " + (Prefs.Island != null && Prefs.Island.Enabled ? "●" : "○"), null, (object s, EventArgs e) =>
		{
			ToggleIsland();
		});
		string[] kinds = WidgetRules.Kinds;
		foreach (string text in kinds)
		{
			string kind = text;
			contextMenuStrip2.Items.Add("开启组件 · " + WidgetRules.Names[Array.IndexOf(WidgetRules.Kinds, kind)], null, (object s, EventArgs e) =>
			{
				SetWidgetEnabled(kind, value: true);
			});
		}
		contextMenuStrip2.Items.Add("工作区管理", null, (object s, EventArgs e) =>
		{
			ManageWorkspaces();
		});
		foreach (Workspace workspace2 in Prefs.Workspaces)
		{
			Workspace workspace = workspace2;
			contextMenuStrip2.Items.Add("打开工作区 · " + workspace.Name, null, (object s, EventArgs e) =>
			{
				LaunchWorkspace(workspace);
			});
		}
		contextMenuStrip2.Items.Add("外观方案", null, (object s, EventArgs e) =>
		{
			ManageSchemes();
		});
		contextMenuStrip2.Items.Add("打开配置文件夹", null, (object s, EventArgs e) =>
		{
			Process.Start(new ProcessStartInfo(Store.Folder)
			{
				UseShellExecute = true
			});
		});
		contextMenuStrip2.Items.Add("检查更新", null, async (object s, EventArgs e) =>
		{
			await OnlineUpdate.CheckManualAsync(null);
		});
		contextMenuStrip2.Items.Add("测试微信通知红点（调试）", null, (object s, EventArgs e) =>
		{
			WeChatNotifier.TestBadge();
		});
		contextMenuStrip2.Items.Add(new ToolStripSeparator());
		contextMenuStrip2.Items.Add("退出 GlassBoard-Source", null, (object s, EventArgs e) =>
		{
			Quit();
		});
		Tray.ContextMenuStrip = contextMenuStrip2;
		contextMenuStrip?.Dispose();
	}

	// 启动后自动检查更新（每天最多一次）；发现新版本只托盘提醒，下载由用户触发
	private async void TryAutoUpdate()
	{
		try
		{
			long now = DateTime.UtcNow.ToFileTimeUtc();
			if (now - Prefs.LastUpdateCheckUtc < 864000000000L)
			{
				return;
			}
			Prefs.LastUpdateCheckUtc = now;
			Save();
			(string title, string body) notice = await OnlineUpdate.AutoUpdateNoticeAsync();
			if (notice.title != null)
			{
				Tray.ShowBalloonTip(6000, notice.title, notice.body, ToolTipIcon.Info);
			}
		}
		catch
		{
		}
	}

	public void Save()
	{
		if (!persistConfiguration)
		{
			return;
		}
		try
		{
			DockOrderRules.Normalize(Prefs);
			Store.Save(Prefs);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			System.Windows.MessageBox.Show("布局保存失败：" + ex.Message, "GlassBoard-Source");
		}
	}

	public void Refresh(HashSet<string> popKeys = null)
	{
		Save();
		// 图标集合/顺序变化：宽度与内容立即到位（宽度动画每帧驱动整行图标重排，
		// 是“来回抖”的根源），窗口水平位置平滑滑动承接宽度变化；
		// popKeys 里的新增图标走弹入动画（0.25 → 1.0，悬停引擎同一套平滑管线）。
		// 不重捕壁纸背景（玻璃层没变，重烘只会闪一下）。
		Dock.Refresh(capture: false, animate: true, popKeys: popKeys);
		Board.SyncGroups();
		Board.Render();
		RefreshWidgets();
	}

	// Dock 要求桌面组件（律动等）沉到自己正下方：组件按 after=Dock 插到普通层，
	// Dock 自身保持非置顶，既不盖普通应用窗口，又永远叠在组件之上。
	public void SinkWidgetsBelow(IntPtr dockHwnd)
	{
		try
		{
			widgets?.SinkWidgetsBelow(dockHwnd);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	public void Toggle(bool force = false)
	{
		if (!GlassSuppressed)
		{
			if (Board.IsVisible && !force)
			{
				Board.CollapseSmooth();
			}
			else
			{
				Board.Open();
			}
		}
	}

	public void ToggleControlCenter()
	{
		if (!GlassSuppressed)
		{
			if (ControlCenter == null)
			{
				ControlCenter = new ControlCenterWindow(this);
			}
			ControlCenter.Toggle();
		}
	}

	// 灵动岛开关（托盘菜单/快捷键入口）
	public void ToggleIsland()
	{
		try
		{
			if (islandHub == null)
			{
				islandHub = new IslandHub(this);
			}
			Prefs.Island = Prefs.Island ?? new IslandOptions();
			Prefs.Island.Normalize();
			// 真开关：关 → 开、开 → 关。旧实现无条件强制开启，导致“关了没反应”。
			bool nextEnabled = !Prefs.Island.Enabled;
			if (!nextEnabled && IslandEnableGuard.RejectQuickDisable())
			{
				// 启用后 1.5 秒内的关闭请求视为误触，保持启用
				Store.Trace("ISLAND quick-disable ignored (tray)");
				return;
			}
			Prefs.Island.Enabled = nextEnabled;
			if (nextEnabled)
			{
				IslandEnableGuard.NoteEnable();
			}
			Save();
			if (Prefs.Island.Enabled && islandHub.Window == null)
			{
				islandHub.Start();
			}
			islandHub.OnPrefsChanged();
			RefreshWidgets();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 设置页实时应用灵动岛样式（不改 Dock/面板）
	internal void ApplyIslandLive()
	{
		try
		{
			Prefs.Island?.Normalize();
			islandHub?.OnPrefsChanged();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 设置页实时应用壁纸（不改 Dock/面板等其它配置）
	internal void ApplyWallpaperLive()
	{
		try
		{
			Prefs.Wallpaper?.Normalize();
			if (Prefs.Wallpaper != null && Prefs.Wallpaper.Enabled && !string.IsNullOrEmpty(Prefs.Wallpaper.Path) && File.Exists(Prefs.Wallpaper.Path))
			{
				WallpaperCore.Apply(Prefs.Wallpaper.Path, Prefs.Wallpaper.Style);
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	public void ApplyGlobalStyle()
	{
		GlobalStyleOptions g = Prefs.GlobalStyle;
		g.Normalize();
		if (!g.Unify)
		{
			return;
		}
		Prefs.Dock.Material = g.Material.Copy();
		Prefs.BoardMaterial = g.Material.Copy();
		Prefs.Widgets.Material = g.Material.Copy();
		Prefs.Dock.OpacityPercent = g.OpacityPercent;
		// 统一模式：组件玻璃跟随全局透明度，唯一来源 GlobalStyle.OpacityPercent
		Prefs.Widgets.OpacityPercent = g.OpacityPercent;
		// 统一透明度拉到 100%：Dock 全透且无边框；大面板保留 10% 底与边框（留一点边）。
		// 组件背景跟随全局材质与透明度（Widgets.Material 与 GlobalStyle 由 ApplyGlobalStyle 统一同步）。
		Prefs.OpacityPercent = Math.Max(10.0, g.OpacityPercent);
		Prefs.Dock.BlurRadius = g.Blur;
		Prefs.Dock.EdgeStrength = g.Edge;
		Prefs.Dock.Radius = g.Radius;
		Save();
	}

	public void SetSystemIconGlyph(string kind, string glyph)
	{
		if (string.IsNullOrWhiteSpace(kind))
		{
			return;
		}
		if (string.IsNullOrWhiteSpace(glyph))
		{
			if (Prefs.SystemIconGlyphs != null)
			{
				Prefs.SystemIconGlyphs.Remove(kind);
			}
			if (Prefs.SystemIconImages != null)
			{
				Prefs.SystemIconImages.Remove(kind);
			}
		}
		else
		{
			if (Prefs.SystemIconGlyphs == null)
			{
				Prefs.SystemIconGlyphs = new Dictionary<string, string>();
			}
			Prefs.SystemIconGlyphs[kind] = SystemIconActions.GlyphKind(glyph);
			if (Prefs.SystemIconImages != null)
			{
				Prefs.SystemIconImages.Remove(kind);
			}
		}
		Save();
		Dock.Refresh(capture: false, animate: false);
	}

	public void ChooseSystemIconImage(string kind)
	{
		if (string.IsNullOrWhiteSpace(kind))
		{
			return;
		}
		Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog
		{
			Filter = "图片与图标|*.png;*.jpg;*.jpeg;*.bmp;*.ico;*.gif;*.svg|SVG 矢量图标|*.svg|所有文件|*.*",
			Title = "选择图标图片（支持 PNG/JPG/BMP/ICO/GIF/SVG）"
		};
		if (dialog.ShowDialog() != true)
		{
			return;
		}
		try
		{
			string stored;
			if (dialog.FileName.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
			{
				// WPF 不能直接解码 SVG：先栅格化为 128px PNG 再使用
				stored = SvgIconConverter.TryConvert(dialog.FileName, 128);
				if (stored == null)
				{
					System.Windows.MessageBox.Show("无法解析该 SVG 文件（仅支持标准矢量路径/矩形/圆形/线条）。\n\n建议使用图标库导出的 PNG 版本。", "GlassBoard-Source");
					return;
				}
			}
			else
			{
				stored = FeatureUi.StoreIcon(dialog.FileName);
			}
			Prefs.SystemIconImages[kind] = stored;
			Prefs.SystemIconGlyphs.Remove(kind);
			Save();
			Dock.Refresh(capture: false, animate: false);
		}
		catch (Exception ex)
		{
			System.Windows.MessageBox.Show("无法加载该图片。\n\n" + ex.Message, "GlassBoard-Source");
		}
	}

	public void Launch(Entry entry)
	{
		try
		{
			Store.Trace("LAUNCH diag begin path=" + entry.Path + " exists=" + File.Exists(entry.Path) + " target=" + entry.LaunchTarget);
			// 用户点击图标 = 已看到该应用：按任务栏惯例熄灭其通知红点。
			// QQ 等应用把已读通知长期留在通知中心，不能只靠系统事件熄灭。
			try
			{
				NotificationCenter.ClearEntry(entry?.Path ?? "");
			}
			catch
			{
			}
			if (SystemPlaces.IsComputer(entry))
			{
				Native.Computer();
				Board.CollapseSmooth();
				return;
			}
			if (RecycleBin.IsEntry(entry))
			{
				Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder")
				{
					UseShellExecute = true
				});
				Board.CollapseSmooth();
				return;
			}
			// 导入时已记录真实目标：优先用 LaunchTarget 启动，源 lnk 删除/移动后也不会失效。
			string launchPath = entry.Path;
			string launchArgs = "";
			if (!string.IsNullOrWhiteSpace(entry.LaunchTarget) && (File.Exists(entry.LaunchTarget) || Directory.Exists(entry.LaunchTarget)))
			{
				launchPath = entry.LaunchTarget;
				launchArgs = entry.LaunchArguments ?? "";
			}
			if (!File.Exists(launchPath) && !Directory.Exists(launchPath))
			{
				AskRemoveEntry(entry);
				return;
			}
			Store.Trace("LAUNCH diag pre-activate path=" + entry.Path + " isFolder=" + entry.IsFolder);
			if (entry.IsFolder || Directory.Exists(entry.Path) || !RunningWindows.Activate(entry))
			{
				Store.Trace("LAUNCH diag activate-false-or-folder path=" + entry.Path);
				// 冷却保护：启动器类入口（汽水音乐等）主程序窗口与入口路径不同，
				// 激活判定失败但 12 秒内刚启动过且进程仍在 → 不再重复拉起。
				Store.Trace("LAUNCH diag pre-cooldown recent=" + RunningWindows.RecentlyLaunched(entry.Path) + " pids=" + RunningWindows.ActiveLaunchPids(entry.Path).Count);
				if (RunningWindows.RecentlyLaunched(entry.Path) && RunningWindows.ActiveLaunchPids(entry.Path).Count > 0)
				{
					Store.Trace("LAUNCH cooldown path=" + entry.Path);
					Board.CollapseSmooth();
					return;
				}
				Store.Trace("LAUNCH diag start path=" + launchPath);
				Process process = Process.Start(new ProcessStartInfo(launchPath)
				{
					UseShellExecute = true,
					Arguments = launchArgs
				});
				// 记录本次启动的进程：窗口路径匹配失败（提权/UWP/启动器转主程序）时，
				// 用它兜底实现"再点 Dock 图标最小化"。
				Store.Trace("LAUNCH diag started " + (process != null ? "ok" : "NULL"));
				if (process != null)
				{
					try
					{
						RunningWindows.NoteLaunch(entry.Path, process.Id, process.ProcessName);
					}
					catch
					{
					}
				}
				// 新进程窗口"显示但不激活"问题（微信 4.0 等：启动过渡窗不抢前台，
				// 用户点击弹窗无反应，必须去托盘再点一次才会激活）：
				// 后台轮询等"主窗尺寸"窗口出现，出现后延迟稳定确认，再走统一恢复/前台链补一次激活。
				// 过滤启动过渡窗（微信 4.0 的 176x199 空白过渡窗等）：尺寸不足 400x300 的不激活。
				Entry launched = entry;
				Task.Run(delegate
				{
					try
					{
						for (int wait = 0; wait < 32; wait++)
						{
							Thread.Sleep(250);
							List<RunningWindow> wins = RunningWindows.For(launched);
							if (wins.Count == 0)
							{
								continue;
							}
							RunningWindow main = wins.FirstOrDefault(delegate (RunningWindow w)
							{
								return RunningWindows.IsWindowVisible(w.Handle) && !RunningWindows.IsIconic(w.Handle) && RunningWindows.IsMainWindowSize(w.Handle);
							});
							if (main == null)
							{
								continue;
							}
							// 稳定确认：过渡窗常闪现后即隐藏，等 600ms 再验证一次仍在可见状态。
							IntPtr mainHandle = main.Handle;
							Thread.Sleep(600);
							if (!RunningWindows.IsWindowVisible(mainHandle) || RunningWindows.IsIconic(mainHandle))
							{
								continue;
							}
							RunningWindows.ActivateHandle(mainHandle);
							Store.Trace("LAUNCH delayed-activate path=" + launched.Path + " hwnd=" + mainHandle.ToInt64());
							return;
						}
					}
					catch (Exception ex)
					{
						Store.LogError("Controller.Launch.WaitWindow", ex);
					}
				});
			}
			Board.CollapseSmooth();
		}
		catch (Exception ex)
		{
			Store.Trace("LAUNCH diag error path=" + entry.Path + " msg=" + ex.Message);
			AskRemoveEntry(entry);
		}
	}

	// 入口失效处理：源文件与目标位置都不存在时，询问是否移除入口
	private void AskRemoveEntry(Entry entry)
	{
		try
		{
			System.Windows.MessageBoxResult result = System.Windows.MessageBox.Show(
				"无法打开「" + entry.Name + "」。\n\n入口对应的文件可能已被移动或删除。\n\n是否从 Dock 与大面板移除该入口？",
				"GlassBoard", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
			if (result == System.Windows.MessageBoxResult.Yes)
			{
				RemovalRules.Remember(Prefs, entry);
				Prefs.Apps.Remove(entry);
				Prefs.Normalize();
				Save();
				Refresh();
				Board.SetStatus("已移除入口「" + entry.Name + "」");
			}
		}
		catch (Exception ex)
		{
			Store.LogError("Controller.AskRemoveEntry", ex);
		}
	}

	public void Add(IEnumerable<string> paths, bool manual = true, string targetGroup = null)
	{
		// 手动拖入面板时，跟随当前分组视图；已有入口直接移到该分组（唯一归属）
		if (manual && targetGroup == null && Board.IsVisible)
		{
			targetGroup = Board.CurrentGroup;
		}
		if (!manual)
		{
			MigrateRemovalIdentities();
		}
		BoardEditState before = BeginBoardEdit();
		int num = 0;
		HashSet<string> addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (string path2 in paths)
		{
			string path = EntryPathRules.Normalize(path2);
			if ((!File.Exists(path) && !Directory.Exists(path)) || !LayoutRules.AllowImport(path, Prefs.Removed, manual))
			{
				continue;
			}
			Entry entry = Prefs.Apps.FirstOrDefault((Entry a) => string.Equals(EntryPathRules.Normalize(a.Path), path, StringComparison.OrdinalIgnoreCase));
			if (entry != null)
			{
				if (manual && targetGroup != null && targetGroup != "全部")
				{
					num += FeatureRules.Move(Prefs, new string[1] { entry.Path }, targetGroup);
				}
				continue;
			}
			Entry entry2 = new Entry
			{
				Name = EntryPathRules.Name(path),
				Path = path,
				IsFolder = Directory.Exists(path)
			};
			LaunchInfoService.Enrich(entry2);
			// 非手动导入（桌面读取）也收录文件夹与文档/媒体文件——桌面文件夹、图片等都能进面板
			if (manual || ((LaunchInfoService.Primary(entry2) || entry2.IsFolder || DocumentRules.Supported(entry2.Path)) && !RemovalRules.Blocked(Prefs, entry2) && !Prefs.Apps.Any((Entry a) => RemovalRules.Same(a, entry2))))
			{
				if (manual)
				{
					RemovalRules.Forget(Prefs, entry2);
				}
				// 手动拖入：跟随当前分组；桌面自动读取：自动识别分组（识别不出 = 未分组）
				entry2.Group = FeatureRules.ImportGroup(Prefs, entry2, manual ? targetGroup : null);
				Prefs.Apps.Add(entry2);
				if (manual)
				{
					addedPaths.Add(path);
				}
				num++;
			}
		}
		if (num > 0)
		{
			EndBoardEdit(before, "添加入口");
			if (manual)
			{
				Refresh(addedPaths.Count > 0 ? addedPaths : null);
			}
			else
			{
				// 桌面自动导入：轻量刷新——新入口未固定到 Dock，跳过 Dock.Refresh/RefreshWidgets，
				// 只同步分组并重建面板磁贴，避免与面板开启动画抢 UI 线程造成抽帧
				Board.SyncGroups();
				Board.Render();
			}
		}
	}

	// 批量移动入口分组：from=当前分组视图，"全部"=按未分组补加成员
	public void TransferEntries(string[] paths, string from, string to)
	{
		BoardEditState before = BeginBoardEdit();
		int num = FeatureRules.Transfer(Prefs, paths, from, to);
		EndBoardEdit(before, "移动分组");
		Board.FinishSelection();
		Refresh();
		Board.SetStatus("已处理 " + num + " 个入口 · 可按 Ctrl+Z 撤销");
	}

	// 移动已有入口到当前分组（图标唯一归属：移入后从原分组消失）
	public void AddExistingToGroup(string group)
	{
		if (group == "全部")
		{
			return;
		}
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Window w = FeatureUi.Dialog("移动已有图标到「" + group + "」", Board, 680.0, 620.0);
			DockPanel dockPanel = new DockPanel
			{
				Margin = new Thickness(22.0)
			};
			w.Content = dockPanel;
			StackPanel stackPanel = new StackPanel();
			DockPanel.SetDock(stackPanel, System.Windows.Controls.Dock.Top);
			dockPanel.Children.Add(stackPanel);
			stackPanel.Children.Add(new TextBlock
			{
				Text = "图标只属于一个分组",
				FontSize = 18.0,
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
			});
			stackPanel.Children.Add(new TextBlock
			{
				Text = ((group == "未分组") ? "选择后会移回未分组。" : "移入后图标只属于本分组，原分组中不再出现。"),
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
			});
			System.Windows.Controls.TextBox query = new System.Windows.Controls.TextBox
			{
				MinHeight = 38.0,
				ToolTip = "搜索已有软件",
				Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
			};
			stackPanel.Children.Add(query);
			WrapPanel wrapPanel = new WrapPanel();
			DockPanel.SetDock(wrapPanel, System.Windows.Controls.Dock.Bottom);
			dockPanel.Children.Add(wrapPanel);
			System.Windows.Controls.ListBox list = new System.Windows.Controls.ListBox
			{
				Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
			};
			dockPanel.Children.Add(list);
			List<Entry> candidates = Prefs.Apps.Where((Entry a) => !FeatureRules.InGroup(a, group)).ToList();
			HashSet<string> selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			Action fill = () =>
			{
				list.Items.Clear();
				foreach (Entry item in candidates.Where((Entry a) => LayoutRules.Matches(a.Name, query.Text.Trim())))
				{
					Entry entry = item;
					System.Windows.Controls.CheckBox checkBox = new System.Windows.Controls.CheckBox
					{
						Content = entry.Name + "  路  " + string.Join(" / ", FeatureRules.Memberships(entry)),
						IsChecked = selected.Contains(entry.Path),
						Margin = new Thickness(7.0),
						ToolTip = entry.Path
					};
					checkBox.Checked += (object ss, RoutedEventArgs ee) =>
					{
						selected.Add(entry.Path);
					};
					checkBox.Unchecked += (object ss, RoutedEventArgs ee) =>
					{
						selected.Remove(entry.Path);
					};
					list.Items.Add(checkBox);
				}
			};
			query.TextChanged += (object ss, TextChangedEventArgs ee) =>
			{
				fill();
			};
			wrapPanel.Children.Add(FeatureUi.Button("全选结果", () =>
			{
				foreach (Entry item2 in candidates.Where((Entry a) => LayoutRules.Matches(a.Name, query.Text.Trim())))
				{
					selected.Add(item2.Path);
				}
				fill();
			}));
			wrapPanel.Children.Add(FeatureUi.Button("取消全选", () =>
			{
				selected.Clear();
				fill();
			}));
			wrapPanel.Children.Add(FeatureUi.Button("移入本组", () =>
			{
				BoardEditState before = BeginBoardEdit();
				int num = FeatureRules.Move(Prefs, selected, group);
				EndBoardEdit(before, "移动已有图标");
				Refresh();
				Board.ClearSearch();
				Board.SetStatus("已移动 " + num + " 个已有图标到「" + group + "」");
				w.Close();
			}));
			wrapPanel.Children.Add(FeatureUi.Button("关闭", () =>
			{
				w.Close();
			}));
			fill();
			w.ShowDialog();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	// 一键识别未分组软件（写 LearnedGroups 记忆，手动分组保留）
	public void AutoGroupApps(Window owner = null)
	{
		BoardEditState before = BeginBoardEdit();
		AutoGroupRules.ReloadCatalog();
		foreach (Entry item in Prefs.Apps.Where((Entry a) => FeatureRules.GroupName(a) == "未分组"))
		{
			LaunchInfoService.Enrich(item);
		}
		int num = AutoGroupRules.ApplyUnassigned(Prefs);
		EndBoardEdit(before, "自动分组");
		Refresh();
		int num2 = Prefs.Apps.Count((Entry a) => FeatureRules.GroupName(a) == "未分组");
		System.Windows.MessageBox.Show(owner ?? OwnerWindow, "已自动分组 " + num + " 个软件。\n还有 " + num2 + " 个未识别（文件夹、媒体文件与暂未收录的软件不自动分组），可手动拖动到分组。已有手动分组已保留。", "GlassBoard");
	}

	public void ManageGroups(Window owner = null)
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Window w = FeatureUi.Dialog("软件分组", owner ?? OwnerWindow, 520.0, 450.0);
			DockPanel dockPanel = new DockPanel
			{
				Margin = new Thickness(22.0)
			};
			w.Content = dockPanel;
			WrapPanel wrapPanel = new WrapPanel();
			DockPanel.SetDock(wrapPanel, System.Windows.Controls.Dock.Bottom);
			dockPanel.Children.Add(wrapPanel);
			System.Windows.Controls.ListBox list = new System.Windows.Controls.ListBox
			{
				Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
			};
			dockPanel.Children.Add(list);
			Action reload = () =>
			{
				string text = list.SelectedItem as string;
				list.ItemsSource = null;
				list.ItemsSource = Prefs.Groups.ToList();
				if (text != null)
				{
					list.SelectedItem = text;
				}
			};
			reload();
			wrapPanel.Children.Add(FeatureUi.Button("新增", () =>
			{
				string name = FeatureUi.Ask(w, "新分组名称");
				if (name != null)
				{
					if (name == "全部" || name == "未分组" || name.Length > 32 || Prefs.Groups.Any((string g) => g.Equals(name, StringComparison.CurrentCultureIgnoreCase)))
					{
						System.Windows.MessageBox.Show(w, "名称重复、过长或属于内置分类。");
					}
					else
					{
						BoardEditState before = BeginBoardEdit();
						Prefs.Groups.Add(name);
						EndBoardEdit(before, "新增分组");
						Refresh();
						reload();
					}
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("改名", () =>
			{
				if (list.SelectedItem is string text)
				{
					string text2 = FeatureUi.Ask(w, "分组改名", text);
					if (text2 != null)
					{
						try
						{
							if (text2.Length > 32)
							{
								throw new ArgumentException("名称最多 32 个字");
							}
							BoardEditState before = BeginBoardEdit();
							FeatureRules.RenameGroup(Prefs, text, text2);
							EndBoardEdit(before, "重命名分组");
							Refresh();
							reload();
						}
						catch (Exception ex)
						{
							System.Windows.MessageBox.Show(w, ex.Message);
						}
					}
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("删除分组", () =>
			{
				if (list.SelectedItem is string text && System.Windows.MessageBox.Show(w, "删除分组「" + text + "」？入口保留并移到未分组。", "GlassBoard", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
				{
					BoardEditState before = BeginBoardEdit();
					FeatureRules.DeleteGroup(Prefs, text);
					EndBoardEdit(before, "删除分组");
					Refresh();
					reload();
				}
			}));
			w.ShowDialog();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public void Choose()
	{
		Board.ModalBusy = true;
		try
		{
			new BatchAddWindow(this).ShowDialog();
		}
		finally
		{
			Board.ModalBusy = false;
		}
	}

	public void AddFromAnywhere()
	{
		Toggle(force: true);
		Choose();
	}

	public void Opacity(double percent)
	{
		Prefs.OpacityPercent = LayoutRules.GlassOpacity(percent);
		Board.SetGlassOpacity(Prefs.OpacityPercent.Value);
	}

	public void Remove(Entry a)
	{
		RemoveMany(new string[1] { a.Path });
	}

	// 老用户迁移：旧版本把回收站/此电脑作为面板入口补进 Apps；新版本这两项不再进面板
	// （此电脑归 Dock 开关管理，回收站归 Dock 独立开关管理），启动时从 Apps 移除一次。
	private void EnsureSystemEntries()
	{
		try
		{
			bool changed = false;
			for (int i = Prefs.Apps.Count - 1; i >= 0; i--)
			{
				Entry a = Prefs.Apps[i];
				if (a == null)
				{
					continue;
				}
				if (string.Equals(a.Path, RecycleBin.Clsid, StringComparison.OrdinalIgnoreCase) || string.Equals(a.Path, SystemPlaces.ComputerClsid, StringComparison.OrdinalIgnoreCase))
				{
					Prefs.Apps.RemoveAt(i);
					changed = true;
				}
			}
			if (changed && persistConfiguration)
			{
				Save();
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 拖文件到回收站：送入系统回收站（可恢复）
	public int DeleteToRecycleBin(string[] paths)
	{
		int num = RecycleBin.Delete(paths);
		Board.SetStatus((num > 0) ? ("已删除 " + num + " 项到回收站，可在回收站恢复") : "未找到可删除的文件");
		return num;
	}

	public void RemoveMany(IEnumerable<string> paths)
	{
		HashSet<string> targets = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
		targets.RemoveWhere((string path) => !Prefs.Apps.Any((Entry a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)));
		int num = Prefs.Apps.Count((Entry a) => targets.Contains(a.Path));
		if (num == 0)
		{
			return;
		}
		Board.ModalBusy = true;
		try
		{
			string messageBoxText = "移除已选的 " + num + " 个入口？\n本次从面板与 Dock 移除，原软件和磁盘文件保留。\n移除后可点击「撤销」。";
			if ((Board.IsVisible ? System.Windows.MessageBox.Show(Board, messageBoxText, "GlassBoard-Source", MessageBoxButton.YesNo) : System.Windows.MessageBox.Show(messageBoxText, "GlassBoard-Source", MessageBoxButton.YesNo)) != MessageBoxResult.Yes)
			{
				return;
			}
			foreach (Entry item in Prefs.Apps.Where((Entry a) => targets.Contains(a.Path)))
			{
				LaunchInfoService.Enrich(item);
			}
			BoardEditState before = BeginBoardEdit();
			EntryRules.Remove(Prefs, targets);
			EndBoardEdit(before, "移除入口");
			Board.FinishSelection();
			Refresh();
			Board.SetStatus("已移除 " + num + " 个入口 · 可撤销本次移除");
		}
		finally
		{
			Board.ModalBusy = false;
		}
	}

	public void UndoRemoval()
	{
		UndoBoard();
	}

	// 拖入口（面板磁贴等）到 Dock 回收站：直接从面板与 Dock 移除入口（可撤销），不弹确认框。
	// 与 RemoveMany 的区别：拖拽到回收站本身已是明确删除意图，走静默+历史记录路径。
	public int RemoveEntryPathsForRecycle(IEnumerable<string> paths)
	{
		HashSet<string> targets = new HashSet<string>(paths ?? new string[0], StringComparer.OrdinalIgnoreCase);
		targets.RemoveWhere((string path) => !Prefs.Apps.Any((Entry a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)));
		int num = Prefs.Apps.Count((Entry a) => targets.Contains(a.Path));
		if (num == 0)
		{
			return 0;
		}
		try
		{
			foreach (Entry item in Prefs.Apps.Where((Entry a) => targets.Contains(a.Path)))
			{
				LaunchInfoService.Enrich(item);
			}
			BoardEditState before = BeginBoardEdit();
			EntryRules.Remove(Prefs, targets);
			EndBoardEdit(before, "拖到回收站移除入口");
			Refresh();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			return 0;
		}
		return num;
	}

	public void Pin(Entry a)
	{
		if (!a.Pinned && Prefs.Apps.Count((Entry x) => x.Pinned) >= 30)
		{
			System.Windows.MessageBox.Show("最多固定 30 个入口。请先取消一个固定。", "GlassBoard-Source");
			return;
		}
		BoardEditState before = BeginBoardEdit();
		a.Pinned = !a.Pinned;
		EndBoardEdit(before, "调整 Dock 固定");
		Refresh(a.Pinned ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			a.Path
		} : null);
	}

	private static IEnumerable<string> Shortcuts(string root)
	{
		if (!Directory.Exists(root))
		{
			yield break;
		}
		Stack<string> pending = new Stack<string>();
		pending.Push(root);
		int count = 0;
		while (pending.Count > 0 && count < 2500)
		{
			string path = pending.Pop();
			string[] files;
			string[] dirs;
			try
			{
				files = Directory.GetFiles(path);
				dirs = Directory.GetDirectories(path);
			}
			catch (Exception ex)
			{
				Store.LogError("Controller.Shortcuts.GetFiles", ex);
				continue;
			}
			string[] array = files;
			foreach (string text in array)
			{
				switch (Path.GetExtension(text).ToLowerInvariant())
				{
				case ".lnk":
				case ".appref-ms":
				case ".url":
					if (StartupEntryRules.Candidate(text))
					{
						count++;
						yield return text;
					}
					break;
				}
			}
			string[] array2 = dirs;
			foreach (string text2 in array2)
			{
				try
				{
					if ((File.GetAttributes(text2) & FileAttributes.ReparsePoint) == 0)
					{
						pending.Push(text2);
					}
				}
				catch (Exception ex)
				{
					Store.LogError("Controller.Shortcuts.GetAttributes", ex);
				}
			}
		}
	}

	// 桌面图标排序权重：软件/快捷方式最前 → 文件夹 → 文档与媒体 → 其他文件
	private static int ImportRank(string path)
	{
		string ext = Path.GetExtension(path).ToLowerInvariant();
		if (ext == ".lnk" || ext == ".url" || ext == ".appref-ms" || ext == ".exe" || ext == ".bat" || ext == ".cmd")
		{
			return 0;
		}
		if (Directory.Exists(path))
		{
			return 1;
		}
		if (DocumentRules.Supported(path))
		{
			return 2;
		}
		return 3;
	}

	public async void Import()
	{
		if (importing)
		{
			return;
		}
		importing = true;
		Board.SetStatus("正在读取桌面…");
		try
		{
			// 首次导入只读桌面：快捷方式（.lnk/.url/.appref-ms）、文件夹与普通文件全部收录，
			// 排序 = 软件/快捷方式 → 文件夹 → 文档与媒体 → 其他文件，组内按中文拼音排序。
			string[] paths = await Task.Run(() =>
			{
				List<string> collected = new List<string>();
				string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
				string commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
				foreach (string root in new string[2] { desktop, commonDesktop }.Where((string r) => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
				{
					if (!Directory.Exists(root))
					{
						continue;
					}
					foreach (string child in Directory.GetFileSystemEntries(root))
					{
						try
						{
							string ext = Path.GetExtension(child).ToLowerInvariant();
							if (ext == ".lnk" || ext == ".appref-ms" || ext == ".url")
							{
								if (StartupEntryRules.Candidate(child))
								{
									collected.Add(child);
								}
							}
							else if (Directory.Exists(child) || File.Exists(child))
							{
								collected.Add(child);
							}
						}
						catch
						{
						}
					}
				}
				return collected.Distinct(StringComparer.OrdinalIgnoreCase)
					.OrderBy((string p) => ImportRank(p))
					.ThenBy((string p) => Path.GetFileNameWithoutExtension(p), StringComparer.Create(new CultureInfo("zh-CN"), ignoreCase: true))
					.ToArray();
			});
			if (ShuttingDown)
			{
				return;
			}
			int count = Prefs.Apps.Count;
			Add(paths, manual: false);
			Prefs.Imported = true;
			if (!Prefs.Apps.Any((Entry a) => a.Pinned))
			{
				string[] common = new string[12]
				{
					"edge", "chrome", "firefox", "微信", "wechat", "qq", "steam", "blender", "maya", "剪映",
					"capcut", "code"
				};
				foreach (Entry item in Prefs.Apps.Where((Entry a) => common.Any((string k) => a.Name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)).Take(7))
				{
					item.Pinned = true;
				}
			}
			Refresh();
			Board.SetStatus("已导入 " + (Prefs.Apps.Count - count) + " 个入口 · 可拖入其他软件");
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			Board.SetStatus("导入失败，可使用右上角添加");
		}
		finally
		{
			importing = false;
		}
	}

	// 每次启动补收桌面新增的文件夹 / 图片 / 文档（幂等：已存在跳过、已移除的不再加回）
	private async void SyncDesktop()
	{
		if (importing)
		{
			return;
		}
		importing = true;
		try
		{
			string[] paths = await Task.Run(() =>
			{
				List<string> collected = new List<string>();
				string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
				string commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
				foreach (string root in new string[2] { desktop, commonDesktop }.Where((string r) => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
				{
					if (!Directory.Exists(root))
					{
						continue;
					}
					foreach (string child in Directory.GetFileSystemEntries(root))
					{
						try
						{
							string ext = Path.GetExtension(child).ToLowerInvariant();
							if (ext == ".lnk" || ext == ".url" || ext == ".appref-ms")
							{
								continue;
							}
							if (Directory.Exists(child) || (File.Exists(child) && DocumentRules.Supported(child)))
							{
								collected.Add(child);
							}
						}
						catch (Exception ex)
						{
							Store.LogError("Controller.SyncDesktop.Enumerate", ex);
						}
					}
				}
				return collected.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
			});
			if (ShuttingDown)
			{
				return;
			}
			Add(paths, manual: false);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		finally
		{
			importing = false;
		}
	}

	public System.Windows.Controls.ContextMenu Menu(Entry a, string tint = "", int opacityPercent = 100)
	{
		System.Windows.Controls.ContextMenu menu = MenuTheme.Create(Prefs.Light, Prefs.Dock.Accent, tint, opacityPercent);
		Action<string, Action> action = (string title, Action action2) =>
		{
			System.Windows.Controls.MenuItem menuItem3 = new System.Windows.Controls.MenuItem
			{
				Header = title
			};
			menuItem3.Click += (object s, RoutedEventArgs e) =>
			{
				// 先收起菜单、下一帧再执行动作：动作里弹出的确认框/新窗口若在菜单关闭前
				// 弹出，会被置顶的 ContextMenu 遮住，表现为"点了没反应"。
				menu.IsOpen = false;
				Dock.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(action2));
			};
			menu.Items.Add(menuItem3);
		};
		action("打开", () =>
		{
			Launch(a);
		});
		action("批量导入…", () =>
		{
			Choose();
		});
		action("打开文件所在位置", () =>
		{
			try
			{
				FileShellActions.Location(a);
			}
			catch (Exception ex)
			{
				System.Windows.MessageBox.Show(ex.Message, "GlassBoard-Source");
			}
		});
		action("文件属性", () =>
		{
			try
			{
				FileShellActions.Properties(a.Path);
			}
			catch (Exception ex)
			{
				System.Windows.MessageBox.Show(ex.Message, "GlassBoard-Source");
			}
		});
		action("系统右键菜单（管理员运行等）", () =>
		{
			Dock.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
			{
				ShellContextMenu.ShowAtCursor(a.Path, Dock);
			}));
		});
		action(a.Pinned ? "取消 Dock 固定" : "固定到 Dock", () =>
		{
			Pin(a);
		});
		action("前移一位", () =>
		{
			int num = Prefs.Apps.IndexOf(a);
			if (num > 0)
			{
				Prefs.Apps.RemoveAt(num);
				Prefs.Apps.Insert(num - 1, a);
				Refresh();
			}
		});
		action("后移一位", () =>
		{
			int num = Prefs.Apps.IndexOf(a);
			if (num < Prefs.Apps.Count - 1)
			{
				Prefs.Apps.RemoveAt(num);
				Prefs.Apps.Insert(num + 1, a);
				Refresh();
			}
		});
		action("修改名称与图标", () =>
		{
			Customize(a);
		});
		action("移除入口", () =>
		{
			Remove(a);
		});
		return menu;
	}

	public System.Windows.Controls.ContextMenu DockMenu(Entry a)
	{
		System.Windows.Controls.ContextMenu menu = MenuTheme.Create(Prefs.Light, Prefs.Dock.Accent, Prefs.Dock.Material.Tint, (int)Prefs.Dock.OpacityPercent);
		// 菜单内容在 Opened 时用后台维护的窗口快照填充——构建全程零 Shell 调用、零同步扫描，右键即开不卡顿
		menu.Opened += (object s, RoutedEventArgs e) =>
		{
			Stopwatch timer = Stopwatch.StartNew();
			FillDockMenu(menu, a);
			timer.Stop();
			Store.Trace("DOCKMENU fill ms=" + timer.ElapsedMilliseconds + " entry=" + a.Name);
		};
		return menu;
	}

	private void FillDockMenu(System.Windows.Controls.ContextMenu menu, Entry a)
	{
		menu.Items.Clear();
		void add(string title, Action action2)
		{
			System.Windows.Controls.MenuItem item = new System.Windows.Controls.MenuItem
			{
				Header = title
			};
			item.Click += (object s, RoutedEventArgs e) =>
			{
				menu.IsOpen = false;
				Dock.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(action2));
			};
			menu.Items.Add(item);
		}

		// 菜单来源按运行状态区分：运行中 → 任务栏式窗口菜单置顶；未运行 → 启动与管理菜单。
		// 文件/快捷方式的 Shell 菜单（管理员运行等）只作为最底部的懒加载子菜单，不再冒充任务栏菜单。
		List<RunningWindow> list = RunningWindows.For(a);
		if (list.Count > 0)
		{
			// —— 任务栏式窗口区（置顶）：一窗一行，行内有 还原/最小化/最大化/关闭 子菜单 ——
			foreach (RunningWindow item in list)
			{
				RunningWindow window = item;
				System.Windows.Controls.MenuItem menuItem = new System.Windows.Controls.MenuItem
				{
					Header = WindowLabel(window),
					ToolTip = window.Title
				};
				menuItem.Click += (object ss, RoutedEventArgs ee) =>
				{
					menu.IsOpen = false;
					RunningWindows.ActivateHandle(window.Handle);
				};
				FillWindowOps(menuItem, window);
				menu.Items.Add(menuItem);
			}
			add("关闭所有窗口", () =>
			{
				RunningWindows.CloseAll(a);
			});
			menu.Items.Add(new Separator());
			add("打开新窗口", () =>
			{
				NewInstance(a);
			});
		}
		else
		{
			add("打开", () =>
			{
				Launch(a);
			});
		}
		if (!a.IsFolder && !Directory.Exists(a.Path))
		{
			add("打开文件所在位置", () =>
			{
				try
				{
					FileShellActions.Location(a);
				}
				catch (Exception ex)
				{
					System.Windows.MessageBox.Show(ex.Message, "GlassBoard-Source");
				}
			});
			add("文件属性", () =>
			{
				try
				{
					FileShellActions.Properties(a.Path);
				}
				catch (Exception ex)
				{
					System.Windows.MessageBox.Show(ex.Message, "GlassBoard-Source");
				}
			});
		}
		menu.Items.Add(new Separator());
		System.Windows.Controls.MenuItem addNew = new System.Windows.Controls.MenuItem
		{
			Header = "添加程序 / 文件 / 文件夹"
		};
		System.Windows.Controls.MenuItem file = new System.Windows.Controls.MenuItem
		{
			Header = "添加软件 / 文件 / 快捷方式…"
		};
		file.Click += (object s, RoutedEventArgs e) =>
		{
			ChooseDockFiles();
		};
		addNew.Items.Add(file);
		System.Windows.Controls.MenuItem folder = new System.Windows.Controls.MenuItem
		{
			Header = "添加文件夹…"
		};
		folder.Click += (object s, RoutedEventArgs e) =>
		{
			ChooseDockFolder();
		};
		addNew.Items.Add(folder);
		menu.Items.Add(addNew);
		add("修改名称与图标", () =>
		{
			Customize(a);
		});
		menu.Items.Add(new Separator());
		add("从 Dock 移除", () =>
		{
			Pin(a);
		});

		// —— 文件菜单（管理员运行 / 属性 / 杀软扫描等）：懒加载子菜单，位于最底部，与任务栏式菜单严格区分 ——
		System.Windows.Controls.MenuItem shell = new System.Windows.Controls.MenuItem
		{
			Header = "文件菜单（管理员运行等）"
		};
		shell.Items.Add(new System.Windows.Controls.MenuItem
		{
			Header = "正在加载…",
			IsEnabled = false
		});
		shell.SubmenuOpened += (object s, RoutedEventArgs e) =>
		{
			if (shell.Tag != null)
			{
				return;
			}
			shell.Tag = true;
			LoadShellMenu(shell, a.Path);
		};
		menu.Items.Add(shell);
	}

	// 任务栏式「打开新窗口」：绕过激活逻辑，直接启动一个新实例。
	private void NewInstance(Entry entry)
	{
		try
		{
			Process process = Process.Start(new ProcessStartInfo(entry.Path)
			{
				UseShellExecute = true
			});
			if (process != null)
			{
				try
				{
					RunningWindows.NoteLaunch(entry.Path, process.Id, process.ProcessName);
				}
				catch
				{
				}
			}
		}
		catch (Exception ex)
		{
			System.Windows.MessageBox.Show("无法打开「" + entry.Name + "」。\n入口可能已移动或卸载。\n\n" + ex.Message, "GlassBoard-Source");
		}
	}

	// 给窗口菜单项挂 还原/最小化/最大化/关闭 子菜单（含快捷键提示样式：纯状态判定，无重活）
	private static void FillWindowOps(System.Windows.Controls.MenuItem menuItem, RunningWindow window)
	{
		void op(string title, Action action2)
		{
			System.Windows.Controls.MenuItem item = new System.Windows.Controls.MenuItem
			{
				Header = title
			};
			item.Click += (object s, RoutedEventArgs e) =>
			{
				action2();
			};
			menuItem.Items.Add(item);
		}
		if (RunningWindows.IsMinimized(window.Handle))
		{
			op("还原", () => RunningWindows.Restore(window.Handle));
		}
		else
		{
			op("最小化", () => RunningWindows.Minimize(window.Handle));
		}
		if (RunningWindows.IsMaximized(window.Handle))
		{
			op("还原", () => RunningWindows.Restore(window.Handle));
		}
		else
		{
			op("最大化", () => RunningWindows.Maximize(window.Handle));
		}
		op("关闭窗口", () => RunningWindows.Close(window.Handle));
	}

	// 首次展开「系统右键菜单」时后台构建原生菜单模型，完成后无缝替换占位项
	private void LoadShellMenu(System.Windows.Controls.MenuItem shell, string path)
	{
		Stopwatch timer = Stopwatch.StartNew();
		IntPtr hwnd = new WindowInteropHelper(Dock).Handle;
		ShellContextMenu.BuildAsync(path, delegate(List<ShellMenuEntry> model)
		{
			timer.Stop();
			Store.Trace("SHELLMENU ready ms=" + timer.ElapsedMilliseconds + " items=" + model.Count + " path=" + path);
			Dock.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
			{
				if (!shell.IsSubmenuOpen)
				{
					return;
				}
				shell.Items.Clear();
				foreach (ShellMenuEntry item in model)
				{
					shell.Items.Add(RenderShellEntry(item, path, hwnd));
				}
			}));
		}, delegate
		{
			timer.Stop();
			Store.Trace("SHELLMENU failed ms=" + timer.ElapsedMilliseconds + " path=" + path);
			Dock.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
			{
				if (!shell.IsSubmenuOpen)
				{
					return;
				}
				shell.Items.Clear();
				shell.Items.Add(new System.Windows.Controls.MenuItem
				{
					Header = "原生菜单不可用",
					IsEnabled = false
				});
			}));
		});
	}

	// 原生菜单模型 → WPF 菜单项（递归子菜单；命令在宿主线程执行）
	private static System.Windows.Controls.Control RenderShellEntry(ShellMenuEntry item, string path, IntPtr hwnd)
	{
		if (item.Separator)
		{
			return new Separator();
		}
		System.Windows.Controls.MenuItem menuItem = new System.Windows.Controls.MenuItem
		{
			Header = item.Text,
			IsEnabled = !item.Disabled,
			IsCheckable = item.Checked,
			IsChecked = item.Checked
		};
		if (item.Sub != null && item.Sub.Count > 0)
		{
			foreach (ShellMenuEntry sub in item.Sub)
			{
				menuItem.Items.Add(RenderShellEntry(sub, path, hwnd));
			}
		}
		menuItem.Click += (object s, RoutedEventArgs e) =>
		{
			menuItem.IsEnabled = false;
			ShellContextMenu.InvokeAsync(path, item.Id, hwnd);
		};
		return menuItem;
	}

	internal static ToggleButton VisibilitySwitch()
	{
		ToggleButton toggleButton = new ToggleButton
		{
			Width = 50.0,
			Height = 26.0,
			Cursor = System.Windows.Input.Cursors.Hand,
			VerticalAlignment = VerticalAlignment.Center
		};
		FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(typeof(Border));
		frameworkElementFactory.Name = "Track";
		frameworkElementFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(13.0));
		frameworkElementFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(System.Windows.Media.Color.FromRgb(83, 87, 99)));
		FrameworkElementFactory frameworkElementFactory2 = new FrameworkElementFactory(typeof(Border));
		frameworkElementFactory2.Name = "Thumb";
		frameworkElementFactory2.SetValue(FrameworkElement.WidthProperty, 20.0);
		frameworkElementFactory2.SetValue(FrameworkElement.HeightProperty, 20.0);
		frameworkElementFactory2.SetValue(FrameworkElement.MarginProperty, new Thickness(3.0));
		frameworkElementFactory2.SetValue(FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Left);
		frameworkElementFactory2.SetValue(Border.CornerRadiusProperty, new CornerRadius(10.0));
		frameworkElementFactory2.SetValue(Border.BackgroundProperty, System.Windows.Media.Brushes.White);
		frameworkElementFactory.AppendChild(frameworkElementFactory2);
		ControlTemplate controlTemplate = new ControlTemplate(typeof(ToggleButton))
		{
			VisualTree = frameworkElementFactory
		};
		Trigger trigger = new Trigger
		{
			Property = ToggleButton.IsCheckedProperty,
			Value = true
		};
		trigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 162, 238)), "Track"));
		trigger.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Right, "Thumb"));
		controlTemplate.Triggers.Add(trigger);
		toggleButton.Template = controlTemplate;
		return toggleButton;
	}

	public void Settings(int selectedPage = -1)
	{
		if (settingsOpen)
		{
			if (settingsWindow != null)
			{
				if (selectedPage >= 0 && settingsTabs != null)
				{
					settingsTabs.SelectedIndex = Math.Max(0, Math.Min(8, selectedPage));
				}
				// 与 Dock 其它图标一致：设置窗口在前台时再点 → 最小化；否则恢复并激活。
				// 显式指定页面（selectedPage>=0）时总是恢复并激活，不做最小化。
				IntPtr handle = new WindowInteropHelper(settingsWindow).Handle;
				if (selectedPage < 0 && handle != IntPtr.Zero && RunningWindows.IsForeground(handle))
				{
					settingsWindow.WindowState = WindowState.Minimized;
					Store.Trace("SETTINGS toggle minimize hwnd=" + handle.ToInt64());
				}
				else
				{
					if (settingsWindow.WindowState == WindowState.Minimized)
					{
						settingsWindow.WindowState = WindowState.Normal;
					}
					settingsWindow.Activate();
					RunningWindows.MarkForeground(handle);
					Store.Trace("SETTINGS toggle activate hwnd=" + handle.ToInt64());
				}
			}
			return;
		}
		settingsOpen = true;
		DispatcherTimer preview = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(100.0)
		};
		DispatcherTimer stateTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(700.0)
		};
		bool flag = false;
		bool cleaned = false;
		bool glassDirty = false;
		// 设置打开前大面板是否开着：关窗后据此决定是否立即重开大面板（及时渲染新样式）
		bool boardWasOpen = false;
		Action cleanup = () =>
		{
			if (cleaned)
			{
				return;
			}
			cleaned = true;
			settingsOpen = false;
			settingsWindow = null;
			settingsTabs = null;
			System.Windows.Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(() =>
			{
				try
				{
					GC.Collect(2, GCCollectionMode.Optimized, false);
					Native.TrimWorkingSet();
				}
				catch (Exception ex)
				{
					Store.Log(ex);
				}
			}));
			RunningWindows.SettingsWindowHandle = IntPtr.Zero;
			preview.Stop();
			stateTimer.Stop();
			Save();
				Store.Trace("GLASS cleanup dirty=" + glassDirty + " unify=" + Prefs.GlobalStyle.Unify + " light=" + Prefs.Light + " op=" + Prefs.OpacityPercent + " dockOp=" + Prefs.Dock.OpacityPercent + " wOp=" + Prefs.Widgets.OpacityPercent + " wMatTint=" + (Prefs.Widgets.Material.Tint ?? ""));
			if (glassDirty)
			{
				ApplyGlobalStyle();
				Dock.SetMaterial(Prefs.Dock.Material);
				Board.SetMaterial(Prefs.BoardMaterial);
				Board.SetGlassOpacity(Prefs.OpacityPercent ?? 72.0);
				Dock.SetGlassOpacity(Prefs.Dock.OpacityPercent);
				Board.SetSurfaceRadius(Prefs.Dock.Radius);
				Board.Render();
			}
			try
			{
				if (!ShuttingDown)
				{
					Dock.Refresh();
					RefreshWidgets();
					widgets?.ApplyGlass();
					// 大面板及时渲染：设置打开前大面板是开着的 → 关窗后立即重开，样式改动当场可见
					if (boardWasOpen)
					{
						Board.Open();
					}
				}
			}
			catch (Exception ex2)
			{
				Store.Log(ex2);
			}
		};
		try
		{
			boardWasOpen = Board.IsVisible;
			Board.HideWithConsent();
			Window w = new Window
			{
				Title = "GlassBoard-Source · 个性化与控制 v" + CurrentVersion,
				Width = Math.Min(940.0, SystemParameters.WorkArea.Width - 40.0),
				Height = Math.Min(790.0, SystemParameters.WorkArea.Height - 50.0),
				MinWidth = 560.0,
				ResizeMode = ResizeMode.CanResize,
				WindowStartupLocation = WindowStartupLocation.CenterScreen,
				Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 30, 38)),
				Foreground = System.Windows.Media.Brushes.White
			};
			Polish.ApplyFont(w);
			settingsWindow = w;
			w.Closed += (object s, EventArgs e) =>
			{
				cleanup();
			};
			Rect workArea = SystemParameters.WorkArea;
			double[] array = SettingsPlacementRules.Vertical(workArea.Top, workArea.Height, Dock.RestingTop, Dock.Height, 790.0);
			w.WindowStartupLocation = WindowStartupLocation.Manual;
			w.Left = workArea.Left + (workArea.Width - w.Width) / 2.0;
			w.Top = array[0];
			w.Height = array[1];
			Polish.Apply(w, light: false);
			Grid grid = new Grid
			{
				Margin = new Thickness(24.0)
			};
			grid.RowDefinitions.Add(new RowDefinition
			{
				Height = GridLength.Auto
			});
			grid.RowDefinitions.Add(new RowDefinition());
			grid.RowDefinitions.Add(new RowDefinition
			{
				Height = GridLength.Auto
			});
			w.Content = grid;
			StackPanel stackPanel = new StackPanel();
			stackPanel.Children.Add(new TextBlock
			{
				Text = "把桌面，变成你的空间",
				FontSize = 25.0,
				Margin = new Thickness(0.0, 0.0, 0.0, 6.0)
			});
			stackPanel.Children.Add(new TextBlock
			{
				Text = "GLASSBOARD  /  个性化、组件与桌面控制",
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 0.0, 0.0, 18.0)
			});
			grid.Children.Add(stackPanel);
			System.Windows.Controls.TabControl tabs = new System.Windows.Controls.TabControl
			{
				Background = System.Windows.Media.Brushes.Transparent,
				BorderThickness = new Thickness(0.0),
				TabStripPlacement = System.Windows.Controls.Dock.Left
			};
			Grid.SetRow(tabs, 1);
			grid.Children.Add(tabs);
			settingsTabs = tabs;
			Func<string, StackPanel> func = (string heading) =>
			{
				Border border = Polish.Section(heading, (heading == "支持创作者") ? "感谢每一份支持，让创作持续生长。" : "调整会即时预览；关闭窗口保留外观与组件设置。", light: false);
				StackPanel stackPanel10 = (StackPanel)border.Child;
				TextElement.SetForeground(stackPanel10, System.Windows.Media.Brushes.White);
				StackPanel stackPanel11 = new StackPanel
				{
					Margin = new Thickness(10.0, 8.0, 0.0, 8.0)
				};
				stackPanel11.Children.Add(border);
				TabItem newItem = new TabItem
				{
					Header = heading,
					Content = new ScrollViewer
					{
						Content = stackPanel11,
						VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
						HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
					}
				};
				tabs.Items.Add(newItem);
				return stackPanel10;
			};
			StackPanel stackPanel2 = func("面板与主题");
			StackPanel stackPanel3 = func("Dock DIY");
			StackPanel stackPanel4 = func("快捷键与开关");
			StackPanel stackPanel5 = func("桌面组件");
			StackPanel stackPanel6 = func("通用");
			StackPanel creatorPage = func("支持创作者");
			StackPanel feedbackPage = func("在线反馈");
			feedbackPage.Children.Add(new TextBlock
			{
				Text = "有想法、想改样式，或发现了 Bug？\n打开在线反馈页直接提交，支持截图（≤2MB），我会通过邮件收到每一条反馈。\n\n小提示：提交问题前，可以先用其他 AI 帮你排查确认，让描述更准确、修复更快。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				FontSize = 14.0,
				LineHeight = 24.0,
				Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
			});
			WrapPanel feedbackButtons = new WrapPanel();
			System.Windows.Controls.Button feedbackOpen = new System.Windows.Controls.Button
			{
				Content = "打开在线反馈页",
				Padding = new Thickness(24.0, 10.0, 24.0, 10.0),
				Cursor = System.Windows.Input.Cursors.Hand
			};
			feedbackOpen.Click += (object s, RoutedEventArgs e) =>
			{
				try
				{
					Process.Start("https://glassboard-feedback.3234243905.workers.dev");
				}
				catch
				{
				}
			};
			System.Windows.Controls.Button feedbackCopy = new System.Windows.Controls.Button
			{
				Content = "复制链接",
				Padding = new Thickness(20.0, 10.0, 20.0, 10.0),
				Margin = new Thickness(10.0, 0.0, 0.0, 0.0),
				Cursor = System.Windows.Input.Cursors.Hand
			};
			feedbackCopy.Click += (object s, RoutedEventArgs e) =>
			{
				try
				{
					System.Windows.Clipboard.SetText("https://glassboard-feedback.3234243905.workers.dev");
					feedbackCopy.Content = "已复制";
				}
				catch
				{
				}
			};
			feedbackButtons.Children.Add(feedbackOpen);
			feedbackButtons.Children.Add(feedbackCopy);
			feedbackPage.Children.Add(feedbackButtons);
			bool creatorLoaded = false;
			Action loadCreator = () =>
			{
				if (!creatorLoaded)
				{
					BuildCreatorSupport(creatorPage, w);
					creatorLoaded = true;
				}
			};
			UpdateNotice.Build(tabs);
			UsageGuide.Build(tabs);
			tabs.SelectionChanged += (object ss, SelectionChangedEventArgs ee) =>
			{
				if (tabs.SelectedIndex == 8)
				{
					loadCreator();
				}
			};
			DockOptions draft = Prefs.Dock.Copy();
			// g 声明在 live()/liveGlobal 之前：两个闭包都要引用统一值
			GlobalStyleOptions g = Prefs.GlobalStyle;
			bool loading = false;
			preview.Tick += (object s, EventArgs e) =>
			{
				preview.Stop();
				// 完整实时刷新：尺寸类滑块（图标大小/间距/缩放）需要连窗口宽高和图标行
				// 一起重算重建才能看到即时效果；capture:false 表示不重捕背景玻璃（不闪烁）。
				Dock.Refresh(capture: false);
			};
			Action live = () =>
			{
				if (!loading)
				{
					// 同步 ItemOrder 时过滤掉被设置开关关闭的系统项（游戏模式等）：
					// 否则关闭开关后该项仍留在 ItemOrder，Dock 上入口不消失。
					draft.ItemOrder = (Prefs.Dock.ItemOrder ?? new List<string>()).Where((string k) => !DockLayoutRules.SystemItem(k) || DockLayoutRules.Visible(draft, k)).ToList();
					draft.RunningOrder = (Prefs.Dock.RunningOrder ?? new List<string>()).ToList();
					if (g.Unify)
					{
						// 统一模式下保存前把统一字段同步进 draft：draft 是打开设置页时的快照，
						// 否则用户在统一区调完再动任何走 live() 的项（图标尺寸等），
						// 会把这五个字段写回旧值 → 重启后样式丢失。
						draft.Material = g.Material.Copy();
						draft.OpacityPercent = g.OpacityPercent;
						draft.BlurRadius = g.Blur;
						draft.EdgeStrength = g.Edge;
						draft.Radius = g.Radius;
					}
				draft.Normalize();
				Prefs.Dock = draft.Copy();
				Save();
				if (!preview.IsEnabled)
					{
						preview.Start();
					}
				}
			};
			Func<StackPanel, string, double, double, double, double, string, Action<double>, Slider> func2 = (StackPanel panel, string label, double min, double max, double value3, double tick, string unit, Action<double> change) =>
			{
				TextBlock caption = new TextBlock
				{
					Text = label + "  " + value3.ToString("0.##") + unit,
					Margin = new Thickness(0.0, 12.0, 0.0, 6.0),
					Foreground = System.Windows.Media.Brushes.White
				};
				panel.Children.Add(caption);
				Slider control = new Slider
				{
					Minimum = min,
					Maximum = max,
					Value = value3,
					TickFrequency = tick,
					IsSnapToTickEnabled = true,
					Margin = new Thickness(0.0, 0.0, 5.0, 4.0)
				};
				panel.Children.Add(control);
				control.ValueChanged += (object s, RoutedPropertyChangedEventArgs<double> e) =>
				{
					caption.Text = label + "  " + control.Value.ToString("0.##") + unit;
					change(control.Value);
				};
				return control;
			};
			Func<StackPanel, string, bool, Action<bool>, System.Windows.Controls.CheckBox> func3 = (StackPanel panel, string label, bool value3, Action<bool> change) =>
			{
				System.Windows.Controls.CheckBox checkBox = new System.Windows.Controls.CheckBox
				{
					Content = label,
					IsChecked = value3,
					Foreground = System.Windows.Media.Brushes.White,
					Margin = new Thickness(0.0, 10.0, 0.0, 8.0)
					};
					checkBox.Style = Polish.CheckStyle();
				panel.Children.Add(checkBox);
				checkBox.Checked += (object s, RoutedEventArgs e) =>
				{
					change(obj: true);
				};
				checkBox.Unchecked += (object s, RoutedEventArgs e) =>
				{
					change(obj: false);
				};
				return checkBox;
			};
			Func<StackPanel, string, string[], int, Action<int>, System.Windows.Controls.ComboBox> func4 = (StackPanel panel, string label, string[] items, int selectedIndex, Action<int> change) =>
			{
				panel.Children.Add(new TextBlock
				{
					Text = label,
					Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
				});
				System.Windows.Controls.ComboBox control = new System.Windows.Controls.ComboBox
				{
					ItemsSource = items,
					SelectedIndex = selectedIndex,
					Height = 32.0
				};
				panel.Children.Add(control);
				control.SelectionChanged += (object s, SelectionChangedEventArgs e) =>
				{
					if (control.SelectedIndex >= 0)
					{
						// 允许传入 null 处理器（如 Dock DIY 一键风格仅用于弹视觉预览，选完即置回 0）
						change?.Invoke(control.SelectedIndex);
					}
				};
				return control;
			};
			// —— “个性化 → 灵动岛”设置页：插到“面板与主题”之后，全部设置只作用于灵动岛 ——
			{
				Border islandBorder = Polish.Section("灵动岛", "顶部居中的动态浮层：音乐、电量、通知、剪贴板与快捷控制。所有调整仅影响灵动岛，实时生效。", light: false);
				StackPanel islandInner = (StackPanel)islandBorder.Child;
				TextElement.SetForeground(islandInner, System.Windows.Media.Brushes.White);
				StackPanel islandWrap = new StackPanel
				{
					Margin = new Thickness(10.0, 8.0, 0.0, 8.0)
				};
				islandWrap.Children.Add(islandBorder);
				TabItem islandTab = new TabItem
				{
					Header = "灵动岛",
					Content = new ScrollViewer
					{
						Content = islandWrap,
						VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
						HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
					}
				};
				tabs.Items.Insert(1, islandTab);
				try
				{
					IslandSettingsUi.Build(islandInner, this, light: false, func2, func3, func4, ApplyIslandLive);
				}
				catch (Exception ex)
				{
					Store.Log(ex);
				}
			}
			// —— “个性化 → 壁纸”设置页：插到“灵动岛”之后，全部设置只作用于桌面壁纸 ——
			{
				Border wallBorder = Polish.Section("壁纸", "静态桌面壁纸：本地导入或官方图库下载，样式可调，支持一键还原系统壁纸。", light: false);
				StackPanel wallInner = (StackPanel)wallBorder.Child;
				TextElement.SetForeground(wallInner, System.Windows.Media.Brushes.White);
				StackPanel wallWrap = new StackPanel
				{
					Margin = new Thickness(10.0, 8.0, 0.0, 8.0)
				};
				wallWrap.Children.Add(wallBorder);
				TabItem wallTab = new TabItem
				{
					Header = "壁纸",
					Content = new ScrollViewer
					{
						Content = wallWrap,
						VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
						HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
					}
				};
				tabs.Items.Insert(2, wallTab);
				try
				{
					WallpaperSettingsUi.Build(wallInner, this, light: false, func2, func3, func4, ApplyWallpaperLive);
				}
				catch (Exception ex)
				{
					Store.Log(ex);
				}
			}
			// 侧边栏最终顺序：更新(0) / 灵动岛(1) / 壁纸(2) / 面板与主题(3) / Dock DIY(4) / 快捷键与开关(5) /
			// 桌面组件(6) / 通用(7) / 支持创作者(8) / 在线反馈(9) / 使用指南(10)。
			// 初始选中与懒加载检查都以插入完成后的最终索引为准（支持创作者 = 8）。
			tabs.SelectedIndex = Math.Max(0, Math.Min(8, selectedPage));
			if (!Prefs.SettingsGuideShown)
			{
				Prefs.SettingsGuideShown = true;
				Save();
				// 首次进入设置：自动切到使用指南（侧边栏最后一项，索引 10）
				if (settingsTabs != null && settingsTabs.Items.Count > 10)
				{
					settingsTabs.SelectedIndex = 10;
				}
			}
			if (tabs.SelectedIndex == 8)
			{
				loadCreator();
			}
			Action liveGlobal = delegate
			{
				glassDirty = true;
			try
			{
				Store.Trace("GLASS liveGlobal unify=" + g.Unify + " light=" + Prefs.Light + " op=" + g.OpacityPercent + " dockOp=" + draft.OpacityPercent + " wOp=" + Prefs.Widgets.OpacityPercent + " matTint=" + (g.Material.Tint ?? ""));
			}
			catch
			{
			}
				live();
				ApplyGlobalStyle();
				// 玻璃模糊/材质变化需要重捕重烘焙背景，否则拖完滑杆窗口毫无反应
				Dock.SetMaterial(Prefs.Dock.Material);
				Board.SetMaterial(Prefs.BoardMaterial);
				// 统一透明度实时下发到大面板玻璃：SetMaterial 用的是大面板自己缓存的 GlassPercent 字段，
				// 统一滑杆改动后该字段是旧值，必须按新的 Prefs.OpacityPercent 重绘一次
				Board.SetGlassOpacity(Prefs.OpacityPercent ?? 72.0);
				// Dock 同理：Refresh 走防抖 Tick，滑杆最后一次拖动后若没等到 Tick，Dock 停留在旧透明度——
				// 显式按新 Prefs.Dock.OpacityPercent 重绘一次，保证统一透明度实时同步到 Dock
				Dock.SetGlassOpacity(Prefs.Dock.OpacityPercent);
				// 统一圆角同步到大面板表面（材质层/底图裁剪跟着 Surface.CornerRadius 走）
				Board.SetSurfaceRadius(Prefs.Dock.Radius);
				Board.Render();
				RefreshWidgets();
				widgets?.ApplyGlass();
			};
			// 统一模式拖动透明度滑条时的轻量下发：只改浓度，不重烘焙材质、不写盘，避免闪烁
			Action ApplyUnifiedOpacity = delegate
			{
				Prefs.Dock.OpacityPercent = g.OpacityPercent;
				Prefs.Widgets.OpacityPercent = g.OpacityPercent;
				Prefs.OpacityPercent = Math.Max(10.0, g.OpacityPercent);
				Dock.SetGlassOpacity(Prefs.Dock.OpacityPercent);
				Board.SetGlassOpacity(Prefs.OpacityPercent ?? 72.0);
				widgets?.ApplyGlass();
				glassDirty = true;
			};
			Slider uOpacity = null;
			Slider uBoard = null;
			System.Windows.Controls.CheckBox unifyBox = func3(stackPanel2, "统一 Dock / 大面板 / 组件外观（开启后下方全局样式同时作用于三处，灵动岛除外）", g.Unify, (bool unify) =>
			{
				g.Unify = unify;
				if (unify)
				{
					g.Material = Prefs.Dock.Material.Copy();
					g.OpacityPercent = Prefs.Dock.OpacityPercent;
					g.Blur = Prefs.Dock.BlurRadius;
					g.Edge = Prefs.Dock.EdgeStrength;
					g.Radius = Prefs.Dock.Radius;
				}
				liveGlobal();
			});
			stackPanel2.Children.Add(new TextBlock
			{
				Text = "开启统一后：透明度在 Dock、大面板、组件三个区域读写同一组全局值（圆角请在 Dock DIY 页调整，统一开启时同步三处）；统一开启时 Dock 与大面板的独立透明度灰显，与「统一透明度」同值。关闭统一后下方统一滑杆停用，请到 Dock DIY 或桌面组件页分别调整。灵动岛不参与统一外观，请到灵动岛设置页单独调节。大面板在设置打开期间自动收起，透明度 / 材质改动于下次打开大面板时生效。",
				FontSize = 12.0,
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 2.0, 0.0, 8.0)
			});
			// 玻璃材质：4 档预设（材质种类/光泽/颗粒/色调打包），单一入口全局生效。
			// Apple 玻璃选中后下方 5 个细节控件启用；其他材质灰显且渲染零影响。
			Slider appleSaturation = null;
			Slider appleTint = null;
			Slider appleBlur = null;
			System.Windows.Controls.CheckBox appleSpecular = null;
			System.Windows.Controls.CheckBox appleHairline = null;
			TextBlock appleTitle = null;
			Action applePropagate = delegate
			{
				g.Material.Normalize();
				Prefs.BoardMaterial = g.Material.Copy();
				Prefs.Widgets.Material = g.Material.Copy();
				Prefs.Dock.Material = g.Material.Copy();
				liveGlobal();
				// 未开统一时 live() 会用打开设置时的快照 draft 覆写 Prefs.Dock（旧材质）——
				// 再补一次直写，保证 Apple 细节滑杆（模糊/饱和度等）实时作用到 Dock 并持久化
				Prefs.Dock.Material = g.Material.Copy();
				Dock.SetMaterial(Prefs.Dock.Material);
				Save();
			};
			Action<bool> setAppleSliders = delegate (bool enabled)
			{
				if (enabled)
				{
					// 切回 Apple 时把细节滑杆同步成当前材质值（预设应用后的同值赋值不会触发 ValueChanged）
					appleSaturation.Value = g.Material.Saturation;
					appleTint.Value = g.Material.TintAlpha * 100.0;
					appleBlur.Value = (g.Material.BlurOverride > 0.0 ? g.Material.BlurOverride : 40.0);
					appleSpecular.IsChecked = g.Material.Specular;
					appleHairline.IsChecked = g.Material.Hairline;
				}
				appleSaturation.IsEnabled = enabled;
				appleSaturation.Opacity = (enabled ? 1.0 : 0.45);
				appleTint.IsEnabled = enabled;
				appleTint.Opacity = (enabled ? 1.0 : 0.45);
				appleBlur.IsEnabled = enabled;
				appleBlur.Opacity = (enabled ? 1.0 : 0.45);
				appleSpecular.IsEnabled = enabled;
				appleSpecular.Opacity = (enabled ? 1.0 : 0.45);
				appleHairline.IsEnabled = enabled;
				appleHairline.Opacity = (enabled ? 1.0 : 0.45);
				appleTitle.Opacity = (enabled ? 1.0 : 0.55);
			};
			bool appleConfirmGuard = false;
			System.Windows.Controls.ComboBox materialBox = null;
			materialBox = func4(stackPanel2, "玻璃材质", MaterialPresetNames, MaterialPresetIndex(g.Material), (int preset) =>
			{
				int previousPreset = MaterialPresetIndex(g.Material);
				if (preset == 3 && !g.Material.LiveBlur && !appleConfirmGuard)
				{
					// 启用 Apple 玻璃前的占用提醒：实时背景模糊持续消耗 CPU/GPU
					MessageBoxResult appleAnswer = System.Windows.MessageBox.Show(w, "Apple 玻璃将启用实时背景模糊（约每秒 10 帧重捕渲染），持续占用较多 CPU / GPU。\n\n切换回其他材质后会自动停止并释放。\n\n确定启用吗？", "启用 Apple 玻璃", MessageBoxButton.YesNo, MessageBoxImage.Information);
					if (appleAnswer != MessageBoxResult.Yes)
					{
						appleConfirmGuard = true;
						materialBox.SelectedIndex = previousPreset;
						appleConfirmGuard = false;
						return;
					}
				}
				ApplyMaterialPreset(g.Material, preset);
				applePropagate();
				setAppleSliders(preset == 3);
			});
			appleTitle = new TextBlock
			{
				Text = "Apple 玻璃细节（仅选中「Apple 玻璃」材质时可用）",
				FontSize = 12.0,
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 8.0, 0.0, 2.0)
			};
			stackPanel2.Children.Add(appleTitle);
			appleSaturation = func2(stackPanel2, "饱和度增强", 1.4, 1.7, g.Material.Saturation, 0.05, " 倍", (double saturation) =>
			{
				g.Material.Saturation = saturation;
				applePropagate();
			});
			appleTint = func2(stackPanel2, "色调叠加", 0.0, 50.0, g.Material.TintAlpha * 100.0, 1.0, "%", (double tintAlpha) =>
			{
				g.Material.TintAlpha = tintAlpha / 100.0;
				applePropagate();
			});
			appleBlur = func2(stackPanel2, "模糊半径（实时预览）", 28.0, 36.0, (g.Material.BlurOverride > 0.0 ? g.Material.BlurOverride : 36.0), 2.0, " px", (double blurOverride) =>
			{
				g.Material.BlurOverride = blurOverride;
				applePropagate();
			});
			stackPanel2.Children.Add(new TextBlock
			{
				Text = "拖动时 Dock / 组件 / 灵动岛实时预览；大面板在关闭设置后生效。数值越小越通透、越大背景越糊。",
				FontSize = 11.0,
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.Gray,
				Margin = new Thickness(0.0, 0.0, 0.0, 4.0)
			});
			appleSpecular = func3(stackPanel2, "镜面高光（顶部高光 + 底部弱反光）", g.Material.Specular, (bool specular) =>
			{
				g.Material.Specular = specular;
				applePropagate();
			});
			appleHairline = func3(stackPanel2, "发丝边框（白色 1px 内边框）", g.Material.Hairline, (bool hairline) =>
			{
				g.Material.Hairline = hairline;
				applePropagate();
			});
			setAppleSliders(MaterialPresetIndex(g.Material) == 3);
			// 强调色：作用于大面板（选中态 / 焦点 / 指示）+ Dock 与组件的文字与部分图标；Dock / 组件玻璃背景不再掺色
			func4(stackPanel2, "强调色（大面板 / Dock 与组件文字·图标）", new string[6] { "晴空蓝", "雾紫", "薄荷绿", "暖金", "玫瑰粉", "月光灰" }, draft.Accent, (int accent) =>
			{
				draft.Accent = accent;
				Polish.AccentIndex = accent;
				Polish.ResetTheme();
				ControlCenter?.RefreshAccent();
				Polish.Apply(w, light: false);
				liveGlobal();
			});
			uOpacity = func2(stackPanel2, "统一透明度", 0.0, 100.0, 100.0 - g.OpacityPercent, 5.0, "%", (double opacity) =>
			{
				g.OpacityPercent = 100.0 - opacity;
				ApplyUnifiedOpacity();
			});
			uOpacity.PreviewMouseLeftButtonUp += (object a, System.Windows.Input.MouseButtonEventArgs e) => liveGlobal();
			uOpacity.KeyUp += (object a, System.Windows.Input.KeyEventArgs e) => liveGlobal();
			func3(stackPanel2, "使用浅色玻璃", Prefs.Light, (bool light) =>
			{
				Prefs.Light = light;
				live();
				// 灵动岛“跟随面板”配色需要随面板明暗同步刷新
				islandHub?.OnPrefsChanged();
			});
			func4(stackPanel2, "大面板尺寸", new string[3] { "舒适 · 中号", "宽阔 · 大号", "铺满 · 全屏" }, Prefs.PanelSize, (int panelSize) =>
			{
				Prefs.PanelSize = panelSize;
				Prefs.Placement.PanelWidth = (Prefs.Placement.PanelHeight = null);
				Save();
			});
			uBoard = func2(stackPanel2, "大面板透明度", 0.0, 100.0, 100.0 - (g.Unify ? g.OpacityPercent : (Prefs.OpacityPercent ?? 72.0)), 5.0, "%", (double num3) =>
			{
				if (g.Unify)
				{
					g.OpacityPercent = 100.0 - num3;
					ApplyUnifiedOpacity();
					return;
				}
				Opacity(100.0 - num3);
				// 大面板透明度带动 Dock 一起变（用户期望联动；Dock DIY 页的独立滑杆仍可单独覆盖，后调者胜）
				draft.OpacityPercent = 100.0 - num3;
				Prefs.Dock = draft.Copy();
				Dock.SetGlassOpacity(draft.OpacityPercent);
				Save();
			});
			uBoard.PreviewMouseLeftButtonUp += (object a, System.Windows.Input.MouseButtonEventArgs e) => liveGlobal();
			uBoard.KeyUp += (object a, System.Windows.Input.KeyEventArgs e) => liveGlobal();
			func3(stackPanel2, "启用界面动效", draft.MotionEnabled, (bool motionEnabled) =>
			{
				draft.MotionEnabled = motionEnabled;
				live();
			});
			func2(stackPanel2, "动效强度", 0.5, 1.5, draft.MotionLevel, 0.1, " 倍", (double motionLevel) =>
			{
				draft.MotionLevel = motionLevel;
				live();
			});
			func2(stackPanel2, "玻璃模糊", 28.0, 36.0, Math.Max(28.0, Math.Min(36.0, g.Unify ? g.Blur : draft.BlurRadius)), 2.0, "", (double blurRadius) =>
			{
				if (g.Unify)
				{
					g.Blur = blurRadius;
					liveGlobal();
					return;
				}
				draft.BlurRadius = blurRadius;
				live();
			});
			func3(stackPanel2, "锁定大面板位置和尺寸", Prefs.Placement.PanelLocked, (bool panelLocked) =>
			{
				Prefs.Placement.PanelLocked = panelLocked;
				Save();
			});
			func3(stackPanel2, "点击外部自动收起大面板（关闭时方便从桌面拖入文件）", Prefs.BoardDismissOnDeactivate, (bool boardDismissOnDeactivate) =>
			{
				Prefs.BoardDismissOnDeactivate = boardDismissOnDeactivate;
				Save();
			});
			func3(stackPanel2, "隐藏大面板搜索栏", Prefs.BoardHideSearch, (bool boardHideSearch) =>
			{
				Prefs.BoardHideSearch = boardHideSearch;
				Save();
				Board.ApplyDisplayOptions();
			});
			func3(stackPanel2, "新增软件自动识别分组", Prefs.AutoGrouping, (bool autoGrouping) =>
			{
				Prefs.AutoGrouping = autoGrouping;
				Save();
			});
			func3(stackPanel2, "隐藏大面板分组栏", Prefs.BoardHideGroups, (bool boardHideGroups) =>
			{
				Prefs.BoardHideGroups = boardHideGroups;
				Save();
				Board.ApplyDisplayOptions();
			});
			func3(stackPanel2, "显示快捷方式箭头角标（大面板与 Dock）", draft.ShowShortcutOverlays, (bool showShortcutOverlays) =>
			{
				draft.ShowShortcutOverlays = showShortcutOverlays;
				Native.ClearIconCache();
				live();
				Board.RefreshIcons();
				Save();
			});
			func4(stackPanel2, "系统入口图标风格", IconPacks.Names, draft.IconPack, (int iconPack) =>
			{
				draft.IconPack = iconPack;
				// 切换内置图标风格：清除自定义上传的图片（图片会压住内置风格），
				// 但保留逐个入口指定的内置样式——切回原风格时仍然显示修改后的图标。
				// 例外：运行列表入口（running）的用户覆盖永久保留（用户指定：改过就一直用改后的）。
				if (Prefs.SystemIconImages != null)
				{
					foreach (string key in Prefs.SystemIconImages.Keys.Where((string k) => k != "running").ToList())
					{
						Prefs.SystemIconImages.Remove(key);
					}
				}
				live();
			});
			stackPanel2.Children.Add(new TextBlock
			{
				Text = "优先读取软件自带的高分辨率图标；仅在加载时处理，不新增后台任务。关闭后清除图标缓存。原始图标像素低时效果有限。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 2.0, 0.0, 8.0)
			});
			// 玻璃材质统一走上方全局「玻璃材质」预设下拉（单一入口，避免调了不生效）
			WrapPanel wrapPanel = new WrapPanel
			{
				Margin = new Thickness(0.0, 12.0, 0.0, 0.0)
			};
			stackPanel2.Children.Add(wrapPanel);
			wrapPanel.Children.Add(FeatureUi.Button("外观方案", () =>
			{
				Save();
				if (ManageSchemes(w))
				{
					draft = Prefs.Dock.Copy();
					w.Close();
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("创作工作区", () =>
			{
				ManageWorkspaces(w);
			}));
			wrapPanel.Children.Add(FeatureUi.Button("管理分组", () =>
			{
				Save();
				ManageGroups(w);
			}));
			wrapPanel.Children.Add(FeatureUi.Button("自动分组未分组软件", () =>
			{
				Save();
				AutoGroupApps(w);
			}));
			wrapPanel.Children.Add(FeatureUi.Button("重置面板位置和尺寸", () =>
			{
				Prefs.Placement.PanelLeft = (Prefs.Placement.PanelTop = (Prefs.Placement.PanelWidth = (Prefs.Placement.PanelHeight = null)));
				Save();
			}));
			stackPanel2.Children.Add(new TextBlock
			{
				Text = "面板平滑展开、图标逐项淡入、悬停轻抬；关闭动效后直接呈现。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 12.0, 0.0, 0.0)
			});
			System.Windows.Controls.ComboBox presets = func4(stackPanel3, "一键风格", new string[4] { "自定义", "紧凑", "均衡", "宽松" }, 0, null);
			Slider icon = func2(stackPanel3, "图标尺寸", 32.0, 64.0, draft.IconSize, 2.0, " px", (double iconSize) =>
			{
				draft.IconSize = iconSize;
				live();
			});
			Slider spacing = func2(stackPanel3, "图标间距", 0.0, 50.0, draft.Spacing, 1.0, " px", (double spacing2) =>
			{
				draft.Spacing = spacing2;
				live();
			});
			Slider radius = func2(stackPanel3, "圆角", 0.0, 48.0, g.Unify ? g.Radius : draft.Radius, 2.0, " px", (double radius2) =>
			{
				if (g.Unify)
				{
					g.Radius = radius2;
					liveGlobal();
					return;
				}
				draft.Radius = radius2;
				live();
			});
			Slider opacity = func2(stackPanel3, "Dock 透明度", 0.0, 100.0, 100.0 - (g.Unify ? g.OpacityPercent : draft.OpacityPercent), 5.0, "%", (double num3) =>
			{
				// Dock 透明度只作用于 Dock：统一开启时该滑杆灰显（统一透明度接管三处），
				// 一键风格预设改动它时也走这里 → 统一模式由 live() 按 g 值覆盖，不会连动大面板/组件。
				draft.OpacityPercent = 100.0 - num3;
				live();
			});
			// 统一关闭时统一区滑杆只写 g.*、无人消费（死控件），按统一开关状态禁用并降低透明度；
			// 统一开启时 Dock / 大面板的独立透明度与「统一透明度」同值，灰显去重，避免误以为只调其中一处。
			Action<bool> setUnifiedSliders = delegate (bool enabled)
			{
				uOpacity.IsEnabled = enabled;
				uOpacity.Opacity = (enabled ? 1.0 : 0.45);
				uBoard.IsEnabled = !enabled;
				uBoard.Opacity = (enabled ? 0.45 : 1.0);
				uBoard.Value = 100.0 - (enabled ? g.OpacityPercent : (Prefs.OpacityPercent ?? 72.0));
				opacity.IsEnabled = !enabled;
				opacity.Opacity = (enabled ? 0.45 : 1.0);
				opacity.Value = 100.0 - (enabled ? g.OpacityPercent : draft.OpacityPercent);
			};
			unifyBox.Checked += delegate { setUnifiedSliders(obj: true); };
			unifyBox.Unchecked += delegate { setUnifiedSliders(obj: false); };
			setUnifiedSliders(g.Unify);
			Slider zoom = func2(stackPanel3, "悬停放大", 1.0, 2.0, draft.Zoom, 0.05, " 倍", (double zoom2) =>
			{
				draft.Zoom = zoom2;
				live();
			});
			System.Windows.Controls.CheckBox labels = func3(stackPanel3, "显示图标名称", draft.ShowLabels, (bool showLabels) =>
			{
				draft.ShowLabels = showLabels;
				live();
			});
			System.Windows.Controls.CheckBox cbComputer = null;
			System.Windows.Controls.CheckBox cbRecycle = null;
			System.Windows.Controls.CheckBox cbSettings = null;
			System.Windows.Controls.CheckBox cbPower = null;
			System.Windows.Controls.CheckBox cbNetwork = null;
			func3(stackPanel3, "收纳整合系统入口（此电脑 / 回收站 / 设置 / 电源 / Wi-Fi·蓝牙收进应用面板与控制中心）", draft.Consolidate, (bool consolidate) =>
			{
				draft.Consolidate = consolidate;
				if (consolidate)
				{
					// 收纳开启时自动收起各独立入口（运行列表与控制中心保留）
					if (cbComputer != null && cbComputer.IsChecked == true) cbComputer.IsChecked = false;
					if (cbRecycle != null && cbRecycle.IsChecked == true) cbRecycle.IsChecked = false;
					if (cbSettings != null && cbSettings.IsChecked == true) cbSettings.IsChecked = false;
					if (cbPower != null && cbPower.IsChecked == true) cbPower.IsChecked = false;
					if (cbNetwork != null && cbNetwork.IsChecked == true) cbNetwork.IsChecked = false;
				}
				live();
			});
			TextBlock consolidateTip = new TextBlock
			{
				Text = "开启后自动关闭下方「此电脑 / 回收站 / 设置 / 电源 / Wi-Fi·蓝牙」入口（运行列表、控制中心与快捷功能不受影响）；关闭收纳后各开关可独立开启。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				FontSize = 11.0,
				Margin = new Thickness(0.0, -4.0, 0.0, 6.0)
			};
			stackPanel3.Children.Add(consolidateTip);
			func3(stackPanel3, "显示快捷功能：桌面图标开关（一键隐藏 / 显示桌面图标）", draft.ShowDesktopIcons, (bool showDesktopIcons) =>
			{
				draft.ShowDesktopIcons = showDesktopIcons;
				live();
			});
			func3(stackPanel3, "显示快捷功能：游戏模式开关", draft.ShowGameMode, (bool showGameMode) =>
			{
				draft.ShowGameMode = showGameMode;
				live();
			});
			cbComputer = func3(stackPanel3, "显示此电脑", draft.ShowComputer, (bool showComputer) =>
			{
				draft.ShowComputer = showComputer;
				live();
			});
			cbRecycle = func3(stackPanel3, "显示回收站（支持把文件拖到图标上直接移入回收站）", draft.ShowRecycle, (bool showRecycle) =>
			{
				draft.ShowRecycle = showRecycle;
				live();
			});
			cbSettings = func3(stackPanel3, "显示设置图标", draft.ShowSettings, (bool showSettings) =>
			{
				draft.ShowSettings = showSettings;
				live();
			});
			cbPower = func3(stackPanel3, "显示电源快捷菜单", draft.ShowPower, (bool showPower) =>
			{
				draft.ShowPower = showPower;
				live();
			});
			cbNetwork = func3(stackPanel3, "显示 Wi-Fi / 蓝牙快捷菜单", draft.ShowNetwork, (bool showNetwork) =>
			{
				draft.ShowNetwork = showNetwork;
				live();
			});
			func3(stackPanel3, "显示运行列表入口（正在运行的程序）", draft.ShowRunningList, (bool showRunningList) =>
			{
				draft.ShowRunningList = showRunningList;
				live();
			});
			func3(stackPanel3, "显示控制中心入口（Wi-Fi / 蓝牙 / 音量 / 亮度）", draft.ShowControlCenter, (bool showControlCenter) =>
			{
				draft.ShowControlCenter = showControlCenter;
				live();
			});
			func3(stackPanel3, "显示分隔线", draft.ShowSeparator, (bool showSeparator) =>
			{
				draft.ShowSeparator = showSeparator;
				live();
			});
			func3(stackPanel3, "Dock 保持在窗口最上方", draft.AlwaysOnTop, (bool alwaysOnTop) =>
			{
				draft.AlwaysOnTop = alwaysOnTop;
				live();
			});
			func3(stackPanel3, "显示软件运行状态", draft.ShowRunning, (bool showRunning) =>
			{
				draft.ShowRunning = showRunning;
				live();
			});
			func3(stackPanel3, "Dock 自动隐藏，靠近所在屏幕底边唤出", draft.AutoHide, (bool autoHide) =>
			{
				draft.AutoHide = autoHide;
				live();
			});
			func2(stackPanel3, "自动隐藏延迟", 200.0, 3000.0, draft.HideDelay, 100.0, " ms", (double hideDelay) =>
			{
				draft.HideDelay = hideDelay;
				live();
			});
			func2(stackPanel3, "底边触发范围", 3.0, 48.0, draft.EdgeRange, 1.0, " px", (double edgeRange) =>
			{
				draft.EdgeRange = edgeRange;
				live();
			});
			func3(stackPanel3, "弹簧弹出效果（也可右键 Dock 切换）", draft.SpringReveal, (bool springReveal) =>
			{
				draft.SpringReveal = springReveal;
				live();
			});
			func3(stackPanel3, "点击波纹（按下图标时的圆形水波）", draft.IconRipple, (bool iconRipple) =>
			{
				draft.IconRipple = iconRipple;
				live();
			});
			func3(stackPanel3, "图标倒影（图标下方的渐隐镜像）", draft.Reflections, (bool reflections) =>
			{
				draft.Reflections = reflections;
				live();
			});
			func4(stackPanel3, "悬停特效", new string[6]
			{
				"经典放大", "放大 + 光晕", "放大 + 上浮", "放大 + 倾斜", "光晕 + 上浮", "全效（含玻璃光斑）"
			}, draft.HoverEffect, (int hoverEffect) =>
			{
				draft.HoverEffect = hoverEffect;
				live();
			});
			func3(stackPanel3, "锁定 Dock 位置", Prefs.Placement.DockLocked, (bool dockLocked) =>
			{
				Prefs.Placement.DockLocked = dockLocked;
				live();
			});
			stackPanel3.Children.Add(FeatureUi.Button("重置 Dock 位置", () =>
			{
				Prefs.Placement.DockCenter = (Prefs.Placement.DockLeft = (Prefs.Placement.DockTop = null));
				Dock.ResetSettledTop();
				live();
			}));
			func4(stackPanel3, "水平位置", new string[3] { "靠左", "居中", "靠右" }, draft.Alignment, (int alignment) =>
			{
				draft.Alignment = alignment;
				Prefs.Placement.DockCenter = (Prefs.Placement.DockLeft = null);
				live();
			});
			func2(stackPanel3, "左右微调", -500.0, 500.0, draft.Offset, 10.0, " px", (double offset) =>
			{
				draft.Offset = offset;
				Prefs.Placement.DockCenter = (Prefs.Placement.DockLeft = null);
				live();
			});
			func2(stackPanel3, "距工作区底边", 0.0, 160.0, Prefs.DockGap, 2.0, " px", (double dockGap) =>
			{
				Prefs.DockGap = dockGap;
				Prefs.Placement.DockTop = null;
				Dock.ResetSettledTop();
				Dock.ApplyDockGap();
				live();
			});
			func2(stackPanel3, "固定应用显示数量", 3.0, 30.0, draft.MaxPinned, 1.0, " 个", (double num3) =>
			{
				draft.MaxPinned = (int)num3;
				live();
			});
			stackPanel3.Children.Add(new TextBlock
			{
				Text = "可固定 30 个入口。数量超限或屏幕放不下时，其余入口收进「更多」。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 12.0, 0.0, 0.0)
			});
			presets.SelectionChanged += (object s, SelectionChangedEventArgs e) =>
			{
				if (presets.SelectedIndex >= 1)
				{
					int selectedIndex = presets.SelectedIndex;
					loading = true;
					icon.Value = selectedIndex switch
					{
						3 => 56, 
						1 => 34, 
						_ => 44, 
					};
					spacing.Value = selectedIndex switch
					{
						3 => 10, 
						1 => 2, 
						_ => 6, 
					};
					radius.Value = selectedIndex switch
					{
						3 => 36, 
						1 => 20, 
						_ => 28, 
					};
					opacity.Value = selectedIndex switch
					{
						3 => 22, 
						1 => 35, 
						_ => 28, 
					};
					zoom.Value = selectedIndex switch
					{
						3 => 1.3, 
						1 => 1.1, 
						_ => 1.2, 
					};
					labels.IsChecked = selectedIndex == 3;
					loading = false;
					live();
				}
			};
			stackPanel4.Children.Add(new TextBlock
			{
				Text = "快捷键与桌面开关",
				FontSize = 18.0
			});
			stackPanel4.Children.Add(new TextBlock
			{
				Text = "可点击录制直接按组合键，保存后生效。右侧开关即时操作。\n隐藏开关：开启彻底隐藏任务栏，关闭显示；自动开关：Windows 任务栏自动隐藏（悬停底部边缘弹出）。\n两者互斥：开启其中一个会自动关闭另一个。注意：彻底隐藏任务栏窗口与 Wallpaper Engine 等动态壁纸可能冲突（表现为背景白屏），如遇白屏请改用自动隐藏。\n修改组合时下方会实时探测冲突（可用/被占用）。快捷键在 GlassBoard-Source 后台运行时始终有效：关闭面板不影响，托盘「退出」才失效；组合被其他软件占用时会每 5 秒自动重试，对方释放后自动接管。",
				Foreground = System.Windows.Media.Brushes.LightGray,
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0.0, 8.0, 0.0, 18.0)
			});
			Dictionary<string, uint> keyChoices = HotkeyRules.Keys();
			Dictionary<int, Tuple<System.Windows.Controls.CheckBox, System.Windows.Controls.ComboBox, System.Windows.Controls.ComboBox>> controls = new Dictionary<int, Tuple<System.Windows.Controls.CheckBox, System.Windows.Controls.ComboBox, System.Windows.Controls.ComboBox>>();
			Dictionary<int, ToggleButton> switches = new Dictionary<int, ToggleButton>();
			Dictionary<int, TextBlock> info = new Dictionary<int, TextBlock>();
			bool syncing = false;
			foreach (HotkeySetting binding in Prefs.Hotkeys.OrderBy((HotkeySetting k) => k.ActionId))
			{
				int id = binding.ActionId;
				StackPanel stackPanel7 = new StackPanel
				{
					Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
				};
				stackPanel4.Children.Add(stackPanel7);
				Grid grid2 = new Grid();
				double[] array2 = new double[4] { 1.7, 1.7, 0.8, 1.1 };
				foreach (double value in array2)
				{
					grid2.ColumnDefinitions.Add(new ColumnDefinition
					{
						Width = new GridLength(value, GridUnitType.Star)
					});
				}
				grid2.ColumnDefinitions.Insert(3, new ColumnDefinition
				{
					Width = new GridLength(64.0)
				});
				stackPanel7.Children.Add(grid2);
				System.Windows.Controls.CheckBox enabled = new System.Windows.Controls.CheckBox
				{
					Content = new TextBlock
					{
						Text = HotkeyRules.Actions[id - 1],
						TextWrapping = TextWrapping.Wrap
					},
					IsChecked = binding.Enabled,
					Foreground = System.Windows.Media.Brushes.White,
					VerticalAlignment = VerticalAlignment.Center,
					Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
				};
				grid2.Children.Add(enabled);
				System.Windows.Controls.ComboBox modifiers = new System.Windows.Controls.ComboBox
				{
					ItemsSource = HotkeyRules.ModifierNames,
					SelectedIndex = Array.IndexOf(HotkeyRules.ModifierValues, binding.Modifiers),
					Height = 32.0,
					Margin = new Thickness(0.0, 0.0, 8.0, 0.0),
					IsEnabled = binding.Enabled
				};
				Grid.SetColumn(modifiers, 1);
				grid2.Children.Add(modifiers);
				System.Windows.Controls.ComboBox key = new System.Windows.Controls.ComboBox
				{
					ItemsSource = keyChoices.Keys.ToList(),
					SelectedItem = keyChoices.First((KeyValuePair<string, uint> k) => k.Value == binding.Key).Key,
					Height = 32.0,
					Margin = new Thickness(0.0, 0.0, 8.0, 0.0),
					IsEnabled = binding.Enabled
				};
				Grid.SetColumn(key, 2);
				grid2.Children.Add(key);
				enabled.Checked += (object s, RoutedEventArgs e) =>
				{
					modifiers.IsEnabled = true;
					key.IsEnabled = true;
				};
				enabled.Unchecked += (object s, RoutedEventArgs e) =>
				{
					modifiers.IsEnabled = false;
					key.IsEnabled = false;
				};
				controls[id] = Tuple.Create(enabled, modifiers, key);
				System.Windows.Controls.Button button = new System.Windows.Controls.Button
				{
					Content = "录制",
					Height = 32.0,
					Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
				};
				Grid.SetColumn(button, 3);
				grid2.Children.Add(button);
				button.Click += (object s, RoutedEventArgs e) =>
				{
					List<HotkeySetting> keys = Dock.SuspendHotkeys();
					HotkeySetting captured;
					try
					{
						captured = FeatureUi.Record(w, id);
					}
					finally
					{
						Dock.ResumeHotkeys(keys);
					}
					if (captured != null)
					{
						enabled.IsChecked = true;
						modifiers.SelectedIndex = Array.IndexOf(HotkeyRules.ModifierValues, captured.Modifiers);
						key.SelectedItem = keyChoices.First((KeyValuePair<string, uint> x) => x.Value == captured.Key).Key;
					}
				};
				if (id == 2 || id == 3 || id == 7)
				{
					StackPanel stackPanel8 = new StackPanel
					{
						Orientation = System.Windows.Controls.Orientation.Horizontal,
						VerticalAlignment = VerticalAlignment.Center
					};
					Grid.SetColumn(stackPanel8, 4);
					grid2.Children.Add(stackPanel8);
					ToggleButton toggleButton = VisibilitySwitch();
					if (id == 7)
					{
						// 以用户偏好为准（与「隐藏任务栏」互斥），不读运行时 ABS_AUTOHIDE 位：
						// 隐藏任务栏内部也走 ABS_AUTOHIDE，读位会让两个开关同时显示开启。
						toggleButton.IsChecked = Prefs.AutoHideTaskbar && !Prefs.HideTaskbar;
					}
					else if (id == 2)
					{
						// 与「自动隐藏」互斥的偏好状态：任务栏窗口可见性受 Windows 原生
						// 自动隐藏影响，不能作为开关状态依据。
						toggleButton.IsChecked = Prefs.HideTaskbar;
					}
					else
					{
						toggleButton.IsChecked = DesktopVisibility.DesiredHidden(taskbar: false);
					}
					toggleButton.ToolTip = ((id == 7) ? "开启 Windows 任务栏自动隐藏" : "开启隐藏，关闭显示");
					stackPanel8.Children.Add(toggleButton);
					stackPanel8.Children.Add(new TextBlock
					{
						Text = ((id == 7) ? "自动" : "隐藏"),
						Margin = new Thickness(6.0, 0.0, 0.0, 0.0),
						VerticalAlignment = VerticalAlignment.Center,
						Foreground = System.Windows.Media.Brushes.White
					});
					switches[id] = toggleButton;
					toggleButton.Checked += (object s, RoutedEventArgs e) =>
					{
						if (!syncing)
						{
							if (id == 7)
							{
								ToggleTaskbarAutoHide(true);
							}
							else
							{
								ShellAction(id - 1, true);
							}
							// 隐藏任务栏与自动隐藏互斥：开启其一，界面同步关闭另一个开关
							syncing = true;
							try
							{
								if (switches.TryGetValue((id == 7) ? 2 : 7, out ToggleButton other))
								{
									other.IsChecked = false;
								}
							}
							finally
							{
								syncing = false;
							}
						}
					};
					toggleButton.Unchecked += (object s, RoutedEventArgs e) =>
					{
						if (!syncing)
						{
							if (id == 7)
							{
								ToggleTaskbarAutoHide(false);
							}
							else
							{
								ShellAction(id - 1, false);
							}
						}
					};
				}
				TextBlock textBlock = new TextBlock
				{
					Foreground = System.Windows.Media.Brushes.LightGray,
					FontSize = 11.0,
					TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(0.0, 6.0, 0.0, 0.0)
				};
				stackPanel7.Children.Add(textBlock);
				info[id] = textBlock;
			}
			Action updateState = () =>
			{
				syncing = true;
				foreach (HotkeySetting hotkey in Prefs.Hotkeys)
				{
					string text2 = ((!hotkey.Enabled) ? "快捷键已关闭" : (Dock.HotkeyActive(hotkey.ActionId) ? "快捷键已注册" : "快捷键未注册，请换组合或重新注册"));
					if (controls.TryGetValue(hotkey.ActionId, out Tuple<System.Windows.Controls.CheckBox, System.Windows.Controls.ComboBox, System.Windows.Controls.ComboBox> row) && row.Item1.IsChecked == true)
					{
						try
						{
							int mi = row.Item2.SelectedIndex;
							string kn = (string)row.Item3.SelectedItem;
							if (mi >= 0 && kn != null)
							{
								uint mods = HotkeyRules.ModifierValues[mi];
								uint vk = keyChoices[kn];
								if (mods != hotkey.Modifiers || vk != hotkey.Key || !hotkey.Enabled)
								{
									string probe = Dock.ProbeHotkey(mods, vk);
									text2 = ((probe == null) ? "新组合可用，保存后生效" : ((probe.Length == 0) ? "该组合已被其他程序占用，请换一个" : "该组合与本程序「" + probe + "」重复，请换一个"));
								}
							}
						}
						catch
						{
						}
					}
					else if (controls.TryGetValue(hotkey.ActionId, out row) && row.Item1.IsChecked == false && hotkey.Enabled)
					{
						text2 = "已取消启用，保存后关闭";
					}
					if (hotkey.ActionId == 2 || hotkey.ActionId == 3)
					{
						bool taskbar = hotkey.ActionId == 2;
						bool? flag2 = DesktopVisibility.IsHidden(taskbar);
						string text3 = text2;
						string text4 = ((!flag2.HasValue) ? "未找到系统窗口" : (flag2.Value ? "隐藏" : "显示"));
						text2 = text3 + " · 实际状态：" + text4;
						switches[hotkey.ActionId].IsChecked = DesktopVisibility.DesiredHidden(taskbar);
					}
					if (hotkey.ActionId == 7)
					{
						try
						{
							// 与「隐藏任务栏」互斥的偏好状态，而非运行时 ABS_AUTOHIDE 位
							bool enabled2 = Prefs.AutoHideTaskbar && !Prefs.HideTaskbar;
							switches[7].IsChecked = enabled2;
							text2 = text2 + " · 自动隐藏：" + (enabled2 ? "开启" : "关闭");
						}
						catch
						{
							text2 += " · 未找到 Windows 任务栏";
						}
					}
					info[hotkey.ActionId].Text = text2;
				}
				syncing = false;
			};
			stateTimer.Tick += (object s, EventArgs e) =>
			{
				updateState();
			};
			updateState();
			stateTimer.Start();
			WrapPanel wrapPanel2 = new WrapPanel();
			stackPanel4.Children.Add(wrapPanel2);
			System.Windows.Controls.Button button2 = new System.Windows.Controls.Button
			{
				Content = "恢复默认快捷键",
				Padding = new Thickness(12.0, 7.0, 12.0, 7.0),
				Margin = new Thickness(0.0, 0.0, 8.0, 6.0)
			};
			wrapPanel2.Children.Add(button2);
			button2.Click += (object s, RoutedEventArgs e) =>
			{
				foreach (HotkeySetting k in HotkeyRules.Defaults())
				{
					Tuple<System.Windows.Controls.CheckBox, System.Windows.Controls.ComboBox, System.Windows.Controls.ComboBox> tuple = controls[k.ActionId];
					tuple.Item1.IsChecked = true;
					tuple.Item2.SelectedIndex = Array.IndexOf(HotkeyRules.ModifierValues, k.Modifiers);
					tuple.Item3.SelectedItem = keyChoices.First((KeyValuePair<string, uint> x) => x.Value == k.Key).Key;
				}
			};
			System.Windows.Controls.Button button3 = new System.Windows.Controls.Button
			{
				Content = "重新注册当前快捷键",
				Padding = new Thickness(12.0, 7.0, 12.0, 7.0),
				Margin = new Thickness(0.0, 0.0, 8.0, 6.0)
			};
			wrapPanel2.Children.Add(button3);
			button3.Click += (object s, RoutedEventArgs e) =>
			{
				System.Windows.MessageBox.Show(w, Dock.RetryHotkeys(), "快捷键注册结果");
				updateState();
			};
			System.Windows.Controls.Button button4 = new System.Windows.Controls.Button
			{
				Content = "显示任务栏与桌面图标",
				Padding = new Thickness(12.0, 7.0, 12.0, 7.0),
				Margin = new Thickness(0.0, 0.0, 8.0, 6.0)
			};
			wrapPanel2.Children.Add(button4);
			button4.Click += (object s, RoutedEventArgs e) =>
			{
				ShellAction(3);
				updateState();
			};
			stackPanel4.Children.Add(new TextBlock
			{
				Text = "隐藏状态与桌面右键菜单自动双向同步；正常退出恢复启动前状态。组合键占用不会阻止直接点击开关。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 12.0, 0.0, 0.0)
			});
			stackPanel5.Children.Add(new TextBlock
			{
				Text = "可选组件 · 默认关闭",
				FontSize = 18.0
			});
			stackPanel5.Children.Add(FeatureUi.Button("组件外观 DIY · 颜色 / 无框 / 时钟 / 音乐按钮", () =>
			{
				CustomizeWidgets(null, w);
			}));
			Dictionary<string, ToggleButton> widgetChecks = new Dictionary<string, ToggleButton>();
			stackPanel5.Children.Add(new TextBlock
			{
				Text = "组件已全部独立：每个组件一个窗口，开关即显隐，位置拖动或边缘吸附即可整理。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
			});
			string[] kinds = WidgetRules.Kinds;
			foreach (string text in kinds)
			{
				string kind = text;
				int num2 = Array.IndexOf(WidgetRules.Kinds, kind);
				Grid grid3 = new Grid
				{
					Margin = new Thickness(0.0, 4.0, 0.0, 9.0)
				};
				StackPanel stackPanel9 = new StackPanel
				{
					Orientation = System.Windows.Controls.Orientation.Horizontal,
					VerticalAlignment = VerticalAlignment.Center
				};
				grid3.Children.Add(stackPanel9);
				ToggleButton enable = VisibilitySwitch();
				enable.IsChecked = WidgetRules.Enabled(Prefs.Widgets, kind);
				enable.ToolTip = "开启 / 关闭" + WidgetRules.Names[num2];
				stackPanel9.Children.Add(enable);
				stackPanel9.Children.Add(new TextBlock
				{
					Text = WidgetRules.Names[num2],
					Margin = new Thickness(10.0, 0.0, 0.0, 0.0),
					Foreground = System.Windows.Media.Brushes.White,
					VerticalAlignment = VerticalAlignment.Center
				});
				widgetChecks[kind] = enable;
				enable.Click += (object s, RoutedEventArgs e) =>
				{
					bool value3 = enable.IsChecked == true;
					SetWidgetEnabled(kind, value3);
				};
				stackPanel5.Children.Add(grid3);
				if (kind == "battery")
				{
					string batteryExe = DeviceBattery.FindExe();
					stackPanel5.Children.Add(new TextBlock
					{
						Text = ((batteryExe.Length != 0) ? "已找到 BatteryHub：" + batteryExe : "内置原生检测：电脑 / 鼠标 / 键盘电量（无需任何程序）。可选：把 BatteryHub 便携版（github.com/krisgfx9/Wireless-Device-Battery-Monitor）放到本程序目录，额外显示耳机 / 手柄 / 罗技 2.4G 接收器等设备。"),
						TextWrapping = TextWrapping.Wrap,
						Foreground = System.Windows.Media.Brushes.Gray,
						FontSize = 11.0,
						Margin = new Thickness(34.0, 0.0, 0.0, 10.0)
					});
				}
			}
			// 律动配色（仅律动组件生效；右键组件菜单里也可切换）
			Grid paletteRow = new Grid
			{
				Margin = new Thickness(0.0, 4.0, 0.0, 9.0)
			};
			paletteRow.ColumnDefinitions.Add(new ColumnDefinition());
			paletteRow.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength(132.0)
			});
			paletteRow.Children.Add(new TextBlock
			{
				Text = "律动配色",
				Foreground = System.Windows.Media.Brushes.White,
				VerticalAlignment = VerticalAlignment.Center
			});
			System.Windows.Controls.ComboBox paletteCombo = new System.Windows.Controls.ComboBox
			{
				ItemsSource = new string[10] { "极光蓝紫", "青绿", "粉红", "橙金", "紫红", "绿", "红", "纯白", "彩虹循环", "跟随强调色" },
				SelectedIndex = Prefs.Widgets.VisualizerColor,
				Height = 34.0
			};
			Grid.SetColumn(paletteCombo, 1);
			paletteRow.Children.Add(paletteCombo);
			paletteCombo.SelectionChanged += (object s, SelectionChangedEventArgs e) =>
			{
				if (paletteCombo.SelectedIndex >= 0 && Prefs.Widgets.VisualizerColor != paletteCombo.SelectedIndex)
				{
					Prefs.Widgets.VisualizerColor = paletteCombo.SelectedIndex;
					Save();
					RefreshWidgets();
				}
			};
			stackPanel5.Children.Add(paletteRow);
			TextBlock componentStatus = new TextBlock
			{
				Text = "组件开关会自动保存，可随时关闭或重新开启。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 6.0, 0.0, 10.0)
			};
			stackPanel5.Children.Add(componentStatus);
			stateTimer.Tick += (object s, EventArgs e) =>
			{
				componentStatus.Text = (string.IsNullOrEmpty(WidgetStatus) ? "组件开关会自动保存，可随时关闭或重新开启。" : WidgetStatus);
				foreach (KeyValuePair<string, ToggleButton> item2 in widgetChecks)
				{
					bool flag2 = WidgetRules.Enabled(Prefs.Widgets, item2.Key);
					if (item2.Value.IsChecked != flag2)
					{
						item2.Value.IsChecked = flag2;
					}
				}
			};
			stackPanel5.Children.Add(FeatureUi.Button("开启全部组件", () =>
			{
				RecoverWidgets();
			}));
			stackPanel5.Children.Add(FeatureUi.Button("重新打开已启用组件", () =>
			{
				ReopenWidgets();
			}));
			func3(stackPanel5, "组件始终置顶", Prefs.Widgets.Topmost, (bool topmost) =>
			{
				Prefs.Widgets.Topmost = topmost;
				RefreshWidgets();
			});
			func3(stackPanel5, "锁定组件位置", Prefs.Widgets.Locked, (bool locked) =>
			{
				Prefs.Widgets.Locked = locked;
				RefreshWidgets();
			});
			stackPanel5.Children.Add(new TextBlock
			{
				Text = "天气城市（留空 = 自动按当前网络定位，无需手动设置）",
				Margin = new Thickness(0.0, 14.0, 0.0, 8.0)
			});
			System.Windows.Controls.TextBox city = new System.Windows.Controls.TextBox
			{
				Text = Prefs.Widgets.City,
				MinHeight = 42.0,
				TextWrapping = TextWrapping.Wrap,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
				VerticalContentAlignment = VerticalAlignment.Center
			};
			stackPanel5.Children.Add(city);
			stackPanel5.Children.Add(FeatureUi.Button("应用天气城市", () =>
			{
				Prefs.Widgets.City = city.Text.Trim();
				Prefs.Widgets.Normalize();
				RefreshWidgets();
				Save();
			}));
			stackPanel5.Children.Add(FeatureUi.Button("自动定位（清除城市）", () =>
			{
				Prefs.Widgets.City = "";
				Prefs.Widgets.Normalize();
				RefreshWidgets();
				Save();
			}));
			// 组件玻璃透明度：统一开启时跟随统一值（此处禁用），关闭统一后可独立调节。
			double widgetGlassNow = (Prefs.GlobalStyle.Unify ? Prefs.GlobalStyle.OpacityPercent : Prefs.Widgets.OpacityPercent);
			TextBlock wgTitle = new TextBlock
			{
				Text = "组件玻璃透明度 % · " + Math.Round(100.0 - widgetGlassNow),
				Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
			};
			stackPanel5.Children.Add(wgTitle);
			Slider wgSlider = new Slider
			{
				Minimum = 0.0,
				Maximum = 100.0,
				Value = 100.0 - widgetGlassNow,
				TickFrequency = 1.0,
				IsSnapToTickEnabled = true,
				MinHeight = 36.0,
				IsEnabled = !Prefs.GlobalStyle.Unify
			};
			wgSlider.ValueChanged += (object a, RoutedPropertyChangedEventArgs<double> e) =>
			{
				wgTitle.Text = "组件玻璃透明度 % · " + Math.Round(wgSlider.Value);
			};
			Action wgCommit = () =>
			{
				Prefs.Widgets.OpacityPercent = 100.0 - wgSlider.Value;
				Save();
				RefreshWidgets();
			};
			wgSlider.PreviewMouseLeftButtonUp += (object a, MouseButtonEventArgs e) => wgCommit();
			wgSlider.KeyUp += (object a, System.Windows.Input.KeyEventArgs e) => wgCommit();
			stackPanel5.Children.Add(wgSlider);
			if (Prefs.GlobalStyle.Unify)
			{
				stackPanel5.Children.Add(new TextBlock
				{
					Text = "已启用「统一透明度」，组件透明度跟随统一值；关闭统一后可在此独立调节。",
					TextWrapping = TextWrapping.Wrap,
					Foreground = System.Windows.Media.Brushes.LightGray,
					Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
				});
			}

			stackPanel5.Children.Add(new TextBlock
			{
				Text = "音乐支持封面、系统媒体会话、持久播放列表、随机与循环。备忘录自动保存并提供文本导出；切换布局或外观方案保留文字。玻璃材质在「常规」页统一选择。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 12.0, 0.0, 12.0)
			});
			stackPanel5.Children.Add(FeatureUi.Button("重置全部组件位置", () =>
			{
				widgets.ResetLayout();
			}));
			bool value2 = false;
			try
			{
				value2 = StartupService.Enabled;
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
			System.Windows.Controls.CheckBox startupCheck = new System.Windows.Controls.CheckBox
			{
				Content = "登录 Windows 后自动启动 GlassBoard-Source",
				IsChecked = value2,
				Foreground = System.Windows.Media.Brushes.White,
				Margin = new Thickness(0.0, 10.0, 0.0, 12.0)
			};
			stackPanel6.Children.Add(startupCheck);
			TextBlock startupInfo = new TextBlock
			{
				Foreground = System.Windows.Media.Brushes.LightGray,
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0.0, 0.0, 0.0, 16.0)
			};
			stackPanel6.Children.Add(startupInfo);
			Action startupState = () =>
			{
				try
				{
					startupInfo.Text = (StartupService.Enabled ? "当前已开启。自动启动使用本程序所在路径；移动程序后，请关闭再开启以更新路径。" : "当前未开启。默认关闭，仅在你打开此开关后启用。");
				}
				catch (Exception ex2)
				{
					startupInfo.Text = "无法读取开机启动设置：" + ex2.Message;
				}
			};
			bool startupSync = false;
			int startupMode = 0;
			try
			{
				startupMode = StartupService.Mode;
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
			Action<bool> setStartup = (bool enabled2) =>
			{
				if (startupSync)
				{
					return;
				}
				try
				{
					StartupService.Set(enabled2, startupMode);
					startupState();
				}
				catch (Exception ex2)
				{
					startupSync = true;
					try
					{
						startupCheck.IsChecked = StartupService.Enabled;
					}
					catch (Exception ex3)
					{
						Store.LogError("Controller.Settings.ReadStartupState", ex3);
						startupCheck.IsChecked = false;
					}
					startupSync = false;
					System.Windows.MessageBox.Show(w, ex2.Message, "无法更新开机启动");
				}
			};
			startupCheck.Checked += (object s, RoutedEventArgs e) =>
			{
				setStartup(obj: true);
			};
			startupCheck.Unchecked += (object s, RoutedEventArgs e) =>
			{
				setStartup(obj: false);
			};
			startupState();
			// 开机启动优先级：立即启动（注册表 Run，登录即拉起）或桌面就绪后启动（启动文件夹，稍晚但更稳）。
			func4(stackPanel6, "开机启动优先级", new string[2] { "登录后立即启动（最快）", "桌面就绪后启动（稍晚，更稳）" }, startupMode, (int mode) =>
			{
				startupMode = mode;
				if (startupCheck.IsChecked == true)
				{
					try
					{
						StartupService.Set(enabled: true, mode);
					}
					catch (Exception ex2)
					{
						System.Windows.MessageBox.Show(w, ex2.Message, "无法更新开机启动");
					}
				}
			});
			stackPanel6.Children.Add(new TextBlock
			{
				Text = "关闭此开关会移除本软件的启动项。便携更新请保留完整程序文件夹，双击 EXE 即可运行。",
				Foreground = System.Windows.Media.Brushes.LightGray,
				TextWrapping = TextWrapping.Wrap
			});
			func3(stackPanel6, "自动识别桌面新增图标并加入启动台", Prefs.AutoDesktopImport, (bool autoDesktopImport) =>
			{
				Prefs.AutoDesktopImport = autoDesktopImport;
				Save();
			});
			stackPanel6.Children.Add(new TextBlock
			{
				Text = "开启后，桌面上新建的快捷方式（.lnk / .url / .exe）会自动出现在启动台大面板里，不会自动固定到 Dock。",
				Foreground = System.Windows.Media.Brushes.LightGray,
				TextWrapping = TextWrapping.Wrap
			});
			BuildGameSettings(stackPanel6);
			stackPanel6.Children.Add(FeatureUi.Button("找回旧版入口", () =>
			{
				RecoverHistoricalEntries(w);
			}));
			stackPanel6.Children.Add(new TextBlock
			{
				Text = "在线更新",
				FontSize = 18.0,
				Margin = new Thickness(0.0, 22.0, 0.0, 10.0)
			});
			TextBlock updateStatus = new TextBlock
			{
				Text = "当前版本 v" + OnlineUpdate.CurrentVersion() + " · 更新只替换程序文件，配置与自定义图标不受影响。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray
			};
			System.Windows.Controls.ProgressBar updateProgress = new System.Windows.Controls.ProgressBar
			{
				Height = 6.0,
				Maximum = 100.0,
				Visibility = Visibility.Collapsed
			};
			WrapPanel updateRow = new WrapPanel
			{
				Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
			};
			updateRow.Children.Add(FeatureUi.Button("检查更新", async () =>
			{
				await OnlineUpdate.CheckManualAsync(w, updateStatus, updateProgress);
			}));
			stackPanel6.Children.Add(updateRow);
			stackPanel6.Children.Add(updateProgress);
			stackPanel6.Children.Add(updateStatus);
			stackPanel6.Children.Add(new TextBlock
			{
				Text = "完整备份与恢复",
				FontSize = 18.0,
				Margin = new Thickness(0.0, 22.0, 0.0, 10.0)
			});
			stackPanel6.Children.Add(new TextBlock
			{
				Text = "备份布局、快捷键、组件、便签、外观方案与自定义图标。软件与音乐文件保留在原位置；开机启动按当前电脑设置保留。",
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray
			});
			WrapPanel wrapPanel4 = new WrapPanel
			{
				Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
			};
			wrapPanel4.Children.Add(FeatureUi.Button("导出完整备份", () =>
			{
				ExportFullBackup();
			}));
			wrapPanel4.Children.Add(FeatureUi.Button("恢复完整备份", () =>
			{
				w.Close();
				Dock.Dispatcher.BeginInvoke((Action)(() =>
				{
					RestoreFullBackup();
				}));
			}));
			stackPanel6.Children.Add(wrapPanel4);
			stackPanel6.Children.Add(new TextBlock
			{
				Text = "卸载 GlassBoard",
				FontSize = 18.0,
				Margin = new Thickness(0.0, 22.0, 0.0, 10.0)
			});
			TextBlock uninstallInfo = new TextBlock
			{
				Text = Uninstaller.Summary(),
				TextWrapping = TextWrapping.Wrap,
				Foreground = System.Windows.Media.Brushes.LightGray,
				Margin = new Thickness(0.0, 0.0, 0.0, 6.0)
			};
			stackPanel6.Children.Add(uninstallInfo);
			WrapPanel uninstallRow = new WrapPanel
			{
				Margin = new Thickness(0.0, 8.0, 0.0, 6.0)
			};
			System.Windows.Controls.Button uninstallBtn = new System.Windows.Controls.Button
			{
				Content = "卸载…",
				Height = 34.0,
				MinWidth = 130.0,
				Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB4, 0x3A, 0x3A)),
				Foreground = System.Windows.Media.Brushes.White,
				Padding = new Thickness(18.0, 0.0, 18.0, 0.0)
			};
			uninstallBtn.Click += (object s, RoutedEventArgs e) =>
			{
				Window uw = FeatureUi.Dialog("卸载 GlassBoard", w, 560.0, 430.0);
				StackPanel usp = new StackPanel
				{
					Margin = new Thickness(24.0)
				};
				usp.Children.Add(new TextBlock
				{
					Text = Uninstaller.Summary() + "\n\n卸载会关闭 GlassBoard 并移除开机启动项。请选择要删除的内容：",
					TextWrapping = TextWrapping.Wrap,
					Foreground = System.Windows.Media.Brushes.LightGray,
					Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
				});
				System.Windows.Controls.CheckBox delData = new System.Windows.Controls.CheckBox
				{
					Content = "删除配置与数据（布局、Dock 入口、图标缓存、歌词缓存、组件数据等）",
					IsChecked = false,
					Margin = new Thickness(0.0, 6.0, 0.0, 0.0)
				};
				System.Windows.Controls.CheckBox delInstall = new System.Windows.Controls.CheckBox
				{
					Content = "删除程序目录（卸载后本软件将无法再运行）",
					IsChecked = false,
					Margin = new Thickness(0.0, 6.0, 0.0, 0.0)
				};
				usp.Children.Add(delData);
				usp.Children.Add(delInstall);
				WrapPanel urow = new WrapPanel
				{
					Margin = new Thickness(0.0, 18.0, 0.0, 0.0)
				};
				System.Windows.Controls.Button confirmBtn = new System.Windows.Controls.Button
				{
					Content = "确认卸载",
					Height = 36.0,
					MinWidth = 120.0,
					Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB4, 0x3A, 0x3A)),
					Foreground = System.Windows.Media.Brushes.White,
					Margin = new Thickness(0.0, 0.0, 10.0, 0.0)
				};
				confirmBtn.Click += (object s2, RoutedEventArgs e2) =>
				{
					uw.Close();
					Uninstaller.Run(delData.IsChecked == true, delInstall.IsChecked == true);
				};
				System.Windows.Controls.Button cancelBtn = new System.Windows.Controls.Button
				{
					Content = "取消",
					Height = 36.0,
					MinWidth = 90.0
				};
				cancelBtn.Click += (object s2, RoutedEventArgs e2) =>
				{
					uw.Close();
				};
				urow.Children.Add(confirmBtn);
				urow.Children.Add(cancelBtn);
				usp.Children.Add(urow);
				uw.Content = usp;
				uw.Show();
			};
			uninstallRow.Children.Add(uninstallBtn);
			stackPanel6.Children.Add(uninstallRow);
			System.Windows.Controls.Button button5 = new System.Windows.Controls.Button
			{
				Content = "保存快捷键并完成",
				Height = 42.0,
				Background = Polish.Color("#416AA9"),
				Foreground = System.Windows.Media.Brushes.White,
				Margin = new Thickness(0.0, 16.0, 0.0, 0.0)
			};
			Grid.SetRow(button5, 2);
			grid.Children.Add(button5);
			button5.Click += (object s, RoutedEventArgs e) =>
			{
				List<HotkeySetting> list = (from row in controls
					select new HotkeySetting
					{
						ActionId = row.Key,
						Enabled = (row.Value.Item1.IsChecked == true),
						Modifiers = HotkeyRules.ModifierValues[row.Value.Item2.SelectedIndex],
						Key = keyChoices[(string)row.Value.Item3.SelectedItem]
					} into k
					orderby k.ActionId
					select k).ToList();
				if (!HotkeyRules.Same(Prefs.Hotkeys, list) && !Dock.ApplyHotkeys(list, out var error))
				{
					System.Windows.MessageBox.Show(w, error, "快捷键未保存");
				}
				else
				{
					Prefs.Hotkeys = list.Select((HotkeySetting k) => k.Copy()).ToList();
					Save();
					RefreshTrayMenu();
					w.Close();
				}
			};
			w.Show();
			RunningWindows.SettingsWindowHandle = new WindowInteropHelper(w).Handle;
			Store.Trace("SETTINGS open hwnd=" + RunningWindows.SettingsWindowHandle.ToInt64());
			flag = true;
		}
		finally
		{
			if (!flag)
			{
				if (settingsWindow != null)
				{
					settingsWindow.Close();
				}
				cleanup();
			}
		}
	}

	public void ShellAction(int action, bool? hidden = null)
	{
		try
		{
			string text;
			switch (action)
			{
			case 1:
			{
				// 以用户偏好为准切换：DesiredHidden 读窗口可见性，Windows 原生自动隐藏
				// 收起时窗口不可见会被误判为"已隐藏"，导致开关方向反转（开了变成显示）。
				bool flag = hidden ?? !Prefs.HideTaskbar;
				if (flag && TaskbarAutoHide.Enabled)
				{
					TaskbarAutoHide.Set(enabled: false);
				}
				text = DesktopVisibility.SetHidden(taskbar: true, flag);
				Prefs.HideTaskbar = flag;
				Prefs.AutoHideTaskbar = false;
				Save();
				break;
			}
			case 2:
				text = (hidden.HasValue ? DesktopVisibility.SetHidden(taskbar: false, hidden.Value) : DesktopVisibility.ToggleIcons());
				Prefs.HideDesktopIcons = DesktopVisibility.DesiredHidden(taskbar: false);
				Save();
				break;
			default:
				try
				{
					TaskbarAutoHide.ShowAndClear();
				}
				catch (Exception ex)
				{
					Store.Log(ex);
				}
				DesktopVisibility.ShowAll();
				Prefs.HideTaskbar = false;
				Prefs.HideDesktopIcons = false;
				Prefs.AutoHideTaskbar = false;
				Save();
				text = "已执行任务栏与桌面图标恢复";
				break;
			}
			Board.SetStatus(text);
			if (Tray != null)
			{
				Tray.ShowBalloonTip(1500, "GlassBoard-Source", text, ToolTipIcon.Info);
			}
		}
		catch (Exception ex2)
		{
			Store.Log(ex2);
			System.Windows.MessageBox.Show("无法切换系统界面：" + ex2.Message, "GlassBoard-Source");
		}
	}

	public void Quit()
	{
		if (ShuttingDown)
		{
			return;
		}
		try
		{
			if (settingsWindow != null)
			{
				settingsWindow.Close();
			}
			Store.Save(Prefs);
			if (widgets != null && !widgets.Notes.Flush())
			{
				throw new IOException("备忘录未能保存，请先导出备忘录或检查配置目录。");
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			System.Windows.MessageBox.Show("退出前保存失败，软件仍保持运行，避免丢失当前内容。\n" + ex.Message, "GlassBoard-Source");
			return;
		}
		ShuttingDown = true;
		try
		{
			ControlCenter?.Close();
		}
		catch (Exception ex)
		{
			Store.LogError("Controller.Quit.CloseControlCenter", ex);
		}
		try
		{
			DesktopVisibility.RestoreOriginal();
		}
		catch (Exception ex2)
		{
			Store.Log(ex2);
		}
		try
		{
			TaskbarAutoHide.Restore();
		}
		catch (Exception ex3)
		{
			Store.Log(ex3);
		}
		try
		{
			CloseWidgets();
		}
		catch (Exception ex4)
		{
			Store.Log(ex4);
		}
		try
		{
			islandHub?.Dispose();
			islandHub = null;
		}
		catch (Exception exIsland)
		{
			Store.Log(exIsland);
		}
		try
		{
			ChatPopupReader.Stop();
		}
		catch (Exception exChat)
		{
			Store.Log(exChat);
		}
		try
		{
			if (Tray != null)
			{
				Tray.Visible = false;
				Tray.Dispose();
			}
		}
		catch (Exception exTray)
		{
			Store.LogError("Controller.Quit.Tray", exTray);
		}
		try
		{
			Dock.ReleaseHotkey();
		}
		catch (Exception exHot)
		{
			Store.LogError("Controller.Quit.ReleaseHotkey", exHot);
		}
		Dock.ReleaseHotkey();
		// 显式摘掉全局鼠标钩子并等待泵线程退出：进程退出前 Unhook，避免钩子残留导致退出后鼠标卡顿数秒。
		try { Program.Exiting = true; } catch { }
		try { RunningWindows.ShutdownTrayListener(); } catch { }
		try { PanelDismissGuard.Shutdown(); } catch { }
		try { MenuAutoDismiss.Shutdown(); } catch { }
		System.Windows.Application.Current.Shutdown();
	}

	private void RecoverHistoricalEntries(Window owner)
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			List<Entry> list = EntryRecoveryRules.Candidates(Prefs, Store.HistoricalEntries());
			if (list.Count == 0)
			{
				System.Windows.MessageBox.Show(owner, "历史配置中没有找到缺失入口。若旧版已多次覆盖配置，仍可能需要从你保留的完整备份中恢复。", "找回旧版入口");
				return;
			}
			Window w = FeatureUi.Dialog("找回旧版入口", owner, 760.0, 580.0);
			DockPanel dockPanel = new DockPanel
			{
				Margin = new Thickness(22.0)
			};
			w.Content = dockPanel;
			TextBlock element = new TextBlock
			{
				Text = "从升级前配置、安全副本和完整备份中找回入口。勾选后合并到当前布局；当前 DIY 保留。标注为已移除的入口默认不勾选。",
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
			};
			DockPanel.SetDock(element, System.Windows.Controls.Dock.Top);
			dockPanel.Children.Add(element);
			WrapPanel wrapPanel = new WrapPanel();
			DockPanel.SetDock(wrapPanel, System.Windows.Controls.Dock.Bottom);
			dockPanel.Children.Add(wrapPanel);
			StackPanel stackPanel = new StackPanel();
			dockPanel.Children.Add(new ScrollViewer
			{
				Content = stackPanel,
				VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
			});
			Dictionary<Entry, System.Windows.Controls.CheckBox> choices = new Dictionary<Entry, System.Windows.Controls.CheckBox>();
			foreach (Entry item in list)
			{
				bool flag = RemovalRules.Blocked(Prefs, item);
				System.Windows.Controls.CheckBox checkBox = new System.Windows.Controls.CheckBox();
				checkBox.Content = new TextBlock
				{
					Text = item.Name + (flag ? " 【曾移除】" : "") + "\n" + item.Path,
					TextWrapping = TextWrapping.Wrap
				};
				checkBox.IsChecked = !flag;
				checkBox.Margin = new Thickness(0.0, 6.0, 0.0, 10.0);
				System.Windows.Controls.CheckBox checkBox2 = checkBox;
				choices.Add(item, checkBox2);
				stackPanel.Children.Add(checkBox2);
			}
			wrapPanel.Children.Add(FeatureUi.Button("全选", () =>
			{
				foreach (System.Windows.Controls.CheckBox value in choices.Values)
				{
					value.IsChecked = true;
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("取消全选", () =>
			{
				foreach (System.Windows.Controls.CheckBox value2 in choices.Values)
				{
					value2.IsChecked = false;
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("合并所选入口", () =>
			{
				List<Entry> list2 = (from x in choices
					where x.Value.IsChecked == true
					select x.Key).ToList();
				if (list2.Count != 0)
				{
					FlushBackupState();
					string text = Path.Combine(Store.Folder, "backups", "找回入口前_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".gbbackup");
					Directory.CreateDirectory(Path.GetDirectoryName(text));
					BackupFiles.Create(Store.Folder, text);
					BoardEditState before = BeginBoardEdit();
					int num = EntryRecoveryRules.Restore(Prefs, list2);
					EndBoardEdit(before, "找回旧版入口");
					Refresh();
					System.Windows.MessageBox.Show(w, "已合并 " + num + " 个入口。", "找回完成");
					w.Close();
				}
			}));
			w.ShowDialog();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			System.Windows.MessageBox.Show(owner, ex.Message, "找回未完成");
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public void CustomizeWidgets(string selected = null, Window owner = null)
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Window w = FeatureUi.Dialog("组件外观 DIY", owner ?? OwnerWindow, 620.0, 730.0);
			StackPanel stackPanel = new StackPanel
			{
				Margin = new Thickness(24.0)
			};
			w.Content = new ScrollViewer
			{
				Content = stackPanel,
				VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
			};
			stackPanel.Children.Add(new TextBlock
			{
				Text = "颜色、无框与样式",
				FontSize = 23.0,
				Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
			});
			System.Windows.Controls.ComboBox kind = new System.Windows.Controls.ComboBox
			{
				ItemsSource = WidgetRules.Names,
				SelectedIndex = Math.Max(0, Array.IndexOf(WidgetRules.Kinds, selected)),
				MinHeight = 36.0
			};
			stackPanel.Children.Add(kind);
			StackPanel editor = new StackPanel
			{
				Margin = new Thickness(0.0, 16.0, 0.0, 0.0)
			};
			stackPanel.Children.Add(editor);
			Action apply = () =>
			{
				Prefs.Widgets.NormalizeStyles();
				Save();
				RefreshWidgets();
			};
			Action fill = null;
			fill = () =>
			{
				editor.Children.Clear();
				string k = WidgetRules.Kinds[Math.Max(0, kind.SelectedIndex)];
				WidgetStyle s = Prefs.Widgets.Style(k);
				Action<string> label = (string text2) =>
				{
					editor.Children.Add(new TextBlock
					{
						Text = text2,
						Margin = new Thickness(0.0, 12.0, 0.0, 6.0),
						TextWrapping = TextWrapping.Wrap
					});
				};
				Action<string, bool, Action<bool>> action = (string content, bool value, Action<bool> set) =>
				{
					System.Windows.Controls.CheckBox b = new System.Windows.Controls.CheckBox
					{
						Content = content,
						IsChecked = value,
						Margin = new Thickness(0.0, 7.0, 0.0, 7.0)
					};
					b.Click += (object a, RoutedEventArgs e) =>
					{
						set(b.IsChecked == true);
						apply();
					};
					editor.Children.Add(b);
				};
				Action<string, string[], int, Action<int>> action2 = (string obj, string[] items, int index, Action<int> set) =>
				{
					label(obj);
					System.Windows.Controls.ComboBox b = new System.Windows.Controls.ComboBox
					{
						ItemsSource = items,
						SelectedIndex = index,
						MinHeight = 36.0
					};
					b.SelectionChanged += (object a, SelectionChangedEventArgs e) =>
					{
						if (b.SelectedIndex >= 0)
						{
							set(b.SelectedIndex);
							apply();
						}
					};
					editor.Children.Add(b);
				};
				if (k == "visualizer")
				{
					// 律动组件是无框装饰：样式/配色实时预览（只重建场景），锚点/偏移/尺寸改动才整窗刷新。
					label("律动样式");
					System.Windows.Controls.ComboBox styleCombo = new System.Windows.Controls.ComboBox
					{
						ItemsSource = new string[6] { "极光镜像柱", "频谱曲线", "双螺旋", "粒子喷泉", "音轨条带", "雷达频谱" },
						SelectedIndex = Prefs.Widgets.VisualizerStyle,
						MinHeight = 36.0
					};
					styleCombo.SelectionChanged += (object a, SelectionChangedEventArgs e) =>
					{
						if (styleCombo.SelectedIndex >= 0)
						{
							Prefs.Widgets.VisualizerStyle = styleCombo.SelectedIndex;
							PreviewVisualizer();
						}
					};
					editor.Children.Add(styleCombo);
					label("律动配色");
					System.Windows.Controls.ComboBox colorCombo = new System.Windows.Controls.ComboBox
					{
						ItemsSource = new string[10] { "极光蓝紫", "青绿", "粉红", "橙金", "紫红", "绿", "红", "纯白", "彩虹循环", "跟随强调色" },
						SelectedIndex = Prefs.Widgets.VisualizerColor,
						MinHeight = 36.0
					};
					colorCombo.SelectionChanged += (object a, SelectionChangedEventArgs e) =>
					{
						if (colorCombo.SelectedIndex >= 0)
						{
							Prefs.Widgets.VisualizerColor = colorCombo.SelectedIndex;
							PreviewVisualizer();
						}
					};
					editor.Children.Add(colorCombo);
					label("位置锚点");
					System.Windows.Controls.ComboBox anchorCombo = new System.Windows.Controls.ComboBox
					{
						ItemsSource = new string[4] { "顶部", "左部", "右部", "下方（Dock 栏上方）" },
						SelectedIndex = Prefs.Widgets.VisualizerAnchor,
						MinHeight = 36.0
					};
					anchorCombo.SelectionChanged += (object a, SelectionChangedEventArgs e) =>
					{
						if (anchorCombo.SelectedIndex >= 0)
						{
							Prefs.Widgets.VisualizerAnchor = anchorCombo.SelectedIndex;
							apply();
						}
					};
					editor.Children.Add(anchorCombo);
					TextBlock oxTitle = new TextBlock
					{
						Text = "水平偏移 · " + Math.Round(Prefs.Widgets.VisualizerOffsetX),
						Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
					};
					editor.Children.Add(oxTitle);
					Slider oxSlider = new Slider
					{
						Minimum = -800.0,
						Maximum = 800.0,
						Value = Prefs.Widgets.VisualizerOffsetX,
						TickFrequency = 1.0,
						IsSnapToTickEnabled = true,
						MinHeight = 36.0
					};
					oxSlider.ValueChanged += (object a, RoutedPropertyChangedEventArgs<double> e) =>
					{
						oxTitle.Text = "水平偏移 · " + Math.Round(oxSlider.Value);
						Prefs.Widgets.VisualizerOffsetX = Math.Round(oxSlider.Value);
						PreviewVisualizerPosition();
					};
					Action oxCommit = () =>
					{
						Prefs.Widgets.VisualizerOffsetX = Math.Round(oxSlider.Value);
						Save();
					};
					oxSlider.PreviewMouseLeftButtonUp += (object a, MouseButtonEventArgs e) => oxCommit();
					oxSlider.KeyUp += (object a, System.Windows.Input.KeyEventArgs e) => oxCommit();
					editor.Children.Add(oxSlider);
					TextBlock oyTitle = new TextBlock
					{
						Text = "垂直偏移 · " + Math.Round(Prefs.Widgets.VisualizerOffsetY),
						Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
					};
					editor.Children.Add(oyTitle);
					Slider oySlider = new Slider
					{
						Minimum = -800.0,
						Maximum = 800.0,
						Value = Prefs.Widgets.VisualizerOffsetY,
						TickFrequency = 1.0,
						IsSnapToTickEnabled = true,
						MinHeight = 36.0
					};
					oySlider.ValueChanged += (object a, RoutedPropertyChangedEventArgs<double> e) =>
					{
						oyTitle.Text = "垂直偏移 · " + Math.Round(oySlider.Value);
						Prefs.Widgets.VisualizerOffsetY = Math.Round(oySlider.Value);
						PreviewVisualizerPosition();
					};
					Action oyCommit = () =>
					{
						Prefs.Widgets.VisualizerOffsetY = Math.Round(oySlider.Value);
						Save();
					};
					oySlider.PreviewMouseLeftButtonUp += (object a, MouseButtonEventArgs e) => oyCommit();
					oySlider.KeyUp += (object a, System.Windows.Input.KeyEventArgs e) => oyCommit();
					editor.Children.Add(oySlider);
				// viz size sliders: component size = panel size (same as other widgets' width slider)
				double defW = widgets.SnapshotWindows.FirstOrDefault(w => w.Kind == k)?.Width ?? Prefs.Widgets.KindPos(k).Width ?? 450.0;
				double defH = Prefs.Widgets.KindPos(k).Height ?? 190.0;
				TextBlock wTitle = new TextBlock
				{
					Text = "\u7ec4\u4ef6\u5bbd\u5ea6 \u00b7 " + Math.Round(defW),
					Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
				};
				editor.Children.Add(wTitle);
				Slider wSlider = new Slider
				{
					Minimum = 240.0,
					Maximum = 1000.0,
					Value = defW,
					MinHeight = 36.0
				};
				wSlider.ValueChanged += (object o2, RoutedPropertyChangedEventArgs<double> e2) =>
				{
					wTitle.Text = "\u7ec4\u4ef6\u5bbd\u5ea6 \u00b7 " + Math.Round(wSlider.Value);
				};
				Action wCommit = () =>
				{
					Prefs.Widgets.KindPos(k).Width = (int)Math.Round(wSlider.Value);
					apply();
				};
				wSlider.PreviewMouseLeftButtonUp += (object o2, MouseButtonEventArgs e2) => wCommit();
				wSlider.KeyUp += (object o2, System.Windows.Input.KeyEventArgs e2) => wCommit();
				editor.Children.Add(wSlider);
				TextBlock hTitle = new TextBlock
				{
					Text = "\u7ec4\u4ef6\u9ad8\u5ea6 \u00b7 " + Math.Round(defH),
					Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
				};
				editor.Children.Add(hTitle);
				Slider hSlider = new Slider
				{
					Minimum = 140.0,
					Maximum = 800.0,
					Value = defH,
					MinHeight = 36.0
				};
				hSlider.ValueChanged += (object o2, RoutedPropertyChangedEventArgs<double> e2) =>
				{
					hTitle.Text = "\u7ec4\u4ef6\u9ad8\u5ea6 \u00b7 " + Math.Round(hSlider.Value);
				};
				Action hCommit = () =>
				{
					Prefs.Widgets.KindPos(k).Height = (int)Math.Round(hSlider.Value);
					apply();
				};
				hSlider.PreviewMouseLeftButtonUp += (object o2, MouseButtonEventArgs e2) => hCommit();
				hSlider.KeyUp += (object o2, System.Windows.Input.KeyEventArgs e2) => hCommit();
				editor.Children.Add(hSlider);
					return;
				}
				Action<string, double, double, double, Action<double>> action3 = (string text2, double min, double max, double value, Action<double> set) =>
				{
					TextBlock title = new TextBlock
					{
						Text = text2 + " 路 " + Math.Round(value),
						Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
					};
					editor.Children.Add(title);
					Slider b = new Slider
					{
						Minimum = min,
						Maximum = max,
						Value = value,
						TickFrequency = 1.0,
						IsSnapToTickEnabled = true
					};
					b.ValueChanged += (object a, RoutedPropertyChangedEventArgs<double> e) =>
					{
						title.Text = text2 + " 路 " + Math.Round(b.Value);
					};
					b.PreviewMouseLeftButtonUp += (object a, MouseButtonEventArgs e) =>
					{
						set(b.Value);
						apply();
					};
					b.KeyUp += (object a, System.Windows.Input.KeyEventArgs e) =>
					{
						set(b.Value);
						apply();
					};
					editor.Children.Add(b);
				};
				label("文字颜色 · 留空使用主题默认色");
				WrapPanel wrapPanel = new WrapPanel();
				editor.Children.Add(wrapPanel);
				System.Windows.Controls.TextBox hex = new System.Windows.Controls.TextBox
				{
					Text = s.TextColor,
					Width = 135.0,
					MinHeight = 36.0,
					MaxLength = 7,
					Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
				};
				wrapPanel.Children.Add(hex);
				wrapPanel.Children.Add(FeatureUi.Button("调色板", () =>
				{
					using ColorDialog colorDialog = new ColorDialog
					{
						FullOpen = true
					};
					if (s.TextColor != "")
					{
						colorDialog.Color = ColorTranslator.FromHtml(s.TextColor);
					}
					if (colorDialog.ShowDialog(new ColorOwner(w)) == DialogResult.OK)
					{
						s.TextColor = ColorTranslator.ToHtml(colorDialog.Color);
						s.TextColor = "#" + colorDialog.Color.R.ToString("X2") + colorDialog.Color.G.ToString("X2") + colorDialog.Color.B.ToString("X2");
						hex.Text = s.TextColor;
						apply();
					}
				}));
				wrapPanel.Children.Add(FeatureUi.Button("应用色值", () =>
				{
					string text2 = WidgetStyle.Color(hex.Text);
					if (hex.Text.Trim() != "" && text2 == "")
					{
						System.Windows.MessageBox.Show(w, "请输入六位色值，例如 #FFFFFF。");
					}
					else
					{
						s.TextColor = text2;
						hex.Text = text2;
						apply();
					}
				}));
				WrapPanel wrapPanel2 = new WrapPanel
				{
					Margin = new Thickness(0.0, 8.0, 0.0, 0.0)
				};
				editor.Children.Add(wrapPanel2);
				string[] array = new string[6] { "#FFFFFF", "#161A22", "#F3DBB3", "#BBDFFF", "#D8C5FF", "#B8E4CE" };
				foreach (string text in array)
				{
					string chosen = text;
					System.Windows.Controls.Button button = new System.Windows.Controls.Button
					{
						Background = (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(text),
						Width = 32.0,
						Height = 28.0,
						Margin = new Thickness(3.0),
						ToolTip = text
					};
					button.Click += (object a, RoutedEventArgs e) =>
					{
						s.TextColor = chosen;
						hex.Text = chosen;
						apply();
					};
					wrapPanel2.Children.Add(button);
				}
								action3("文字不透明度 %", 0.0, 100.0, s.TextOpacity, (double v) =>
				{
					s.TextOpacity = v;
				});
				action("增强可读性 · 无框底衬", s.TextShadow, (bool v) =>
				{
					s.TextShadow = v;
				});
				action("无框模式 · 隐藏玻璃底板、边框、拖动条和角标", s.Frameless, (bool v) =>
				{
					s.Frameless = v;
				});
				label("无框时可拖动文字区域移动组件；音乐按钮、备忘录输入正常使用。右键可重新进入 DIY，锁定后可从总设置解锁。");
				label("所在面板宽度 · 实时生效，松手落盘");
				double kindWidthNow = widgets.SnapshotWindows.FirstOrDefault(w => w.Kind == k)?.Width ?? Prefs.Widgets.KindPos(k).Width ?? 450.0;
				TextBlock kwTitle = new TextBlock
				{
					Text = "所在面板宽度 · " + Math.Round(kindWidthNow),
					Margin = new Thickness(0.0, 12.0, 0.0, 6.0)
				};
				editor.Children.Add(kwTitle);
				Slider kwSlider = new Slider
				{
					Minimum = (k == "calendar" ? 140.0 : 240.0),
					Maximum = 1000.0,
					Value = kindWidthNow,
					TickFrequency = 1.0,
					IsSnapToTickEnabled = true,
					MinHeight = 36.0
				};
				kwSlider.ValueChanged += (object a, RoutedPropertyChangedEventArgs<double> e) =>
				{
					kwTitle.Text = "所在面板宽度 · " + Math.Round(kwSlider.Value);
					double kw = Math.Round(kwSlider.Value);
					Prefs.Widgets.KindPos(k).Width = kw;
					widgets.ResizeKind(k, kw, null);
				};
				kwSlider.PreviewMouseLeftButtonUp += (object a, MouseButtonEventArgs e) => Save();
				kwSlider.KeyUp += (object a, System.Windows.Input.KeyEventArgs e) => Save();
				editor.Children.Add(kwSlider);
				if (k == "clock")
				{
					action2("时钟样式 · 共 13 款", ClockCatalog.Names, s.ClockStyle, (int v) =>
					{
						s.ClockStyle = v;
					});
					editor.Children.Add(FeatureUi.Button("使用无框推荐效果", () =>
					{
						s.Frameless = true;
						s.TextShadow = true;
						if (s.TextColor == "")
						{
							s.TextColor = "#FFFFFF";
						}
						apply();
						fill();
					}));
					label("时钟字体 · 可选择或填写已安装字体；留空使用样式默认字体");
					System.Windows.Controls.TextBox font = new System.Windows.Controls.TextBox
					{
						Text = s.Font,
						MinHeight = 36.0
					};
					editor.Children.Add(font);
					System.Windows.Controls.ComboBox fontList = new System.Windows.Controls.ComboBox
					{
						ItemsSource = (from f in Fonts.SystemFontFamilies
							select f.Source into x
							orderby x
							select x).ToList(),
						MinHeight = 34.0,
						Margin = new Thickness(0.0, 6.0, 0.0, 0.0)
					};
					fontList.SelectionChanged += (object a, SelectionChangedEventArgs e) =>
					{
						if (fontList.SelectedItem != null)
						{
							font.Text = fontList.SelectedItem.ToString();
						}
					};
					editor.Children.Add(fontList);
					editor.Children.Add(FeatureUi.Button("应用字体", () =>
					{
						s.Font = font.Text.Trim();
						apply();
					}));
					action3("时间字号", 28.0, 100.0, s.ClockSize, (double v) =>
					{
						s.ClockSize = v;
					});
					action("显示日期", s.ShowDate, (bool v) =>
					{
						s.ShowDate = v;
					});
					action("24 小时制", s.Hour24, (bool v) =>
					{
						s.Hour24 = v;
					});
					action2("显示时区", TimeZones.Labels, TimeZones.Index(Prefs.Widgets.TimeZoneId), (int v) =>
					{
						Prefs.Widgets.TimeZoneId = TimeZones.List[v].Id;
					});
				}
				if (k == "music")
				{
					action2("播放按钮样式", new string[5] { "经典圆形", "极简线性", "实心图标", "圆角方形", "玻璃胶囊" }, s.MusicButtons, (int v) =>
					{
						s.MusicButtons = v;
					});
					action2("布局样式", new string[3] { "横向封面", "纵向居中", "圆形唱片" }, s.MusicLayout, (int v) =>
					{
						s.MusicLayout = v;
					});
				}
				if (k == "todo")
				{
					action2("布局样式", new string[2] { "紧凑列表", "分栏" }, s.TodoLayout, (int v) =>
					{
						s.TodoLayout = v;
					});
				}
				WrapPanel wrapPanel3 = new WrapPanel
				{
					Margin = new Thickness(0.0, 16.0, 0.0, 0.0)
				};
				editor.Children.Add(wrapPanel3);
				wrapPanel3.Children.Add(FeatureUi.Button("配色应用到全部组件", () =>
				{
					string[] kinds = WidgetRules.Kinds;
					foreach (string kind2 in kinds)
					{
						WidgetStyle widgetStyle = Prefs.Widgets.Style(kind2);
						widgetStyle.TextColor = s.TextColor;
						widgetStyle.TextOpacity = s.TextOpacity;
						widgetStyle.TextShadow = s.TextShadow;
					}
					apply();
				}));
				wrapPanel3.Children.Add(FeatureUi.Button("无框状态应用到全部", () =>
				{
					string[] kinds = WidgetRules.Kinds;
					foreach (string kind2 in kinds)
					{
						Prefs.Widgets.Style(kind2).Frameless = s.Frameless;
					}
					apply();
				}));
				wrapPanel3.Children.Add(FeatureUi.Button("恢复本组件默认外观", () =>
				{
					Prefs.Widgets.Styles.Remove(s);
					apply();
					fill();
				}));
			};
			kind.SelectionChanged += (object a, SelectionChangedEventArgs e) =>
			{
				fill();
			};
			fill();
			stackPanel.Children.Add(FeatureUi.Button("完成", () =>
			{
				w.Close();
			}));
			w.ShowDialog();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public DockPinResult PinDockPaths(IEnumerable<string> paths, DockDropTarget target)
	{
		List<Entry> list = new List<Entry>();
		foreach (string item in paths.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			if (string.IsNullOrWhiteSpace(item))
			{
				continue;
			}
			string path = EntryPathRules.Normalize(item);
			Entry entry = Prefs.Apps.FirstOrDefault((Entry a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
			if (entry == null)
			{
				if (!File.Exists(path) && !Directory.Exists(path))
				{
					continue;
				}
				entry = new Entry
				{
					Name = EntryPathRules.Name(path),
					Path = path,
					IsFolder = Directory.Exists(path)
				};
				LaunchInfoService.Enrich(entry);
			}
			if (string.IsNullOrEmpty(entry.LaunchTarget) && File.Exists(entry.Path))
			{
				LaunchInfoService.Enrich(entry);
			}
			list.Add(entry);
		}
		BoardEditState before = BeginBoardEdit();
		DockPinResult dockPinResult = DockPinRules.Apply(Prefs, list, target);
		DockLayoutRules.SyncApps(Prefs);
		if (target != null)
		{
			IEnumerable<string> enumerable;
			if (!target.Before)
			{
				enumerable = dockPinResult.Paths.AsEnumerable().Reverse();
			}
			else
			{
				IEnumerable<string> paths2 = dockPinResult.Paths;
				enumerable = paths2;
			}
			foreach (string item2 in enumerable)
			{
				DockLayoutRules.Move(Prefs, item2, target.Path, target.Before);
			}
		}
		EndBoardEdit(before, "拖入 Dock 固定");
		Dock.Refresh(capture: false, animate: true, popKeys: (dockPinResult.Paths.Count > 0 ? new HashSet<string>(dockPinResult.Paths, StringComparer.OrdinalIgnoreCase) : null));
		Board.Render();
		Board.SetStatus((dockPinResult.Paths.Count == 0) ? "未添加入口" : ("已放入 Dock " + dockPinResult.Paths.Count + " 个 · Ctrl+Z 撤销" + ((dockPinResult.Skipped > 0) ? ("；已达 20 个上限，跳过 " + dockPinResult.Skipped + " 个") : "")));
		return dockPinResult;
	}

	/// <summary>关机/注销引擎停机（必须在 UI 线程执行；SessionEnding 广播线程只投递不执行）。</summary>
	internal void ShutdownEngines()
	{
		try { HealthMonitor.Shutdown(); } catch { }
		try { NotificationCenter.Shutdown(); } catch { }
		try { BatteryCore.Stop(); } catch { }
		try { IslandClipboard.Stop(); } catch { }
		try { IslandAudio.Stop(); } catch { }
		try { ChatPopupReader.Stop(); } catch { }
		try { widgets?.Dispose(); } catch { }
		try { islandHub?.Dispose(); } catch { }
		try { VideoWallpaper.Stop(); } catch { }
	}

	private void MigrateRemovalIdentities()
	{
		if (removalMigrated)
		{
			return;
		}
		removalMigrated = true;
		foreach (Entry item in Prefs.Apps.Where((Entry a) => string.IsNullOrWhiteSpace(a.LaunchTarget)))
		{
			try
			{
				LaunchInfoService.Enrich(item);
			}
			catch (Exception ex)
			{
				Store.LogError("Controller.MigrateRemovalIdentities.Enrich", ex);
			}
		}
		foreach (string path in Prefs.Removed.ToList())
		{
			if (Prefs.Apps.Any((Entry a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)) || (!File.Exists(path) && !Directory.Exists(path)))
			{
				continue;
			}
			try
			{
				Entry removed = LaunchInfoService.Read(path);
				if (!Prefs.Apps.Any((Entry a) => RemovalRules.Same(a, removed)))
				{
					RemovalRules.Remember(Prefs, removed);
				}
			}
			catch (Exception ex)
			{
				Store.LogError("Controller.MigrateRemovalIdentities.Read", ex);
			}
		}
		RemovalRules.ReconcileActive(Prefs);
		Save();
	}

	public void ChooseDockFiles()
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
			{
				Title = "添加软件或文件到 Dock",
				Multiselect = true,
				Filter = "所有文件|*.*"
			};
			if (openFileDialog.ShowDialog(OwnerWindow) != true)
			{
				return;
			}
			Add(openFileDialog.FileNames, manual: true);
			BoardEditState before = BeginBoardEdit();
			string[] fileNames = openFileDialog.FileNames;
			foreach (string path in fileNames)
			{
				Entry entry = Prefs.Apps.FirstOrDefault((Entry a) => string.Equals(a.Path, EntryPathRules.Normalize(path), StringComparison.OrdinalIgnoreCase));
				if (entry != null && !entry.Pinned && Prefs.Apps.Count((Entry a) => a.Pinned) < 30)
				{
					entry.Pinned = true;
				}
			}
			EndBoardEdit(before, "添加到 Dock");
			Refresh();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public void ChooseDockFolder()
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			string text = FeatureUi.PickFolder(OwnerWindow, "选择要固定到 Dock 的文件夹");
			if (text == null)
			{
				return;
			}
			Add(new string[1] { text }, manual: true);
			BoardEditState before = BeginBoardEdit();
			Entry entry = Prefs.Apps.FirstOrDefault((Entry a) => string.Equals(a.Path, EntryPathRules.Normalize(text), StringComparison.OrdinalIgnoreCase));
			if (entry != null && !entry.Pinned && Prefs.Apps.Count((Entry a) => a.Pinned) < 30)
			{
				entry.Pinned = true;
			}
			EndBoardEdit(before, "添加文件夹到 Dock");
			Refresh();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public void SetGameMode(bool enabled)
	{
		if (enabled && System.Windows.MessageBox.Show(OwnerWindow, "是否进入游戏模式？\n\n进入后 Dock、灵动岛与桌面组件都会隐藏。\n\n退出方法：右键右下角托盘里的 GlassBoard 图标，选择「退出游戏模式」。", "游戏模式", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
		{
			return;
		}
		Prefs.GameMode = enabled;
		if (enabled)
		{
			// 进入游戏模式：若用户开了隐藏任务栏，先暂时把任务栏显示出来，
			// 否则游戏里找不到系统界面；记录状态供退出时恢复。
			if (Prefs.HideTaskbar)
			{
				DesktopVisibility.SetHidden(taskbar: true, hide: false);
				Prefs.GameModeRevealTaskbar = true;
				Prefs.HideTaskbar = false;
			}
		}
		else if (Prefs.GameModeRevealTaskbar)
		{
			RestoreTaskbarAfterGameMode();
		}
		Save();
		ApplyGameMode();
		RefreshTrayMenu();
	}

	private void RestoreTaskbarAfterGameMode()
	{
		// 退出游戏模式：恢复进入前开启的隐藏任务栏；原本没开隐藏的用户不受影响。
		DesktopVisibility.SetHidden(taskbar: true, hide: true);
		Prefs.HideTaskbar = true;
		Prefs.GameModeRevealTaskbar = false;
	}

	public void CheckGameMode()
	{
		if (Prefs.AutoGameMode || Prefs.GameMode || glassSuppressed)
		{
			ApplyGameMode();
		}
	}

	public void ApplyGameMode()
	{
		Dock.GamePolling(Prefs.AutoGameMode);
		bool autoFullscreen = Environment.TickCount - bootTick > 10000 && FullscreenState.Active();
		bool flag = GameModeRules.Suppressed(Prefs.GameMode, Prefs.AutoGameMode, Prefs.AutoGameMode && autoFullscreen, desktop: false);
		if (!postInit)
		{
			// 初始化未完成：仅置状态让各模块静默轮询，不执行窗口隐藏/恢复（启动早期 Hide 易卡死渲染管线）
			GameModeRules.Active = flag;
			glassSuppressed = flag;
			return;
		}
		if (flag && !GameModeRules.Active && !Prefs.GameMode)
		{
			// 自动全屏进入去抖：瞬时全屏（启动闪屏/切窗动画）不立即切换，连续 1.5s 仍全屏才进入
			if (!gameModePending)
			{
				gameModePending = true;
				gameModePendingTick = Environment.TickCount;
				if (gameModeDebounce == null)
				{
					gameModeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
					gameModeDebounce.Tick += GameModeDebounceTick;
				}
				if (!gameModeDebounce.IsEnabled)
				{
					gameModeDebounce.Start();
				}
			}
			return;
		}
		if (!flag)
		{
			gameModePending = false;
			if (gameModeDebounce != null && gameModeDebounce.IsEnabled)
			{
				gameModeDebounce.Stop();
			}
		}
		ApplyGameModeNow(flag);
	}

	private void GameModeDebounceTick(object sender, EventArgs e)
	{
		if (!gameModePending)
		{
			if (gameModeDebounce != null)
			{
				gameModeDebounce.Stop();
			}
			return;
		}
		if (Environment.TickCount - gameModePendingTick < 1500)
		{
			return;
		}
		gameModePending = false;
		if (gameModeDebounce != null)
		{
			gameModeDebounce.Stop();
		}
		if (!GameModeRules.Active)
		{
			bool still = GameModeRules.Suppressed(Prefs.GameMode, Prefs.AutoGameMode, Prefs.AutoGameMode && FullscreenState.Active(), desktop: false);
			if (still)
			{
				ApplyGameModeNow(true);
			}
		}
	}

	private void ApplyGameModeNow(bool flag)
	{
		GameModeRules.Active = flag;
		if (flag)
		{
			// 游戏模式全屏静默：停 LL 鼠标钩子、音频采集、轮询、动态壁纸、弹窗等，自动模式每次进入幂等安全
			PanelDismissGuard.Suppress();
			IslandAudio.GameModePause();
			if (Music != null)
			{
				Music.PausePolling();
			}
			if (Island != null)
			{
				Island.GameModePause();
			}
			VideoWallpaper.PauseForGameMode();
		}
		else
		{
			// 退出游戏模式：恢复动态壁纸、弹窗、音频采集、轮询、LL 鼠标钩子
			VideoWallpaper.ResumeFromGameMode();
			if (Island != null)
			{
				Island.GameModeResume();
			}
			if (Music != null)
			{
				Music.ResumePolling();
			}
			IslandAudio.GameModeResume();
			PanelDismissGuard.Resume();
		}
		if (flag == glassSuppressed)
		{
			return;
		}
		glassSuppressed = flag;
		if (flag)
		{
			Board.HideWithConsent();
			Dock.HideWithConsent();
			if (widgets != null)
			{
				widgets.SetVisible(visible: false);
			}
		}
		else
		{
			Dock.Refresh(capture: false);
			Dock.Show();
			if (widgets != null)
			{
				widgets.SetVisible(visible: true);
			}
		}
		if (Tray != null)
		{
			RefreshTrayMenu();
		}
	}

	private void BuildGameSettings(StackPanel panel)
	{
		panel.Children.Add(new TextBlock
		{
			Text = "游戏模式",
			FontSize = 18.0,
			Margin = new Thickness(0.0, 22.0, 0.0, 10.0)
		});
		System.Windows.Controls.CheckBox checkBox = new System.Windows.Controls.CheckBox
		{
			Content = "游戏模式：隐藏 Dock、大面板和小组件",
			IsChecked = Prefs.GameMode,
			Margin = new Thickness(0.0, 6.0, 0.0, 8.0)
		};
		panel.Children.Add(checkBox);
		checkBox.Checked += (object s, RoutedEventArgs e) =>
		{
			SetGameMode(enabled: true);
		};
		checkBox.Unchecked += (object s, RoutedEventArgs e) =>
		{
			SetGameMode(enabled: false);
		};
		System.Windows.Controls.CheckBox checkBox2 = new System.Windows.Controls.CheckBox
		{
			Content = "检测全屏应用时自动进入（默认关闭）",
			IsChecked = Prefs.AutoGameMode,
			Margin = new Thickness(0.0, 6.0, 0.0, 8.0)
		};
		panel.Children.Add(checkBox2);
		checkBox2.Checked += (object s, RoutedEventArgs e) =>
		{
			Prefs.AutoGameMode = true;
			Save();
			ApplyGameMode();
		};
		checkBox2.Unchecked += (object s, RoutedEventArgs e) =>
		{
			Prefs.AutoGameMode = false;
			Save();
			ApplyGameMode();
		};
		panel.Children.Add(new TextBlock
		{
			Text = "游戏模式期间玻璃窗口完全隐藏，避免触碰底边误唤醒。右键系统托盘可退出；自动模式离开全屏后恢复 Dock 和组件。组件配置不关闭或清空。",
			TextWrapping = TextWrapping.Wrap
		});
	}

	// 玻璃材质预设：每档自带 材质种类/光泽/颗粒/色调 组合，设置页只暴露「玻璃材质」一个入口。
	// 4 档：标准毛玻璃 / 磨砂霜感 / 浓郁深色 / Apple 玻璃（轻盈渐变、纯净实色、明亮渐变已删除——
	// 渐变双档肉眼难分且观感廉价，纯净实色被 Apple 玻璃替代）。
	// Apple 玻璃 = 饱和度增强 + 色调叠加 + 镜面高光 + 发丝边框 + 专属模糊半径（30px）。
	// 旧配置只有 Kind 0-3（无色调），MaterialPresetIndex 按种类就近映射，保证升级不丢样式。
	private static readonly string[] MaterialPresetNames = new string[4]
	{
		"标准毛玻璃", "磨砂霜感", "浓郁深色", "Apple 玻璃"
	};

	private static readonly (int kind, double gloss, double grain, string tint, double saturation, double tintAlpha, bool tintBlend, bool specular, bool hairline, double blurOverride, bool liveBlur, double tintOpacity)[] MaterialPresetValues = new (int, double, double, string, double, double, bool, bool, bool, double, bool, double)[]
	{
		// preset 0 = Mica (blur 28 + saturate 1.6 + rgba(255,255,255,0.10))
		(0, 0.15, 0.0, "#FFFFFF", 1.6, 0.10, false, false, false, 0.0,  false, 0.15),
		(0, 0.0,  0.60, "#E4E9F2", 1.0, 0.10, false, false, false, 0.0,  false, 1.0),
		(2, 0.10, 0.0, "#16213A", 1.0, 0.10, false, false, false, 0.0,  false, 1.0),
		(2, 0.35, 0.06, "",       1.15, 0.10, true,  true,  true,  40.0, true,  1.0)
	};

	private static int MaterialPresetIndex(MaterialOptions m)
	{
		m.Normalize();
		// Apple 玻璃的细节滑杆会改动 Saturation/TintAlpha 等，TintBlend 是它唯一的稳定标识
		if (m.TintBlend)
		{
			return 3;
		}
		if (m.Kind == 2 && string.Equals(m.Tint, "#16213A", StringComparison.OrdinalIgnoreCase))
		{
			return 2;
		}
		if (m.Kind == 0 && string.Equals(m.Tint, "#E4E9F2", StringComparison.OrdinalIgnoreCase))
		{
			return 1;
		}
		return 0;
	}

	private static void ApplyMaterialPreset(MaterialOptions m, int preset)
	{
		int i = Math.Max(0, Math.Min(MaterialPresetValues.Length - 1, preset));
		m.Kind = MaterialPresetValues[i].kind;
		m.Gloss = Math.Min(0.12, MaterialPresetValues[i].gloss);
		m.Grain = MaterialPresetValues[i].grain;
		m.Tint = MaterialPresetValues[i].tint;
		m.Saturation = MaterialPresetValues[i].saturation;
		m.TintAlpha = MaterialPresetValues[i].tintAlpha;
		m.TintBlend = MaterialPresetValues[i].tintBlend;
		m.Specular = MaterialPresetValues[i].specular;
		m.Hairline = MaterialPresetValues[i].hairline;
		m.BlurOverride = MaterialPresetValues[i].blurOverride;
		m.LiveBlur = MaterialPresetValues[i].liveBlur;
		m.TintOpacity = MaterialPresetValues[i].tintOpacity;
	}

	// 旧版 Apple 玻璃（TintBlend=true 但无 LiveBlur 字段，反序列化后为 false）升级为
	// 完整新版预设。启动时对全局/大面板/Dock/组件四处材质各跑一次。
	private static void UpgradeAppleMaterial(MaterialOptions m)
	{
		if (m != null && m.TintBlend && !m.LiveBlur)
		{
			ApplyMaterialPreset(m, 3);
		}
	}

	private void BuildMaterialEditor(StackPanel panel, string title, MaterialOptions options, Action changed)
	{
		options.Normalize();
		panel.Children.Add(new TextBlock
		{
			Text = title,
			FontSize = 17.0,
			Margin = new Thickness(0.0, 18.0, 0.0, 8.0)
		});
		System.Windows.Controls.ComboBox types = new System.Windows.Controls.ComboBox
		{
			ItemsSource = new string[4] { "磨砂玻璃", "清透玻璃", "亚克力", "渐变玻璃" },
			SelectedIndex = options.Kind,
			Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
		};
		panel.Children.Add(types);
		types.SelectionChanged += (object s, SelectionChangedEventArgs e) =>
		{
			if (types.SelectedIndex >= 0)
			{
				options.Kind = types.SelectedIndex;
				changed();
			}
		};
		System.Windows.Controls.TextBox tint = new System.Windows.Controls.TextBox
		{
			Text = options.Tint,
			MinHeight = 36.0,
			ToolTip = "输入 #RRGGBB，例如 #334A70；留空使用当前主题颜色"
		};
		panel.Children.Add(new TextBlock
		{
			Text = "材质色调（#RRGGBB，留空随主题）",
			Margin = new Thickness(0.0, 6.0, 0.0, 5.0)
		});
		panel.Children.Add(tint);
		panel.Children.Add(FeatureUi.Button("应用色调", () =>
		{
			string text = tint.Text.Trim();
			if (text.Length > 0 && !Regex.IsMatch(text, "^#[a-fA-F0-9]{6}$"))
			{
				System.Windows.MessageBox.Show("请输入 #RRGGBB 格式的颜色，例如 #334A70。", "GlassBoard-Source");
			}
			else
			{
				options.Tint = text;
				changed();
			}
		}));
		Action<string, double, Action<double>> action = (string label, double value, Action<double> set) =>
		{
			TextBlock caption = new TextBlock
			{
				Text = label + " " + Math.Round(value * 100.0) + "%",
				Margin = new Thickness(0.0, 8.0, 0.0, 4.0)
			};
			panel.Children.Add(caption);
			Slider control = new Slider
			{
				Minimum = 0.0,
				Maximum = 1.0,
				Value = value,
				TickFrequency = 0.05,
				IsSnapToTickEnabled = true
			};
			panel.Children.Add(control);
			control.ValueChanged += (object s, RoutedPropertyChangedEventArgs<double> e) =>
			{
				set(control.Value);
				caption.Text = label + " " + Math.Round(control.Value * 100.0) + "%";
				changed();
			};
		};
		action("反光", options.Gloss, (double v) =>
		{
			options.Gloss = Math.Min(0.12, v);
		});
		action("细纹理", options.Grain, (double v) =>
		{
			options.Grain = v;
		});
		System.Windows.Controls.CheckBox checkBox = new System.Windows.Controls.CheckBox
		{
			Content = "显示材质阴影",
			IsChecked = options.Shadow,
			Margin = new Thickness(0.0, 10.0, 0.0, 5.0)
		};
		panel.Children.Add(checkBox);
		checkBox.Checked += (object s, RoutedEventArgs e) =>
		{
			options.Shadow = true;
			changed();
		};
		checkBox.Unchecked += (object s, RoutedEventArgs e) =>
		{
			options.Shadow = false;
			changed();
		};
	}

	public BoardEditState BeginBoardEdit()
	{
		return BoardEditState.Capture(Prefs);
	}

	public void EndBoardEdit(BoardEditState before, string label)
	{
		editHistory.Remember(before, Prefs, label);
		Save();
	}

	public void UndoBoard()
	{
		string text = editHistory.Undo(Prefs);
		if (text != null)
		{
			Board.FinishSelection();
			Refresh();
			Board.SetStatus("已撤销：" + text);
		}
	}

	public void RedoBoard()
	{
		string text = editHistory.Redo(Prefs);
		if (text != null)
		{
			Board.FinishSelection();
			Refresh();
			Board.SetStatus("已重做：" + text);
		}
	}

	public void ReorderEntry(string path, Entry target)
	{
		Entry entry = Prefs.Apps.FirstOrDefault((Entry a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
		if (entry != null && entry != target)
		{
			BoardEditState before = BeginBoardEdit();
			int val = Prefs.Apps.IndexOf(target);
			Prefs.Apps.Remove(entry);
			Prefs.Apps.Insert(Math.Min(val, Prefs.Apps.Count), entry);
			EndBoardEdit(before, "调整图标顺序");
			Refresh();
		}
	}

	// 拖动排序提交：sequence 是拖放结束时当前页磁贴的最终顺序（含被拖项），
	// sliceOffset 是当前页在 Apps 列表中的起始下标。仅当顺序实际变化时才写入历史。
	public bool ReorderToSequence(string[] sequence, int sliceOffset)
	{
		List<Entry> sliceNow = Prefs.Apps.Skip(sliceOffset).Take(sequence.Length).ToList();
		if (sliceNow.Count != sequence.Length)
		{
			return false;
		}
		// 安全网：过滤视图下页内顺序与 Apps 切片不一致，直接放弃提交（交由 Render 复原）
		HashSet<string> seqSet = new HashSet<string>(sequence, StringComparer.OrdinalIgnoreCase);
		if (seqSet.Count != sliceNow.Count || sliceNow.Any((Entry a) => !seqSet.Contains(a.Path)))
		{
			return false;
		}
		List<Entry> target = new List<Entry>();
		foreach (string path in sequence)
		{
			Entry entry = Prefs.Apps.FirstOrDefault((Entry a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
			if (entry == null)
			{
				return false;
			}
			target.Add(entry);
		}
		bool changed = false;
		for (int i = 0; i < target.Count; i++)
		{
			if (sliceNow[i] != target[i])
			{
				changed = true;
				break;
			}
		}
		if (!changed)
		{
			return false;
		}
		BoardEditState before = BeginBoardEdit();
		// 一次性重建（同 ReorderView：先构建局部新列表再整体替换，杜绝中途异常删空列表）
		List<Entry> fresh = Prefs.Apps.Where((Entry a) => !sliceNow.Contains(a)).ToList();
		int offset = Math.Min(sliceOffset, fresh.Count);
		for (int i = 0; i < target.Count; i++)
		{
			fresh.Insert(offset + i, target[i]);
		}
		Prefs.Apps = fresh;
		EndBoardEdit(before, "调整图标顺序");
		Refresh();
		return true;
	}

	// 滚动视图（无分页）拖动排序提交：sequence 是当前视图磁贴的最终顺序（含被拖项）。
	// 视图可能是文件夹过滤视图，因此按路径集合重排——把目标项从 Apps 移除后，
	// 按视图内顺序重新插入到「原最小下标」处，其他项保持相对位置不变。
	public bool ReorderView(string[] sequence)
	{
		if (sequence.Length == 0)
		{
			return false;
		}
		HashSet<string> seqSet = new HashSet<string>(sequence, StringComparer.OrdinalIgnoreCase);
		List<Entry> targets = Prefs.Apps.Where((Entry a) => seqSet.Contains(a.Path)).ToList();
		if (targets.Count != seqSet.Count || targets.Count != sequence.Length)
		{
			return false;
		}
		List<Entry> ordered = new List<Entry>();
		foreach (string path in sequence)
		{
			Entry entry = targets.FirstOrDefault((Entry a) => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
			if (entry == null)
			{
				return false;
			}
			ordered.Add(entry);
		}
		// 顺序未变则无需写入
		bool changed = false;
		for (int i = 0; i < ordered.Count; i++)
		{
			if (targets[i] != ordered[i])
			{
				changed = true;
				break;
			}
		}
		if (!changed)
		{
			return false;
		}
		BoardEditState before = BeginBoardEdit();
		// 一次性重建（先构建局部新列表，成功后整体替换 Prefs.Apps）：
		// 旧实现"先 Remove 全部再逐个 Insert"在插入下标越界时会把列表删空后中断，
		// 用户拖"第一行前两个图标互换"即触发——图标全部消失（Bug 反馈 2026-11-24）。
		int insertAt = Math.Max(0, targets.Min((Entry a) => Prefs.Apps.IndexOf(a)));
		List<Entry> fresh = Prefs.Apps.Where((Entry a) => !seqSet.Contains(a.Path)).ToList();
		insertAt = Math.Min(insertAt, fresh.Count);
		for (int i = 0; i < ordered.Count; i++)
		{
			fresh.Insert(insertAt + i, ordered[i]);
		}
		Prefs.Apps = fresh;
		EndBoardEdit(before, "调整图标顺序");
		Refresh();
		return true;
	}


	private void FlushBackupState()
	{
		Store.Save(Prefs);
		if (widgets == null)
		{
			RefreshWidgets();
		}
		if (!widgets.Notes.Flush())
		{
			throw new IOException("备忘录尚未保存，请先处理保存错误");
		}
		NoteFiles.Write(Path.Combine(Store.Folder, "notes.json"), widgets.Notes.Book);
	}

	public void ExportFullBackup()
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Microsoft.Win32.SaveFileDialog saveFileDialog = new Microsoft.Win32.SaveFileDialog
			{
				FileName = "GlassBoard-Source_完整备份_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".gbbackup",
				Filter = "GlassBoard-Source 完整备份|*.gbbackup"
			};
			if (saveFileDialog.ShowDialog(OwnerWindow) == true)
			{
				FlushBackupState();
				BackupFiles.Create(Store.Folder, saveFileDialog.FileName);
				System.Windows.MessageBox.Show(OwnerWindow, "布局、快捷键、组件、便签、外观方案与自定义图标已备份。", "备份完成");
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			System.Windows.MessageBox.Show(OwnerWindow, ex.Message, "备份失败");
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public void RestoreFullBackup()
	{
		if (settingsWindow != null)
		{
			settingsWindow.Close();
		}
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
			{
				Filter = "GlassBoard-Source 完整备份|*.gbbackup"
			};
			if (openFileDialog.ShowDialog(OwnerWindow) != true)
			{
				return;
			}
			BackupFiles.Read(openFileDialog.FileName);
			if (System.Windows.MessageBox.Show(OwnerWindow, "恢复此备份中的布局、快捷键与便签？\n当前配置会先自动保存为恢复前备份。开机启动开关按当前电脑保留。", "恢复完整备份", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
			{
				FlushBackupState();
				string text = Path.Combine(Store.Folder, "backups", "恢复前_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".gbbackup");
				Directory.CreateDirectory(Path.GetDirectoryName(text));
				BackupFiles.Create(Store.Folder, text);
				List<HotkeySetting> hotkeys = Prefs.Hotkeys.Select((HotkeySetting k) => k.Copy()).ToList();
				BackupFiles.Restore(openFileDialog.FileName, Store.Folder);
				Prefs = Store.Load(mergeJournal: false);
				widgets.Notes.Reload();
				bool flag = Dock.ApplyHotkeys(Prefs.Hotkeys, out var error);
				if (!flag)
				{
					Prefs.Hotkeys = hotkeys;
				}
				editHistory.Clear();
				bool isVisible = Board.IsVisible;
				Refresh();
				widgets.RefreshNotes();
				RefreshTrayMenu();
				if (isVisible)
				{
					Board.Open();
				}
				System.Windows.MessageBox.Show(OwnerWindow, "配置已恢复。恢复前备份已保存到：\n" + text + (flag ? "" : ("\n快捷键与系统冲突，已保留原快捷键：" + error)), "恢复完成");
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			System.Windows.MessageBox.Show(OwnerWindow, ex.Message, "恢复失败");
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	private static BitmapSource CreatorImage(string key)
	{
		try
		{
			using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("GlassBoard.Assets." + key + ".jpg"))
			{
				if (stream == null)
				{
					return null;
				}
				BitmapImage bitmapImage = new BitmapImage();
				bitmapImage.BeginInit();
				bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
				bitmapImage.StreamSource = stream;
				bitmapImage.EndInit();
				bitmapImage.Freeze();
				return bitmapImage;
			}
		}
		catch (Exception ex)
		{
			Store.LogError("Controller.CreatorImage", ex);
			return null;
		}
	}

	private void ShowCreatorImage(Window owner, string key, string title)
	{
		BitmapSource src = CreatorImage(key);
		if (src == null)
		{
			return;
		}
		Window window = FeatureUi.Dialog(title, owner, 680.0, 850.0);
		window.ResizeMode = ResizeMode.CanResize;
		DockPanel dockPanel = new DockPanel
		{
			Margin = new Thickness(18.0)
		};
		dockPanel.Children.Add(new System.Windows.Controls.Image
		{
			Source = src,
			Stretch = Stretch.Uniform
		});
		window.Content = dockPanel;
		window.ShowDialog();
	}

	public void BuildCreatorSupport(StackPanel panel, Window owner)
	{
		panel.Children.Add(new TextBlock
		{
			Text = "谢谢你的支持与陪伴，也谢谢每一次认真反馈。你的鼓励，会帮助我继续打磨 GlassBoard-Source，让桌面更舒服、更好用。",
			TextWrapping = TextWrapping.Wrap,
			Foreground = System.Windows.Media.Brushes.LightGray,
			FontSize = 14.0,
			LineHeight = 24.0,
			Margin = new Thickness(0.0, 0.0, 0.0, 14.0)
		});
		WrapPanel wrapPanel = new WrapPanel();
		panel.Children.Add(wrapPanel);
		AddCreatorQr(wrapPanel, owner, "wechat", "微信收款");
		AddCreatorQr(wrapPanel, owner, "alipay", "支付宝收款");
	}

	private void AddCreatorQr(WrapPanel panel, Window owner, string key, string title)
	{
		BitmapSource src = CreatorImage(key);
		if (src == null)
		{
			return;
		}
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(0.0, 0.0, 16.0, 0.0),
			Cursor = System.Windows.Input.Cursors.Hand,
			ToolTip = "点击查看大图"
		};
		System.Windows.Controls.Image qr = new System.Windows.Controls.Image
		{
			Source = src,
			Width = 190.0,
			Height = 190.0,
			Stretch = Stretch.Uniform
		};
		RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.HighQuality);
		Border card = new Border
		{
			Background = System.Windows.Media.Brushes.White,
			CornerRadius = new CornerRadius(10.0),
			Padding = new Thickness(10.0),
			HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
			Child = qr
		};
		stackPanel.Children.Add(card);
		stackPanel.Children.Add(new TextBlock
		{
			Text = title,
			FontSize = 13.0,
			Foreground = System.Windows.Media.Brushes.White,
			HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
			Margin = new Thickness(0.0, 8.0, 0.0, 0.0)
		});
		stackPanel.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			e.Handled = true;
			ShowCreatorImage(owner, key, title);
		};
		panel.Children.Add(stackPanel);
	}

	public void RefreshWidgets()
	{
		if (widgets == null)
		{
			widgets = new WidgetManager(this);
		}
		widgets.Sync();
	}

	// 律动实时预览：保存配置并只重建律动场景（样式/配色），不整窗刷新。
	public void PreviewVisualizer()
	{
		Save();
		if (widgets == null)
		{
			widgets = new WidgetManager(this);
		}
		widgets.PreviewVisualizer();
	}

	// 律动位置实时预览：拖动偏移滑杆时实时移动律动窗口，不落盘、不重建。
	public void PreviewVisualizerPosition()
	{
		if (widgets == null)
		{
			widgets = new WidgetManager(this);
		}
		widgets.PreviewVisualizerPosition();
	}

	public void SetWidgetEnabled(string kind, bool value)
	{
		if (widgets == null)
		{
			widgets = new WidgetManager(this);
		}
		widgets.Enable(kind, value);
	}

	public void RecoverWidgets()
	{
		try
		{
			if (File.Exists(Store.FileName))
			{
				File.Copy(Store.FileName, Store.FileName + ".before-widget-recovery-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"), overwrite: false);
			}
			WidgetRules.Recover(Prefs.Widgets);
			Save();
			Store.Trace("RECOVER enable all widgets, preserve contents and layout");
			ReopenWidgets();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			System.Windows.MessageBox.Show(ex.Message, "组件恢复失败");
		}
	}

	public void ReopenWidgets()
	{
		if (widgets == null)
		{
			widgets = new WidgetManager(this);
		}
		widgets.Reopen();
		if (!string.IsNullOrEmpty(widgets.LastError))
		{
			System.Windows.MessageBox.Show(widgets.LastError + "\n详细记录位于配置文件夹 error.log。", "组件打开失败");
		}
	}

	public void CloseWidgets()
	{
		if (widgets != null)
		{
			widgets.Dispose();
			widgets = null;
		}
	}

	public void ConfigureWidgets()
	{
		Settings(6); // 设置侧边栏最终顺序中“桌面组件”页索引
	}

	public void AddFolder()
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			string text = FeatureUi.PickFolder(OwnerWindow, "选择要放入玻璃板的文件夹（添加文件夹本身）");
			if (text != null)
			{
				Add(new string[1] { text });
				Board.ClearSearch();
				Board.SetStatus("已添加文件夹入口 · 点击打开，右键可固定到 Dock");
			}
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public void ShowNotes()
	{
		Prefs.Widgets.Notes = true;
		RefreshWidgets();
		Save();
	}

	public async void ToggleTaskbarAutoHide(bool? enabled = null)
	{
		try
		{
			bool flag = enabled ?? (!TaskbarAutoHide.Enabled);
			if (flag)
			{
				DesktopVisibility.SetHidden(taskbar: true, hide: false);
			}
			TaskbarAutoHide.Set(flag);
			Prefs.AutoHideTaskbar = flag;
			Prefs.HideTaskbar = false;
			Save();
			Board.SetStatus("已请求" + (flag ? "启用" : "关闭") + " Windows 任务栏自动隐藏");
			await Task.Delay(250);
			if (System.Windows.Application.Current != null && !System.Windows.Application.Current.Dispatcher.HasShutdownStarted)
			{
				Dock.Refresh();
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			System.Windows.MessageBox.Show(ex.Message, "Windows 任务栏自动隐藏");
		}
	}

	public void Customize(Entry entry)
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Window w = FeatureUi.Dialog("名称与图标", OwnerWindow, 500.0, 280.0);
			StackPanel stackPanel = new StackPanel
			{
				Margin = new Thickness(22.0)
			};
			w.Content = stackPanel;
			stackPanel.Children.Add(new TextBlock
			{
				Text = "显示名称",
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
			});
			System.Windows.Controls.TextBox name = new System.Windows.Controls.TextBox
			{
				Text = entry.Name,
				MinHeight = 38.0
			};
			stackPanel.Children.Add(name);
			string icon = entry.IconPath;
			TextBlock info = new TextBlock
			{
				Text = (string.IsNullOrWhiteSpace(icon) ? "使用软件原图标" : "已使用自定义图标"),
				Margin = new Thickness(0.0, 12.0, 0.0, 12.0)
			};
			stackPanel.Children.Add(info);
			WrapPanel wrapPanel = new WrapPanel();
			stackPanel.Children.Add(wrapPanel);
			wrapPanel.Children.Add(FeatureUi.Button("选择图标", () =>
			{
				Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
				{
					Filter = "图标图片|*.png;*.ico;*.jpg;*.jpeg;*.bmp"
				};
				if (openFileDialog.ShowDialog(w) == true)
				{
					try
					{
						icon = FeatureUi.StoreIcon(openFileDialog.FileName);
						info.Text = "已选择图标，点击保存应用";
					}
					catch (Exception ex)
					{
						System.Windows.MessageBox.Show(w, ex.Message, "无法读取图标");
					}
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("恢复原图标", () =>
			{
				icon = null;
				info.Text = "使用软件原图标";
			}));
			stackPanel.Children.Add(FeatureUi.Button("保存", () =>
			{
				if (!string.IsNullOrWhiteSpace(name.Text))
				{
					BoardEditState before = BeginBoardEdit();
					entry.Name = name.Text.Trim();
					entry.IconPath = icon;
					EndBoardEdit(before, "自定义名称与图标");
					Refresh();
					w.Close();
				}
			}));
			w.ShowDialog();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public void ManageWorkspaces(Window owner = null)
	{
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Window w = FeatureUi.Dialog("工作区 · 一次打开一组工具", owner ?? OwnerWindow, 780.0, 640.0);
			Grid grid = new Grid
			{
				Margin = new Thickness(22.0)
			};
			w.Content = grid;
			grid.RowDefinitions.Add(new RowDefinition
			{
				Height = GridLength.Auto
			});
			grid.RowDefinitions.Add(new RowDefinition());
			grid.RowDefinitions.Add(new RowDefinition
			{
				Height = GridLength.Auto
			});
			StackPanel stackPanel = new StackPanel();
			grid.Children.Add(stackPanel);
			stackPanel.Children.Add(new TextBlock
			{
				Text = "把应用、素材文件夹和项目文件组成一个工作区",
				FontSize = 17.0,
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
			});
			System.Windows.Controls.TextBox name = new System.Windows.Controls.TextBox
			{
				Text = "创作工作区",
				MinHeight = 38.0,
				Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
			};
			stackPanel.Children.Add(name);
			Grid grid2 = new Grid();
			grid2.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength(190.0)
			});
			grid2.ColumnDefinitions.Add(new ColumnDefinition());
			Grid.SetRow(grid2, 1);
			grid.Children.Add(grid2);
			System.Windows.Controls.ListBox saved = new System.Windows.Controls.ListBox
			{
				Margin = new Thickness(0.0, 0.0, 12.0, 12.0),
				DisplayMemberPath = "Name"
			};
			grid2.Children.Add(saved);
			System.Windows.Controls.ListBox choices = new System.Windows.Controls.ListBox
			{
				Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
			};
			Grid.SetColumn(choices, 1);
			grid2.Children.Add(choices);
			Dictionary<string, System.Windows.Controls.CheckBox> picked = new Dictionary<string, System.Windows.Controls.CheckBox>(StringComparer.OrdinalIgnoreCase);
			Workspace current = null;
			Action<IEnumerable<string>> fill = (IEnumerable<string> paths) =>
			{
				HashSet<string> hashSet = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
				choices.Items.Clear();
				picked.Clear();
				foreach (Entry item in Prefs.Apps.Concat(from path in hashSet
					where !Prefs.Apps.Any((Entry a) => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
					select new Entry
					{
						Name = Path.GetFileNameWithoutExtension(path),
						Path = path
					}).ToList())
				{
					System.Windows.Controls.CheckBox checkBox = new System.Windows.Controls.CheckBox
					{
						Content = item.Name,
						ToolTip = item.Path,
						IsChecked = hashSet.Contains(item.Path),
						Margin = new Thickness(5.0)
					};
					picked[item.Path] = checkBox;
					choices.Items.Add(checkBox);
				}
			};
			Action reload = () =>
			{
				saved.ItemsSource = null;
				saved.ItemsSource = Prefs.Workspaces.ToList();
			};
			reload();
			fill(new string[0]);
			saved.SelectionChanged += (object s, SelectionChangedEventArgs e) =>
			{
				current = saved.SelectedItem as Workspace;
				if (current != null)
				{
					name.Text = current.Name;
					fill(current.Paths);
				}
			};
			WrapPanel wrapPanel = new WrapPanel();
			Grid.SetRow(wrapPanel, 2);
			grid.Children.Add(wrapPanel);
			wrapPanel.Children.Add(FeatureUi.Button("新建", () =>
			{
				saved.SelectedItem = null;
				current = null;
				name.Text = "新工作区";
				fill(new string[0]);
			}));
			wrapPanel.Children.Add(FeatureUi.Button("全选", () =>
			{
				foreach (System.Windows.Controls.CheckBox value in picked.Values)
				{
					value.IsChecked = true;
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("取消全选", () =>
			{
				foreach (System.Windows.Controls.CheckBox value2 in picked.Values)
				{
					value2.IsChecked = false;
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("保存工作区", () =>
			{
				string title = name.Text.Trim();
				List<string> list = (from x in picked
					where x.Value.IsChecked == true
					select x.Key).ToList();
				if (title.Length == 0 || list.Count == 0)
				{
					System.Windows.MessageBox.Show(w, "填写名称并勾选至少一个入口。");
				}
				else if (Prefs.Workspaces.Any((Workspace x) => x != current && x.Name.Equals(title, StringComparison.CurrentCultureIgnoreCase)))
				{
					System.Windows.MessageBox.Show(w, "工作区名称已存在。");
				}
				else
				{
					if (current == null)
					{
						current = new Workspace();
						Prefs.Workspaces.Add(current);
					}
					current.Name = title;
					current.Paths = list;
					Save();
					RefreshTrayMenu();
					Workspace selectedItem = current;
					reload();
					saved.SelectedItem = selectedItem;
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("打开已选", () =>
			{
				Workspace work = new Workspace
				{
					Name = name.Text,
					Paths = (from x in picked
						where x.Value.IsChecked == true
						select x.Key).ToList()
				};
				w.Close();
				LaunchWorkspace(work);
			}));
			wrapPanel.Children.Add(FeatureUi.Button("删除工作区", () =>
			{
				if (current != null)
				{
					Prefs.Workspaces.Remove(current);
					current = null;
					Save();
					RefreshTrayMenu();
					reload();
					fill(new string[0]);
				}
			}));
			w.ShowDialog();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
	}

	public async void LaunchWorkspace(Workspace work)
	{
		work.Normalize();
		Board.CollapseSmooth();
		RunningWindows.Scan();
		List<string> failures = new List<string>();
		foreach (string path in work.Paths)
		{
			if (System.Windows.Application.Current == null || System.Windows.Application.Current.Dispatcher.HasShutdownStarted)
			{
				return;
			}
			try
			{
				if (!RunningWindows.IsRunning(Prefs.Apps.FirstOrDefault((Entry a) => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) ?? new Entry
				{
					Path = path,
					Name = Path.GetFileNameWithoutExtension(path)
				}))
				{
					Process.Start(new ProcessStartInfo(path)
					{
						UseShellExecute = true
					});
				}
			}
			catch (Exception ex)
			{
				Store.LogError("Controller.LaunchWorkspace.Start", ex);
				failures.Add(Path.GetFileName(path));
			}
			await Task.Delay(150);
		}
		if (failures.Count > 0)
		{
			System.Windows.MessageBox.Show("这些入口无法打开：\n" + string.Join("\n", failures), work.Name);
		}
	}

	public bool ManageSchemes(Window owner = null)
	{
		bool applied = false;
		bool modalBusy = Board.ModalBusy;
		Board.ModalBusy = true;
		try
		{
			Window w = FeatureUi.Dialog("外观方案", owner ?? OwnerWindow, 650.0, 480.0);
			DockPanel dockPanel = new DockPanel
			{
				Margin = new Thickness(22.0)
			};
			w.Content = dockPanel;
			TextBlock element = new TextBlock
			{
				Text = "保存配色、尺寸、位置、图标和应用布局；切换保留后来新增的入口。",
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
			};
			DockPanel.SetDock(element, System.Windows.Controls.Dock.Top);
			dockPanel.Children.Add(element);
			WrapPanel wrapPanel = new WrapPanel();
			DockPanel.SetDock(wrapPanel, System.Windows.Controls.Dock.Bottom);
			dockPanel.Children.Add(wrapPanel);
			System.Windows.Controls.ListBox list = new System.Windows.Controls.ListBox
			{
				Margin = new Thickness(0.0, 0.0, 0.0, 14.0),
				DisplayMemberPath = "Name"
			};
			dockPanel.Children.Add(list);
			Dictionary<AppearanceScheme, string> files = new Dictionary<AppearanceScheme, string>();
			Action reload = () =>
			{
				files.Clear();
				string[] array = SchemeStore.Files();
				foreach (string text in array)
				{
					try
					{
						AppearanceScheme key = SchemeStore.Load(text);
						files[key] = text;
					}
					catch (Exception ex)
					{
						Store.LogError("Controller.ManageSchemes.Reload", ex);
					}
				}
				list.ItemsSource = null;
				list.ItemsSource = files.Keys.OrderBy((AppearanceScheme s) => s.Name).ToList();
			};
			reload();
			wrapPanel.Children.Add(FeatureUi.Button("保存当前", () =>
			{
				string text = FeatureUi.Ask(w, "方案名称");
				if (text != null)
				{
					AppearanceScheme data = FeatureRules.Capture(Prefs, text);
					SchemeStore.Embed(data);
					SchemeStore.Save(data, Path.Combine(SchemeStore.Folder, Guid.NewGuid().ToString("N") + ".json"));
					reload();
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("应用方案", () =>
			{
				if (!(list.SelectedItem is AppearanceScheme key))
				{
					return;
				}
				try
				{
					AppearanceScheme appearanceScheme = SchemeStore.Load(files[key]);
					SchemeStore.Materialize(appearanceScheme);
					FeatureRules.Apply(Prefs, appearanceScheme);
					editHistory.Clear();
					applied = true;
					Refresh();
					RefreshTrayMenu();
					Board.HideWithConsent();
					w.Close();
				}
				catch (Exception ex)
				{
					System.Windows.MessageBox.Show(w, ex.Message, "无法应用方案");
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("导出", () =>
			{
				if (list.SelectedItem is AppearanceScheme key)
				{
					Microsoft.Win32.SaveFileDialog saveFileDialog = new Microsoft.Win32.SaveFileDialog
					{
						FileName = "GlassBoard-Source_外观方案.json",
						Filter = "外观方案|*.json"
					};
					if (saveFileDialog.ShowDialog(w) == true)
					{
						File.Copy(files[key], saveFileDialog.FileName, overwrite: true);
					}
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("导入", () =>
			{
				Microsoft.Win32.OpenFileDialog openFileDialog = new Microsoft.Win32.OpenFileDialog
				{
					Filter = "外观方案|*.json"
				};
				if (openFileDialog.ShowDialog(w) != true)
				{
					return;
				}
				try
				{
					SchemeStore.Save(SchemeStore.Load(openFileDialog.FileName), Path.Combine(SchemeStore.Folder, Guid.NewGuid().ToString("N") + ".json"));
					reload();
				}
				catch (Exception ex)
				{
					System.Windows.MessageBox.Show(w, ex.Message, "无法导入方案");
				}
			}));
			wrapPanel.Children.Add(FeatureUi.Button("删除方案", () =>
			{
				if (list.SelectedItem is AppearanceScheme key && System.Windows.MessageBox.Show(w, "删除保存的方案？当前外观保持。", "GlassBoard-Source", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
				{
					File.Delete(files[key]);
					reload();
				}
			}));
			w.ShowDialog();
		}
		finally
		{
			Board.ModalBusy = modalBusy;
		}
		if (applied && settingsWindow != null && owner != settingsWindow)
		{
			settingsWindow.Close();
		}
		return applied;
	}

	public bool ReorderDock(string path, string target, bool before)
	{
		BoardEditState before2 = BeginBoardEdit();
		if (!Dock.MoveLayout(path, target, before))
		{
			return false;
		}
		EndBoardEdit(before2, "调整 Dock 顺序");
		Dock.Refresh(capture: false, animate: false);
		Board.Render();
		return true;
	}

	public void StepDock(string path, int step)
	{
		BoardEditState before = BeginBoardEdit();
		if (Dock.StepLayout(path, step))
		{
			EndBoardEdit(before, "调整 Dock 顺序");
			Dock.Refresh(capture: false, animate: false);
			Board.Render();
		}
	}

	// 系统入口右键菜单"隐藏此入口"：等价于设置页中的入口开关（应用面板不可隐藏）。
	public void HideSystemEntry(string key)
	{
		if (key == DockLayoutRules.Computer)
		{
			Prefs.Dock.ShowComputer = false;
		}
		else if (key == DockLayoutRules.Recycle)
		{
			Prefs.Dock.ShowRecycle = false;
		}
		else if (key == DockLayoutRules.ControlCenter)
		{
			Prefs.Dock.ShowControlCenter = false;
		}
		else if (key == DockLayoutRules.Power)
		{
			Prefs.Dock.ShowPower = false;
		}
		else if (key == DockLayoutRules.Network)
		{
			Prefs.Dock.ShowNetwork = false;
		}
		else if (key == DockLayoutRules.Settings)
		{
			Prefs.Dock.ShowSettings = false;
		}
		else if (key == DockLayoutRules.RunningList)
		{
			Prefs.Dock.ShowRunningList = false;
		}
		else
		{
			return;
		}
		Store.Save(Prefs);
		Dock.Refresh(capture: false, animate: true);
	}

	private void AddDockWindowMenus(System.Windows.Controls.ContextMenu menu, Entry entry)
	{
		if (entry.IsFolder || Directory.Exists(entry.Path))
		{
			return;
		}
		System.Windows.Controls.MenuItem opened = new System.Windows.Controls.MenuItem
		{
			Header = "切换已打开的窗口"
		};
		System.Windows.Controls.MenuItem associate = new System.Windows.Controls.MenuItem
		{
			Header = "关联正在运行的窗口",
			ToolTip = "用于游戏、特殊启动器或无法自动识别的软件；关联后点击切回该软件"
		};
		menu.Items.Add(opened);
		menu.Items.Add(associate);
		menu.Opened += (object s, RoutedEventArgs e) =>
		{
			// 用后台维护的窗口快照填充（无同步扫描）；随后异步增量刷新，完成后再重填一次
			Stopwatch timer = Stopwatch.StartNew();
			FillWindowMenu(opened, associate, entry);
			timer.Stop();
			Store.Trace("DOCKMENU windows ms=" + timer.ElapsedMilliseconds + " entry=" + entry.Name);
			RunningWindows.RefreshAsync(delegate
			{
				if (!menu.IsOpen)
				{
					return;
				}
				menu.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
				{
					if (menu.IsOpen)
					{
						FillWindowMenu(opened, associate, entry);
					}
				}));
			});
		};
	}

	private void FillWindowMenu(System.Windows.Controls.MenuItem opened, System.Windows.Controls.MenuItem associate, Entry entry)
	{
		opened.Items.Clear();
		associate.Items.Clear();
		List<RunningWindow> list = RunningWindows.For(entry);
		opened.IsEnabled = list.Count > 0;
		foreach (RunningWindow item in list)
		{
			RunningWindow selected = item;
			System.Windows.Controls.MenuItem menuItem = new System.Windows.Controls.MenuItem
			{
				Header = WindowLabel(selected),
				ToolTip = selected.Title
			};
			menuItem.Click += (object ss, RoutedEventArgs ee) =>
			{
				RunningWindows.ActivateHandle(selected.Handle);
			};
			FillWindowOps(menuItem, selected);
			opened.Items.Add(menuItem);
		}
		List<RunningWindow> list2 = RunningWindows.Snapshot();
		associate.IsEnabled = list2.Count > 0 || !string.IsNullOrEmpty(entry.WindowTarget);
		foreach (RunningWindow item2 in list2)
		{
			RunningWindow selected2 = item2;
			System.Windows.Controls.MenuItem menuItem2 = new System.Windows.Controls.MenuItem
			{
				Header = WindowLabel(selected2),
				ToolTip = selected2.Path,
				IsCheckable = true,
				IsChecked = string.Equals(entry.WindowTarget, selected2.Path, StringComparison.OrdinalIgnoreCase)
			};
			menuItem2.Click += (object ss, RoutedEventArgs ee) =>
			{
				BoardEditState before = BeginBoardEdit();
				entry.WindowTarget = selected2.Path;
				EndBoardEdit(before, "关联 Dock 窗口");
				Refresh();
			};
			associate.Items.Add(menuItem2);
		}
		if (!string.IsNullOrEmpty(entry.WindowTarget))
		{
			associate.Items.Add(new Separator());
			System.Windows.Controls.MenuItem menuItem3 = new System.Windows.Controls.MenuItem
			{
				Header = "取消手动关联"
			};
			menuItem3.Click += (object ss, RoutedEventArgs ee) =>
			{
				BoardEditState before = BeginBoardEdit();
				entry.WindowTarget = null;
				EndBoardEdit(before, "取消 Dock 窗口关联");
				Refresh();
			};
			associate.Items.Add(menuItem3);
		}
	}

	private static string WindowLabel(RunningWindow window)
	{
		string text = (string.IsNullOrWhiteSpace(window.Title) ? Path.GetFileNameWithoutExtension(window.Path) : window.Title);
		if (text.Length <= 72)
		{
			return text;
		}
		return text.Substring(0, 69) + "…";
	}
}
