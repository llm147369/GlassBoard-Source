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
		foreach (WidgetWindow value in new List<WidgetWindow>(windows.Values))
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
			if (GameModeRules.Active)
			{
				return; // 游戏模式全静默：天气/闹钟/组件 tick 全停，退出后自动补拉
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
				Label = string.Join(" 路 ", messages),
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
		foreach (WidgetWindow value in windows.Values.ToList())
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
		foreach (WidgetWindow value in windows.Values.ToList())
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

	// 统一外观/透明度改动后显式下发到每个组件窗口（不依赖签名重建）
	public void ApplyGlass()
	{
		foreach (WidgetWindow value in windows.Values.ToList())
		{
			if (value.Kind == "visualizer")
			{
				continue;
			}
			try
			{
				value.ApplyWidgetGlass();
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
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
			if (value3.DragActive)
			{
				// 拖动守卫：窗口正在被拖时跳过选项同步/重建，绝不把窗口拽回存档位置。
				continue;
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

	// 任一组件拖动中（聚合拖动守卫）：每秒 Tick 的日历/监控周期 UI 重活在拖动期间全部让路，
	// 保证拖动窗口独占 UI 线程与渲染帧预算。
	internal bool AnyDragActive()
	{
		foreach (WidgetWindow value in windows.Values.ToList())
		{
			if (value.DragActive)
			{
				return true;
			}
		}
		return false;
	}

	// —— 统一 placement 解算入口（四条路径共用：拖动 / DIY 改尺寸 / 重置位置 / 加载自愈）——
	// 输入 kind + 期望矩形，输出合法矩形：工作区钳制 →（可选）屏幕边吸附 →（可选）邻居吸附 →
	// 冲突解算：先平移自己让位（取位移最小的方向，锚住远离障碍物的一边）；仍放不下再钳制自身
	// 尺寸到刚好不重叠（不低于最小 240×140）。**永不修改其他组件的 Left/Top**。
	// 拖动路径传 snapEdges/snapNeighbors=true（贴边滑动、邻居吸附体验），其余路径 false。
	// Snap tolerance shared by drop-time SolvePlacement and live drag magnet (px)
	internal static double SnapThreshold = 14.0;

	// Live drag magnet: pull toward screen edges / neighbor edges while within SnapThreshold.
	// Smooth per-frame approach; final alignment still done by SolvePlacement on drop.
	internal Rect SnapMagnet(WidgetWindow self, Rect want)
	{
		Rect work = (self != null ? DesktopWindowPolicy.WorkArea(self) : SystemParameters.WorkArea);
		double w = want.Width;
		double h = want.Height;
		double left = want.Left;
		double top = want.Top;
		left = MagnetAxis(left, work.Left);
		left = MagnetAxis(left, work.Right - w);
		top = MagnetAxis(top, work.Top);
		top = MagnetAxis(top, work.Bottom - h);
		foreach (WidgetWindow p in Obstacles(self))
		{
			double ox = p.Left;
			double oy = p.Top;
			double ow = p.Width;
			double oh = p.Height;
			if (top < oy + oh + SnapThreshold && top + h > oy - SnapThreshold)
			{
				left = MagnetAxis(left, ox);
				left = MagnetAxis(left, ox + ow - w);
				left = MagnetAxis(left, ox + ow);
				left = MagnetAxis(left, ox - w);
			}
			if (oh - h > SnapThreshold)
			{
				double ct = oy + (oh - h) / 2.0;
				if (Math.Abs(top - ct) <= SnapThreshold && !Intersects(left, ct, w, h, p))
				{
					top = MagnetAxis(top, ct);
				}
			}
			if (left < ox + ow + SnapThreshold && left + w > ox - SnapThreshold)
			{
				top = MagnetAxis(top, oy);
				top = MagnetAxis(top, oy + oh - h);
				top = MagnetAxis(top, oy + oh);
				top = MagnetAxis(top, oy - h);
			}
			if (ow - w > SnapThreshold)
			{
				double cl = ox + (ow - w) / 2.0;
				if (Math.Abs(left - cl) <= SnapThreshold && !Intersects(left, top, w, h, p))
				{
					left = MagnetAxis(left, cl);
				}
			}
		}
		List<WidgetWindow> obs = Obstacles(self);
		for (int guard = 0; guard < 16; guard++)
		{
			WidgetWindow hit = null;
			foreach (WidgetWindow p in obs)
			{
				if (Intersects(left, top, w, h, p))
				{
					hit = p;
					break;
				}
			}
			if (hit == null)
			{
				break;
			}
			double ox = hit.Left;
			double oy = hit.Top;
			double ow = hit.Width;
			double oh = hit.Height;
			double best = double.MaxValue;
			double bestL = left;
			double bestT = top;
			TryShift(ox - w, top, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			TryShift(ox + ow, top, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			TryShift(left, oy - h, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			TryShift(left, oy + oh, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			if (best < double.MaxValue)
			{
				left = bestL;
				top = bestT;
				continue;
			}
			break;
		}
		return new Rect(left, top, w, h);
	}

	private static double MagnetAxis(double current, double line)
	{
		double d = line - current;
		double ad = Math.Abs(d);
		if (ad <= SnapThreshold)
		{
			return (ad <= 2.0) ? line : current + d * 0.45;
		}
		return current;
	}

	internal Rect SolvePlacement(string kind, Rect want, bool snapEdges, bool snapNeighbors, bool allowShrink)
	{
		windows.TryGetValue(kind, out WidgetWindow self);
		if (self != null && self.DragActive)
		{
			// 拖动守卫：正在被拖的窗口不做任何解算，原样返回期望矩形。
			return want;
		}
		Rect work = (self != null ? DesktopWindowPolicy.WorkArea(self) : SystemParameters.WorkArea);
		double w = (double.IsNaN(want.Width) || want.Width < 1.0) ? 240.0 : want.Width;
		double h = (double.IsNaN(want.Height) || want.Height < 1.0) ? 140.0 : want.Height;
		double left = want.Left;
		double top = want.Top;
		if (double.IsNaN(left))
		{
			left = work.Right - w - 18.0;
		}
		if (double.IsNaN(top))
		{
			top = work.Top + 18.0;
		}
		if (snapEdges)
		{
			if (Math.Abs(left - work.Left) <= SnapThreshold)
			{
				left = work.Left;
			}
			else if (Math.Abs(left + w - work.Right) <= SnapThreshold)
			{
				left = work.Right - w;
			}
			if (Math.Abs(top - work.Top) <= SnapThreshold)
			{
				top = work.Top;
			}
			else if (Math.Abs(top + h - work.Bottom) <= SnapThreshold)
			{
				top = work.Bottom - h;
			}
		}
		if (snapNeighbors)
		{
			foreach (WidgetWindow p in Obstacles(self))
			{
				double ox = p.Left;
				double oy = p.Top;
				double ow = p.Width;
				double oh = p.Height;
				bool vRange = top < oy + oh + SnapThreshold && top + h > oy - SnapThreshold;
				if (vRange)
				{
					if (Math.Abs(left - ox) <= SnapThreshold)
					{
						left = ox;
					}
					else if (Math.Abs(left + w - (ox + ow)) <= SnapThreshold)
					{
						left = ox + ow - w;
					}
					else if (Math.Abs(left - (ox + ow)) <= SnapThreshold)
					{
						left = ox + ow;
					}
					else if (Math.Abs(left + w - ox) <= SnapThreshold)
					{
						left = ox - w;
					}
					if (oh - h > SnapThreshold)
					{
						double ct = oy + (oh - h) / 2.0;
						if (Math.Abs(top - ct) <= SnapThreshold)
						{
							top = ct;
						}
					}
				}
				bool hRange = left < ox + ow + SnapThreshold && left + w > ox - SnapThreshold;
				if (hRange)
				{
					if (Math.Abs(top - oy) <= SnapThreshold)
					{
						top = oy;
					}
					else if (Math.Abs(top + h - (oy + oh)) <= SnapThreshold)
					{
						top = oy + oh - h;
					}
					else if (Math.Abs(top - (oy + oh)) <= SnapThreshold)
					{
						top = oy + oh;
					}
					else if (Math.Abs(top + h - oy) <= SnapThreshold)
					{
						top = oy - h;
					}
					if (ow - w > SnapThreshold)
					{
						double cl = ox + (ow - w) / 2.0;
						if (Math.Abs(left - cl) <= SnapThreshold)
						{
							left = cl;
						}
					}
				}
			}
		}
		// 冲突解算：只动自己。逐轮找重叠障碍物，选位移最小的平移候选（左/右/上/下四方向），
		// 平移不可行（越界或仍相交）时再缩尺寸（仅 allowShrink）。
		List<WidgetWindow> obs = Obstacles(self);
		for (int guard = 0; guard < 16; guard++)
		{
			WidgetWindow hit = obs.FirstOrDefault((WidgetWindow p) => Intersects(left, top, w, h, p));
			if (hit == null)
			{
				break;
			}
			double ox = hit.Left;
			double oy = hit.Top;
			double ow = hit.Width;
			double oh = hit.Height;
			double best = double.MaxValue;
			double bestL = left;
			double bestT = top;
			TryShift(ox - w, top, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			TryShift(ox + ow, top, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			TryShift(left, oy - h, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			TryShift(left, oy + oh, ref left, ref top, ref best, ref bestL, ref bestT, w, h, obs, work);
			if (best < double.MaxValue)
			{
				left = bestL;
				top = bestT;
				continue;
			}
			// 平移不可行 → 钳制自身尺寸到刚好不重叠（贴近障碍物边缘）
			if (!allowShrink)
			{
				break;
			}
			bool shrunk = false;
			if (w > (kind == "calendar" ? 140.0 : 240.0) && ox > left)
			{
				double nw = Math.Max((kind == "calendar" ? 140.0 : 240.0), ox - left);
				if (nw < w)
				{
					w = nw;
					shrunk = true;
				}
			}
			if (h > 140.0 && oy > top)
			{
				double nh = Math.Max(140.0, oy - top);
				if (nh < h)
				{
					h = nh;
					shrunk = true;
				}
			}
			if (!shrunk)
			{
				break;
			}
		}
		left = FeatureRules.Position(left, work.Left, work.Width, w);
		top = FeatureRules.Position(top, work.Top, work.Height, h);
		return new Rect(left, top, w, h);
	}

	// 平移候选：钳回工作区后与障碍物不重叠才入选，取位移最小者。
	private static void TryShift(double nl, double nt, ref double left, ref double top, ref double best, ref double bestL, ref double bestT, double w, double h, List<WidgetWindow> obs, Rect work)
	{
		double nl2 = FeatureRules.Position(nl, work.Left, work.Width, w);
		double nt2 = FeatureRules.Position(nt, work.Top, work.Height, h);
		if (obs.Any((WidgetWindow p) => Intersects(nl2, nt2, w, h, p)))
		{
			return;
		}
		double dist = Math.Abs(nl2 - left) + Math.Abs(nt2 - top);
		if (dist < best)
		{
			best = dist;
			bestL = nl2;
			bestT = nt2;
		}
	}

	// 障碍物 = 其余可见组件窗口（排除自己与 visualizer 桌面装饰层；Locked 组件不可拖但仍是障碍物）。
	private List<WidgetWindow> Obstacles(WidgetWindow self)
	{
		List<WidgetWindow> list = new List<WidgetWindow>();
		foreach (WidgetWindow p in windows.Values)
		{
			if (p != self && p.Kind != "visualizer" && p.IsVisible)
			{
				list.Add(p);
			}
		}
		return list;
	}

	private static bool Intersects(double l, double t, double w, double h, WidgetWindow p)
	{
		return !(l + w <= p.Left || p.Left + p.Width <= l || t + h <= p.Top || p.Top + p.Height <= t);
	}

	// DIY 尺寸滑杆实时路径：应用宽度/高度 → UpdateOptions → SolvePlacement 解算自身位置（含必要时
	// 收缩到不重叠）→ 落位。只动自己；visualizer 不解算（锚点定位）。调用方负责落盘。
	internal void ResizeKind(string kind, double? width, double? height)
	{
		if (kind == "visualizer")
		{
			WidgetKindPosition vp = C.Prefs.Widgets.KindPos(kind);
			if (width.HasValue)
			{
				vp.Width = Math.Round(width.Value);
			}
			if (height.HasValue)
			{
				vp.Height = Math.Round(height.Value);
			}
			if (windows.TryGetValue(kind, out WidgetWindow vw) && vw != null && !vw.IsStopped)
			{
				vw.UpdateOptions(kind);
			}
			return;
		}
		WidgetKindPosition pos = C.Prefs.Widgets.KindPos(kind);
		if (width.HasValue)
		{
			pos.Width = Math.Round(width.Value);
		}
		if (height.HasValue)
		{
			pos.Height = Math.Round(height.Value);
		}
		if (!windows.TryGetValue(kind, out WidgetWindow w) || w == null || w.IsStopped)
		{
			return;
		}
		w.UpdateOptions(kind);
		Rect solved = SolvePlacement(kind, new Rect(w.Left, w.Top, w.Width, w.Height), snapEdges: false, snapNeighbors: false, allowShrink: true);
		bool moved = Math.Abs(solved.Left - w.Left) > 0.5 || Math.Abs(solved.Top - w.Top) > 0.5;
		bool sized = Math.Abs(solved.Width - w.Width) > 0.5;
		if (moved)
		{
			pos.Left = solved.Left;
			pos.Top = solved.Top;
			Store.Trace("WIDGET RESIZE move kind=" + kind + " -> " + Math.Round(solved.Left) + "," + Math.Round(solved.Top));
		}
		if (sized)
		{
			pos.Width = Math.Round(solved.Width);
			Store.Trace("WIDGET RESIZE shrink kind=" + kind + " w=" + Math.Round(solved.Width));
		}
		if (moved || sized)
		{
			w.UpdateOptions(kind);
		}
	}

	// 重置位置：清除旧位置后按**实际尺寸**级联排布（级联步进 = 上一个组件的实际宽/高 + 16px 间距），
	// 右上角起向下排、触底换列；律动保持锚点定位。排布结果立即落盘。
	internal void ResetLayout()
	{
		WidgetOptions o = C.Prefs.Widgets;
		o.Panels.Clear();
		o.KindPositions.Clear();
		C.Prefs.Placement.WidgetLeft = null;
		C.Prefs.Placement.WidgetTop = null;
		Sync();
		Rect area = SystemParameters.WorkArea;
		double x = area.Right - 18.0;
		double y = area.Top + 18.0;
		double colW = 0.0;
		foreach (string kind in WidgetRules.Kinds)
		{
			if (!WidgetRules.Enabled(o, kind) || kind == "visualizer")
			{
				continue;
			}
			if (!windows.TryGetValue(kind, out WidgetWindow w) || w == null || !w.IsVisible)
			{
				continue;
			}
			double wd = (double.IsNaN(w.Width) ? WidgetSizing.SuggestedWidth(kind, area.Width) : w.Width);
			double ht = (double.IsNaN(w.Height) ? 240.0 : w.Height);
			if (y + ht > area.Bottom - 18.0)
			{
				x -= colW + 16.0;
				y = area.Top + 18.0;
				colW = 0.0;
			}
			WidgetKindPosition pos = o.KindPos(kind);
			pos.Left = x - wd;
			pos.Top = y;
			w.Relocate(FeatureRules.Position(pos.Left.Value, area.Left, area.Width, wd), FeatureRules.Position(pos.Top.Value, area.Top, area.Height, ht));
			colW = Math.Max(colW, wd);
			y += ht + 16.0;
		}
		C.Save();
		Store.Trace("WIDGET RESET layout actual-size cascade");
	}

	// 加载自愈：仅当窗口与障碍物重叠时才解算（同一 SolvePlacement 入口，允许必要时收缩自身尺寸），
	// 一次到位——解算结果保证不与任何障碍物相交，因此不会像旧实现那样级联推挤邻居。
	private void ResolveKindOverlaps()
	{
		if (C.Prefs.Widgets.Locked)
		{
			Store.Trace("WIDGET OVERLAP skip locked");
			return;
		}
		try
		{
			foreach (WidgetWindow w in windows.Values.ToList())
			{
				if (w == null || !w.IsVisible || w.Kind == "visualizer" || w.DragActive)
				{
					// DragActive：拖动守卫——正在被拖的窗口既不挪动也不收缩，位置完全交给鼠标。
					continue;
				}
				if (!Obstacles(w).Any((WidgetWindow p) => Intersects(w.Left, w.Top, w.Width, w.Height, p)))
				{
					continue;
				}
				Rect solved = SolvePlacement(w.Kind, new Rect(w.Left, w.Top, w.Width, w.Height), snapEdges: false, snapNeighbors: false, allowShrink: true);
				bool moved = Math.Abs(solved.Left - w.Left) > 0.5 || Math.Abs(solved.Top - w.Top) > 0.5;
				bool sized = Math.Abs(solved.Width - w.Width) > 0.5;
				WidgetKindPosition pos = C.Prefs.Widgets.KindPos(w.Kind);
				if (moved)
				{
					w.Relocate(solved.Left, solved.Top);
					pos.Left = solved.Left;
					pos.Top = solved.Top;
					Store.Trace("WIDGET overlap fixed kind=" + w.Kind + " -> " + Math.Round(solved.Left) + "," + Math.Round(solved.Top));
				}
				if (sized)
				{
					pos.Width = Math.Round(solved.Width);
					w.UpdateOptions(w.Kind);
					Store.Trace("WIDGET overlap shrunk kind=" + w.Kind + " w=" + Math.Round(solved.Width));
				}
				if (moved || sized)
				{
					C.Save();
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
		foreach (WidgetWindow value in windows.Values.ToList())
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
