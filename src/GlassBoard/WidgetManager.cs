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

	private readonly Dictionary<string, WidgetWindow> windows = new Dictionary<string, WidgetWindow>();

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

	// 组件打开失败冷却：同一 kind 60s 内不反复重试（防止 error.log/弹窗风暴），
	// 用户点"重新打开组件"（Reopen）时清空强制重试。
	private readonly Dictionary<string, DateTime> failedKinds = new Dictionary<string, DateTime>();

	private readonly List<Window> reminderWindows = new List<Window>();

	internal List<WidgetWindow> SnapshotWindows => windows.Values.ToList();

	public bool MusicVisible => windows.Values.Any((WidgetWindow w) => w.IsVisible && w.Kind == "music");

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
			if (value.Kind == "visualizer")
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
			if (value.Kind == "visualizer")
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
		failedKinds.Clear();
		Sync();
	}

	// Dock 要求组件沉到自己正下方（只对律动生效：律动永远贴桌面最底层）。
	internal void SinkWidgetsBelow(IntPtr dockHwnd)
	{
		foreach (WidgetWindow value in windows.Values)
		{
			if (value.Kind != "visualizer")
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

	// 全分离改造后窗口高度一律由内容自适应（FitContent），DIY 高度滑杆之外不应有固定高度。
	// 老版本迁移时曾把旧面板高度平摊进 Height——这里一次性释放（律动除外，其尺寸完全由 DIY 决定），
	// 之后新建/恢复的组件都按内容自然高度落位。
	private void ReleaseLegacyHeights(WidgetOptions o)
	{
		if (o.KindHeightsReleased)
		{
			return;
		}
		foreach (WidgetKindPosition pos in o.KindPositions)
		{
			if (pos.Kind != "visualizer")
			{
				pos.Height = null;
			}
		}
		o.KindHeightsReleased = true;
		C.Save();
		Store.Trace("WIDGET heights released");
	}

	private void Reconcile()
	{
		WidgetOptions o = C.Prefs.Widgets;
		o.Normalize();
		MigrateBgPreset(o);
		MigrateKindLayout(o);
		ReleaseLegacyHeights(o);
		List<string> enabled = WidgetRules.Kinds.Where((string k) => WidgetRules.Enabled(o, k)).ToList();
		LastError = "";
		Store.Trace("WIDGET SYNC enabled=" + string.Join(",", enabled) + " windows=" + windows.Count);
		Notes.Flush();
		bool flag = recreate;
		recreate = false;
		foreach (string key in windows.Keys.ToList())
		{
			if (windows.TryGetValue(key, out var value) && (flag || value.IsStopped || !enabled.Contains(key)))
			{
				windows.Remove(key);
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
		foreach (string kind in enabled)
		{
			if (!windows.TryGetValue(kind, out var value3))
			{
				if (failedKinds.TryGetValue(kind, out DateTime coolUntil) && DateTime.UtcNow < coolUntil)
				{
					continue;
				}
				value3 = new WidgetWindow(this, kind);
				windows.Add(kind, value3);
			}
			try
			{
				value3.UpdateOptions(kind);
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
				failedKinds.Remove(kind);
				Store.Trace("WIDGET SHOW kind=" + kind + " visible=" + value3.IsVisible + " loaded=" + value3.IsLoaded + " rect=" + value3.Left + "," + value3.Top + "," + value3.Width + "," + value3.Height);
			}
			catch (Exception ex2)
			{
				windows.Remove(kind);
				TryStop(value3);
				Store.Log(ex2);
				Store.Trace("WIDGET FAILED kind=" + kind + " error=" + ex2);
				failedKinds[kind] = DateTime.UtcNow.AddSeconds(60.0);
				string firstFrame = (ex2.StackTrace ?? "").Split('\n').FirstOrDefault((string l) => l.Trim().StartsWith("在 GlassBoard") || l.Trim().StartsWith("at GlassBoard")) ?? "";
				firstFrame = firstFrame.Trim();
				LastError = "组件 " + WidgetRules.Names[Array.IndexOf(WidgetRules.Kinds, kind)] + " 打开失败：" + ex2.GetType().Name + "：" + ex2.Message + (string.IsNullOrEmpty(firstFrame) ? "" : (" @" + firstFrame));
			}
		}
		timer.Interval = TimeSpan.FromSeconds((enabled.Count != 0 || o.Clock || !o.Alarms.All((ClockAlarm a) => !a.Enabled) || o.TimerDueUtc.HasValue) ? 1 : 30);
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
		ResolveKindOverlaps();
	}

	// 面板制 → 全分离的一次性迁移：每个已启用 kind 的初始位置 = 原面板位置 + 级联偏移（+28px/窗，
	// 按 Kinds 数组序号），并做工作区钳制，保证不重叠、不出屏；Width/OpacityPercent 从原面板平摊
	// （Height 不平摊，交给内容自适应；HideControls 已废弃，不迁移）。律动保持锚点定位（Left/Top 仅记录，窗口仍按锚点+偏移摆放）。
	// 完成即 KindLayoutMigrated=true 并落盘——此后 *Panel 字段与 Panels 不再被任何逻辑读取。
	private void MigrateKindLayout(WidgetOptions o)
	{
		if (o.KindLayoutMigrated)
		{
			return;
		}
		try
		{
			Rect area = SystemParameters.WorkArea;
			int seq = 0;
			foreach (string kind in WidgetRules.Kinds)
			{
				if (!WidgetRules.Enabled(o, kind))
				{
					continue;
				}
				int oldPanel = kind switch
				{
					"music" => o.MusicPanel, 
					"weather" => o.WeatherPanel, 
					"clock" => o.ClockPanel, 
					"battery" => o.BatteryPanel, 
					"visualizer" => 4, 
					_ => o.NotesPanel, 
				};
				WidgetPanelPosition legacy = o.Position(oldPanel);
				WidgetKindPosition pos = o.KindPos(kind);
				pos.Width = legacy.Width;
				pos.OpacityPercent = null;
				double w = pos.Width ?? 420.0;
				double h = pos.Height ?? 240.0;
				double x = legacy.Left ?? (area.Right - w - 18.0 - (double)(oldPanel % 2) * (w - 8.0));
				double y = legacy.Top ?? (area.Top + 18.0 + (double)(oldPanel / 2 * 245));
				x += (double)(seq * 28);
				y += (double)(seq * 28);
				x = FeatureRules.Position(x, area.Left, area.Width, w);
				y = FeatureRules.Position(y, area.Top, area.Height, h);
				pos.Left = x;
				pos.Top = y;
				seq++;
			}
			o.KindLayoutMigrated = true;
			C.Save();
			Store.Trace("WIDGET MIGRATE kind layout: " + string.Join(",", o.KindPositions.Select((WidgetKindPosition p) => p.Kind + "=" + p.Left + "," + p.Top)));
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 透明度 → 四档预设的一次性归档：按旧解析（per-kind 覆盖 → 统一外观值 → 组件全局）的生效浓度落档。
	// =0 或原本 Frameless → 3（无框）；>=85 → 1（浓郁）；55-84 → 0（标准）；<55 → 2（轻透）。
	// 完成后 BgPresetMigrated=true，此后 BgPreset 是唯一背景来源（OpacityPercent 只留作旧档兼容）。
	private void MigrateBgPreset(WidgetOptions o)
	{
		if (o.BgPresetMigrated)
		{
			return;
		}
		try
		{
			foreach (string kind in WidgetRules.Kinds)
			{
				WidgetKindPosition pos = o.KindPositions.FirstOrDefault((WidgetKindPosition x) => x.Kind == kind);
				if (pos == null)
				{
					continue;
				}
				double oldPercent = pos.OpacityPercent ?? (C.Prefs.GlobalStyle.Unify ? Math.Max(10.0, C.Prefs.GlobalStyle.OpacityPercent) : o.OpacityPercent);
				int preset;
				if (oldPercent <= 0.0 || o.Style(kind).Frameless)
				{
					preset = 3;
				}
				else if (oldPercent >= 85.0)
				{
					preset = 1;
				}
				else if (oldPercent >= 55.0)
				{
					preset = 0;
				}
				else
				{
					preset = 2;
				}
				Store.Trace("WIDGET BGPRESET migrate kind=" + kind + " old=" + oldPercent.ToString("F0") + " -> preset=" + preset);
				pos.BgPreset = preset;
			}
			o.BgPresetMigrated = true;
			C.Save();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 存量自愈：窗口加载落位时若与已落位的其他组件重叠，沿 +X/+Y 逐级挪开（16px × 最多 50 次）。
	// 仍挪不开（会被推出工作区）则保留原位并打 Trace；障碍物 = 其余可见窗口（排除 visualizer 装饰层；
	// Locked 组件不可拖但仍是障碍物）。不重叠时零成本（不落盘）。
	private void ResolveKindOverlaps()
	{
		try
		{
			Rect area = SystemParameters.WorkArea;
			foreach (WidgetWindow w in windows.Values.ToList())
			{
				if (w == null || !w.IsVisible)
				{
					continue;
				}
				Rect r = new Rect(w.Left, w.Top, w.Width, w.Height);
				bool moved = false;
				bool stuck = false;
				int guard = 0;
				while (guard++ < 50)
				{
					WidgetWindow hit = windows.Values.FirstOrDefault((WidgetWindow p) => p != w && p.Kind != "visualizer" && p.IsVisible && !(r.Right <= p.Left || p.Left + p.Width <= r.Left || r.Bottom <= p.Top || p.Top + p.Height <= r.Top));
					if (hit == null)
					{
						break;
					}
					double nx = r.Left + 16.0;
					double ny = r.Top + 16.0;
					if (nx + r.Width <= area.Right + 1.0 && ny + r.Height <= area.Bottom + 1.0)
					{
						r = new Rect(nx, ny, r.Width, r.Height);
						moved = true;
					}
					else
					{
						stuck = true;
						break;
					}
				}
				if (moved)
				{
					w.Relocate(r.Left, r.Top);
					WidgetKindPosition pos = C.Prefs.Widgets.KindPos(w.Kind);
					pos.Left = r.Left;
					pos.Top = r.Top;
					C.Save();
					Store.Trace("WIDGET overlap fixed kind=" + w.Kind + " -> " + r.Left + "," + r.Top);
				}
				else if (stuck)
				{
					Store.Trace("WIDGET overlap stuck kind=" + w.Kind + " at " + r.Left + "," + r.Top);
				}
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
		WidgetWindow existing;
		if (!windows.TryGetValue(window.Kind, out existing) || existing != window || !(!closed & disable))
		{
			return;
		}
		windows.Remove(window.Kind);
		WidgetRules.Enable(C.Prefs.Widgets, window.Kind, value: false);
		C.Save();
		Store.Trace("WIDGET CLOSED kind=" + window.Kind);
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
			windows.Remove(value.Kind);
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
