using System;
using System.Collections.Generic;
using System.Linq;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Threading;

namespace GlassBoard;

public sealed class WidgetManager : IDisposable
{
	public readonly Controller C;

	public readonly NotesRepository Notes = new NotesRepository();

	public readonly TodoRepository Todos = new TodoRepository();

	public readonly WeatherEngine Weather;

	public MusicEngine Music;

	public readonly DeviceBattery Battery;

	private readonly WidgetRegistry<WidgetWindow> windows = new WidgetRegistry<WidgetWindow>();

	// Send 优先级：Background 队列里堆积的刷新任务（运行扫描/音乐轮询等）会把它拖后
	// 2-3 秒，时钟秒数就“隔两三秒跳一下”。Send 优先级 tick 插队到渲染/输入之前，
	// tick 内只有闹钟检查+文本赋值，无风险。
	private readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Send)
	{
		Interval = TimeSpan.FromSeconds(1.0)
	};

	private bool closed;

	private bool syncing;

	private bool pending;

	private bool recreate;

	private bool queued;

	private DateTime lastWeatherCheck = DateTime.MinValue;
	private DateTime lastTickUtc = DateTime.MinValue;

	public string LastError = "";

	// 面板打开失败冷却：同一面板 60s 内不反复重试（防止 error.log/弹窗风暴），
	// 用户点"重新打开组件"（Reopen）时清空强制重试。
	private readonly Dictionary<int, DateTime> failedPanels = new Dictionary<int, DateTime>();

	private readonly List<Window> reminderWindows = new List<Window>();

	internal List<WidgetWindow> SnapshotWindows => windows.Values.ToList();

	public bool MusicVisible => windows.Values.Any((WidgetWindow w) => w.IsVisible && w.Kinds.Contains("music"));

	public WidgetManager(Controller c)
	{
		C = c;
		Weather = new WeatherEngine(c);
		Weather.Changed += () =>
		{
			foreach (WidgetWindow value in windows.Values)
			{
				if (value.IsVisible)
				{
					value.UpdateWeather();
				}
			}
		};
		Battery = new DeviceBattery(c);
		Battery.Changed += RefreshBattery;
		timer.Tick += (object s, EventArgs e) =>
		{
			if (closed || Program.Exiting)
			{
				return;
			}
			// 诊断：DispatcherTimer 1s 若被 UI 线程阻塞，实际间隔会拉长到 2-3s（时钟秒数跳格）。
			double gapMs = (DateTime.UtcNow - lastTickUtc).TotalMilliseconds;
			if (lastTickUtc != DateTime.MinValue && gapMs > 1150.0)
			{
				Store.Trace("WIDGET tick gap=" + (int)gapMs + "ms");
			}
			lastTickUtc = DateTime.UtcNow;
			if ((DateTime.UtcNow - lastWeatherCheck).TotalSeconds >= 30.0)
			{
				lastWeatherCheck = DateTime.UtcNow;
				Weather.Update();
			}
			List<string> list = ClockRules.Check(C.Prefs.Widgets, DateTime.Now, DateTime.UtcNow);
			if (list.Count > 0)
			{
				C.Save();
				ShowReminder(list);
			}
			foreach (WidgetWindow value2 in windows.Values)
			{
				if (value2.IsVisible)
				{
					value2.Tick();
				}
			}
		};
		timer.Start();
	}

	private void ShowReminder(List<string> messages)
	{
		Window w = FeatureUi.Dialog("时间到了", null, 380.0, 230.0);
		w.Topmost = true;
		w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(24.0)
		};
		w.Content = stackPanel;
		stackPanel.Children.Add(new TextBlock
		{
			Text = string.Join("\n", messages),
			FontSize = 20.0,
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(0.0, 0.0, 0.0, 20.0)
		});
		WrapPanel wrapPanel = new WrapPanel();
		stackPanel.Children.Add(wrapPanel);
		wrapPanel.Children.Add(FeatureUi.Button("5 分钟后提醒", () =>
		{
			DateTime dueLocal = DateTime.Now.AddMinutes(5.0);
			C.Prefs.Widgets.Alarms.Add(new ClockAlarm
			{
				Label = string.Join(" · ", messages),
				DueLocal = dueLocal,
				Hour = dueLocal.Hour,
				Minute = dueLocal.Minute,
				Enabled = true
			});
			C.Save();
			w.Close();
		}));
		wrapPanel.Children.Add(FeatureUi.Button("知道了", () =>
		{
			w.Close();
		}));
		DispatcherTimer sound = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(2.0)
		};
		DateTime until = DateTime.UtcNow.AddSeconds(30.0);
		sound.Tick += (object s, EventArgs e) =>
		{
			if (DateTime.UtcNow >= until)
			{
				sound.Stop();
			}
			else
			{
				SystemSounds.Exclamation.Play();
			}
		};
		w.Closed += (object s, EventArgs e) =>
		{
			sound.Stop();
			reminderWindows.Remove(w);
		};
		reminderWindows.Add(w);
		w.Show();
		SystemSounds.Exclamation.Play();
		sound.Start();
		if (C.Tray != null)
		{
			C.Tray.ShowBalloonTip(5000, "GlassBoard 时间提醒", string.Join(" · ", messages), ToolTipIcon.Info);
		}
	}

	public void QueueSync()
	{
		if (closed || queued)
		{
			return;
		}
		queued = true;
		System.Windows.Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
		{
			queued = false;
			if (closed)
			{
				return;
			}
			try
			{
				Sync();
			}
			catch (Exception ex)
			{
				Store.Log(ex);
				LastError = "组件刷新失败：" + ex.Message;
				Store.Trace("WIDGET QUEUED FAILED " + ex);
			}
		}));
	}

	// 律动实时预览：只重建律动场景，不整窗 Sync。
	public void PreviewVisualizer()
	{
		foreach (WidgetWindow value in windows.Values.ToList())
		{
			if (value.PanelId == WidgetRules.VisualizerPanelId)
			{
				value.UpdateVisualizerStyle();
			}
		}
	}

	// 律动位置实时预览：拖动偏移滑杆时只重算窗口位置，不重建场景。
	public void PreviewVisualizerPosition()
	{
		foreach (WidgetWindow value in windows.Values.ToList())
		{
			if (value.PanelId == WidgetRules.VisualizerPanelId)
			{
				value.RepositionVisualizer();
			}
		}
	}

	public void SetVisible(bool visible)
	{
		foreach (WidgetWindow value in windows.Values)
		{
			if (visible && !C.GlassSuppressed)
			{
				value.Show();
				value.Tick();
				value.UpdateMusic();
				value.UpdateWeather();
				value.UpdateBattery();
			}
			else
			{
				value.HideWithConsent();
			}
		}
		if (visible)
		{
			// 组件（律动等）显示后把 Dock 提到 Z 序最顶：Dock 拖动/悬浮时绝不落在组件下方。
			C.Dock.RaiseAboveWidgets();
			if (Music != null)
			{
				Music.Wake();
			}
		}
	}

	public void Reopen()
	{
		recreate = true;
		failedPanels.Clear();
		Sync();
	}

	// Dock 要求组件沉到自己正下方（只对律动生效：律动永远贴桌面最底层）。
	internal void SinkWidgetsBelow(IntPtr dockHwnd)
	{
		foreach (WidgetWindow value in windows.Values)
		{
			if (value.PanelId != WidgetRules.VisualizerPanelId)
			{
				continue;
			}
			value.SinkBelow(dockHwnd);
		}
	}

	public void Sync()
	{
		if (closed)
		{
			return;
		}
		if (syncing)
		{
			pending = true;
			return;
		}
		syncing = true;
		try
		{
			do
			{
				pending = false;
				Reconcile();
			}
			while (pending && !closed);
		}
		finally
		{
			syncing = false;
		}
	}

	private void Reconcile()
	{
		WidgetOptions o = C.Prefs.Widgets;
		o.Normalize();
		Dictionary<int, List<string>> dictionary = WidgetRules.Layout(o);
		LastError = "";
		Store.Trace("WIDGET SYNC enabled=" + string.Join(",", WidgetRules.Kinds.Where((string k) => WidgetRules.Enabled(o, k))) + " panels=" + dictionary.Count);
		Notes.Flush();
		bool flag = recreate;
		recreate = false;
		foreach (int key in windows.Keys)
		{
			if (windows.TryGetValue(key, out var value) && (flag || value.IsStopped || !dictionary.TryGetValue(key, out var value2) || !value.Kinds.SequenceEqual(value2)))
			{
				windows.Remove(key, value);
				TryStop(value);
			}
		}
		if (!C.MusicNeeded && Music != null)
		{
			MusicEngine music = Music;
			Music = null;
			try
			{
				music.Dispose();
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
			// 引擎已销毁：让灵动岛解绑旧实例（否则岛挂死）
			C.ReattachMusic();
		}
		if (C.MusicNeeded && Music == null)
		{
			Music = new MusicEngine(C);
			Music.Changed += RefreshMusic;
			// 新实例：让灵动岛重新绑定，保证音乐页/收起条继续工作
			C.ReattachMusic();
		}
		HashSet<int> freshPanels = new HashSet<int>();
		foreach (KeyValuePair<int, List<string>> item in dictionary)
		{
			if (!windows.TryGetValue(item.Key, out var value3))
			{
				if (failedPanels.TryGetValue(item.Key, out DateTime coolUntil) && DateTime.UtcNow < coolUntil)
				{
					continue;
				}
				value3 = new WidgetWindow(this, item.Key);
				windows.Add(item.Key, value3);
				freshPanels.Add(item.Key);
			}
			try
			{
				value3.UpdateOptions(item.Value);
				if (C.GlassSuppressed)
				{
					value3.HideWithConsent();
				}
				else if (!value3.IsVisible)
				{
					value3.Show();
					// 首次显示沉到普通窗口层底部：开启组件不盖用户应用窗口。
					value3.SinkToBottom();
				}
				failedPanels.Remove(item.Key);
				Store.Trace("WIDGET SHOW panel=" + item.Key + " kinds=" + string.Join(",", item.Value) + " visible=" + value3.IsVisible + " loaded=" + value3.IsLoaded + " rect=" + value3.Left + "," + value3.Top + "," + value3.Width + "," + value3.Height);
			}
			catch (Exception ex2)
			{
				windows.Remove(item.Key, value3);
				TryStop(value3);
				Store.Log(ex2);
				Store.Trace("WIDGET FAILED panel=" + item.Key + " error=" + ex2);
				failedPanels[item.Key] = DateTime.UtcNow.AddSeconds(60.0);
				string firstFrame = (ex2.StackTrace ?? "").Split('\n').FirstOrDefault((string l) => l.Trim().StartsWith("在 GlassBoard") || l.Trim().StartsWith("at GlassBoard")) ?? "";
				firstFrame = firstFrame.Trim();
				LastError = "面板 " + (char)(65 + item.Key) + " 打开失败：" + ex2.GetType().Name + "：" + ex2.Message + (string.IsNullOrEmpty(firstFrame) ? "" : (" @" + firstFrame));
			}
		}
		timer.Interval = TimeSpan.FromSeconds((dictionary.Count != 0 || o.Clock || !o.Alarms.All((ClockAlarm a) => !a.Enabled) || o.TimerDueUtc.HasValue) ? 1 : 30);
		if (Music != null)
		{
			try
			{
				Music.Update();
				Music.Start();
			}
			catch (Exception ex3)
			{
				Store.Log(ex3);
				LastError = "音乐初始化失败：" + ex3.Message;
			}
		}
		Weather.Update();
		Battery.SetEnabled(o.Battery);
		ResolvePanelOverlaps(freshPanels);
	}

	// 分离/整合或历史位置残留时，多个面板窗口可能互相重叠，两层毛玻璃背景叠在一起。
	// 只允许"本次 Sync 新建"的面板让路：用户摆好的旧面板是固定障碍物，永不被动——
	// 否则开启新组件会把旧组件的位置挤走并落盘（用户反馈"影响另一个组件位置"）。
	// 按面板序检查普通面板（0-3）两两重叠；律动（面板 4）锚点定位不参与。
	private void ResolvePanelOverlaps(HashSet<int> freshPanels)
	{
		try
		{
			Rect area = SystemParameters.WorkArea;
			List<WidgetWindow> placed = new List<WidgetWindow>();
			foreach (int key in windows.Keys.Where((int k) => k >= 0 && k <= 3).OrderBy((int k) => k))
			{
				if (!windows.TryGetValue(key, out WidgetWindow w) || !w.IsVisible)
				{
					continue;
				}
				Rect r = new Rect(w.Left, w.Top, w.Width, w.Height);
				bool moved = false;
				if (freshPanels != null && freshPanels.Contains(key))
				{
					int guard = 0;
					while (guard++ < 8)
					{
						if (!placed.Any((WidgetWindow p) => !(r.Right <= p.Left + 1.0 || p.Left + p.Width <= r.Left + 1.0 || r.Bottom <= p.Top + 1.0 || p.Top + p.Height <= r.Top + 1.0)))
						{
							break;
						}
						WidgetWindow hit = placed.First((WidgetWindow p) => !(r.Right <= p.Left + 1.0 || p.Left + p.Width <= r.Left + 1.0 || r.Bottom <= p.Top + 1.0 || p.Top + p.Height <= r.Top + 1.0));
						double nx = r.Left;
						double ny = hit.Top + hit.Height + 16.0;
						if (ny + r.Height > area.Bottom - 8.0)
						{
							nx = hit.Left + hit.Width + 16.0;
							ny = area.Top + 16.0;
						}
						r = new Rect(nx, ny, r.Width, r.Height);
						moved = true;
					}
				}
				if (moved)
				{
					if (r.Right > area.Right - 8.0)
					{
						r.X = Math.Max(area.Left + 8.0, area.Right - 8.0 - r.Width);
					}
					if (r.Bottom > area.Bottom - 8.0)
					{
						r.Y = Math.Max(area.Top + 8.0, area.Bottom - 8.0 - r.Height);
					}
					w.Relocate(r.Left, r.Top);
					WidgetPanelPosition pos = C.Prefs.Widgets.Position(key);
					pos.Left = r.Left;
					pos.Top = r.Top;
					C.Save();
					Store.Trace("WIDGET overlap fixed panel=" + key + " -> " + r.Left + "," + r.Top);
				}
				placed.Add(w);
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	private void TryStop(WidgetWindow w)
	{
		try
		{
			w.Stop();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	private void RefreshMusic()
	{
		foreach (WidgetWindow item in windows.Values.ToList())
		{
			if (item.IsVisible)
			{
				item.UpdateMusic();
			}
		}
	}

	private void RefreshBattery()
	{
		foreach (WidgetWindow item in windows.Values.ToList())
		{
			if (item.IsVisible)
			{
				item.UpdateBattery();
			}
		}
	}

	public void RefreshNotes()
	{
		foreach (WidgetWindow item in windows.Values.ToList())
		{
			item.ReloadNotes();
		}
	}

	public void Assign(string kind, int panel)
	{
		Notes.Flush();
		WidgetRules.Assign(C.Prefs.Widgets, kind, panel);
		C.Save();
		Sync();
	}

	public void Enable(string kind, bool value)
	{
		WidgetRules.Enable(C.Prefs.Widgets, kind, value);
		Notes.Flush();
		C.Save();
		Store.Trace("WIDGET COMMAND kind=" + kind + " enabled=" + value);
		QueueSync();
	}

	public void Closed(WidgetWindow window, bool disable)
	{
		if (!windows.Remove(window.PanelId, window) || !(!closed & disable))
		{
			return;
		}
		foreach (string kind in window.Kinds)
		{
			WidgetRules.Enable(C.Prefs.Widgets, kind, value: false);
		}
		C.Save();
		Store.Trace("WIDGET CLOSED panel=" + window.PanelId);
		QueueSync();
	}

	public void Dispose()
	{
		closed = true;
		timer.Stop();
		foreach (Window item in reminderWindows.ToList())
		{
			item.Close();
		}
		foreach (WidgetWindow value in windows.Values)
		{
			windows.Remove(value.PanelId, value);
			TryStop(value);
		}
		try
		{
			Notes.Dispose();
			Todos.Dispose();
		}
		finally
		{
			Weather.Stop();
			Battery.Dispose();
			if (Music != null)
			{
				MusicEngine music = Music;
				Music = null;
				music.Dispose();
			}
		}
	}
}
