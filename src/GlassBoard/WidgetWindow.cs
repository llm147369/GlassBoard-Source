using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GlassBoard;

public sealed class WidgetWindow : GlassWindow
{
	private TextBlock weekday;

	private TextBlock clockHours;

	private TextBlock clockMinutes;

	private TextBlock clockSeconds;

	private FrameworkElement weatherIcon;

	private string musicLayoutSignature = "";

	private readonly WidgetManager M;
	private bool desktopRaised;

	private readonly Border moveGrip;

	public readonly string Kind;

	// 手动拖动管线状态：裸拖与 grip/指针拖共用。抓取偏移制（鼠标 ? 窗口左上角），
	// MouseMove 热路径只有一行位置计算；dragActive 期间一切位置/尺寸/重烘焙入口被守卫。
	private bool dragActive;
	private bool gripDragging;
	private double dragOffsetX;
	private double dragOffsetY;
	private Point dragDownPoint;
	internal bool DragActive => dragActive || gripDragging;

	

	private bool stopped;

	private bool editingNotes;

	private bool building;

	private bool resizing;

	private string signature = "";

	private StackPanel stack;

	// 非日历组件的字号缩放（与日历 FitContent 同机制）：缩放一律直接改 FontSize，
	// 文字按最终字号重新排版 + 重新栅格化，任何缩放系数下都清晰；LayoutTransform 恒为 null。
	private double contentFontScale = 1.0;
	private Grid clockStyle1Grid;
	private Viewbox clockStyle1Box;
	private Viewbox clockStyle5Box;
	private Grid clockColGrid;
	private Grid clockTransformGrid;
	private Grid weatherGrid;
	private Grid musicGrid;
	private Button musicPrev;
	private Button musicNext;
	private readonly List<Grid> monRows = new List<Grid>();
	private readonly List<Grid> batteryRows = new List<Grid>();
	private bool dragMoved;
	private bool monNullLogged;
	private DateTime monLogAt;
	private bool capturedForDrag;
	private int dragFrameNo;
	private Rect dragWa;
	private System.Windows.Media.Effects.Effect dragSavedShadow;

	private ScrollViewer viewport;

	private Grid contentScale;

	private double minimumWidgetHeight = 200.0;

	private ImageSource shownArtwork;

	private bool? shownPlaying;

	private TextBlock clock;

	private TextBlock date;

	private TextBlock clockStatus;

	private TextBlock weatherTemperature;

	private TextBlock weatherPlace;

	private TextBlock weatherDetails;

	private TextBlock weatherStatus;

	private StackPanel batteryList;

	private TextBlock batteryStatus;

	// —— 今日卡片 ——
	private TextBlock calCardHeader;

	private TextBlock calCardBigDay;

	private TextBlock calCardLunar;

	private TextBlock calCardTerm;

		// 今日卡片基准内容宽（基准字号 78/84 下的大数字文本宽）：字号缩放 k 的分母，恒定不变防极限环。
		private double calBaseContentW = 128.0;
		private DateTime lastCalCardCheck;

	// —— 系统监控卡片 ——
	private TextBlock monCpuText;

	private TextBlock monMemText;

	private TextBlock monNetText;

	private TextBlock monGpuText;

	private ProgressBar monCpuBar;

	private ProgressBar monMemBar;

	private ProgressBar monNetBar;

	private ProgressBar monGpuBar;

	private FrameworkElement monGpuRow;

	private TextBlock musicTitle;

	private TextBlock musicArtist;

	private TextBlock musicStatus;

	private TextBlock noteStatus;

	private Border cover;

	private Button play;

	private Border musicBarTrack;

	private Border musicBarFill;

	private TextBlock musicTime;

	private TextBlock musicTimeCur;

	private TextBlock musicTimeTotal;

	private Grid musicTimeGrid;

	private Grid musicCoverSpinHost;

	private RotateTransform musicCoverSpin;

	private double musicCoverBaseRadius = 16.0;

	private bool musicSeeking;

	private DispatcherTimer musicProgressTimer;

	private ComboBox notePicker;

	private TextBox noteTitle;

	private TextBox noteBody;

	private NoteItem currentNote;

	// 待办区（todo 入口在 Header 右上角“+”；默认收起，展开后显示输入行+今日/历史列表）
	private StackPanel todoZone;

	private TextBox todoInput;

	private StackPanel todoTodayList;

	private StackPanel todoHistoryList;
	private TextBox todoWInput;

	private StackPanel todoWToday;

	private StackPanel todoWHistory;

	private TextBlock todoWCount;

	private Button todoWHistBtn;

	private bool todoWHistOpen;

	private bool todoWRefreshing;

	private bool todoOpen;

	private bool refreshingTodos;

	private TextBlock posterDay;

	private TextBlock posterMonth;

	private TextBlock orbitLabel;

	private RotateTransform hourRotation;

	private RotateTransform minuteRotation;

	private System.Windows.Shapes.Path orbitArc;

	private string clockStamp = "";

	// —— 音乐律动 ——
	private Canvas vizCanvas;
	private Grid vizScaleHost;

	private DispatcherTimer vizTimer;

	private DateTime vizLast = DateTime.MinValue;

	private int vizStyle = -1;

	private int vizPalette;

	private double[] vizPartSeed;

	private bool vizAttached;

	private readonly double[] vizEnv = new double[24];

	private readonly double[] vizTarget = new double[24];

	private readonly double[] vizPeak = new double[24];

	private readonly double[] vizVel = new double[24];

	private System.Windows.Shapes.Path vizWaveA;

	private System.Windows.Shapes.Path vizWaveB;

	private System.Windows.Shapes.Path vizWaveC;

	private readonly List<FrameworkElement> vizShapes = new List<FrameworkElement>();

	private readonly List<EllipseGeometry> vizOrbit = new List<EllipseGeometry>();

	private double vizWavePhase;



	private bool BareShell => (Kind == "visualizer" || StyleFor(Kind).Frameless);

	private string AppearanceSignature => StyleFor(Kind).Signature() + "/" + M.C.Prefs.Widgets.Locked;

	public bool IsStopped => stopped;


	private WidgetStyle StyleFor(string kind)
	{
		return M.C.Prefs.Widgets.Style(kind);
	}

	private void InitializeBareDragging()
	{
		// 律动组件是独立无框装饰：点击不拖动、无任何交互。
		if (Kind == "visualizer")
		{
			return;
		}
		// 裸拖（不依赖 DragMove 模态）：MouseDown 零延迟进拖动态（只记起点，不 Handled、不捕获，
		// 点击语义原样保留）→ MouseMove 先校验左键、再 1:1 跟随（热路径只算位置）→
		// MouseUp 真拖过才做一次 SolvePlacement 落位 + 落盘。
		Root.PreviewMouseMove += (object a, MouseEventArgs e) =>
		{
			// 悬浮跟走防护第一道：Win32 实时按键状态校验（WPF e.LeftButton/Mouse.LeftButton
			// 在捕获态偶发误报 Released，会中途掐断拖动）。左键没按住立刻清拖动态；
			// 若本次真拖过但 MouseUp 事件被吞（捕获被夺/事件路由断裂），这里兜底落位。
			if ((Native.GetAsyncKeyState(1) & 0x8000) == 0)
			{
				FinishDrag();
				dragActive = false;
				GlassWindow.GlobalDragPaused = gripDragging || dragActive;
				return;
			}
			if (!dragActive)
			{
				return;
			}
			Point current = Mouse.GetPosition(null);
			double dx = current.X - dragDownPoint.X;
			double dy = current.Y - dragDownPoint.Y;
			if (!dragMoved)
			{
				// 未达位移阈值：不算拖动（此时松手 = 普通点击，原样放行给原元素——
				// 日历切月/选日期/回今天全靠这条）。阈值 4px（曼哈顿）防手抖误吞点击。
				if (Math.Abs(dx) + Math.Abs(dy) < 4.0)
				{
					return;
				}
				dragMoved = true;
				DragShadowOff();
				DragMove();
				FinishDrag();
				return;
			}
		};
		Root.LostMouseCapture += (object a, MouseEventArgs e) =>
		{
			// 悬浮跟走防护第二道：捕获被夺/窗口失焦时清拖动态（up 丢失时由按键校验兜底落位）。
			Store.Trace("WIDGET DRAG lost kind=" + Kind + " active=" + dragActive + " moved=" + dragMoved);
			if (dragActive && dragMoved)
			{
				FinishDrag();
			}
			dragActive = false;
			gripDragging = false;
			GlassWindow.GlobalDragPaused = gripDragging || dragActive;
		};
		Root.PreviewMouseLeftButtonUp += (object a, MouseButtonEventArgs e) =>
		{
			Store.Trace("WIDGET DRAG up-event kind=" + Kind + " active=" + dragActive + " moved=" + dragMoved + " at=" + Math.Round(Left) + "," + Math.Round(Top));
			if (!dragActive)
			{
				return;
			}
			FinishDrag();
			gripDragging = false;
			GlassWindow.GlobalDragPaused = gripDragging || dragActive;
		};
		Root.PreviewMouseLeftButtonDown += (object a, MouseButtonEventArgs e) =>
		{
			if (BareShell && !M.C.Prefs.Widgets.Locked && e.ButtonState == MouseButtonState.Pressed)
			{
				DependencyObject dependencyObject = e.OriginalSource as DependencyObject;
				while (dependencyObject != null && dependencyObject != Root)
				{
					if (dependencyObject is ButtonBase || dependencyObject is TextBoxBase || dependencyObject is ComboBox || dependencyObject is Thumb || dependencyObject is ScrollBar)
					{
						return;
					}
					dependencyObject = ((dependencyObject is Visual) ? VisualTreeHelper.GetParent(dependencyObject) : LogicalTreeHelper.GetParent(dependencyObject));
				}
				if (dependencyObject == Root)
				{
					// 零延迟进入拖动态：记录抓取偏移（鼠标屏幕坐标 ? 窗口 Left/Top），不 Handled、不捕获。
					Point p = Mouse.GetPosition(null);
					dragActive = true;
					GlassWindow.GlobalDragPaused = true;
					dragMoved = false;
					capturedForDrag = false;
					dragFrameNo = 0;
					dragDownPoint = p;
							dragWa = DesktopWindowPolicy.WorkArea(this);
					dragOffsetX = p.X - Left;
					dragOffsetY = p.Y - Top;
					Store.Trace("WIDGET DRAG down kind=" + Kind + " src=" + e.OriginalSource.GetType().Name + " off=" + Math.Round(dragOffsetX) + "," + Math.Round(dragOffsetY) + " at=" + Math.Round(Left) + "," + Math.Round(Top));
				}
			}
		};
	}

	// 拖动落位（幂等）：真拖过才执行一次 SolvePlacement 吸附解算 + 落盘 + 重烘焙。
	// 调用点：MouseUp 事件、MouseMove 按键校验兜底（up 被吞时）、LostMouseCapture。
	private void FinishDrag()
	{
		if (!dragMoved)
		{
			// 没拖过 = 普通点击：什么都不做，点击自然到达原元素（日历切月/选日期靠这个保持可靠）。
			dragActive = false;
				GlassWindow.GlobalDragPaused = gripDragging || dragActive;
			return;
		}
		dragMoved = false;
		dragActive = false;
				GlassWindow.GlobalDragPaused = gripDragging || dragActive;
		DragShadowOn();
		try
		{
			Root.ReleaseMouseCapture();
		}
		catch
		{
		}
		double l = Left;
		double t = Top;
		// 落位时才跑一次 SolvePlacement：屏幕边吸附 + 邻居吸附 + 冲突解算。
		ResolveDrag(ref l, ref t, pointer: false);
		Store.Trace("WIDGET DRAG solved kind=" + Kind + " raw=" + Math.Round(Left) + "," + Math.Round(Top) + " -> " + Math.Round(l) + "," + Math.Round(t));
		Left = l;
		Top = t;
		WidgetKindPosition widgetPanelPosition = M.C.Prefs.Widgets.KindPos(Kind);
		widgetPanelPosition.Left = Left;
		widgetPanelPosition.Top = Top;
		if (Kind == "clock")
		{
			M.C.Prefs.Placement.WidgetLeft = Left;
			M.C.Prefs.Placement.WidgetTop = Top;
		}
		M.C.Save();
		Backdrop(LightTheme);
		ApplyWidgetGlass();
		// 拖动结束后把 Dock 提回组件之上（律动/时钟等绝不盖住 Dock）。
		M.C.Dock.RaiseAboveWidgets();
	}

	// 拖动守卫：拖动态期间任何路径的 Backdrop 重烘焙都直接跳过（烘焙结果基于旧位置，会闪）。
	public override void Backdrop(bool light)
	{
		if (dragActive || gripDragging)
		{
			return;
		}
		base.Backdrop(light);
	}

	// 拖动期间暂停实时模糊循环：100ms 重捕+换图会在拖动中周期性锁渲染管线，
	// 且捕获区含自家窗口画面，底图出现组件副本叠影（用户看到两个相同组件）。
	// 落位后 FinishDrag 走 Backdrop 隐藏式重烘恢复正确底图。
	protected override bool PauseLiveBlur => dragActive || gripDragging;

	// 手动拖入口：记录抓取偏移并捕获鼠标（标题拖共用）。
	private void BeginManualDrag()
	{
		if (M.C.Prefs.Widgets.Locked)
		{
			return;
		}
		Point p = Mouse.GetPosition(null);
		dragActive = true;
		GlassWindow.GlobalDragPaused = true;
		dragMoved = true;
		capturedForDrag = false;
		dragFrameNo = 0;
		dragDownPoint = p;
		dragWa = DesktopWindowPolicy.WorkArea(this);
		dragOffsetX = p.X - Left;
		dragOffsetY = p.Y - Top;
		DragShadowOff();
		DragMove();
		FinishDrag();
		Store.Trace("WIDGET DRAG manual down kind=" + Kind + " off=" + Math.Round(dragOffsetX) + "," + Math.Round(dragOffsetY) + " at=" + Math.Round(Left) + "," + Math.Round(Top));
	}

	// 拖动管线统一入口：候选位置 → WidgetManager.SolvePlacement（工作区钳制 → 屏幕边吸附 →
	// 邻居吸附 → 冲突解算：先平移自己让位、仍放不下才钳制自身尺寸，永不推邻居）。
	private void ResolveDrag(ref double left, ref double top, bool pointer)
	{
		Rect solved = M.SolvePlacement(Kind, new Rect(left, top, Width, Height), snapEdges: true, snapNeighbors: true, allowShrink: false);
		left = solved.Left;
		top = solved.Top;
	}

	// —— 拖动性能三件套：关阴影 / 暂停 LiveBlur / 渲染帧驱动 ——

	// DropShadowEffect 在 AllowsTransparency 透明窗口上是软件渲染大头：拖动每帧整窗
	// 重绘都要重算阴影，掉帧明显。拖动期间卸下阴影，落位后原样恢复。
	private void DragShadowOff()
	{
		if (Surface.Effect != null)
		{
			dragSavedShadow = Surface.Effect;
			Surface.Effect = null;
		}
	}

	private void DragShadowOn()
	{
		if (dragSavedShadow != null)
		{
			Surface.Effect = dragSavedShadow;
			dragSavedShadow = null;
		}
	}
	private void OnWidgetSourceInitialized(object sender, EventArgs e)
	{
		System.Windows.Interop.HwndSource hwndSource = (System.Windows.Interop.HwndSource)System.Windows.PresentationSource.FromVisual(this);
		if (hwndSource != null)
		{
			hwndSource.AddHook(WidgetWndProc);
		}
	}

	private const int WM_MOVING = 0x0216;

	[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
	private struct WIDGETRECT
	{
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;
	}

	private IntPtr WidgetWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
	{
		if (msg == WM_MOVING && lParam != IntPtr.Zero)
		{
			WIDGETRECT wrect = (WIDGETRECT)System.Runtime.InteropServices.Marshal.PtrToStructure(lParam, typeof(WIDGETRECT));
			Rect wa = DesktopWindowPolicy.WorkArea(this);
			int ww = wrect.Right - wrect.Left;
			int wh = wrect.Bottom - wrect.Top;
			int nleft = (int)Math.Round(FeatureRules.Position(wrect.Left, wa.Left, wa.Width, ww));
			int ntop = (int)Math.Round(FeatureRules.Position(wrect.Top, wa.Top, wa.Height, wh));
			if (nleft != wrect.Left || ntop != wrect.Top)
			{
				wrect.Left = nleft;
				wrect.Top = ntop;
				wrect.Right = nleft + ww;
				wrect.Bottom = ntop + wh;
				System.Runtime.InteropServices.Marshal.StructureToPtr(wrect, lParam, false);
				handled = true;
				Store.Trace("WIDGET DRAG moving clamp kind=" + Kind + " -> " + nleft + "," + ntop + " " + ww + "x" + wh);
			}
		}
		return IntPtr.Zero;
	}


	private Brush StyleInk(string kind)
	{
		WidgetStyle widgetStyle = StyleFor(kind);
		Brush brush;
		if (widgetStyle.TextColor == "")
		{
			brush = (M.C.Prefs.Light ? Polish.Ink(light: true) : Brushes.White);
		}
		else
		{
			brush = (Brush)new BrushConverter().ConvertFromString(widgetStyle.TextColor);
		}
		if (brush is SolidColorBrush { Color: var color })
		{
			color.A = (byte)Math.Round(255.0 * widgetStyle.TextOpacity / 100.0);
			SolidColorBrush solidColorBrush2 = new SolidColorBrush(color);
			solidColorBrush2.Freeze();
			return solidColorBrush2;
		}
		return brush;
	}

	private void PaintText(DependencyObject root, WidgetStyle s, Brush ink)
	{
		if (root is TextBlock textBlock)
		{
			textBlock.Foreground = ink;
			textBlock.Opacity = 1.0;
		}
		if (root is Control control)
		{
			control.Foreground = ink;
		}
		for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
		{
			PaintText(VisualTreeHelper.GetChild(root, i), s, ink);
		}
	}

	private void EnsureBacking(Border card, bool want)
	{
		Grid grid = card.Child as Grid;
		if (want)
		{
			if (grid != null && grid.Children.Count > 0 && grid.Children[0] is Border backing0 && backing0.Tag as string == "backing")
			{
				return;
			}
			UIElement content = card.Child;
			Border backing = new Border
			{
				Tag = "backing",
				CornerRadius = new CornerRadius(Math.Max(0.0, card.CornerRadius.TopLeft - 1.0)),
				Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(26, LightTheme ? (byte)255 : (byte)0, LightTheme ? (byte)255 : (byte)0, LightTheme ? (byte)255 : (byte)0)),
				Margin = new Thickness(1.0),
				IsHitTestVisible = false
			};
			grid = new Grid();
			grid.Children.Add(backing);
			card.Child = grid;
			if (content != null)
			{
				grid.Children.Add(content);
			}
		}
		else if (grid != null && grid.Children.Count == 2 && grid.Children[0] is Border backing1 && backing1.Tag as string == "backing")
		{
			UIElement content = grid.Children[1];
			grid.Children.Clear();
			card.Child = content;
		}
	}

	private void PaintCard(Border card, string kind)
	{
		WidgetStyle s = StyleFor(kind);
		EnsureBacking(card, s.TextShadow && s.Frameless);
		PaintText(card, s, StyleInk(kind));
	}

	private void ApplyCardAppearance()
	{
		if (stack == null)
		{
			return;
		}
		foreach (Border item in stack.Children.OfType<Border>())
		{
			string text = item.Tag as string;
			if (WidgetRules.Kinds.Contains(text))
			{
				// 一 kind 一窗后卡片只是布局容器：背景浓度只由窗口玻璃层（GlassPercent）涂一遍，
				// 卡片不再自涂 Fill + Line，否则 framed 组件出现"玻璃外圈 + 卡片内底"双层背景与双道描边。
				// 无框（BareShell）时给透明画刷保命中：整块组件面积可抓拖，但不产生视觉背景。
				item.Background = (BareShell ? System.Windows.Media.Brushes.Transparent : null);
				item.BorderBrush = null;
				item.BorderThickness = new Thickness(0.0);
				PaintCard(item, text);
			}
		}
		if (Kind == "visualizer" || StyleFor(Kind).Frameless)
		{
			// backdrop 只隐藏不丢弃：切回有框直接恢复显示，禁止重新捕获+烘焙。
			Surface.Visibility = Visibility.Collapsed;
			foreach (Border item2 in from b in Root.Children.OfType<Border>()
				where b.Tag as string == "material" || b.Tag as string == "backdrop"
				select b)
			{
				item2.Visibility = Visibility.Collapsed;
			}
			return;
		}
		Surface.Visibility = Visibility.Visible;
		foreach (Border item3 in from b in Root.Children.OfType<Border>()
			where b.Tag as string == "material" || b.Tag as string == "backdrop"
			select b)
		{
			item3.Visibility = Visibility.Visible;
		}
	}

	private void AddAppearanceMenu(ContextMenu menu, string kind)
	{
		MenuItem menuItem = new MenuItem
		{
			Header = "外观 DIY · 文字颜色 / 无框 / 样式"
		};
		menuItem.Click += (object s, RoutedEventArgs e) =>
		{
			M.C.CustomizeWidgets(kind, this);
		};
		menu.Items.Insert(0, menuItem);
		MenuItem bare = new MenuItem
		{
			Header = "无框模式",
			IsCheckable = true,
			IsChecked = StyleFor(kind).Frameless
		};
		bare.Click += (object s, RoutedEventArgs e) =>
		{
			StyleFor(kind).Frameless = bare.IsChecked;
			M.C.Save();
			// 只动本窗：不 M.Sync()、不 Build()——背景包/拆由 ApplyCardAppearance 处理，
			// 切回有框时 backdrop 只恢复显示，不重新捕获烘焙。
			ApplyCardAppearance();
			ApplyWidgetGlass();
			FitContent();
		};
		menu.Items.Insert(1, bare);
	}

	private void ClockDesign(StackPanel parent)
	{
		WidgetStyle widgetStyle = StyleFor("clock");
		ResetAdvancedClock();
		weekday = (clockHours = (clockMinutes = null));
		clock = new TextBlock
		{
			FontSize = widgetStyle.ClockSize,
			FontWeight = FontWeights.SemiBold,
			Foreground = TextBrush
		};
		date = new TextBlock
		{
			FontSize = 13.0,
			Margin = new Thickness(2.0, 4.0, 0.0, 0.0),
			Foreground = MutedBrush
		};
		clockStatus = new TextBlock
		{
			FontSize = 11.0,
			Margin = new Thickness(2.0, 9.0, 0.0, 0.0),
			TextTrimming = TextTrimming.CharacterEllipsis,
			Foreground = MutedBrush
		};
		if (!string.IsNullOrEmpty(widgetStyle.Font))
		{
			clock.FontFamily = new FontFamily(widgetStyle.Font);
		}
		StackPanel stackPanel = new StackPanel
		{
			Cursor = Cursors.SizeAll
		};
		if (widgetStyle.ClockStyle >= 5)
		{
			AdvancedClock(stackPanel, widgetStyle);
		}
		else if (widgetStyle.ClockStyle == 1)
		{
			Grid grid = new Grid
			{
				Height = 126.0
			};
			clockStyle1Grid = grid;
			weekday = new TextBlock
			{
				FontFamily = new FontFamily("Segoe Script"),
				FontSize = 70.0,
				FontStyle = FontStyles.Italic,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			};
			Viewbox weekdayBox = new Viewbox
			{
				Child = weekday,
				Stretch = Stretch.Uniform,
				StretchDirection = StretchDirection.DownOnly,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0),
				MaxHeight = 112.0
			};
			clockStyle1Box = weekdayBox;
			grid.Children.Add(weekdayBox);
			StackPanel stackPanel2 = new StackPanel
			{
				VerticalAlignment = VerticalAlignment.Center,
				HorizontalAlignment = HorizontalAlignment.Center,
				Margin = new Thickness(0.0, 18.0, 0.0, 0.0)
			};
			TextBlock textBlock = clock;
			HorizontalAlignment horizontalAlignment = (date.HorizontalAlignment = HorizontalAlignment.Center);
			textBlock.HorizontalAlignment = horizontalAlignment;
			stackPanel2.Children.Add(clock);
			stackPanel2.Children.Add(date);
			grid.Children.Add(stackPanel2);
			stackPanel.Children.Add(grid);
		}
		else if (widgetStyle.ClockStyle == 4)
		{
			StackPanel stackPanel3 = new StackPanel
			{
				Orientation = Orientation.Horizontal,
				HorizontalAlignment = HorizontalAlignment.Center
			};
			clockHours = new TextBlock
			{
				FontSize = widgetStyle.ClockSize,
				FontFamily = clock.FontFamily,
				FontWeight = FontWeights.SemiBold
			};
			clockMinutes = new TextBlock
			{
				FontSize = widgetStyle.ClockSize,
				FontFamily = clock.FontFamily,
				FontWeight = FontWeights.SemiBold
			};
			TextBlock[] array = new TextBlock[2] { clockHours, clockMinutes };
			foreach (TextBlock child in array)
			{
				stackPanel3.Children.Add(new Border
				{
					CornerRadius = new CornerRadius(12.0),
					Padding = new Thickness(14.0, 8.0, 14.0, 8.0),
					Margin = new Thickness(3.0),
					Background = new SolidColorBrush(Color.FromArgb(35, 150, 160, 180)),
					Child = child
				});
			}
			stackPanel.Children.Add(stackPanel3);
			date.HorizontalAlignment = HorizontalAlignment.Center;
			stackPanel.Children.Add(date);
		}
		else
		{
			if (widgetStyle.ClockStyle == 3)
			{
				weekday = new TextBlock
				{
					FontSize = 28.0,
					FontWeight = FontWeights.SemiBold
				};
				stackPanel.Children.Add(weekday);
			}
			if (widgetStyle.ClockStyle == 2)
			{
				clock.FontWeight = FontWeights.UltraLight;
				clock.HorizontalAlignment = HorizontalAlignment.Center;
				date.HorizontalAlignment = HorizontalAlignment.Center;
			}
			stackPanel.Children.Add(clock);
			stackPanel.Children.Add(date);
		}
		date.Visibility = ((!widgetStyle.ShowDate) ? Visibility.Collapsed : Visibility.Visible);
		if (!widgetStyle.Frameless)
		{
			stackPanel.Children.Add(clockStatus);
		}
		stackPanel.MouseLeftButtonDown += (object a, MouseButtonEventArgs e) =>
		{
			if (e.ClickCount != 1 || M.C.Prefs.Widgets.Locked)
			{
				return;
			}
			e.Handled = true;
			BeginManualDrag();
		};
		parent.Children.Add(stackPanel);
	}

	private static bool SetText(TextBlock text, string value)
	{
		if (text == null || text.Text == value)
		{
			return false;
		}
		text.Text = value;
		return true;
	}

	private void ClockTick()
	{
		WidgetStyle widgetStyle = StyleFor("clock");
		DateTime now = TimeZones.Now(M.C.Prefs.Widgets.TimeZoneId);
		CultureInfo cultureInfo = CultureInfo.GetCultureInfo("en-US");
		SetText(clock, now.ToString(widgetStyle.Hour24 ? "HH:mm:ss" : "hh:mm:ss tt", cultureInfo));
		SetText(clockHours, now.ToString(widgetStyle.Hour24 ? "HH" : "hh"));
		SetText(clockMinutes, now.ToString("mm") + (widgetStyle.Hour24 ? "" : (" " + now.ToString("tt", cultureInfo))));
		SetText(clockSeconds, now.ToString("ss"));
		if (widgetStyle.ClockStyle >= 5)
		{
			AdvancedClockTick(now, widgetStyle);
		}
		else
		{
			SetText(date, (widgetStyle.ClockStyle == 1) ? now.ToString("dd MMMM", cultureInfo) : now.ToString("M月d日  dddd"));
			SetText(weekday, now.ToString("dddd", cultureInfo));
		}
		if (weekday != null)
		{
			weekday.Opacity = ((widgetStyle.ClockStyle == 1) ? 0.3 : 1.0);
		}
		if (clockStatus != null)
		{
			string clockStatusText = ClockRules.Display(M.C.Prefs.Widgets, DateTime.UtcNow);
			if (string.IsNullOrEmpty(clockStatusText))
			{
				clockStatus.Visibility = Visibility.Collapsed;
			}
			else
			{
				clockStatus.Visibility = Visibility.Visible;
				SetText(clockStatus, clockStatusText);
				clockStatus.ToolTip = clockStatusText;
			}
		}
	}

	// 时钟秒数用渲染帧驱动：DispatcherTimer 在 UI 线程繁忙时会延迟触发（现象=秒数
	// 隔两三秒才跳一下）。渲染帧每帧回调一次，秒变化立即反映，永不累积延迟。
	private bool clockFrameHooked;
	private int lastClockSecond = -1;
	private void HookClockFrame()
	{
		if (clockFrameHooked || clockSeconds == null)
		{
			return;
		}
		clockFrameHooked = true;
		CompositionTarget.Rendering += ClockFrame;
	}
	private void UnhookClockFrame()
	{
		if (!clockFrameHooked)
		{
			return;
		}
		clockFrameHooked = false;
		CompositionTarget.Rendering -= ClockFrame;
		lastClockSecond = -1;
		Store.Trace("CLOCK frame unhooked");
	}
	private void ClockFrame(object sender, EventArgs e)
	{
		if (!IsVisible || clock == null)
		{
			// 双保险：窗口隐藏后帧钩必须摘掉（渲染循环空闲=无 WM_TIMER 空转）
			UnhookClockFrame();
			return;
		}
		DateTime now = TimeZones.Now(M.C.Prefs.Widgets.TimeZoneId);
		if (now.Second != lastClockSecond)
		{
			lastClockSecond = now.Second;
			ClockTick();
		}
	}

	private Button MusicGlyph(string icon, Action action, double size, bool primary)
	{
		int musicButtons = StyleFor("music").MusicButtons;
		Button button = Button("", (object a, RoutedEventArgs e) =>
		{
			action();
		}, (musicButtons == 4) ? (size + 12.0) : size);
		button.Height = size;
		button.Margin = new Thickness(3.0);
		button.Tag = "musicTransport";
		FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(typeof(Border));
		frameworkElementFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(musicButtons switch
		{
			0 => size / 2.0, 
			4 => size / 2.0, 
			3 => 9.0, 
			_ => 0.0, 
		}));
		DependencyProperty backgroundProperty = Border.BackgroundProperty;
		SolidColorBrush value;
		switch (musicButtons)
		{
		default:
			value = ((primary && StyleFor("music").TextColor == "") ? Brushes.White : new SolidColorBrush(Color.FromArgb(35, 180, 190, 210)));
			break;
		case 4:
			value = new SolidColorBrush(Color.FromArgb(44, 180, 200, 240));
			break;
		case 1:
		case 2:
			value = new SolidColorBrush(Color.FromArgb(1, byte.MaxValue, byte.MaxValue, byte.MaxValue));
			break;
		}
		frameworkElementFactory.SetValue(backgroundProperty, value);
		frameworkElementFactory.SetValue(Border.BorderBrushProperty, (musicButtons == 4) ? Polish.Line(LightTheme) : Brushes.Transparent);
		frameworkElementFactory.SetValue(Border.BorderThicknessProperty, new Thickness((musicButtons == 4) ? 1 : 0));
		FrameworkElementFactory frameworkElementFactory2 = new FrameworkElementFactory(typeof(ContentPresenter));
		frameworkElementFactory2.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
		frameworkElementFactory2.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
		frameworkElementFactory.AppendChild(frameworkElementFactory2);
		button.Template = new ControlTemplate(typeof(Button))
		{
			VisualTree = frameworkElementFactory
		};
		button.Content = TransportIcon(icon, primary);
		return button;
	}

	private FrameworkElement TransportIcon(string icon, bool primary)
	{
		int musicButtons = StyleFor("music").MusicButtons;
		Brush brush = ((primary && musicButtons == 0 && StyleFor("music").TextColor == "") ? Polish.Ink(light: true) : StyleInk("music"));
		FrameworkElement frameworkElement = Polish.Icon(icon, brush, primary ? 22 : 17);
		System.Windows.Shapes.Path path = frameworkElement as System.Windows.Shapes.Path;
		if (musicButtons == 1 && path != null)
		{
			path.Stroke = brush;
			path.StrokeThickness = 1.4;
			path.Fill = Brushes.Transparent;
		}
		return frameworkElement;
	}

	private FrameworkElement WeatherSymbol(string icon)
	{
		string text = icon switch
		{
			"cloud" => "M 3,15 C -1,8 5,5 7,7 C 9,0 17,3 16,8 C 22,8 22,15 17,15 Z", 
			"fog" => "M 2,6 L 18,6 M 0,10 L 20,10 M 3,14 L 17,14 M 1,18 L 19,18", 
			"storm" => "M 3,12 C -1,6 5,4 7,6 C 9,0 17,3 16,7 C 22,7 22,12 17,12 M 11,10 L 7,16 L 12,16 L 9,22", 
			"snow" => "M 10,1 L 10,19 M 2,5 L 18,15 M 2,15 L 18,5 M 7,3 L 10,6 L 13,3 M 7,17 L 10,14 L 13,17", 
			"rain" => "M 3,13 C -1,6 5,4 7,6 C 9,0 17,3 16,7 C 22,7 22,13 17,13 Z M 6,16 L 4,20 M 12,16 L 10,20 M 18,16 L 16,20", 
			_ => null, 
		};
		if (text == null)
		{
			return Polish.Icon((icon == "sun") ? "sun" : "calendar", StyleInk("weather"), 44.0);
		}
		return new System.Windows.Shapes.Path
		{
			Data = Geometry.Parse(text),
			Stroke = StyleInk("weather"),
			StrokeThickness = 1.5,
			Fill = Brushes.Transparent,
			StrokeLineJoin = PenLineJoin.Round,
			Width = 44.0,
			Height = 44.0,
			Stretch = Stretch.Uniform
		};
	}

	public WidgetWindow(WidgetManager manager, string kind)
		: base(29.0)
	{
		M = manager;
		Kind = kind;
		// 组件内边距覆写为 10（基类 14 留给灵动岛）；玻璃 Surface 从 10px 内缘开始。
		Root.Margin = new Thickness(10.0);
		InitializeBareDragging();
		// 时钟帧钩生命周期跟随可见性：隐藏即脱钩（Rendering 订阅存在会让 WPF 渲染时钟
		// 每帧 tick，消息泵每秒空转几十圈）；可见时按需重挂（仅时钟面板有秒针变化）。
		IsVisibleChanged += delegate
		{
			if (IsVisible)
			{
				HookClockFrame();
			}
			else
			{
				UnhookClockFrame();
			}
		};
		Title = "GlassBoard 组件 " + WidgetRules.Names[Array.IndexOf(WidgetRules.Kinds, kind)];
		ShowActivated = false;
		DesktopCoverGuard.Track(this, (bool r) =>
		{
			desktopRaised = r;
			ApplyTopmost();
			if (Kind == "visualizer")
			{
				// 置顶位翻转后 WPF 会把窗口放到所在 Z 层顶部：抬起时排到 Dock 之后，
				// 收回时压回最底，避免律动停在别的窗口上层。
				M.C.Dock.RaiseAboveWidgets();
			}
		});
		moveGrip = new Border
		{
			Width = 48.0,
			Height = 5.0,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0.0, 9.0, 0.0, 0.0),
			Cursor = Cursors.SizeAll,
			ToolTip = "拖动组件面板",
			CornerRadius = new CornerRadius(3.0),
			Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 180, 195, 215))
		};
		IsVisibleChanged += (object s, DependencyPropertyChangedEventArgs e) =>
		{
			if (musicProgressTimer == null)
			{
				return;
			}
			if ((bool)e.NewValue)
			{
				musicProgressTimer.Start();
			}
			else
			{
				musicProgressTimer.Stop();
			}
		};
		Closed += (object s, EventArgs e) =>
		{
			if (musicProgressTimer != null)
			{
				musicProgressTimer.Stop();
				musicProgressTimer = null;
			}
		};
		Root.Children.Add(moveGrip);
		SourceInitialized += OnWidgetSourceInitialized;
		moveGrip.PreviewMouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
		{
			if (M.C.Prefs.Widgets.Locked)
			{
				return;
			}
			Point p = Mouse.GetPosition(null);
			gripDragging = true;
			dragActive = true;
			dragMoved = false;
			dragFrameNo = 0;
			dragDownPoint = p;
			dragWa = DesktopWindowPolicy.WorkArea(this);
			dragOffsetX = p.X - Left;
			dragOffsetY = p.Y - Top;
		};
		moveGrip.PreviewMouseMove += (object s, MouseEventArgs e) =>
		{
			if (!gripDragging)
			{
				return;
			}
			if ((Native.GetAsyncKeyState(1) & 0x8000) == 0)
			{
				FinishDrag();
				gripDragging = false;
				GlassWindow.GlobalDragPaused = gripDragging || dragActive;
				return;
			}
			Point current = Mouse.GetPosition(null);
			double dx = current.X - dragDownPoint.X;
			double dy = current.Y - dragDownPoint.Y;
			if (!dragMoved)
			{
				if (Math.Abs(dx) + Math.Abs(dy) < 4.0)
				{
					return;
				}
				dragMoved = true;
				DragShadowOff();
				DragMove();
				gripDragging = false;
				FinishDrag();
				return;
			}
		};
		// 组件尺寸只在设置 DIY 宽/高滑杆里调（WidgetSizing 路径），无缩放手柄。
		Closed += (object s, EventArgs e) =>
		{
			// 只有用户主动关闭才禁用组件；程序退出/系统关机时保持启用状态。
			// 窗口关闭与整个程序退出可能交错发生（外部 WM_CLOSE、在线更新重启等），
			// 因此把禁用判定延迟到 UI 空闲回调：若届时程序已进入退出流程
			// （ShuttingDown=true），或回调根本来不及执行，就绝不算"用户关闭"。
			bool disable = !stopped && !M.C.ShuttingDown;
			stopped = true;
			if (Kind == "monitor")
			{
				MonitorService.SetActive("widget:" + Kind, false);
			}
			if (!disable)
			{
				M.Closed(this, false);
				return;
			}
			Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(() =>
			{
				if (M.C.ShuttingDown)
				{
					M.Closed(this, false);
				}
				else
				{
					M.Closed(this, true);
				}
			}));
		};
	}

	public void Stop()
	{
		if (!stopped)
		{
			stopped = true;
			DetachViz();
			Close();
		}
	}

	// 系统会话结束（关机/注销）：在窗口被销毁前标记退出，避免组件被当作"用户关闭"而禁用
	public void MarkSessionEnding()
	{
		M.C.ShuttingDown = true;
	}

	private void ApplyTopmost()
	{
		if (Kind == "visualizer")
		{
			// 律动永远贴桌面最底层：只有桌面保护（Win+D 显示桌面）时置顶，
			// 其余时间普通层沉在 Dock 之下，“组件置顶”设置对律动不生效。
			Topmost = desktopRaised;
		}
		else
		{
			Topmost = desktopRaised || M.C.Prefs.Widgets.Topmost;
		}
	}

	// 律动 Z 序沉到 Dock 正下方：非置顶 + SetWindowPos after=Dock（NOSIZE|NOMOVE|NOACTIVATE）。
	// Dock 保持非置顶，普通应用窗口激活时盖律动、Dock 又叠在律动之上。
	internal void SinkBelow(IntPtr dockHwnd)
	{
		try
		{
			if (dockHwnd == IntPtr.Zero)
			{
				return;
			}
			Topmost = desktopRaised;
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			if (hwnd != IntPtr.Zero)
			{
				if (desktopRaised)
				{
					// 桌面抬起（Win+D）时与 Dock 同处 Z 层：排在 Dock 之后（其下方）
					Native.SetWindowPos(hwnd, dockHwnd, 0, 0, 0, 0, 0x0013u);
				}
				else
				{
					// 平时压到普通层最底。不能用 after=Dock —— Dock 置顶时跨层排序会把
					// 律动弹到普通窗口最上层（站在别的窗口上）。
					Native.SetWindowPos(hwnd, new IntPtr(1), 0, 0, 0, 0, 0x0013u);
				}
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 组件背景不掺强调色（强调色只用于标题文字等前景元素）
	protected override int AccentForFill => -1;

	public void UpdateOptions(string kind)
	{
		if (dragActive)
		{
			// 拖动守卫：选项同步/重建会把窗口拽回存档位置与尺寸，拖动态期间整个入口跳过。
			// 数据刷新走独立 Tick() 链，不受影响。
			return;
		}
		WidgetOptions widgets = M.C.Prefs.Widgets;
		// 单 kind 窗口：Kind 在构造时固定，UpdateOptions 只刷新选项
		bool flag = signature != Kind + "/" + M.C.Prefs.Light + "/" + widgets.CompactMusic + "/" + AppearanceSignature + "/" + GlassMaterials.DarkSurface(widgets.Material, M.C.Prefs.Light) + "/" + M.C.Prefs.Dock.Accent + "/" + widgets.VisualizerStyle + "/" + widgets.VisualizerColor;
		LightTheme = M.C.Prefs.Light;
		MotionEnabled = M.C.Prefs.Dock.MotionEnabled;
		MotionLevel = M.C.Prefs.Dock.MotionLevel;
		ConfigureGlass(M.C.Prefs.Dock, widgets.Material);
		SetSurfaceRadius(M.C.Prefs.Dock.Radius);
		GlassPercent = EffectiveGlassPercent();
		ApplyTopmost();
		moveGrip.Visibility = ((BareShell || widgets.Locked || Kind == "clock") ? Visibility.Collapsed : Visibility.Visible);
		Polish.Apply(this, LightTheme);
		Rect rect = DesktopWindowPolicy.WorkArea(this);
		if (Kind == "visualizer")
		{
			// 律动组件：宽高完全由 DIY 滑杆决定，不参与 FitContent 内容自适应。
			WidgetKindPosition vizSize = widgets.KindPos(Kind);
			Width = Math.Max(240.0, Math.Min(vizSize.Width ?? 450.0, rect.Width - 30.0));
			Height = Math.Max(72.0, Math.Min(vizSize.Height ?? 190.0, rect.Height - 30.0));
			if (vizScaleHost != null)
			{
				vizScaleHost.LayoutTransform = new System.Windows.Media.ScaleTransform((Width - 28.0) / 380.0, (Height - 28.0) / 190.0);
			}
			Store.Trace("WIDGET viz size kind=" + Kind + " posW=" + vizSize.Width + " posH=" + vizSize.Height + " W=" + Math.Round(Width) + " H=" + Math.Round(Height));
		}
		else
		{
			Width = Math.Max(Math.Min((Kind == "calendar" ? 140.0 : 240.0), rect.Width - 30.0), Math.Min(widgets.KindPos(Kind).Width ?? WidgetSizing.SuggestedWidth(Kind, rect.Width), rect.Width - 30.0));
		}
		if (flag)
		{
			Build();
			signature = Kind + "/" + LightTheme + "/" + widgets.CompactMusic + "/" + AppearanceSignature + "/" + GlassMaterials.DarkSurface(widgets.Material, LightTheme) + "/" + M.C.Prefs.Dock.Accent + "/" + widgets.VisualizerStyle + "/" + widgets.VisualizerColor;
		}
		Tick();
		UpdateMusic();
		UpdateWeather();
		UpdateBattery();
		if (Kind == "calendar")
		{
			// Build 期间 building=true 会让 RefreshCalendarCard 早退：42 格骨架在 Build 收尾时补建，
			// 否则日历只剩标题+星期行+空网格（窗口高停在占位值）。
			RefreshCalendarCard();
		}
		FitContent();
		WidgetKindPosition widgetPanelPosition = widgets.KindPos(Kind);
		double? num = widgetPanelPosition.Left;
		double? num2 = widgetPanelPosition.Top;
		if (Kind == "visualizer")
		{
			// 律动组件：按锚点定位到工作区四边（不落盘 Left/Top，位置完全由锚点+偏移决定）。
			VisualizerAnchor(out double vx, out double vy, rect, widgets);
			num = vx;
			num2 = vy;
		}
		else
		{
			if (Kind == "clock")
			{
				num = num ?? M.C.Prefs.Placement.WidgetLeft;
				num2 = num2 ?? M.C.Prefs.Placement.WidgetTop;
			}
			// 首次定位立即落盘：默认公式依赖窗口宽高，内容变化会让位置来回漂移
			// （用户反馈"组件每次出现位置都不一样"的根因）。落盘后位置只随
			// 用户拖动或重叠错位变化，永远稳定。
			if (num == null || num2 == null)
			{
				num = num ?? (rect.Right - Width - 18.0 - (double)(Array.IndexOf(WidgetRules.Kinds, Kind) % 2) * (Width - 8.0));
				num2 = num2 ?? (rect.Top + 18.0 + (double)(Array.IndexOf(WidgetRules.Kinds, Kind) / 2 * 245));
				widgetPanelPosition.Left = num;
				widgetPanelPosition.Top = num2;
				M.C.Save();
			}
		}
		double finalLeft = num ?? (rect.Right - Width - 18.0 - (double)(Array.IndexOf(WidgetRules.Kinds, Kind) % 2) * (Width - 8.0));
		double finalTop = num2 ?? (rect.Top + 18.0 + (double)(Array.IndexOf(WidgetRules.Kinds, Kind) / 2 * 245));
		// NaN/Infinity 兜底：任一位置源损坏（Dock 未显示、配置异常、显示器枚举中途）都会
		// 让窗口 Left/Top=NaN → 面板创建抛异常进入 60s 冷却 → 组件永远打不开。
		// 这里统一落回工作区右上默认位，保证"打开"本身永远成功。
		if (double.IsNaN(finalLeft) || double.IsInfinity(finalLeft))
		{
			finalLeft = rect.Right - Width - 18.0;
		}
		if (double.IsNaN(finalTop) || double.IsInfinity(finalTop))
		{
			finalTop = rect.Top + 18.0;
		}
		Left = FeatureRules.Position(finalLeft, rect.Left, rect.Width, Width);
		Top = FeatureRules.Position(finalTop, rect.Top, rect.Height, Height);
		Backdrop(LightTheme);
		ApplyWidgetGlass();
		Store.Trace("WIDGET GLASS kind=" + Kind + " bare=" + BareShell + " glass=" + GlassPercent + " styles=" + string.Join(",", Kind + ":" + StyleFor(Kind).Frameless));
		RootWidgetMenu();
		Tick();
		UpdateMusic();
		UpdateWeather();
		UpdateBattery();
	}

	// 重叠错位专用：直接落位并刷新玻璃（不重建内容、不动配置里的 Position，由调用方落盘）。
	internal void Relocate(double left, double top)
	{
		Left = left;
		Top = top;
		Backdrop(LightTheme);
		ApplyWidgetGlass();
	}

	// 组件首次显示后沉到普通窗口层底部：开启组件时不盖住用户的应用窗口。
	// 点击组件仍可正常激活交互；Win+D 显示桌面时由 DesktopCoverGuard 临时置顶。
	// 律动组件与其他组件一致：普通状态压到窗口最底层，桌面抬起时由 SinkBelow 抬到 Dock 之后
	internal void SinkToBottom()
	{
		try
		{
			if (Topmost)
			{
				return;
			}
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			if (hwnd != IntPtr.Zero)
			{
				Native.SetWindowPos(hwnd, new IntPtr(1), 0, 0, 0, 0, 0x0013u);
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 律动组件锚点定位：算出应处的 Left/Top（锚点边固定，尺寸变化时锚点边不动）。
	private void VisualizerAnchor(out double left, out double top, Rect rect, WidgetOptions widgets)
	{
		double ox = widgets.VisualizerOffsetX;
		double oy = widgets.VisualizerOffsetY;
		double centerX = rect.Left + (rect.Width - Width) / 2.0;
		double centerY = rect.Top + (rect.Height - Height) / 2.0;
		switch (widgets.VisualizerAnchor)
		{
		case 0:
			left = centerX + ox;
			top = rect.Top + oy;
			break;
		case 1:
			left = rect.Left + ox;
			top = centerY + oy;
			break;
		case 2:
			left = rect.Right - Width + ox;
			top = centerY + oy;
			break;
		default:
			// 下方：Dock 栏上方，留 12px 间距保证不重合（底边固定，向上生长）。
			left = centerX + ox;
			double dockTop = M.C.Dock.Top;
			if (double.IsNaN(dockTop) || double.IsInfinity(dockTop) || !M.C.Dock.IsVisible)
			{
				// Dock 从未显示（Top=NaN）/隐藏时：贴工作区底部，绝不把 NaN 传入窗口位置
				// （NaN 会原样穿过 FeatureRules.Position，律动面板创建即失败，永远打不开）。
				top = rect.Bottom - Height - 12.0 + oy;
			}
			else
			{
				top = dockTop - Height - 12.0 + oy;
			}
			break;
		}
	}

	// 律动组件偏移实时预览：只重算位置，不重建场景、不整窗刷新。
	public void RepositionVisualizer()
	{
		if (Kind != "visualizer")
		{
			return;
		}
		Rect rect = DesktopWindowPolicy.WorkArea(this);
		VisualizerAnchor(out double left, out double top, rect, M.C.Prefs.Widgets);
		Left = FeatureRules.Position(left, rect.Left, rect.Width, Width);
		Top = FeatureRules.Position(top, rect.Top, rect.Height, Height);
	}

	private void FitContent()
	{
		// 律动组件尺寸完全由 DIY 宽/高滑杆决定（Viewbox Stretch.Fill 拉伸画布），
		// 不做内容自适应，否则调宽度会按比例连带改高度、位置跟着漂移。
		if (Kind == "visualizer")
		{
			return;
		}
		if (dragActive)
		{
			// 拖动守卫：拖动态期间一切尺寸重算/位置修正入口直接跳过，窗口只跟随鼠标。
			return;
		}
		if (stack == null || contentScale == null || building || resizing)
		{
			return;
		}
		resizing = true;
		try
		{
			Rect rect = DesktopWindowPolicy.WorkArea(this);
			double num = Math.Max(100.0, Width - 28.0);
			// 日历：测量宽放宽到 600，让自然宽浮出来（缩放恒 1.0，窗口向自然尺寸靠拢）。
			double measureW = (Kind == "calendar" ? 600.0 : 422.0);
			stack.Width = measureW - 32.0;
			double num2;
			if (Kind == "calendar")
			{
				// LayoutTransform 会等比放大 Measure 出的 DesiredSize：先摘掉再测量，
				// 否则上一次的缩放比例反哺本次高度计算，形成 227?277 高度极限环。
				System.Windows.Media.Transform savedLayoutTransform = stack.LayoutTransform;
				stack.LayoutTransform = null;
				try
				{
					stack.Measure(new Size(measureW, double.PositiveInfinity));
				}
				finally
				{
					stack.LayoutTransform = savedLayoutTransform;
				}
				num2 = Math.Ceiling(stack.DesiredSize.Height);
				// 日历数据未到：按 4 行日程预留占位高度，禁止先小后大跳变
				// 日历：无 DIY 宽度时撑到自然尺寸；用户 DIY 指定过宽度则尊重用户值（Normalize 已保证 >=140）。
				stack.Width = double.NaN; // 清掉临时测量宽，否则文字按568宽容器居中排到窗口外
				double? diyW = M.C.Prefs.Widgets.KindPos(Kind).Width;
				double contentW = 0.0;
				if (calCardBigDay != null)
				{
					calCardBigDay.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
					contentW = Math.Max(contentW, calCardBigDay.DesiredSize.Width);
					if (calCardHeader != null)
					{
						calCardHeader.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
						contentW = Math.Max(contentW, calCardHeader.DesiredSize.Width);
					}
					if (calCardLunar != null)
					{
						calCardLunar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
						contentW = Math.Max(contentW, calCardLunar.DesiredSize.Width);
					}
					if (calCardTerm != null)
					{
						calCardTerm.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
						contentW = Math.Max(contentW, calCardTerm.DesiredSize.Width);
					}
				}
				double natural = Math.Min(rect.Width - 30.0, Math.Max(140.0, contentW + 28.0));
				double want = (diyW.HasValue ? diyW.Value : natural);
				if (Math.Abs(want - Width) > 0.5 && !double.IsNaN(want))
				{
					Width = want;
					num = Math.Max(100.0, want - 28.0);
					if (IsVisible)
					{
						Left = FeatureRules.Position(Left, rect.Left, rect.Width, Width);
					}
				}
			// 字号跟随面板宽度等比缩放：DIY 拖宽时字跟着大（k=可用宽/自然内容宽，自然宽时恒 1.0）。
			
if (calCardBigDay != null)
			{
				
double contentBase = calBaseContentW;
				
double k = Math.Max(0.6, Math.Min(4.0, num / contentBase));
				
calCardBigDay.FontSize = (BareShell ? 78.0 : 72.0) * k;
				
calCardHeader.FontSize = (BareShell ? 17.0 : 15.0) * Math.Min(k, 2.0);
				
calCardLunar.FontSize = (BareShell ? 14.0 : 13.0) * k;
				
calCardTerm.FontSize = (BareShell ? 13.5 : 12.5) * k;
				
stack.Measure(new Size(num, double.PositiveInfinity));
				
num2 = Math.Ceiling(stack.DesiredSize.Height);
			}
			}
			else
			{
				// 非日历组件：与日历同机制——先把字号归一到基准值测自然宽，再按
				// “可用宽/自然宽”的系数 k 直接缩放字号（stack.LayoutTransform 恒为 null）。
				// 文字按最终字号重新排版 + 重新栅格化，任何缩放系数下都与日历一样清晰。
				ApplyFontScale(1.0);
				stack.Measure(new Size(measureW, double.PositiveInfinity));
				double sw = stack.DesiredSize.Width;
				double k = (sw > 0.0) ? Math.Max(0.2, Math.Min(8.0, num / sw)) : 1.0;
				ApplyFontScale(k);
				// 换行宽随 k 同步收放：390k + 24k 边距 = num，与旧 LayoutTransform 视觉宽度一致
				stack.Width = Math.Max(64.0, (measureW - 32.0) * k);
				stack.Measure(new Size(num, double.PositiveInfinity));
				num2 = Math.Ceiling(stack.DesiredSize.Height);
			}
			minimumWidgetHeight = WidgetSizing.MinimumHeight(num2, rect.Height - 30.0);
			double num3 = num2 + 20.0;
			WidgetKindPosition widgetPanelPosition = M.C.Prefs.Widgets.KindPos(Kind);
			// 日历恒按自然高度定窗高：不参与最小高度公式、不被存量 Height 压小。
			double num4 = (Kind == "calendar" ? Math.Min(rect.Height - 30.0, Math.Max(72.0, num3)) : (BareShell ? Math.Min(rect.Height - 30.0, Math.Max(72.0, num3)) : Math.Max(minimumWidgetHeight, Math.Min(rect.Height - 30.0, widgetPanelPosition.Height ?? num3))));
			contentScale.Width = num;
			contentScale.Height = Math.Max(BareShell ? 44 : 100, num4 - 20.0);
			viewport.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
			viewport.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
			if (!BareShell && widgetPanelPosition.Height.HasValue)
			{
				widgetPanelPosition.Height = num4;
			}
			if (Math.Abs(Height - num4) > 0.5 || double.IsNaN(Height))
			{
				Height = num4;
				if (IsVisible)
				{
					Top = FeatureRules.Position(Top, rect.Top, rect.Height, Height);
					Backdrop(LightTheme);
					ApplyWidgetGlass();
				}
			}
			// 日历验收 Trace：scale / stack DesiredSize / 窗口宽高
			if (Kind == "calendar")
			{
				double sc = ((stack.LayoutTransform as System.Windows.Media.ScaleTransform) != null) ? ((System.Windows.Media.ScaleTransform)stack.LayoutTransform).ScaleX : 1.0;
				Store.Trace("CAL fit scale=" + sc.ToString("0.000") + " desired=" + stack.DesiredSize.Width.ToString("0") + "x" + stack.DesiredSize.Height.ToString("0") + " win=" + Width.ToString("0") + "x" + Height.ToString("0") + " loaded=" + (CalendarService.Loaded ? 1 : 0));
			}
		}
		finally
		{
			resizing = false;
		}
	}

	// —— 非日历组件的字号缩放（与日历 FitContent 同机制）——
	// 缩放一律直接改写 FontSize：文字按最终字号重新排版 + 重新栅格化，任何缩放
	// 系数下都清晰；固定像素尺寸（封面/图标/列宽/行高/边距）随同一系数缩放，
	// 保持原有布局比例。LayoutTransform 恒为 null，唯一例外是纯矢量图形
	// （时钟样式 8/9 表盘：无文字无 ClearType，矢量重画不会发虚）。
	private void ApplyFontScale(double k)
	{
		if (stack == null)
		{
			return;
		}
		double ratio = (contentFontScale > 0.001) ? (k / contentFontScale) : 1.0;
		if (Math.Abs(ratio - 1.0) > 1E-06)
		{
			ScaleTexts(stack, ratio);
			ScaleFixedParts(ratio, k);
		}
		contentFontScale = k;
	}

	// 逻辑树遍历：只动本组件自己创建的元素（模板内元素走 FontSize 继承，不会重复缩放）。
	private static void ScaleTexts(DependencyObject root, double ratio)
	{
		foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(root))
		{
			if (!(child is DependencyObject dep))
			{
				continue;
			}
			if (dep is FrameworkElement tagged && tagged.Tag is string tagStr && tagStr == "fontFixed")
			{
				// 样式 9 表盘内文字：由 Viewbox + LayoutTransform 统一缩放，不重复改字号
				continue;
			}
			if (dep is TextBlock textBlock && !double.IsNaN(textBlock.FontSize))
			{
				textBlock.FontSize = textBlock.FontSize * ratio;
			}
			else if (dep is Control control && !double.IsNaN(control.FontSize))
			{
				control.FontSize = control.FontSize * ratio;
			}
			if (dep is ContentControl contentControl && contentControl.Content is FrameworkElement contentIcon)
			{
				ScaleIcon(contentIcon, ratio);
			}
			if (dep is System.Windows.Controls.Decorator decorator && decorator.Child is FrameworkElement childIcon)
			{
				ScaleIcon(childIcon, ratio);
			}
			ScaleTexts(dep, ratio);
		}
	}

	// 矢量图标（Viewbox/Path）只改宽高：几何按新尺寸重画，保持锐利；位图 Image 不动。
	private static void ScaleIcon(FrameworkElement icon, double ratio)
	{
		if (icon is Viewbox box)
		{
			if (!double.IsNaN(box.Width))
			{
				box.Width = box.Width * ratio;
			}
			if (!double.IsNaN(box.Height))
			{
				box.Height = box.Height * ratio;
			}
			return;
		}
		if (icon is System.Windows.Shapes.Path path)
		{
			if (!double.IsNaN(path.Width))
			{
				path.Width = path.Width * ratio;
			}
			if (!double.IsNaN(path.Height))
			{
				path.Height = path.Height * ratio;
			}
		}
	}

	// 各组件固定像素尺寸随缩放系数等比调整（与字号同乘 k，视觉比例与旧 LayoutTransform 一致）。
	private void ScaleFixedParts(double ratio, double k)
	{
		Thickness margin = stack.Margin;
		stack.Margin = new Thickness(margin.Left * ratio, margin.Top * ratio, margin.Right * ratio, margin.Bottom * ratio);
		if (Kind == "clock")
		{
			if (clockStyle1Grid != null)
			{
				clockStyle1Grid.Height = clockStyle1Grid.Height * ratio;
			}
			if (clockStyle1Box != null)
			{
				clockStyle1Box.MaxHeight = clockStyle1Box.MaxHeight * ratio;
			}
			if (clockStyle5Box != null)
			{
				clockStyle5Box.MaxHeight = clockStyle5Box.MaxHeight * ratio;
			}
			if (clockColGrid != null)
			{
				foreach (ColumnDefinition columnDefinition in clockColGrid.ColumnDefinitions)
				{
					if (columnDefinition.Width.IsAbsolute)
					{
						columnDefinition.Width = new GridLength(columnDefinition.Width.Value * ratio);
					}
				}
			}
			if (clockTransformGrid != null)
			{
				// 样式 8/9 表盘：LayoutTransform 设绝对系数 k（纯矢量，清晰）。
				clockTransformGrid.LayoutTransform = (Math.Abs(k - 1.0) < 1E-06) ? null : new System.Windows.Media.ScaleTransform(k, k);
			}
			if (clockHours != null && clockHours.LineHeight > 0.0)
			{
				clockHours.LineHeight = clockHours.FontSize * 1.5 / 1.55;
			}
			if (clockMinutes != null && clockMinutes.LineHeight > 0.0)
			{
				clockMinutes.LineHeight = clockMinutes.FontSize * 1.5 / 1.55;
			}
		}
		else if (Kind == "weather")
		{
			if (weatherIcon != null)
			{
				weatherIcon.Width = weatherIcon.Width * ratio;
				weatherIcon.Height = weatherIcon.Height * ratio;
			}
			if (weatherGrid != null && weatherGrid.ColumnDefinitions.Count > 1 && weatherGrid.ColumnDefinitions[1].Width.IsAbsolute)
			{
				weatherGrid.ColumnDefinitions[1].Width = new GridLength(weatherGrid.ColumnDefinitions[1].Width.Value * ratio);
			}
			if (weatherStatus != null)
			{
				weatherStatus.MaxHeight = weatherStatus.MaxHeight * ratio;
			}
		}
		else if (Kind == "music")
		{
			if (cover != null)
			{
				cover.Width = cover.Width * ratio;
				cover.Height = cover.Height * ratio;
				cover.CornerRadius = new CornerRadius(musicCoverBaseRadius * k);
				cover.Clip = new RectangleGeometry(new Rect(0.0, 0.0, cover.Width, cover.Height), musicCoverBaseRadius * k, musicCoverBaseRadius * k);
			}
			if (musicCoverSpinHost != null)
			{
				musicCoverSpinHost.Width = musicCoverSpinHost.Width * ratio;
				musicCoverSpinHost.Height = musicCoverSpinHost.Height * ratio;
			}
			if (musicBarTrack != null)
			{
				musicBarTrack.Height = musicBarTrack.Height * ratio;
				musicBarTrack.CornerRadius = new CornerRadius(1.25 * k);
			}
			if (musicBarFill != null)
			{
				musicBarFill.Height = musicBarFill.Height * ratio;
				musicBarFill.CornerRadius = new CornerRadius(1.25 * k);
			}
			if (musicGrid != null && musicGrid.ColumnDefinitions.Count > 0 && musicGrid.ColumnDefinitions[0].Width.IsAbsolute)
			{
				musicGrid.ColumnDefinitions[0].Width = new GridLength(musicGrid.ColumnDefinitions[0].Width.Value * ratio);
			}
			if (musicPrev != null)
			{
				musicPrev.Width = musicPrev.Width * ratio;
				musicPrev.Height = musicPrev.Height * ratio;
			}
			if (play != null)
			{
				play.Width = play.Width * ratio;
				play.Height = play.Height * ratio;
			}
			if (musicNext != null)
			{
				musicNext.Width = musicNext.Width * ratio;
				musicNext.Height = musicNext.Height * ratio;
			}
			if (musicTitle != null)
			{
				musicTitle.MaxHeight = musicTitle.MaxHeight * ratio;
			}
			if (musicStatus != null)
			{
				musicStatus.MaxHeight = musicStatus.MaxHeight * ratio;
			}
		}
		else if (Kind == "monitor")
		{
			foreach (Grid grid in monRows)
			{
				if (grid.ColumnDefinitions.Count > 0 && grid.ColumnDefinitions[0].Width.IsAbsolute)
				{
					grid.ColumnDefinitions[0].Width = new GridLength(grid.ColumnDefinitions[0].Width.Value * ratio);
				}
			}
			ScaleBar(monCpuBar, ratio);
			ScaleBar(monMemBar, ratio);
			ScaleBar(monGpuBar, ratio);
		}
		else if (Kind == "battery")
		{
			foreach (Grid grid in batteryRows)
			{
				if (grid.ColumnDefinitions.Count > 0 && grid.ColumnDefinitions[0].Width.IsAbsolute)
				{
					grid.ColumnDefinitions[0].Width = new GridLength(grid.ColumnDefinitions[0].Width.Value * ratio);
				}
			}
			if (batteryStatus != null)
			{
				batteryStatus.MaxHeight = batteryStatus.MaxHeight * ratio;
			}
		}
		else
		{
			if (noteBody != null)
			{
				noteBody.Height = noteBody.Height * ratio;
			}
			if (noteTitle != null)
			{
				noteTitle.MinHeight = noteTitle.MinHeight * ratio;
			}
			if (notePicker != null)
			{
				notePicker.MinHeight = notePicker.MinHeight * ratio;
			}
			if (todoInput != null)
			{
				todoInput.MinHeight = todoInput.MinHeight * ratio;
			}
		}
	}

	private static void ScaleBar(FrameworkElement bar, double ratio)
	{
		if (bar != null && !double.IsNaN(bar.Height))
		{
			bar.Height = bar.Height * ratio;
		}
	}

	// 组件自身 Viewbox/文字统一缩放后的溢出校正入口（原 RescaleContent）。
	private void RescaleContent()
	{
		if (stack == null || contentScale == null || building || resizing)
		{
			return;
		}
		// 日历不参与等比缩放：LayoutTransform 恒为 null（scale=1.0），窗口尺寸由 FitContent 按自然高度决定。
		if (Kind == "calendar")
		{
			if (stack.LayoutTransform != null)
			{
				stack.LayoutTransform = null;
			}
			return;
		}
		double aw = contentScale.ActualWidth;
		double ah = contentScale.ActualHeight;
		if (aw <= 0.0 || ah <= 0.0)
		{
			return;
		}
		// 非日历组件的缩放已由 FitContent 用 ApplyFontScale 直接改字号完成，这里只做
		// 溢出校正：DIY 高度小于内容自然高时按比例再收一次字号，避免内容被 viewport 裁掉。
		stack.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
		double sh = stack.DesiredSize.Height;
		if (sh <= 0.0)
		{
			return;
		}
		double fix = ah / sh;
		if (fix < 0.995)
		{
			ApplyFontScale(contentFontScale * fix);
		}
	}

	// 轻量玻璃重绘（不重建窗口）：设置页/右键透明度滑杆拖动中实时调用。
	internal void ApplyWidgetGlass()
	{
		if (Kind == "visualizer")
		{
			// 音乐律动死命令：无背景无边框
			GlassPercent = 0.0;
			Surface.Visibility = Visibility.Collapsed;
			Surface.BorderBrush = Brushes.Transparent;
			return;
		}
		// 材质直接跟随大面板（Prefs.Widgets.Material 已由全局 g.Material 统一同步）
		SetMaterial(M.C.Prefs.Widgets.Material.Copy());
		// 透明度跟随全局（GlobalStyle.OpacityPercent：0=全透 100=全实）
		GlassPercent = EffectiveGlassPercent();
		SetGlassOpacity(GlassPercent);
		// 边框始终保留；100% 透明时把 Surface 从基类 Collapse 拉回，只留一条边框
		Surface.BorderBrush = Polish.Line(LightTheme);
		if (GlassPercent == 0.0)
		{
			Surface.Visibility = Visibility.Visible;
			Surface.Background = Brushes.Transparent;
		}
		ApplyCardAppearance();
	}
	// 组件玻璃浓度：统一模式跟随全局；非统一模式用组件独立透明度（Widgets.OpacityPercent）。
	internal double EffectiveGlassPercent()
	{
		if (M.C.Prefs.GlobalStyle.Unify)
		{
			return M.C.Prefs.GlobalStyle.OpacityPercent;
		}
		return M.C.Prefs.Widgets.OpacityPercent;
	}

	private Button Small(string text, Action action, double width = 30.0)
	{
		Button button = Button(text, (object s, RoutedEventArgs e) =>
		{
			action();
		}, width);
		button.Height = 28.0;
		button.Margin = new Thickness(2.0, 0.0, 2.0, 0.0);
		button.FontSize = 12.0;
		return button;
	}

	private Button Glyph(string icon, Action action, double size = 34.0, bool primary = false)
	{
		Button button = Button("", (object s, RoutedEventArgs e) =>
		{
			action();
		}, size);
		button.Height = size;
		button.Margin = new Thickness(3.0);
		button.Content = Polish.Icon(icon, primary ? Polish.Ink(light: true) : TextBrush, (size >= 48.0) ? 22 : 17);
		if (primary)
		{
			button.Style = Polish.ButtonStyle(light: true);
			button.Background = new LinearGradientBrush(Color.FromRgb(224, 234, byte.MaxValue), Colors.White, 90.0);
			button.BorderBrush = Brushes.Transparent;
			FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(typeof(Border));
			frameworkElementFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(size / 2.0));
			frameworkElementFactory.SetBinding(Border.BackgroundProperty, new Binding("Background")
			{
				RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
			});
			FrameworkElementFactory frameworkElementFactory2 = new FrameworkElementFactory(typeof(ContentPresenter));
			frameworkElementFactory2.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
			frameworkElementFactory2.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
			frameworkElementFactory.AppendChild(frameworkElementFactory2);
			button.Template = new ControlTemplate(typeof(Button))
			{
				VisualTree = frameworkElementFactory
			};
		}
		return button;
	}

	private void Build()
	{
		building = true;
		try
		{
			// 重建场景前先停旧律动帧循环：否则旧 vizTimer 继续引用已清空的画布字段。
			DetachViz();
			musicLayoutSignature = "";
			shownArtwork = null;
			shownPlaying = null;
			ContentGrid.Children.Clear();
			clock = (date = (clockStatus = (weatherTemperature = (weatherPlace = (weatherDetails = (weatherStatus = (musicTitle = (musicArtist = (musicStatus = (noteStatus = null))))))))));
			cover = null;
			play = null;
			notePicker = null;
			noteTitle = (noteBody = null);
			currentNote = null;
			todoZone = null;
			todoInput = null;
			todoTodayList = null;
			todoHistoryList = null;
			todoWInput = null;
			todoWToday = null;
			todoWHistory = null;
			todoWCount = null;
			todoWHistBtn = null;
			todoWHistOpen = false;
			todoWRefreshing = false;
			todoOpen = false;
			refreshingTodos = false;
			contentFontScale = 1.0;
			clockStyle1Grid = null;
			clockStyle1Box = null;
			clockStyle5Box = null;
			clockColGrid = null;
			clockTransformGrid = null;
			weatherGrid = null;
			musicGrid = null;
			musicPrev = null;
			musicNext = null;
			musicBarTrack = null;
			musicBarFill = null;
			musicTime = null;
			musicTimeCur = null;
			musicTimeTotal = null;
			musicTimeGrid = null;
			musicCoverSpinHost = null;
			musicCoverSpin = null;
			musicCoverBaseRadius = 16.0;
			musicSeeking = false;
			if (musicProgressTimer != null)
			{
				musicProgressTimer.Stop();
				musicProgressTimer = null;
			}
			monRows.Clear();
			batteryRows.Clear();
			if (Kind == "visualizer")
			{
				BuildVisualizerPanel();
			}
			else
			{
				stack = new StackPanel
				{
					Margin = (BareShell ? new Thickness(2.0) : (Kind == "calendar" ? new Thickness(8.0, 10.0, 8.0, 8.0) : new Thickness(12.0, 14.0, 12.0, 10.0)))
				};
				// Viewbox 用 RenderTransform 缩放：文字被“栅格化后再放大”，组件越大越糊。
				// 改用 Grid + LayoutTransform：缩放发生在布局阶段，文字按新尺寸重新布局并
				// 重新栅格化，任何放大倍数下都保持原生清晰度（resize 重排是低频操作）。
				contentScale = new Grid
				{
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Top
				};
				contentScale.Children.Add(stack);
				contentScale.SizeChanged += (object s, System.Windows.SizeChangedEventArgs e) => RescaleContent();
				viewport = new ScrollViewer
				{
					Content = contentScale,
					VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
					HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
				};
				ContentGrid.Children.Add(viewport);
				string kind = Kind;
				StackPanel stackPanel = new StackPanel();
				Border border = new Border
				{
					Background = Polish.Card(LightTheme),
					BorderBrush = Polish.Line(LightTheme),
					BorderThickness = new Thickness(1.0),
					CornerRadius = new CornerRadius(22.0),
					Tag = kind,
					Padding = (StyleFor(kind).Frameless ? new Thickness(4.0) : new Thickness(8.0)),
					Margin = new Thickness(0.0),
					Child = stackPanel
				};
				stack.Children.Add(border);
				if (kind != "todo" && !StyleFor(kind).Frameless)
				{
					Header(stackPanel, kind);
				}
				switch (kind)
				{
				case "clock":
					ClockDesign(stackPanel);
					HookClockFrame();
					break;
				case "weather":
					Weather(stackPanel);
					break;
				case "music":
					Music(stackPanel);
					break;
				case "visualizer":
					Visualizer(stackPanel);
					break;
				case "battery":
					Battery(stackPanel);
					break;
				case "calendar":
					Calendar(stackPanel);
					break;
				case "monitor":
					Monitor(stackPanel);
					break;
				case "todo":
					Todo(stackPanel);
					break;
				default:
					Notes(stackPanel);
					break;
				}
				PaintCard(border, kind);
				if (kind == "music")
				{
					musicProgressTimer = new DispatcherTimer
					{
						Interval = TimeSpan.FromSeconds(1.0)
					};
					musicProgressTimer.Tick += (object s, EventArgs e) => UpdateMusicProgress();
					if (IsVisible)
					{
						musicProgressTimer.Start();
					}
				}
			}
		}
		finally
		{
			building = false;
		}
	}

	// 律动独立面板：Viewbox 直接填满窗口，尺寸完全由 DIY 宽/高滑杆决定。
	private void BuildVisualizerPanel()
	{
		contentScale = new Grid
		{
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch
		};
		vizStyle = M.C.Prefs.Widgets.VisualizerStyle;
		vizPalette = M.C.Prefs.Widgets.VisualizerColor;
		vizCanvas = new Canvas
		{
			Width = 380.0,
			Height = 190.0
		};
		// 律动画布固定 380x190 坐标系：用 LayoutTransform 布局级缩放替代 Viewbox 渲染级拉伸，
		// 柱条/文字按物理尺寸重新栅格化，放大不糊（Viewbox 是栅格化后拉伸）。
		vizScaleHost = new Grid
		{
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch
		};
		vizScaleHost.Children.Add(vizCanvas);
		contentScale.Children.Add(vizScaleHost);
		viewport = new ScrollViewer
		{
			Content = contentScale,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
		};
		ContentGrid.Children.Add(viewport);
		BuildVizScene();
		StartVizLoop();
		if (vizScaleHost != null)
		{
			vizScaleHost.LayoutTransform = new System.Windows.Media.ScaleTransform((Width - 28.0) / 380.0, (Height - 28.0) / 190.0);
			Store.Trace("WIDGET viz panel built kind=" + Kind + " W=" + Math.Round(Width) + " H=" + Math.Round(Height) + " scale=" + Math.Round((Width - 28.0) / 380.0, 3) + "x" + Math.Round((Height - 28.0) / 190.0, 3));
		}
	}

	private ContextMenu WidgetMenu(string kind)
	{
		ContextMenu contextMenu = MenuTheme.Create(LightTheme, M.C.Prefs.Dock.Accent, M.C.Prefs.Widgets.Material.Tint, (int)WidgetSizing.PresetGlass(M.C.Prefs.Widgets.KindPos(Kind).BgPreset));
		if (kind == "clock")
		{
			MenuItem menuItem = new MenuItem
			{
				Header = "闹钟与倒计时"
			};
			menuItem.Click += (object ss, RoutedEventArgs ee) =>
			{
				ClockSettings();
			};
			contextMenu.Items.Add(menuItem);
			contextMenu.Items.Add(new Separator());
		}
		if (kind == "visualizer")
		{
			string[] vizNames = new string[6] { "极光镜像柱", "频谱曲线", "双螺旋", "粒子喷泉", "音轨条带", "雷达频谱" };
			for (int i = 0; i < vizNames.Length; i++)
			{
				int styleIdx = i;
				MenuItem menuItemV = new MenuItem
				{
					Header = "律动样式 · " + vizNames[i],
					IsCheckable = true,
					IsChecked = M.C.Prefs.Widgets.VisualizerStyle == styleIdx
				};
				menuItemV.Click += (object ss, RoutedEventArgs ee) =>
				{
					M.C.Prefs.Widgets.VisualizerStyle = styleIdx;
					M.C.Save();
					M.QueueSync();
				};
				contextMenu.Items.Add(menuItemV);
			}
			string[] palNames = new string[10] { "极光蓝紫", "青绿", "粉红", "橙金", "紫红", "绿", "红", "纯白", "彩虹循环", "跟随强调色" };
			MenuItem paletteMenu = new MenuItem
			{
				Header = "律动配色"
			};
			for (int p = 0; p < palNames.Length; p++)
			{
				int palIdx = p;
				MenuItem menuItemP = new MenuItem
				{
					Header = palNames[p],
					IsCheckable = true,
					IsChecked = M.C.Prefs.Widgets.VisualizerColor == palIdx
				};
				menuItemP.Click += (object ss, RoutedEventArgs ee) =>
				{
					M.C.Prefs.Widgets.VisualizerColor = palIdx;
					M.C.Save();
					M.QueueSync();
				};
				paletteMenu.Items.Add(menuItemP);
			}
			contextMenu.Items.Add(paletteMenu);
			contextMenu.Items.Add(new Separator());
		}
		if (kind == "music")
		{
			MenuItem menuItem2 = new MenuItem
			{
				Header = "系统音乐模式",
				IsCheckable = true,
				IsChecked = !M.Music.Local
			};
			menuItem2.Click += (object ss, RoutedEventArgs ee) =>
			{
				M.Music.Mode(local: false);
			};
			contextMenu.Items.Add(menuItem2);
			MenuItem menuItem3 = new MenuItem
			{
				Header = "本地音乐模式",
				IsCheckable = true,
				IsChecked = M.Music.Local
			};
			menuItem3.Click += (object ss, RoutedEventArgs ee) =>
			{
				M.Music.Mode(local: true);
			};
			contextMenu.Items.Add(menuItem3);
			MenuItem compatibility = new MenuItem
			{
				Header = "自动补充音乐封面",
				IsCheckable = true,
				IsChecked = M.C.Prefs.Widgets.AutoNativeMediaCompatibility
			};
			compatibility.Click += (object ss, RoutedEventArgs ee) =>
			{
				M.C.Prefs.Widgets.AutoNativeMediaCompatibility = compatibility.IsChecked;
				M.C.Prefs.Widgets.NativeMediaCompatibility = false;
				M.C.Save();
				M.Music.Update();
			};
			contextMenu.Items.Add(compatibility);
			MenuItem menuItem4 = new MenuItem
			{
				Header = "查看音乐读取状态"
			};
			menuItem4.Click += (object ss, RoutedEventArgs ee) =>
			{
				MessageBox.Show(this, M.Music.Diagnostics(), "音乐读取状态");
			};
			contextMenu.Items.Add(menuItem4);
			MenuItem menuItem5 = new MenuItem
			{
				Header = "播放列表"
			};
			menuItem5.Click += (object ss, RoutedEventArgs ee) =>
			{
				Playlist();
			};
			contextMenu.Items.Add(menuItem5);
			MenuItem menuItem6 = new MenuItem
			{
				Header = "添加音乐"
			};
			menuItem6.Click += (object ss, RoutedEventArgs ee) =>
			{
				M.Music.Pick(this, append: true);
			};
			contextMenu.Items.Add(menuItem6);
			contextMenu.Items.Add(new Separator());
		}
		contextMenu.Items.Add(new Separator());
		MenuItem lockPosition = new MenuItem
		{
			Header = "锁定组件位置和尺寸",
			IsCheckable = true,
			IsChecked = M.C.Prefs.Widgets.Locked
		};
		lockPosition.Click += (object ss, RoutedEventArgs ee) =>
		{
			M.C.Prefs.Widgets.Locked = lockPosition.IsChecked;
			M.C.Save();
			M.Sync();
		};
		contextMenu.Items.Add(lockPosition);
		MenuItem menuItem9 = new MenuItem
		{
			Header = "恢复自动尺寸"
		};
		menuItem9.Click += (object ss, RoutedEventArgs ee) =>
		{
			WidgetKindPosition widgetPanelPosition = M.C.Prefs.Widgets.KindPos(Kind);
			widgetPanelPosition.Width = (widgetPanelPosition.Height = null);
			M.C.Save();
			M.Sync();
		};
		contextMenu.Items.Add(menuItem9);
		contextMenu.Closed += (object ss, RoutedEventArgs ee) =>
		{
			M.C.Save();
		};
		MenuItem menuItem10 = new MenuItem
		{
			Header = "组件设置"
		};
		menuItem10.Click += (object ss, RoutedEventArgs ee) =>
		{
			M.C.ConfigureWidgets();
		};
		contextMenu.Items.Add(menuItem10);
		AddAppearanceMenu(contextMenu, kind);
		return contextMenu;
	}

	private void RootWidgetMenu()
	{
		// 律动组件独立无框：无右键菜单。
		if (Kind == "visualizer")
		{
			return;
		}
		ContextMenu contextMenu = MenuTheme.Create(LightTheme, M.C.Prefs.Dock.Accent, M.C.Prefs.Widgets.Material.Tint, (int)WidgetSizing.PresetGlass(M.C.Prefs.Widgets.KindPos(Kind).BgPreset));
		contextMenu.Closed += (object ss, RoutedEventArgs ee) =>
		{
			M.C.Save();
		};
		// 组件已全部分离：直接把本组件的菜单项并入根菜单。
		ContextMenu contextMenu2 = WidgetMenu(Kind);
		while (contextMenu2.Items.Count > 0)
		{
			object newItem = contextMenu2.Items[0];
			contextMenu2.Items.RemoveAt(0);
			contextMenu.Items.Add(newItem);
		}
		ContextMenu = contextMenu;
	}

	private void Header(StackPanel parent, string kind)
	{
		// 标题文字已按用户要求删除；保留一条细窄透明拖拽热区（移动组件入口）。
		Grid grid = new Grid
		{
			Height = (kind == "notes" ? 26.0 : 8.0),
			Margin = new Thickness(0.0, 0.0, 0.0, 4.0),
			Background = System.Windows.Media.Brushes.Transparent,
			Cursor = Cursors.SizeAll,
			ToolTip = "拖动移动组件"
		};
		grid.MouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
		{
			if (!M.C.Prefs.Widgets.Locked && e.ButtonState == MouseButtonState.Pressed)
			{
				BeginManualDrag();
			}
		};
		if (kind == "notes")
		{
			// 待办入口：右上角加号（顶替已删除的标题行位置）。
			Button todoPlus = Glyph("plus", () =>
			{
				ToggleTodos();
			}, 26.0);
			todoPlus.ToolTip = "待办事项";
			todoPlus.HorizontalAlignment = HorizontalAlignment.Right;
			todoPlus.Margin = new Thickness(0.0, 0.0, 0.0, 0.0);
			grid.Children.Add(todoPlus);
		}
		parent.Children.Add(grid);
	}
	private void Clock(StackPanel parent)
	{
		clock = new TextBlock
		{
			FontSize = 48.0,
			FontWeight = FontWeights.Light,
			Foreground = TextBrush
		};
		date = new TextBlock
		{
			FontSize = 12.0,
			Foreground = MutedBrush,
			Margin = new Thickness(3.0, 5.0, 0.0, 0.0)
		};
		clockStatus = new TextBlock
		{
			FontSize = 11.0,
			Foreground = MutedBrush,
			Margin = new Thickness(3.0, 9.0, 0.0, 0.0),
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		StackPanel stackPanel = new StackPanel
		{
			Background = Brushes.Transparent,
			Cursor = Cursors.SizeAll,
			ToolTip = "拖动时间或日期移动组件；锁定时不可移动"
		};
		stackPanel.Children.Add(clock);
		stackPanel.Children.Add(date);
		stackPanel.Children.Add(clockStatus);
		stackPanel.MouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
		{
			if (e.ClickCount != 1 || M.C.Prefs.Widgets.Locked)
			{
				return;
			}
			e.Handled = true;
			BeginManualDrag();
		};
		parent.Children.Add(stackPanel);
	}

	private void ClockSettings()
	{
		WidgetOptions o = M.C.Prefs.Widgets;
		Window w = FeatureUi.Dialog("闹钟与倒计时", this, 540.0, 650.0);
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
			Text = "闹钟",
			FontSize = 21.0,
			Margin = new Thickness(0.0, 0.0, 0.0, 12.0)
		});
		ListBox list = new ListBox
		{
			Height = 150.0
		};
		stackPanel.Children.Add(list);
		Action fill = () =>
		{
			int selectedIndex = list.SelectedIndex;
			list.ItemsSource = o.Alarms.Select((ClockAlarm a) => (a.Enabled ? "开启  " : "关闭  ") + a.Hour.ToString("00") + ":" + a.Minute.ToString("00") + " · " + (a.Daily ? "每天" : "单次") + " · " + a.Label).ToList();
			if (selectedIndex >= 0 && selectedIndex < o.Alarms.Count)
			{
				list.SelectedIndex = selectedIndex;
			}
		};
		fill();
		WrapPanel wrapPanel = new WrapPanel
		{
			Margin = new Thickness(0.0, 8.0, 0.0, 12.0)
		};
		stackPanel.Children.Add(wrapPanel);
		wrapPanel.Children.Add(FeatureUi.Button("开启 / 关闭", () =>
		{
			int selectedIndex = list.SelectedIndex;
			if (selectedIndex >= 0)
			{
				ClockAlarm clockAlarm = o.Alarms[selectedIndex];
				clockAlarm.Enabled = !clockAlarm.Enabled;
				if (clockAlarm.Enabled)
				{
					clockAlarm.DueLocal = ClockRules.Next(clockAlarm.Hour, clockAlarm.Minute, DateTime.Now);
				}
				M.C.Save();
				fill();
			}
		}));
		wrapPanel.Children.Add(FeatureUi.Button("删除已选", () =>
		{
			int selectedIndex = list.SelectedIndex;
			if (selectedIndex >= 0)
			{
				o.Alarms.RemoveAt(selectedIndex);
				M.C.Save();
				fill();
			}
		}));
		WrapPanel wrapPanel2 = new WrapPanel();
		stackPanel.Children.Add(wrapPanel2);
		TextBox time = new TextBox
		{
			Text = DateTime.Now.AddMinutes(1.0).ToString("HH:mm"),
			Width = 75.0,
			MinHeight = 38.0,
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		};
		TextBox label = new TextBox
		{
			Text = "闹钟",
			Width = 180.0,
			MinHeight = 38.0
		};
		wrapPanel2.Children.Add(time);
		wrapPanel2.Children.Add(label);
		CheckBox daily = new CheckBox
		{
			Content = "每天重复",
			IsChecked = false,
			Margin = new Thickness(0.0, 10.0, 0.0, 8.0)
		};
		stackPanel.Children.Add(daily);
		stackPanel.Children.Add(FeatureUi.Button("添加闹钟", () =>
		{
			if (!DateTime.TryParseExact(time.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var result))
			{
				MessageBox.Show(w, "请填写 24 小时制时间，例如 08:30。");
			}
			else if (o.Alarms.Count >= 50)
			{
				MessageBox.Show(w, "最多添加 50 个闹钟。");
			}
			else
			{
				o.Alarms.Add(new ClockAlarm
				{
					Hour = result.Hour,
					Minute = result.Minute,
					Label = (string.IsNullOrWhiteSpace(label.Text) ? "闹钟" : label.Text.Trim()),
					Daily = (daily.IsChecked == true),
					DueLocal = ClockRules.Next(result.Hour, result.Minute, DateTime.Now)
				});
				M.C.Save();
				fill();
			}
		}));
		stackPanel.Children.Add(new TextBlock
		{
			Text = "倒计时",
			FontSize = 21.0,
			Margin = new Thickness(0.0, 22.0, 0.0, 10.0)
		});
		TextBlock countdown = new TextBlock
		{
			Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
		};
		stackPanel.Children.Add(countdown);
		TextBox minutes = new TextBox
		{
			Text = "5",
			Width = 80.0,
			MinHeight = 38.0,
			HorizontalAlignment = HorizontalAlignment.Left
		};
		stackPanel.Children.Add(minutes);
		stackPanel.Children.Add(new TextBlock
		{
			Text = "分钟 · 1–1440",
			Margin = new Thickness(0.0, 5.0, 0.0, 8.0)
		});
		WrapPanel wrapPanel3 = new WrapPanel();
		stackPanel.Children.Add(wrapPanel3);
		wrapPanel3.Children.Add(FeatureUi.Button("开始", () =>
		{
			if (!int.TryParse(minutes.Text, out var result) || result < 1 || result > 1440)
			{
				MessageBox.Show(w, "请输入 1 到 1440 分钟。");
			}
			else
			{
				ClockRules.Start(o, result * 60, DateTime.UtcNow);
				M.C.Save();
			}
		}));
		wrapPanel3.Children.Add(FeatureUi.Button("暂停 / 继续", () =>
		{
			if (o.TimerDueUtc.HasValue)
			{
				ClockRules.Pause(o, DateTime.UtcNow);
			}
			else
			{
				ClockRules.Resume(o, DateTime.UtcNow);
			}
			M.C.Save();
		}));
		wrapPanel3.Children.Add(FeatureUi.Button("取消", () =>
		{
			ClockRules.Cancel(o);
			M.C.Save();
		}));
		stackPanel.Children.Add(new TextBlock
		{
			Text = "到时弹窗并播放系统提示音，可稍后 5 分钟再提醒。GlassBoard 需保持运行；隐藏时钟仍会提醒。",
			TextWrapping = TextWrapping.Wrap,
			FontSize = 12.0,
			Margin = new Thickness(0.0, 16.0, 0.0, 0.0)
		});
		DispatcherTimer refresh = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(1.0)
		};
		refresh.Tick += (object s, EventArgs e) =>
		{
			countdown.Text = ClockRules.Display(o, DateTime.UtcNow);
		};
		w.Closed += (object s, EventArgs e) =>
		{
			refresh.Stop();
		};
		countdown.Text = ClockRules.Display(o, DateTime.UtcNow);
		refresh.Start();
		w.ShowDialog();
		Tick();
	}

	private void Weather(StackPanel parent)
	{
		weatherPlace = new TextBlock
		{
			Foreground = TextBrush,
			FontSize = 14.0,
			FontWeight = FontWeights.Medium,
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
		};
		parent.Children.Add(weatherPlace);
		Grid grid = new Grid();
		weatherGrid = grid;
		grid.ColumnDefinitions.Add(new ColumnDefinition());
		grid.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(60.0)
		});
		StackPanel stackPanel = new StackPanel();
		grid.Children.Add(stackPanel);
		weatherTemperature = new TextBlock
		{
			Foreground = TextBrush,
			FontSize = 43.0,
			FontWeight = FontWeights.SemiBold,
			Margin = new Thickness(0.0, 4.0, 0.0, 0.0)
		};
		stackPanel.Children.Add(weatherTemperature);
		weatherIcon = new ContentControl
		{
			Content = WeatherSymbol("cloud"),
			Width = 44.0,
			Height = 44.0
		};
		Grid.SetColumn(weatherIcon, 1);
		grid.Children.Add(weatherIcon);
		parent.Children.Add(grid);
		weatherDetails = new TextBlock
		{
			Foreground = TextBrush,
			FontSize = 12.0,
			Margin = new Thickness(0.0, 5.0, 0.0, 8.0)
		};
		parent.Children.Add(weatherDetails);
		weatherStatus = new TextBlock
		{
			Foreground = MutedBrush,
			FontSize = 10.0,
			VerticalAlignment = VerticalAlignment.Center,
			TextWrapping = TextWrapping.Wrap,
			MaxHeight = 56.0,
			TextTrimming = TextTrimming.CharacterEllipsis,
			Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
		};
		parent.Children.Add(weatherStatus);
	}

	// 设备电量：原生 BatteryCore（电脑/鼠标/键盘）+ 可选 BatteryHub 扩展行。
	// 具体行由 UpdateBattery 按引擎 Devices 列表重建（60s 刷新一次）。
	private void Battery(StackPanel parent)
	{
		batteryList = new StackPanel
		{
			Margin = new Thickness(0.0, 2.0, 0.0, 0.0)
		};
		parent.Children.Add(batteryList);
		batteryStatus = new TextBlock
		{
			Foreground = MutedBrush,
			FontSize = 10.0,
			VerticalAlignment = VerticalAlignment.Center,
			TextWrapping = TextWrapping.Wrap,
			MaxHeight = 56.0,
			TextTrimming = TextTrimming.CharacterEllipsis,
			Margin = new Thickness(0.0, 6.0, 0.0, 8.0)
		};
		parent.Children.Add(batteryStatus);
	}

	// 今日卡片：顶行(月日·星期) + 大日期数字 + 农历 + 节气倒计时（全本地计算，零联网零权限）。
	// 农历走 CalendarService.LunarText，节气走 CalendarService.TermOf（1900-2100 通用公式，误差 <1 天）。
	// 跨天由 TickCalendarCard 驱动刷新。
	private void Calendar(StackPanel parent)
	{
		calCardHeader = new TextBlock
		{
			FontSize = (BareShell ? 17.0 : 15.0),
			FontWeight = FontWeights.SemiBold,
			Foreground = MutedBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			TextWrapping = TextWrapping.NoWrap,
			Margin = new Thickness(0.0, 2.0, 0.0, 0.0),
			Background = System.Windows.Media.Brushes.Transparent
		};
		Viewbox calHeaderBox = new Viewbox
		{
			Stretch = Stretch.Uniform,
			StretchDirection = StretchDirection.DownOnly,
			HorizontalAlignment = HorizontalAlignment.Center,
			Child = calCardHeader
		};
		parent.Children.Add(calHeaderBox);
		calCardBigDay = new TextBlock
		{
			FontSize = (BareShell ? 78.0 : 72.0),
			FontWeight = FontWeights.SemiBold,
			Foreground = TextBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			Margin = new Thickness(0.0, -10.0, 0.0, -8.0),
			Background = System.Windows.Media.Brushes.Transparent
		};
		parent.Children.Add(calCardBigDay);
		calCardLunar = new TextBlock
		{
			FontSize = (BareShell ? 14.0 : 13.0),
			Foreground = MutedBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			Background = System.Windows.Media.Brushes.Transparent
		};
		parent.Children.Add(calCardLunar);
		calCardTerm = new TextBlock
		{
			FontSize = (BareShell ? 13.5 : 12.5),
			Foreground = MutedBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			Margin = new Thickness(0.0, 8.0, 0.0, 0.0),
			Background = System.Windows.Media.Brushes.Transparent
		};
		parent.Children.Add(calCardTerm);


		RefreshCalendarCard();
	}

	// 局部刷新：只更新今日卡片的四个文本块，不重建容器。
	private void RefreshCalendarCard()
	{
		if (calCardHeader == null)
		{
			return;
		}
		DateTime today = DateTime.Now;
		string[] weekCn = new string[]
		{
			"周一",
			"周二",
			"周三",
			"周四",
			"周五",
			"周六",
			"周日"
		};
		int dow = ((int)today.DayOfWeek + 6) % 7;
				calCardHeader.Inlines.Clear();
		calCardHeader.Inlines.Add(new System.Windows.Documents.Run(today.ToString("yyyy年M月") + "  "));
		calCardHeader.Inlines.Add(new System.Windows.Documents.Run(weekCn[dow]) { FontSize = (BareShell ? 12.0 : 11.0) });
		calCardBigDay.Text = today.Day.ToString();
		string termToday = CalendarService.TermOf(today);
		if (termToday != null)
		{
			// 今天恰逢节气：农历行让位（LunarText 在节气日也返回节气名），节气行高亮"今日xx"。
			calCardLunar.Text = "";
			calCardTerm.Text = "今日" + termToday;
			calCardTerm.Foreground = new SolidColorBrush(IconPacks.AccentColor(M.C.Prefs.Dock.Accent));
		}
		else
		{
			string lunar = CalendarService.LunarText(today);
			calCardLunar.Text = (string.IsNullOrEmpty(lunar) ? "" : "农历" + lunar);
			string nextTerm = null;
			int days = 0;
			for (int d = 1; d <= 40; d++)
			{
				nextTerm = CalendarService.TermOf(today.AddDays(d));
				if (nextTerm != null)
				{
					days = d;
					break;
				}
			}
			calCardTerm.Text = ((nextTerm == null) ? "" : ("距" + nextTerm + "还有 " + days + " 天"));
			calCardTerm.Foreground = MutedBrush;
		}
		FitContent();
	}

	private void TickCalendarCard()
	{
		if (calCardHeader == null || !IsVisible)
		{
			return;
		}
		Store.Trace("CAL render hdrAw=" + calCardHeader.ActualWidth + "x" + calCardHeader.ActualHeight + " bigAw=" + calCardBigDay.ActualWidth + "x" + calCardBigDay.ActualHeight + " lunarAw=" + calCardLunar.ActualWidth + "x" + calCardLunar.ActualHeight + " termAw=" + calCardTerm.ActualWidth + "x" + calCardTerm.ActualHeight + " vis=" + IsVisible + " op=" + calCardHeader.Opacity + " fg=" + calCardHeader.Foreground + " cs=" + (contentScale != null ? contentScale.ActualWidth + "x" + contentScale.ActualHeight : "null") + " winW=" + Width);
		DateTime now = DateTime.Now;
		if (lastCalCardCheck.Date != now.Date)
		{
			lastCalCardCheck = now;
			RefreshCalendarCard();
		}
	}
	// 系统监控卡片：四行紧凑指标，样式照设备电量卡（字号/行距/PaintCard 上色）。
	// 采样走 MonitorService（与灵动岛共用），1 秒节拍由 WidgetManager.Tick 驱动。
	private void Monitor(StackPanel parent)
	{
		monCpuText = null;
		monMemText = null;
		monNetText = null;
		monGpuText = null;
		monCpuBar = null;
		monMemBar = null;
		monGpuBar = null;
		monGpuRow = null;
		parent.Children.Add(MonitorRow("CPU", 0.0, out monCpuText, out monCpuBar, true));
		parent.Children.Add(MonitorRow("内存", 0.0, out monMemText, out monMemBar, true));
		parent.Children.Add(MonitorRow("网络", 0.0, out monNetText, out monNetBar, false));
		monGpuRow = MonitorRow("GPU", 0.0, out monGpuText, out monGpuBar, true);
		parent.Children.Add(monGpuRow);
	}

	private FrameworkElement MonitorRow(string name, double value, out TextBlock valueText, out ProgressBar bar, bool withBar)
	{
		Grid row = new Grid
		{
			Margin = new Thickness(0.0, 3.0, 0.0, 3.0)
		};
		row.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(40.0)
		});
		row.ColumnDefinitions.Add(new ColumnDefinition());
		row.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = GridLength.Auto
		});
		TextBlock nameText = new TextBlock
		{
			Text = name,
			Foreground = TextBrush,
			FontSize = 12.0,
			VerticalAlignment = VerticalAlignment.Center
		};
		row.Children.Add(nameText);
		bar = null;
		if (withBar)
		{
			bar = new ProgressBar
			{
				Minimum = 0.0,
				Maximum = 100.0,
				Value = value,
				Height = 4.0,
				Foreground = new SolidColorBrush(IconPacks.AccentColor(M.C.Prefs.Dock.Accent)),
				Background = Polish.Line(LightTheme),
				BorderThickness = new Thickness(0.0),
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(4.0, 0.0, 8.0, 0.0)
			};
			Grid.SetColumn(bar, 1);
			row.Children.Add(bar);
		}
		valueText = new TextBlock
		{
			Text = "--",
			Foreground = TextBrush,
			FontSize = 12.0,
			FontWeight = FontWeights.SemiBold,
			VerticalAlignment = VerticalAlignment.Center
		};
		Grid.SetColumn(valueText, 2);
		row.Children.Add(valueText);
		monRows.Add(row);
		return row;
	}

	private void TickMonitorCard(bool dragging)
	{
		if (monCpuText == null)
		{
			if (!monNullLogged)
			{
				monNullLogged = true;
				Store.Trace("WIDGET MON null kind=" + Kind + " vis=" + IsVisible + " active=" + MonitorService.Active + " latest=" + MonitorService.Latest);
			}
			return;
		}
		// 需求上报永远执行（采样表启停由引用计数决定）；UI 刷新在任一组件拖动期间让路。
		MonitorService.SetActive("widget:" + Kind, Kind == "monitor" && IsVisible);
		if ((DateTime.UtcNow - monLogAt).TotalSeconds >= 15.0)
		{
			monLogAt = DateTime.UtcNow;
			Store.Trace("WIDGET MON kind=" + Kind + " vis=" + IsVisible + " drag=" + dragging + " active=" + MonitorService.Active + " latest=" + MonitorService.Latest + " cpu=" + MonitorService.CpuPercent.ToString("0") + " mem=" + MonitorService.MemPercent.ToString("0"));
		}
		if (dragging || !MonitorService.Latest)
		{
			return;
		}
		monCpuText.Text = MonitorService.CpuPercent.ToString("0") + "%";
		monCpuBar.Value = MonitorService.CpuPercent;
		monMemText.Text = MonitorService.MemPercent.ToString("0") + "%（" + MonitorService.MemUsedGB.ToString("0.0") + "/" + MonitorService.MemTotalGB.ToString("0.0") + " GB）";
		monMemBar.Value = MonitorService.MemPercent;
		monNetText.Text = "↑ " + MonitorService.FormatRate(MonitorService.UpRate) + "  ↓ " + MonitorService.FormatRate(MonitorService.DownRate);
		if (monGpuRow != null)
		{
			monGpuRow.Visibility = (MonitorService.GpuAvailable ? Visibility.Visible : Visibility.Collapsed);
			monGpuText.Text = MonitorService.GpuPercent.ToString("0") + "%";
			monGpuBar.Value = MonitorService.GpuPercent;
		}
	}

	private void Music(StackPanel parent)
	{
		int musicLayout = Math.Max(0, Math.Min(2, StyleFor("music").MusicLayout));
		bool round = musicLayout == 2;
		double coverSize = ((musicLayout == 0) ? 96.0 : 120.0);
		musicCoverBaseRadius = (round ? coverSize / 2.0 : 16.0);
		cover = new Border
		{
			Width = coverSize,
			Height = coverSize,
			CornerRadius = new CornerRadius(musicCoverBaseRadius),
			Background = Polish.Card(LightTheme),
			Clip = new RectangleGeometry(new Rect(0.0, 0.0, coverSize, coverSize), musicCoverBaseRadius, musicCoverBaseRadius)
		};
		FrameworkElement coverHost = cover;
		if (round)
		{
			musicCoverSpin = new RotateTransform(0.0);
			cover.RenderTransform = musicCoverSpin;
			cover.RenderTransformOrigin = new Point(0.5, 0.5);
			Grid spinGrid = new Grid
			{
				Width = coverSize,
				Height = coverSize,
				HorizontalAlignment = HorizontalAlignment.Center
			};
			spinGrid.Children.Add(cover);
			musicCoverSpinHost = spinGrid;
			coverHost = spinGrid;
		}
		musicTitle = new TextBlock
		{
			Foreground = TextBrush,
			FontSize = 18.0,
			FontWeight = FontWeights.SemiBold,
			TextWrapping = TextWrapping.Wrap,
			MaxHeight = 48.0,
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		musicArtist = new TextBlock
		{
			Foreground = MutedBrush,
			FontSize = 12.0,
			TextTrimming = TextTrimming.CharacterEllipsis,
			Margin = new Thickness(0.0, 5.0, 0.0, 0.0)
		};
		musicBarTrack = new Border
		{
			Height = 2.5,
			CornerRadius = new CornerRadius(1.25),
			Background = Polish.Line(LightTheme),
			Opacity = 0.55,
			Cursor = System.Windows.Input.Cursors.Hand
		};
		musicBarFill = new Border
		{
			Height = 2.5,
			CornerRadius = new CornerRadius(1.25),
			Background = new SolidColorBrush(IconPacks.AccentColor(M.C.Prefs.Dock.Accent)),
			Width = 0.0,
			HorizontalAlignment = HorizontalAlignment.Left
		};
		Grid barGrid = new Grid();
		barGrid.Children.Add(musicBarTrack);
		barGrid.Children.Add(musicBarFill);
		HookMusicSeek(musicBarTrack);
		barGrid.Margin = new Thickness(0.0, 8.0, 0.0, 2.0);
		if (musicLayout == 0)
		{
			Grid grid = new Grid();
			musicGrid = grid;
			grid.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength(coverSize)
			});
			grid.ColumnDefinitions.Add(new ColumnDefinition());
			grid.Children.Add(cover);
			StackPanel stackPanel = new StackPanel
			{
				Margin = new Thickness(14.0, 2.0, 0.0, 0.0),
				VerticalAlignment = VerticalAlignment.Center
			};
			Grid.SetColumn(stackPanel, 1);
			grid.Children.Add(stackPanel);
			stackPanel.Children.Add(musicTitle);
			stackPanel.Children.Add(musicArtist);
			stackPanel.Children.Add(barGrid);
			musicTime = new TextBlock
			{
				Foreground = MutedBrush,
				FontSize = 10.0,
				Margin = new Thickness(0.0, 4.0, 0.0, 0.0)
			};
			stackPanel.Children.Add(musicTime);
			parent.Children.Add(grid);
		}
		else
		{
			coverHost.Margin = new Thickness(0.0, 2.0, 0.0, 10.0);
			parent.Children.Add(coverHost);
			musicTitle.HorizontalAlignment = HorizontalAlignment.Center;
			musicTitle.TextAlignment = TextAlignment.Center;
			parent.Children.Add(musicTitle);
			musicArtist.HorizontalAlignment = HorizontalAlignment.Center;
			musicArtist.TextAlignment = TextAlignment.Center;
			parent.Children.Add(musicArtist);
			barGrid.Margin = new Thickness(0.0, 10.0, 0.0, 4.0);
			parent.Children.Add(barGrid);
			Grid timeGrid = new Grid
			{
				Margin = new Thickness(0.0, 2.0, 0.0, 4.0)
			};
			musicTimeGrid = timeGrid;
			musicTimeCur = new TextBlock
			{
				Foreground = MutedBrush,
				FontSize = 10.0,
				HorizontalAlignment = HorizontalAlignment.Left
			};
			musicTimeTotal = new TextBlock
			{
				Foreground = MutedBrush,
				FontSize = 10.0,
				HorizontalAlignment = HorizontalAlignment.Right
			};
			timeGrid.Children.Add(musicTimeCur);
			timeGrid.Children.Add(musicTimeTotal);
			parent.Children.Add(timeGrid);
		}
		StackPanel stackPanel2 = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			HorizontalAlignment = HorizontalAlignment.Center,
			Margin = new Thickness(0.0, 8.0, 0.0, 3.0)
		};
		Button button = MusicGlyph("previous", () =>
		{
			M.Music.Action("previous");
		}, 34.0, primary: false);
		button.ToolTip = "上一首";
		stackPanel2.Children.Add(button);
		musicPrev = button;
		play = MusicGlyph("play", () =>
		{
			if (M.Music.Local && M.C.Prefs.Widgets.Playlist.Count == 0)
			{
				M.Music.Pick(this);
			}
			else
			{
				M.Music.Action("toggle");
			}
		}, 44.0, primary: true);
		play.ToolTip = "播放 / 暂停";
		stackPanel2.Children.Add(play);
		Button button2 = MusicGlyph("next", () =>
		{
			M.Music.Action("next");
		}, 34.0, primary: false);
		button2.ToolTip = "下一首";
		stackPanel2.Children.Add(button2);
		musicNext = button2;
		parent.Children.Add(stackPanel2);
		musicStatus = new TextBlock
		{
			Foreground = MutedBrush,
			FontSize = 10.0,
			TextWrapping = TextWrapping.Wrap,
			MaxHeight = 42.0,
			TextTrimming = TextTrimming.CharacterEllipsis,
			Margin = new Thickness(0.0, 4.0, 0.0, 0.0)
		};
		parent.Children.Add(musicStatus);
	}

	private void Playlist()
	{
		if (M.Music == null)
		{
			return;
		}
		Window w = FeatureUi.Dialog("播放列表", this, 540.0, 510.0);
		DockPanel dockPanel = new DockPanel
		{
			Margin = new Thickness(22.0)
		};
		w.Content = dockPanel;
		WrapPanel wrapPanel = new WrapPanel();
		DockPanel.SetDock(wrapPanel, Dock.Bottom);
		dockPanel.Children.Add(wrapPanel);
		ListBox list = new ListBox();
		dockPanel.Children.Add(list);
		Action fill = () =>
		{
			list.ItemsSource = null;
			list.ItemsSource = M.C.Prefs.Widgets.Playlist.Select((string p) => System.IO.Path.GetFileNameWithoutExtension(p)).ToList();
			list.SelectedIndex = M.C.Prefs.Widgets.TrackIndex;
		};
		fill();
		wrapPanel.Children.Add(FeatureUi.Button("添加", () =>
		{
			M.Music.Pick(w, append: true);
			fill();
		}));
		wrapPanel.Children.Add(FeatureUi.Button("播放已选", () =>
		{
			if (list.SelectedIndex >= 0)
			{
				M.Music.Select(list.SelectedIndex);
			}
			fill();
		}));
		wrapPanel.Children.Add(FeatureUi.Button("移除已选", () =>
		{
			if (list.SelectedIndex >= 0)
			{
				M.Music.Remove(list.SelectedIndex);
			}
			fill();
		}));
		list.MouseDoubleClick += (object s, MouseButtonEventArgs e) =>
		{
			if (list.SelectedIndex >= 0)
			{
				M.Music.Select(list.SelectedIndex);
			}
		};
		w.ShowDialog();
	}

	// ===================== 音乐律动组件 =====================
	// 6 套内置样式，全部由 IslandAudio 的 24 频段 WASAPI 回环频谱驱动（覆盖任何播放器）。
	// 帧循环 15ms（Render 优先级），指数平滑 + 峰值帽独立回落，视觉连贯不抖。
	private void Visualizer(StackPanel parent)
	{
		vizStyle = M.C.Prefs.Widgets.VisualizerStyle;
		vizPalette = M.C.Prefs.Widgets.VisualizerColor;
		vizCanvas = new Canvas
		{
			Width = 380.0,
			Height = 190.0
		};
		// 内部画布固定 380×190 坐标系（各样式硬编码布局），经 Viewbox 拉伸填满面板内容区。
		// 组件实际大小由面板尺寸决定（DIY「组件宽度/高度」滑杆 + 面板右下角拖动）。
		// 同独立面板：LayoutTransform 布局级缩放，放大清晰。
		vizScaleHost = new Grid();
		vizScaleHost.Children.Add(vizCanvas);
		parent.Children.Add(vizScaleHost);
		BuildVizScene();
		StartVizLoop();
	}

	// 启动 15ms 帧循环 + WASAPI 采集（引用计数，律动与灵动岛共用）。
	private void StartVizLoop()
	{
		if (vizAttached)
		{
			return;
		}
		vizAttached = true;
		IslandAudio.AudioLevels += OnVizLevels;
		IslandAudio.Acquire();
		vizTimer = new DispatcherTimer(DispatcherPriority.Render)
		{
			Interval = TimeSpan.FromMilliseconds(15.0)
		};
		vizTimer.Tick += (object s, EventArgs e) => VizTick();
		vizTimer.Start();
	}

	private void DetachViz()
	{
		if (!vizAttached)
		{
			return;
		}
		vizAttached = false;
		try
		{
			IslandAudio.AudioLevels -= OnVizLevels;
		}
		catch
		{
		}
		try
		{
			IslandAudio.Release();
		}
		catch
		{
		}
		if (vizTimer != null)
		{
			vizTimer.Stop();
			vizTimer = null;
		}
	}

	// 实时预览入口：DIY 里切换律动样式/配色时只重建场景，不整窗重建。
	public void UpdateVisualizerStyle()
	{
		if (vizCanvas == null)
		{
			return;
		}
		vizStyle = M.C.Prefs.Widgets.VisualizerStyle;
		vizPalette = M.C.Prefs.Widgets.VisualizerColor;
		BuildVizScene();
	}

	// 采集线程回调 → 只存目标值；绘制在 UI 帧循环里做平滑。
	private void OnVizLevels(double[] levels)
	{
		if (levels == null || levels.Length < 24 || vizCanvas == null)
		{
			return;
		}
		try
		{
			Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)delegate
			{
				for (int i = 0; i < 24; i++)
				{
					double l = levels[i];
					if (l < 0.0)
					{
						l = 0.0;
					}
					else if (l > 1.0)
					{
						l = 1.0;
					}
					vizTarget[i] = l;
				}
			});
		}
		catch
		{
		}
	}

	private Color VizHue(double t)
	{
		t = Math.Max(0.0, Math.Min(1.0, t));
		int p = vizPalette;
		if (p == 7)
		{
			byte v = (byte)Math.Round(150.0 + 105.0 * t);
			return Color.FromRgb(v, v, v);
		}
		double h;
		if (p == 8)
		{
			h = t * 360.0;
		}
		else if (p == 9)
		{
			try
			{
				Color accent = IconPacks.AccentColor(M.C.Prefs.Dock.Accent);
				double ah, as2, al;
				RgbToHsl(accent, out ah, out as2, out al);
				return HslToRgb((ah + 40.0 * t) % 360.0, 0.82, 0.6);
			}
			catch
			{
			}
			h = 218.0 + 92.0 * t;
		}
		else
		{
			double h0 = 218.0;
			double h1 = 310.0;
			switch (p)
			{
			case 0: h0 = 218.0; h1 = 310.0; break;
			case 1: h0 = 156.0; h1 = 205.0; break;
			case 2: h0 = 305.0; h1 = 342.0; break;
			case 3: h0 = 20.0; h1 = 52.0; break;
			case 4: h0 = 262.0; h1 = 322.0; break;
			case 5: h0 = 100.0; h1 = 155.0; break;
			case 6: h0 = 352.0; h1 = 20.0; break;
			}
			if (h0 > h1)
			{
				h1 += 360.0;
			}
			h = h0 + (h1 - h0) * t;
		}
		return HslToRgb(h, 0.82, 0.6);
	}

	private static Color HslToRgb(double h, double s, double l)
	{
		h = ((h % 360.0) + 360.0) % 360.0;
		double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
		double x = c * (1.0 - Math.Abs(h / 60.0 % 2.0 - 1.0));
		double m = l - c / 2.0;
		double r;
		double g;
		double b;
		if (h < 60.0)
		{
			r = c; g = x; b = 0.0;
		}
		else if (h < 120.0)
		{
			r = x; g = c; b = 0.0;
		}
		else if (h < 180.0)
		{
			r = 0.0; g = c; b = x;
		}
		else if (h < 240.0)
		{
			r = 0.0; g = x; b = c;
		}
		else if (h < 300.0)
		{
			r = x; g = 0.0; b = c;
		}
		else
		{
			r = c; g = 0.0; b = x;
		}
		return Color.FromRgb((byte)Math.Round((r + m) * 255.0), (byte)Math.Round((g + m) * 255.0), (byte)Math.Round((b + m) * 255.0));
	}

	private static void RgbToHsl(Color c, out double h, out double s, out double l)
	{
		double r = c.R / 255.0;
		double g = c.G / 255.0;
		double b = c.B / 255.0;
		double max = Math.Max(r, Math.Max(g, b));
		double min = Math.Min(r, Math.Min(g, b));
		l = (max + min) / 2.0;
		double d = max - min;
		if (d < 1e-6)
		{
			h = 0.0;
			s = 0.0;
			return;
		}
		s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
		if (max == r)
		{
			h = (g - b) / d + (g < b ? 6.0 : 0.0);
		}
		else if (max == g)
		{
			h = (b - r) / d + 2.0;
		}
		else
		{
			h = (r - g) / d + 4.0;
		}
		h *= 60.0;
	}

	private void BuildVizScene()
	{
		vizCanvas.Children.Clear();
		vizShapes.Clear();
		vizOrbit.Clear();
		for (int i = 0; i < 24; i++)
		{
			vizEnv[i] = 0.0;
			vizTarget[i] = 0.0;
			vizPeak[i] = 0.0;
			vizVel[i] = 0.0;
		}
		vizWaveA = null;
		vizWaveB = null;
		vizWaveC = null;
		vizWavePhase = 0.0;
		switch (vizStyle)
		{
		case 0:
			// 极光镜像柱：上下对称、低音蓝→高音紫红
			for (int j = 0; j < 32; j++)
			{
				SolidColorBrush solidColorBrush = new SolidColorBrush(VizHue(j / 31.0));
				solidColorBrush.Freeze();
				double x = 15.0 + j * 10.94;
				Rectangle item = new Rectangle
				{
					Width = 6.6,
					Height = 0.0,
					RadiusX = 3.0,
					RadiusY = 3.0,
					Fill = solidColorBrush,
					RenderTransformOrigin = new Point(0.5, 1.0)
				};
				Canvas.SetLeft(item, x);
				Canvas.SetTop(item, 95.0);
				Rectangle rectangle = new Rectangle
				{
					Width = 6.6,
					Height = 0.0,
					RadiusX = 3.0,
					RadiusY = 3.0,
					Fill = new SolidColorBrush(Color.FromArgb(140, solidColorBrush.Color.R, solidColorBrush.Color.G, solidColorBrush.Color.B)),
					RenderTransformOrigin = new Point(0.5, 0.0)
				};
				Canvas.SetLeft(rectangle, x);
				Canvas.SetBottom(rectangle, 95.0);
				vizCanvas.Children.Add(item);
				vizCanvas.Children.Add(rectangle);
				vizShapes.Add(item);
				vizShapes.Add(rectangle);
			}
			break;
		case 1:
		{
			// 频谱曲线：平滑频谱包络 + 线下渐变填充 + 顶点发光（录音室频谱仪风）
			System.Windows.Shapes.Path fill = new System.Windows.Shapes.Path
			{
				Data = new PathGeometry()
			};
			fill.Fill = new LinearGradientBrush(Color.FromArgb(150, 120, 180, 255), Color.FromArgb(0, 120, 180, 255), 90.0);
			vizCanvas.Children.Add(fill);
			vizWaveA = fill;
			System.Windows.Shapes.Path line = new System.Windows.Shapes.Path
			{
				Data = new PathGeometry(),
				StrokeThickness = 2.4,
				Stroke = new SolidColorBrush(Color.FromArgb(235, 140, 200, 255)),
				StrokeLineJoin = PenLineJoin.Round
			};
			vizCanvas.Children.Add(line);
			vizWaveB = line;
			for (int k = 0; k < 24; k++)
			{
				Ellipse ellipse = new Ellipse
				{
					Width = 7.0,
					Height = 7.0,
					Fill = new SolidColorBrush(VizHue(k / 23.0))
				};
				Canvas.SetLeft(ellipse, 0.0);
				Canvas.SetTop(ellipse, 0.0);
				vizCanvas.Children.Add(ellipse);
				vizShapes.Add(ellipse);
			}
			break;
		}
		case 2:
		{
			// 双螺旋：两带正弦缠绕 + 24 节点发光（DNA 风）
			for (int m = 0; m < 24; m++)
			{
				Ellipse ellipse2 = new Ellipse
				{
					Width = 7.0,
					Height = 7.0,
					Fill = new SolidColorBrush(VizHue(m / 23.0))
				};
				Canvas.SetLeft(ellipse2, 0.0);
				Canvas.SetTop(ellipse2, 0.0);
				vizCanvas.Children.Add(ellipse2);
				vizShapes.Add(ellipse2);
			}
			System.Windows.Shapes.Polyline polyline = new System.Windows.Shapes.Polyline
			{
				StrokeThickness = 1.6,
				Stroke = new SolidColorBrush(Color.FromArgb(160, 130, 190, 255))
			};
			System.Windows.Shapes.Polyline polyline2 = new System.Windows.Shapes.Polyline
			{
				StrokeThickness = 1.2,
				Stroke = new SolidColorBrush(Color.FromArgb(100, 200, 150, 255))
			};
			vizCanvas.Children.Add(polyline);
			vizCanvas.Children.Add(polyline2);
			vizShapes.Add(polyline);
			vizShapes.Add(polyline2);
			break;
		}
		case 3:
		{
			// 粒子喷泉：24 发射器 × 3 粒子，能量喷射 + 相位错开 + 横向漂移
			vizPartSeed = new double[72];
			Random random = new Random(12345);
			for (int m2 = 0; m2 < 72; m2++)
			{
				vizPartSeed[m2] = random.NextDouble();
				Ellipse ellipse3 = new Ellipse
				{
					Width = 5.0,
					Height = 5.0,
					Fill = new SolidColorBrush(VizHue(m2 % 24 / 23.0))
				};
				Canvas.SetLeft(ellipse3, 0.0);
				Canvas.SetTop(ellipse3, 0.0);
				vizCanvas.Children.Add(ellipse3);
				vizShapes.Add(ellipse3);
			}
			break;
		}
		case 4:
		{
			// 音轨条带 v2：48 根细柱（24 采集点双倍插值）+ 发光峰值帽
			for (int n2 = 0; n2 < 48; n2++)
			{
				double x3 = 10.0 + n2 * 7.4;
				double t2 = n2 / 47.0;
				Color barC = VizHue(t2);
				SolidColorBrush solidColorBrush3 = new SolidColorBrush(Color.FromArgb(225, barC.R, barC.G, barC.B));
				solidColorBrush3.Freeze();
				Rectangle rectangle3 = new Rectangle
				{
					Width = 4.6,
					Height = 0.0,
					RadiusX = 2.3,
					RadiusY = 2.3,
					Fill = solidColorBrush3
				};
				Canvas.SetLeft(rectangle3, x3);
				Canvas.SetBottom(rectangle3, 25.0);
				vizCanvas.Children.Add(rectangle3);
				vizShapes.Add(rectangle3);
				Rectangle rectangle4 = new Rectangle
				{
					Width = 5.2,
					Height = 4.0,
					RadiusX = 2.0,
					RadiusY = 2.0,
					Fill = new SolidColorBrush(Color.FromArgb(255, (byte)Math.Min(255, barC.R + 60), (byte)Math.Min(255, barC.G + 60), (byte)Math.Min(255, barC.B + 60)))
				};
				Canvas.SetLeft(rectangle4, x3 - 0.3);
				Canvas.SetBottom(rectangle4, 25.0);
				vizCanvas.Children.Add(rectangle4);
				vizShapes.Add(rectangle4);
			}
			break;
		}
		case 5:
		{
			// 雷达频谱：24 颗绕心旋转的频谱点 + 中心低频呼吸核
			for (int o = 0; o < 24; o++)
			{
				Ellipse ellipse4 = new Ellipse
				{
					Width = 5.0,
					Height = 5.0,
					Fill = new SolidColorBrush(VizHue(o / 23.0))
				};
				Canvas.SetLeft(ellipse4, 0.0);
				Canvas.SetTop(ellipse4, 0.0);
				vizCanvas.Children.Add(ellipse4);
				vizShapes.Add(ellipse4);
			}
			Ellipse ellipse5 = new Ellipse
			{
				Width = 20.0,
				Height = 20.0,
				Fill = new SolidColorBrush(VizHue(0.0))
			};
			Canvas.SetLeft(ellipse5, 180.0);
			Canvas.SetTop(ellipse5, 85.0);
			vizCanvas.Children.Add(ellipse5);
			vizShapes.Add(ellipse5);
			break;
		}
	}
}

	private void VizTick()
	{
		if (vizCanvas == null || vizStyle < 0)
		{
			return;
		}
		if (GameModeRules.Active)
		{
			return; // 游戏模式全静默：律动 15ms 帧循环空转
		}
		DateTime now = DateTime.UtcNow;
		double dt = (vizLast == DateTime.MinValue) ? 0.016 : (now - vizLast).TotalSeconds;
		vizLast = now;
		if (double.IsNaN(dt) || dt <= 0.0)
		{
			dt = 0.016;
		}
		else if (dt > 0.1)
		{
			dt = 0.1;
		}
		double kUp = 1.0 - Math.Exp(-dt / 0.030);
		double kDn = 1.0 - Math.Exp(-dt / 0.085);
		for (int i = 0; i < 24; i++)
		{
			// 攻击/释放分离：上升跟得快（鼓点感），回落带尾音（丝滑感）
			double k2 = vizTarget[i] > vizEnv[i] ? kUp : kDn;
			vizEnv[i] += (vizTarget[i] - vizEnv[i]) * k2;
			// 峰值帽：缓慢回落，二次弹落
			vizPeak[i] = Math.Max(vizEnv[i], vizPeak[i] - dt * 0.35);
		}
		vizWavePhase += dt;
		switch (vizStyle)
		{
		case 0:
			for (int j = 0; j < 32; j++)
			{
				int i2 = Math.Min(23, (int)Math.Round(j * 23.0 / 31.0));
				double h = vizEnv[i2] * 82.0 + 1.0;
				((Rectangle)vizShapes[j * 2]).Height = h;
				((Rectangle)vizShapes[j * 2 + 1]).Height = h * 0.82;
			}
			break;
		case 1:
		{
			// 频谱曲线：三点平滑后重建填充/描边路径 + 顶点发光
			double[] sm = new double[24];
			for (int i = 0; i < 24; i++)
			{
				double prev = (i > 0) ? vizEnv[i - 1] : vizEnv[i];
				double next = (i < 23) ? vizEnv[i + 1] : vizEnv[i];
				sm[i] = vizEnv[i] * 0.55 + (prev + next) * 0.225;
			}
			StreamGeometry fillGeom = new StreamGeometry();
			using (StreamGeometryContext ctx = fillGeom.Open())
			{
				ctx.BeginFigure(new Point(10.0, 165.0), true, true);
				for (int m = 0; m < 24; m++)
				{
					ctx.LineTo(new Point(10.0 + m * 15.22, 164.0 - sm[m] * 122.0), true, false);
				}
				ctx.LineTo(new Point(370.0, 165.0), true, false);
				ctx.LineTo(new Point(10.0, 165.0), true, false);
			}
			vizWaveA.Data = fillGeom;
			Color lowC = VizHue(0.12);
			Color highC = VizHue(0.9);
			vizWaveA.Fill = new LinearGradientBrush(Color.FromArgb((byte)Math.Round(120.0 + 80.0 * AvgEnv(0, 24)), lowC.R, lowC.G, lowC.B), Color.FromArgb(0, highC.R, highC.G, highC.B), 90.0);
			StreamGeometry lineGeom = new StreamGeometry();
			using (StreamGeometryContext ctx = lineGeom.Open())
			{
				bool first = true;
				for (int m2 = 0; m2 < 24; m2++)
				{
					double x = 10.0 + m2 * 15.22;
					double y = 164.0 - sm[m2] * 122.0;
					if (first)
					{
						ctx.BeginFigure(new Point(x, y), false, false);
						first = false;
					}
					else
					{
						ctx.LineTo(new Point(x, y), true, false);
					}
				}
			}
			vizWaveB.Data = lineGeom;
			vizWaveB.Stroke = new SolidColorBrush(VizHue(0.3));
			for (int n = 0; n < 24; n++)
			{
				double x2 = 10.0 + n * 15.22;
				double y2 = 164.0 - sm[n] * 122.0;
				FrameworkElement dot = vizShapes[n];
				double size = 5.0 + vizPeak[n] * 5.0;
				dot.Width = size;
				dot.Height = size;
				Canvas.SetLeft(dot, x2 - size / 2.0);
				Canvas.SetTop(dot, y2 - size / 2.0);
			}
			break;
		}
		case 2:
		{
			// 双螺旋：两带正弦缠绕 + 节点发光；无信号时保持待机波浪（相位驱动呼吸），避免静音时静止成一条线
			double beat2 = AvgEnv(0, 10);
			double idle2 = 6.0 + (Math.Sin(vizWavePhase * 0.9) + 1.0) * 5.0;
			double amp = Math.Max(beat2 * 26.0 + 7.0, idle2);
			double twist = vizWavePhase * 2.1;
			System.Windows.Shapes.Polyline frontP = (System.Windows.Shapes.Polyline)vizShapes[24];
			System.Windows.Shapes.Polyline backP = (System.Windows.Shapes.Polyline)vizShapes[25];
			frontP.Points.Clear();
			backP.Points.Clear();
			for (int n2 = 0; n2 < 24; n2++)
			{
				double x3 = 12.0 + n2 * 15.5;
				double e = Math.Sin(x3 * 0.052 + twist) * amp;
				double y3 = 95.0 + e;
				int band = Math.Min(23, n2);
				double se = 1.0 + Math.Sin(vizWavePhase * 1.7 + n2 * 0.55) * 0.4;
				frontP.Points.Add(new Point(x3, y3 - 5.0 - vizEnv[band] * 4.0 - se * 1.5));
				backP.Points.Add(new Point(x3, y3 + 5.0 + vizEnv[band] * 4.0 + se * 1.5));
				FrameworkElement node = vizShapes[n2];
				double size2 = 5.5 + vizEnv[band] * 5.0 + se * 1.2;
				node.Width = size2;
				node.Height = size2;
				Canvas.SetLeft(node, x3 - size2 / 2.0);
				Canvas.SetTop(node, y3 - size2 / 2.0);
			}
			break;
		}
		case 3:
		{
			// 粒子喷泉：绝对正弦喷发 + 横向漂移 + 相位错开
			for (int n3 = 0; n3 < 24; n3++)
			{
				double e2 = vizEnv[n3];
				for (int p = 0; p < 3; p++)
				{
					int idx = n3 * 3 + p;
					double seed = (vizPartSeed != null && idx < vizPartSeed.Length) ? vizPartSeed[idx] : 0.3;
					double ph = vizWavePhase * (1.4 + seed * 1.2) + p * 2.094 + seed * 6.28;
					double burst = Math.Abs(Math.Sin(ph));
					double h3 = e2 * (110.0 + seed * 34.0) * burst;
					double x4 = 12.0 + n3 * 15.4 + Math.Sin(ph * 0.8 + seed * 9.0) * e2 * 26.0;
					double y4 = 164.0 - h3;
					FrameworkElement part = vizShapes[idx];
					double size3 = 3.0 + e2 * (3.5 + seed * 2.5) * (0.5 + burst);
					part.Width = size3;
					part.Height = size3;
					Canvas.SetLeft(part, x4 - size3 / 2.0);
					Canvas.SetTop(part, y4 - size3 / 2.0);
				}
			}
			break;
		}
		case 4:
		{
			for (int n2 = 0; n2 < 48; n2++)
			{
				double pos = n2 * 23.0 / 47.0;
				int lo = (int)Math.Floor(pos);
				int hi = Math.Min(23, lo + 1);
				double frac = pos - lo;
				double e = vizEnv[lo] * (1.0 - frac) + vizEnv[hi] * frac;
				double h2 = e * 118.0 + 1.0;
				((Rectangle)vizShapes[n2 * 2]).Height = h2;
				double p2 = vizPeak[lo] * (1.0 - frac) + vizPeak[hi] * frac;
				double ph = p2 * 118.0 + 3.0;
				vizShapes[n2 * 2 + 1].Opacity = 0.35 + e * 0.65;
				Canvas.SetBottom(vizShapes[n2 * 2 + 1], 25.0 + ph - 2.0);
			}
			break;
		}
		case 5:
		{
			// 雷达频谱：绕心旋转 + 径向距离随频段能量 + 中心呼吸核
			for (int o = 0; o < 24; o++)
			{
				double ang = o * 15.0 * Math.PI / 180.0 + vizWavePhase * 0.35;
				double len = 30.0 + vizEnv[o] * 58.0;
				double ex = 190.0 + Math.Cos(ang) * len;
				double ey = 95.0 + Math.Sin(ang) * len;
				FrameworkElement el2 = vizShapes[o];
				double size4 = 4.0 + vizEnv[o] * 5.5;
				el2.Width = size4;
				el2.Height = size4;
				Canvas.SetLeft(el2, ex - size4 / 2.0);
				Canvas.SetTop(el2, ey - size4 / 2.0);
			}
			double breath = 16.0 + AvgEnv(0, 8) * 12.0;
			SizeCenter(vizShapes[24], breath);
			break;
		}
		}
	}

	private double AvgEnv(int from, int to)
	{
		double sum = 0.0;
		for (int i = from; i < to; i++)
		{
			sum += vizEnv[i];
		}
		return sum / (double)(to - from);
	}

	private void SizeCenter(FrameworkElement el, double size)
	{
		el.Width = size;
		el.Height = size;
		Canvas.SetLeft(el, 190.0 - size / 2.0);
		Canvas.SetTop(el, 95.0 - size / 2.0);
	}

	private void WavePath(System.Windows.Shapes.Path path, double freq, double phase, double amp, double yBase)
	{
		if (path == null)
		{
			return;
		}
		StreamGeometry streamGeometry = new StreamGeometry();
		using (StreamGeometryContext ctx = streamGeometry.Open())
		{
			bool first = true;
			for (int i = 0; i <= 76; i++)
			{
				double x = i * 5.0;
				double e = Math.Sin(x * freq + phase) * amp + Math.Sin(x * freq * 2.1 + phase * 1.7) * amp * 0.32;
				double y = yBase + e;
				if (first)
				{
					ctx.BeginFigure(new Point(x, y), false, false);
					first = false;
				}
				else
				{
					ctx.LineTo(new Point(x, y), true, false);
				}
			}
		}
		path.Data = streamGeometry;
	}

	private void Notes(StackPanel parent)
	{
		notePicker = new ComboBox
		{
			MinHeight = 42.0,
			FontSize = 14.0,
			Margin = new Thickness(0.0, 0.0, 0.0, 10.0),
			HorizontalContentAlignment = HorizontalAlignment.Stretch
		};
		FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(typeof(TextBlock));
		frameworkElementFactory.SetBinding(TextBlock.TextProperty, new Binding("DisplayTitle"));
		frameworkElementFactory.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
		frameworkElementFactory.SetValue(TextBlock.ForegroundProperty, StyleInk("notes"));
		frameworkElementFactory.SetValue(FrameworkElement.MaxWidthProperty, Math.Max(80.0, Width - 160.0));
		notePicker.ItemTemplate = new DataTemplate
		{
			VisualTree = frameworkElementFactory
		};
		parent.Children.Add(notePicker);
		noteTitle = new TextBox
		{
			FontSize = 17.0,
			MaxLength = 120,
			FontWeight = FontWeights.SemiBold,
			MinHeight = 48.0,
			Padding = new Thickness(12.0, 9.0, 12.0, 9.0),
			TextWrapping = TextWrapping.Wrap,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			VerticalContentAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0.0, 0.0, 0.0, 10.0),
			ToolTip = "备忘录标题"
		};
		parent.Children.Add(noteTitle);
		noteBody = new TextBox
		{
			Height = 170.0,
			VerticalContentAlignment = VerticalAlignment.Top,
			AcceptsReturn = true,
			AcceptsTab = true,
			TextWrapping = TextWrapping.Wrap,
			VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
			FontSize = 14.0,
			ToolTip = "随手记下想法，内容自动保存"
		};
		parent.Children.Add(noteBody);
		noteTitle.TextChanged += (object s, TextChangedEventArgs e) =>
		{
			NoteEdited();
		};
		noteBody.TextChanged += (object s, TextChangedEventArgs e) =>
		{
			NoteEdited();
		};
		notePicker.DropDownOpened += (object s, EventArgs e) =>
		{
			M.Notes.Flush();
			notePicker.Items.Refresh();
		};
		notePicker.SelectionChanged += (object s, SelectionChangedEventArgs e) =>
		{
			if (!editingNotes && notePicker.SelectedItem is NoteItem noteItem)
			{
				M.Notes.Select(noteItem.Id);
				LoadNote();
			}
		};
		WrapPanel wrapPanel = new WrapPanel
		{
			Margin = new Thickness(0.0, 10.0, 0.0, 0.0)
		};
		wrapPanel.Children.Add(Small("新建", () =>
		{
			M.Notes.Add();
			M.RefreshNotes();
		}, 51.0));
		wrapPanel.Children.Add(Small("清单", () =>
		{
			noteBody.SelectedText = "? ";
			noteBody.Focus();
		}, 51.0));
		wrapPanel.Children.Add(Small("导出", () =>
		{
			SaveFileDialog saveFileDialog = new SaveFileDialog
			{
				FileName = "备忘录.txt",
				Filter = "文本文件|*.txt"
			};
			if (saveFileDialog.ShowDialog(this) == true)
			{
				try
				{
					M.Notes.Export(saveFileDialog.FileName);
				}
				catch (Exception ex)
				{
					MessageBox.Show(this, ex.Message, "导出失败");
				}
			}
		}, 51.0));
		wrapPanel.Children.Add(Small("删除", () =>
		{
			if (MessageBox.Show(this, "删除这条备忘录？", "GlassBoard-Source", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
			{
				M.Notes.Remove();
				M.RefreshNotes();
			}
		}, 51.0));
		parent.Children.Add(wrapPanel);
		noteStatus = new TextBlock
		{
			Foreground = MutedBrush,
			FontSize = 10.0,
			Margin = new Thickness(0.0, 8.0, 0.0, 0.0)
		};
		parent.Children.Add(noteStatus);
		// ── 待办区（默认收起，点 Header 右上角“+”展开）──
		todoZone = new StackPanel
		{
			Margin = new Thickness(0.0, 12.0, 0.0, 0.0),
			Visibility = Visibility.Collapsed
		};
		Grid todoRow = new Grid();
		todoRow.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(1.0, GridUnitType.Star)
		});
		todoInput = new TextBox
		{
			FontSize = 13.0,
			MinHeight = 36.0,
			Padding = new Thickness(10.0, 6.0, 10.0, 6.0),
			VerticalContentAlignment = VerticalAlignment.Center
		};
		Grid todoInputWrap = new Grid();
		TextBlock todoHint = new TextBlock
		{
			Text = "输入待办，回车添加",
			FontSize = 13.0,
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromArgb(110, 150, 150, 150)),
			Margin = new Thickness(14.0, 0.0, 0.0, 0.0),
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false
		};
		todoInput.TextChanged += (object s2, TextChangedEventArgs e2) =>
		{
			todoHint.Opacity = (string.IsNullOrEmpty(todoInput.Text) ? 1.0 : 0.0);
		};
		todoInputWrap.Children.Add(todoInput);
		todoInputWrap.Children.Add(todoHint);
		Grid.SetColumn(todoInputWrap, 0);
		todoRow.Children.Add(todoInputWrap);
		todoInput.KeyDown += (object s, KeyEventArgs e) =>
		{
			if (e.Key == Key.Enter)
			{
				AddTodo();
			}
		};
		todoZone.Children.Add(todoRow);
		TextBlock todayHeader = new TextBlock
		{
			Text = "今日待办",
			Foreground = MutedBrush,
			FontSize = 10.0,
			FontWeight = FontWeights.SemiBold,
			Margin = new Thickness(0.0, 10.0, 0.0, 2.0)
		};
		todoZone.Children.Add(todayHeader);
		todoTodayList = new StackPanel();
		todoZone.Children.Add(todoTodayList);
		Grid historyHeader = new Grid
		{
			Margin = new Thickness(0.0, 12.0, 0.0, 2.0)
		};
		TextBlock historyTitle = new TextBlock
		{
			Text = "历史待办",
			Foreground = MutedBrush,
			FontSize = 10.0,
			FontWeight = FontWeights.SemiBold,
			VerticalAlignment = VerticalAlignment.Center
		};
		historyHeader.Children.Add(historyTitle);
		Button todoClear = Small("清空", () =>
		{
			if (MessageBox.Show(this, "清空全部历史待办？", "GlassBoard-Source", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
			{
				M.Todos.ClearHistory();
				UpdateTodos();
				FitContent();
			}
		}, 51.0);
		todoClear.HorizontalAlignment = HorizontalAlignment.Right;
		historyHeader.Children.Add(todoClear);
		todoZone.Children.Add(historyHeader);
		todoHistoryList = new StackPanel();
		todoZone.Children.Add(todoHistoryList);
		parent.Children.Add(todoZone);
		ReloadNotes();
	}

	private void Todo(StackPanel parent)
	{
		WidgetStyle s = StyleFor(Kind);
		int layout = Math.Max(0, Math.Min(1, s.TodoLayout));
		todoWRefreshing = false;
		todoWHistOpen = false;
		todoWInput = new TextBox
		{
			FontSize = 13.0 * contentFontScale,
			Height = 36.0,
			VerticalAlignment = VerticalAlignment.Stretch,
			Margin = new Thickness(0.0, 6.0, 0.0, 0.0)
		};
		todoWInput.KeyDown += (object a, KeyEventArgs e) =>
		{
			if (e.Key == Key.Enter)
			{
				AddTodoWidget();
			}
		};
		Grid inputRow = new Grid();
		inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
		Grid inputWrap2 = new Grid();
		TextBlock todoWHint = new TextBlock
		{
			Text = "输入待办，回车添加",
			FontSize = 13.0 * contentFontScale,
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromArgb(110, 150, 150, 150)),
			Margin = new Thickness(14.0, 3.0, 0.0, 0.0),
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false
		};
		todoWInput.TextChanged += (object a2, TextChangedEventArgs e2) =>
		{
			todoWHint.Opacity = (string.IsNullOrEmpty(todoWInput.Text) ? 1.0 : 0.0);
		};
		inputWrap2.Children.Add(todoWInput);
		inputWrap2.Children.Add(todoWHint);
		Grid.SetColumn(inputWrap2, 0);
		inputRow.Children.Add(inputWrap2);
		todoWToday = new StackPanel();
		todoWHistory = new StackPanel();
		todoWHistBtn = Small("已完成 · 0", ToggleTodoWidgetHist, 84.0);
		if (layout == 0)
		{
			parent.Children.Add(inputRow);
			parent.Children.Add(todoWToday);
			parent.Children.Add(todoWHistBtn);
			parent.Children.Add(todoWHistory);
			todoWHistory.Visibility = Visibility.Collapsed;
		}
		else
		{
			Grid cols = new Grid();
			cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
			cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12.0) });
			cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
			TextBlock todayHeader = new TextBlock
			{
				Text = "今日",
				FontSize = 12.0 * contentFontScale,
				Foreground = Polish.Muted(LightTheme),
				Margin = new Thickness(0.0, 8.0, 0.0, 2.0)
			};
			StackPanel left = new StackPanel();
			left.Children.Add(todayHeader);
			left.Children.Add(todoWToday);
			TextBlock histHeader = new TextBlock
			{
				Text = "已完成",
				FontSize = 12.0 * contentFontScale,
				Foreground = Polish.Muted(LightTheme),
				Margin = new Thickness(0.0, 8.0, 0.0, 2.0)
			};
			StackPanel right = new StackPanel();
			right.Children.Add(histHeader);
			right.Children.Add(todoWHistory);
			Grid.SetColumn(left, 0);
			Grid.SetColumn(right, 2);
			cols.Children.Add(left);
			cols.Children.Add(right);
			parent.Children.Add(inputRow);
			parent.Children.Add(cols);
		}
		UpdateTodoWidget();
	}

	private void ToggleTodoWidgetHist()
	{
		todoWHistOpen = !todoWHistOpen;
		if (todoWHistory != null)
		{
			todoWHistory.Visibility = (todoWHistOpen ? Visibility.Visible : Visibility.Collapsed);
		}
		FitContent();
	}

	private void AddTodoWidget()
	{
		string text = ((todoWInput != null) ? todoWInput.Text : "").Trim();
		if (text.Length == 0)
		{
			if (todoWInput != null)
			{
				todoWInput.Focus();
			}
			return;
		}
		if (text.Length > 200)
		{
			text = text.Substring(0, 200);
		}
		M.Todos.Add(text);
		todoWInput.Text = "";
		UpdateTodoWidget();
		FitContent();
	}

	private void UpdateTodoWidget()
	{
		if (todoWToday == null || todoWHistory == null)
		{
			return;
		}
		todoWRefreshing = true;
		try
		{
			todoWToday.Children.Clear();
			todoWHistory.Children.Clear();
			foreach (TodoItem item in M.Todos.Today())
			{
				todoWToday.Children.Add(TodoRow(item, UpdateTodoWidget));
			}
			foreach (TodoItem item in M.Todos.History())
			{
				todoWHistory.Children.Add(TodoRow(item, UpdateTodoWidget));
			}
			if (todoWToday.Children.Count == 0)
			{
				TextBlock empty = new TextBlock
				{
					Text = "☆ 今天没有待办",
					FontSize = 12.0 * contentFontScale,
					Foreground = Polish.Muted(LightTheme),
					Margin = new Thickness(0.0, 6.0, 0.0, 2.0)
				};
				todoWToday.Children.Add(empty);
			}
			if (todoWCount != null)
			{
				todoWCount.Text = M.Todos.Today().Count.ToString("0");
			}
			if (todoWHistBtn != null)
			{
				todoWHistBtn.Content = "已完成 · " + M.Todos.History().Count.ToString("0");
			}
			UpdateTodos();
		}
		finally
		{
			todoWRefreshing = false;
		}
	}
	private void ToggleTodos()
	{
		if (todoZone == null)
		{
			return;
		}
		todoOpen = !todoOpen;
		todoZone.Visibility = (todoOpen ? Visibility.Visible : Visibility.Collapsed);
		if (todoOpen)
		{
			UpdateTodos();
			todoInput.Focus();
		}
		FitContent();
	}

	private void AddTodo()
	{
		string text = (todoInput?.Text ?? "").Trim();
		if (text.Length == 0)
		{
			todoInput?.Focus();
			return;
		}
		if (text.Length > 200)
		{
			text = text.Substring(0, 200);
		}
		M.Todos.Add(text);
		todoInput.Text = "";
		UpdateTodos();
		FitContent();
	}

	private void UpdateTodos()
	{
		if (todoTodayList == null || todoHistoryList == null)
		{
			return;
		}
		refreshingTodos = true;
		try
		{
			todoTodayList.Children.Clear();
			todoHistoryList.Children.Clear();
			foreach (TodoItem item in M.Todos.Today())
			{
				todoTodayList.Children.Add(TodoRow(item, UpdateTodos));
			}
			foreach (TodoItem item in M.Todos.History())
			{
				todoHistoryList.Children.Add(TodoRow(item, UpdateTodos));
			}
		}
		finally
		{
			refreshingTodos = false;
		}
	}

	private static Button todoActiveDel = null;

	private FrameworkElement TodoRow(TodoItem item, Action refresh)
	{
		bool done = item.Done > 0L;
		Brush accent = new SolidColorBrush(IconPacks.AccentColor(M.C.Prefs.Dock.Accent));
		Brush hitBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0));
		Border box = new Border
		{
			Width = 18.0,
			Height = 18.0,
			CornerRadius = new CornerRadius(4.0),
			BorderThickness = new Thickness(1.0),
			IsHitTestVisible = false,
			VerticalAlignment = VerticalAlignment.Center,
			Background = (done ? accent : hitBrush),
			BorderBrush = (done ? accent : Polish.Muted(LightTheme))
		};
		TextBlock boxText = new TextBlock
		{
			Text = (done ? "\u2713" : ""),
			FontSize = 12.0,
			FontWeight = FontWeights.Bold,
			Foreground = Brushes.White,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false
		};
		box.Child = boxText;
		TextBlock rowText = new TextBlock
		{
			Text = item.Text,
			FontSize = 13.0 * contentFontScale,
			VerticalAlignment = VerticalAlignment.Center,
			TextWrapping = TextWrapping.Wrap,
			Foreground = (done ? Polish.Muted(LightTheme) : Polish.Ink(LightTheme)),
			TextDecorations = (done ? TextDecorations.Strikethrough : null),
			IsHitTestVisible = false
		};
		Button rowDel = Small("\u00D7", () =>
		{
			M.Todos.Remove(item.Id);
			refresh();
			FitContent();
		}, 28.0);
		rowDel.Width = 28.0;
		rowDel.Height = 28.0;
		rowDel.Margin = new Thickness(6.0, 0.0, 2.0, 0.0);
		rowDel.FontSize = 14.0;
		rowDel.FontWeight = FontWeights.SemiBold;
		rowDel.Visibility = Visibility.Collapsed;
		rowDel.IsHitTestVisible = false;
		rowDel.VerticalAlignment = VerticalAlignment.Center;
		rowDel.HorizontalAlignment = HorizontalAlignment.Right;
		Grid left = new Grid
		{
			MinHeight = 28.0,
			Margin = new Thickness(0.0, 2.0, 0.0, 2.0),
			IsHitTestVisible = false
		};
		left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26.0) });
		left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
		Grid.SetColumn(box, 0);
		Grid.SetColumn(rowText, 1);
		left.Children.Add(box);
		left.Children.Add(rowText);
		Grid grid = new Grid
		{
			Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0)),
			Cursor = Cursors.Hand
		};
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
		grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36.0) });
		Grid.SetColumn(left, 0);
		Grid.SetColumn(rowDel, 1);
		grid.Children.Add(left);
		grid.Children.Add(rowDel);
		grid.MouseEnter += (object s, MouseEventArgs e) =>
		{
			if (todoActiveDel != null && todoActiveDel != rowDel)
			{
				todoActiveDel.Visibility = Visibility.Collapsed;
				todoActiveDel.IsHitTestVisible = false;
			}
			todoActiveDel = rowDel;
			rowDel.Visibility = Visibility.Visible;
			rowDel.IsHitTestVisible = true;
		};
		grid.MouseMove += (object s, MouseEventArgs e) =>
		{
			if (todoActiveDel != rowDel)
			{
				if (todoActiveDel != null)
				{
					todoActiveDel.Visibility = Visibility.Collapsed;
					todoActiveDel.IsHitTestVisible = false;
				}
				todoActiveDel = rowDel;
				rowDel.Visibility = Visibility.Visible;
				rowDel.IsHitTestVisible = true;
			}
		};
		grid.MouseLeave += (object s, MouseEventArgs e) =>
		{
			if (todoActiveDel == rowDel)
			{
				rowDel.Visibility = Visibility.Collapsed;
				rowDel.IsHitTestVisible = false;
				todoActiveDel = null;
			}
		};
		grid.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			if (IsInside(e.OriginalSource as DependencyObject, rowDel))
			{
				return;
			}
			done = !done;
			M.Todos.SetDone(item.Id, done);
			System.Windows.Media.Animation.DoubleAnimation fade = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0, new System.Windows.Duration(TimeSpan.FromMilliseconds(180)));
			fade.Completed += (object s2, EventArgs e2) =>
			{
				refresh();
				FitContent();
			};
			grid.BeginAnimation(UIElement.OpacityProperty, fade);
		};
		return grid;
	}

	private static bool IsInside(DependencyObject node, DependencyObject ancestor)
	{
		while (node != null)
		{
			if (node == ancestor)
			{
				return true;
			}
			node = VisualTreeHelper.GetParent(node);
		}
		return false;
	}

	private void NoteEdited()
	{
		if (editingNotes || currentNote == null)
		{
			return;
		}
		bool flag = currentNote.Title != noteTitle.Text;
		currentNote.Title = noteTitle.Text;
		currentNote.Body = noteBody.Text;
		if (flag)
		{
			editingNotes = true;
			try
			{
				notePicker.Items.Refresh();
			}
			finally
			{
				editingNotes = false;
			}
		}
		M.Notes.Changed();
		if (noteStatus != null)
		{
			SetText(noteStatus, M.Notes.Status);
		}
		FitContent();
	}

	public void ReloadNotes()
	{
		if (notePicker != null)
		{
			editingNotes = true;
			notePicker.ItemsSource = null;
			notePicker.ItemsSource = M.Notes.Book.Items;
			notePicker.SelectedItem = M.Notes.Book.Selected;
			editingNotes = false;
			LoadNote();
		}
	}

	private void LoadNote()
	{
		editingNotes = true;
		currentNote = M.Notes.Book.Selected;
		noteTitle.Text = currentNote.Title;
		noteBody.Text = currentNote.Body;
		editingNotes = false;
		FitContent();
	}

	public void UpdateBattery()
	{
		if (building || batteryList == null || M.Battery == null)
		{
			return;
		}
		DeviceBattery engine = M.Battery;
		List<DeviceBatteryInfo> devices = engine.Devices ?? new List<DeviceBatteryInfo>();
		batteryList.Children.Clear();
		batteryRows.Clear();
		if (devices.Count == 0)
		{
			TextBlock empty = new TextBlock
			{
				Text = "未检测到无线设备",
				Foreground = StyleInk("battery"),
				FontSize = 12.0 * contentFontScale,
				Margin = new Thickness(0.0, 0.0, 0.0, 6.0),
				TextWrapping = TextWrapping.Wrap
			};
			batteryList.Children.Add(empty);
		}
		foreach (DeviceBatteryInfo d in devices)
		{
			Grid row = new Grid
			{
				Margin = new Thickness(0.0, 2.0, 0.0, 2.0)
			};
			row.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength(34.0 * contentFontScale)
			});
			row.ColumnDefinitions.Add(new ColumnDefinition());
			row.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = GridLength.Auto
			});
			TextBlock icon = new TextBlock
			{
				Text = BatteryGlyph(d.Kind),
				FontSize = 16.0 * contentFontScale,
				VerticalAlignment = VerticalAlignment.Center,
				Opacity = (d.Asleep ? 0.45 : 1.0)
			};
			row.Children.Add(icon);
			TextBlock name = new TextBlock
			{
				Text = d.Name + (string.IsNullOrWhiteSpace(d.Via) ? "" : ("\n" + d.Via)),
				Foreground = StyleInk("battery"),
				FontSize = 12.0 * contentFontScale,
				VerticalAlignment = VerticalAlignment.Center,
				TextWrapping = TextWrapping.Wrap,
				Margin = new Thickness(0.0, 0.0, 6.0, 0.0),
				Opacity = (d.Asleep ? 0.45 : 1.0),
				ToolTip = d.Key
			};
			Grid.SetColumn(name, 1);
			row.Children.Add(name);
			TextBlock percent = new TextBlock
			{
				Text = d.Percent + "%" + (d.Charging ? " ?" : ""),
				Foreground = ((d.Percent <= 15) ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 107, 107)) : StyleInk("battery")),
				FontSize = 12.0 * contentFontScale,
				FontWeight = FontWeights.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
				Opacity = (d.Asleep ? 0.45 : 1.0)
			};
			Grid.SetColumn(percent, 2);
			row.Children.Add(percent);
			batteryList.Children.Add(row);
			batteryRows.Add(row);
		}
		batteryStatus.Text = engine.Message;
		batteryStatus.ToolTip = engine.Message;
		FitContent();
	}

	private static string BatteryGlyph(string kind)
	{
		return kind switch
		{
			"pc" => "\uD83D\uDCBB",
			"mouse" => "\uD83D\uDDB1",
			"keyboard" => "\u2328\uFE0F",
			"headset" or "headphones" => "\uD83C\uDFA7",
			"gamepad" or "controller" => "\uD83C\uDFAE",
			"phone" => "\uD83D\uDCF1",
			_ => "\uD83D\uDD0B"
		};
	}

	public void Tick()
	{
		if (clock != null)
		{
			ClockTick();
		}
		if (noteStatus != null)
		{
			SetText(noteStatus, M.Notes.Status);
		}
		// 任一组件拖动中：日历/监控卡的周期 UI 重活全部让路（UI 线程零打扰，拖动结束后下一拍自动补）。
		bool dragging = M != null && M.AnyDragActive();
		if (!dragging)
		{
			TickCalendarCard();
		}
		TickMonitorCard(dragging);
	}

	public void UpdateWeather()
	{
		if (weatherTemperature != null)
		{
			WeatherSnapshot snapshot = M.Weather.Snapshot;
			weatherTemperature.Text = ((snapshot == null) ? "—°" : (snapshot.Current.Temperature.ToString("0.#") + "°"));
			TextBlock textBlock = weatherPlace;
			string text;
			if (snapshot != null)
			{
				text = WeatherPresentation.Place(M.C.Prefs.Widgets.City, snapshot.Place);
			}
			else
			{
				text = (string.IsNullOrWhiteSpace(M.C.Prefs.Widgets.City) ? "自动定位天气" : M.C.Prefs.Widgets.City);
			}
			textBlock.Text = text;
			if (weatherIcon != null)
			{
				((ContentControl)weatherIcon).Content = WeatherSymbol((snapshot == null) ? "cloud" : WeatherPresentation.Icon(snapshot.Current.Code, snapshot.Current.Description));
			}
			weatherDetails.Text = ((snapshot == null) ? "" : (WeatherPresentation.Description(snapshot.Current.Code, snapshot.Current.Description) + "  ·  风速 " + snapshot.Current.Wind.ToString("0.#") + " km/h"));
			weatherStatus.Text = M.Weather.Message;
			weatherStatus.ToolTip = M.Weather.Message;
			weatherPlace.ToolTip = weatherPlace.Text;
			FitContent();
		}
	}

	public void UpdateMusic()
	{
		if (building || musicStatus == null || play == null || M.Music == null)
		{
			return;
		}
		MusicEngine music = M.Music;
		string text = music.Title + "\n" + music.Artist + "\n" + music.Album + "\n" + music.Status + "/" + music.Playing + "/" + music.Local + "/" + M.C.Prefs.Widgets.Playlist.Count;
		if (!(musicLayoutSignature == text) || shownArtwork != (music.Artwork ?? music.AppIcon))
		{
			musicLayoutSignature = text;
			musicTitle.Text = music.Title;
			musicTitle.ToolTip = music.Title;
			musicArtist.Text = music.Artist;
			musicArtist.ToolTip = music.Album;
			TextBlock textBlock = musicStatus;
			string text2;
			if (string.IsNullOrWhiteSpace(music.Status))
			{
				if (music.Local)
				{
					text2 = "本地播放 · " + M.C.Prefs.Widgets.Playlist.Count + " 首";
				}
				else if (music.Session == null || !music.Session.Available)
				{
					text2 = ((!string.IsNullOrWhiteSpace(music.Title) && music.Title != "等待系统音乐") ? "窗口标题读取 · 播放中" : "暂无音乐播放");
				}
				else
				{
					string friendlyName = MusicPlatforms.FriendlyName(music.Session?.Source ?? "");
					text2 = friendlyName;
				}
			}
			else
			{
				text2 = music.Status;
			}
			textBlock.Text = text2;
			textBlock.Visibility = ((text2.Length == 0) ? Visibility.Collapsed : Visibility.Visible);
			musicStatus.ToolTip = music.Status;
			if (shownArtwork != (music.Artwork ?? music.AppIcon) || cover.Child == null)
			{
				shownArtwork = music.Artwork ?? music.AppIcon;
				cover.Child = ((shownArtwork == null) ? Polish.Icon("music", Polish.Color("#E8EDFF"), 34.0) : new Image
				{
					Source = shownArtwork,
					Stretch = ((music.Artwork == null) ? Stretch.Uniform : Stretch.UniformToFill)
				});
			}
			if (shownPlaying != music.Playing)
			{
				shownPlaying = music.Playing;
				play.Content = TransportIcon(music.Playing ? "pause" : "play", primary: true);
				ApplyCoverSpin(music.Playing);
			}
			FitContent();
		}
		UpdateMusicProgress();
	}

	private void UpdateMusicProgress()
	{
		if (musicBarTrack == null || musicBarFill == null || M.Music == null)
		{
			return;
		}
		double duration = M.Music.Duration;
		if (duration <= 0.0)
		{
			if (musicBarTrack.Visibility != Visibility.Collapsed)
			{
				musicBarTrack.Visibility = Visibility.Collapsed;
				musicBarFill.Visibility = Visibility.Collapsed;
				if (musicTime != null)
				{
					musicTime.Visibility = Visibility.Collapsed;
				}
				if (musicTimeGrid != null)
				{
					musicTimeGrid.Visibility = Visibility.Collapsed;
				}
				FitContent();
			}
			return;
		}
		if (musicBarTrack.Visibility != Visibility.Visible)
		{
			musicBarTrack.Visibility = Visibility.Visible;
			musicBarFill.Visibility = Visibility.Visible;
			if (musicTime != null)
			{
				musicTime.Visibility = Visibility.Visible;
			}
			if (musicTimeGrid != null)
			{
				musicTimeGrid.Visibility = Visibility.Visible;
			}
			FitContent();
		}
		double position = Math.Max(0.0, Math.Min(M.Music.Position, duration));
		double trackWidth = musicBarTrack.ActualWidth;
		if (trackWidth > 0.0)
		{
			musicBarFill.Width = trackWidth * (position / duration);
		}
		string cur = FormatMusicTime(position);
		string total = FormatMusicTime(duration);
		if (musicTime != null)
		{
			musicTime.Text = cur + " / " + total;
		}
		if (musicTimeCur != null)
		{
			musicTimeCur.Text = cur;
			musicTimeTotal.Text = total;
		}
	}

	private static string FormatMusicTime(double seconds)
	{
		TimeSpan span = TimeSpan.FromSeconds(Math.Max(0.0, seconds));
		if (span.Hours > 0)
		{
			return span.Hours + ":" + span.Minutes.ToString("00") + ":" + span.Seconds.ToString("00");
		}
		return ((int)span.TotalMinutes) + ":" + span.Seconds.ToString("00");
	}

	private void ApplyCoverSpin(bool spinning)
	{
		if (musicCoverSpin == null)
		{
			return;
		}
		if (spinning)
		{
			double from = musicCoverSpin.Angle % 360.0;
			System.Windows.Media.Animation.DoubleAnimation animation = new System.Windows.Media.Animation.DoubleAnimation(from, from + 360.0, new Duration(TimeSpan.FromSeconds(24.0)));
			animation.RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever;
			musicCoverSpin.BeginAnimation(RotateTransform.AngleProperty, animation);
		}
		else
		{
			double angle = musicCoverSpin.Angle;
			musicCoverSpin.BeginAnimation(RotateTransform.AngleProperty, null);
			musicCoverSpin.Angle = angle;
		}
	}

	private void HookMusicSeek(Border track)
	{
		musicSeeking = false;
		track.MouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
		{
			if (M.Music == null || M.Music.Duration <= 0.0 || !M.Music.CanSeek)
			{
				return;
			}
			musicSeeking = true;
			track.CaptureMouse();
			SeekPreview(e.GetPosition(track));
			e.Handled = true;
		};
		track.MouseMove += (object s, MouseEventArgs e) =>
		{
			if (musicSeeking)
			{
				SeekPreview(e.GetPosition(track));
			}
		};
		track.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			if (!musicSeeking)
			{
				return;
			}
			musicSeeking = false;
			track.ReleaseMouseCapture();
			if (M.Music != null && M.Music.Duration > 0.0 && M.Music.CanSeek)
			{
				double ratio = Math.Max(0.0, Math.Min(1.0, e.GetPosition(track).X / Math.Max(1.0, track.ActualWidth)));
				M.Music.Seek(ratio * M.Music.Duration);
			}
			e.Handled = true;
		};
	}

	private void SeekPreview(Point point)
	{
		if (musicBarTrack == null || musicBarFill == null)
		{
			return;
		}
		double ratio = Math.Max(0.0, Math.Min(1.0, point.X / Math.Max(1.0, musicBarTrack.ActualWidth)));
		musicBarFill.Width = musicBarTrack.ActualWidth * ratio;
	}

	private void ResetAdvancedClock()
	{
		posterDay = (posterMonth = (orbitLabel = null));
		hourRotation = (minuteRotation = null);
		orbitArc = null;
		clockStamp = "";
	}

	private TextBlock ClockText(double size, string font = null)
	{
		TextBlock textBlock = new TextBlock
		{
			FontSize = size,
			Foreground = StyleInk("clock"),
			FontWeight = FontWeights.SemiBold
		};
		if (!string.IsNullOrEmpty(font))
		{
			textBlock.FontFamily = new FontFamily(font);
		}
		return textBlock;
	}

	private Border ClockRule(double width = 40.0)
	{
		return new Border
		{
			Width = width,
			Height = 1.0,
			Background = StyleInk("clock"),
			Opacity = 0.45,
			Margin = new Thickness(0.0, 10.0, 0.0, 10.0),
			HorizontalAlignment = HorizontalAlignment.Center
		};
	}

	private void AdvancedClock(StackPanel body, WidgetStyle s)
	{
		string text = (string.IsNullOrEmpty(s.Font) ? null : s.Font);
		if (s.ClockStyle == 5)
		{
			weekday = ClockText(34.0);
			weekday.FontWeight = FontWeights.SemiBold;
			Viewbox weekdayBox5 = new Viewbox
			{
				Child = weekday,
				Stretch = Stretch.Uniform,
				StretchDirection = StretchDirection.DownOnly,
				HorizontalAlignment = HorizontalAlignment.Center,
				MaxHeight = 45.0,
				Margin = new Thickness(0.0, 4.0, 0.0, 4.0)
			};
			clockStyle5Box = weekdayBox5;
			body.Children.Add(weekdayBox5);
			body.Children.Add(ClockRule(34.0));
			TextBlock textBlock = date;
			HorizontalAlignment horizontalAlignment = (clock.HorizontalAlignment = HorizontalAlignment.Center);
			textBlock.HorizontalAlignment = horizontalAlignment;
			date.FontSize = 12.0;
			clock.FontSize = s.ClockSize * 0.68;
			body.Children.Add(date);
			body.Children.Add(clock);
		}
		else if (s.ClockStyle == 6 || s.ClockStyle == 12)
		{
			Grid grid = new Grid();
			clockColGrid = grid;
			grid.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength((s.ClockStyle == 6) ? 125 : 90)
			});
			grid.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength(18.0)
			});
			grid.ColumnDefinitions.Add(new ColumnDefinition());
			StackPanel stackPanel = new StackPanel
			{
				VerticalAlignment = VerticalAlignment.Center
			};
			posterMonth = ClockText(12.0);
			posterMonth.HorizontalAlignment = HorizontalAlignment.Center;
			posterDay = ClockText((s.ClockStyle == 6) ? 84 : 56, (s.ClockStyle == 6) ? "Georgia" : null);
			posterDay.HorizontalAlignment = HorizontalAlignment.Center;
			stackPanel.Children.Add(posterMonth);
			stackPanel.Children.Add(posterDay);
			grid.Children.Add(stackPanel);
			Border border = new Border
			{
				Width = 1.0,
				Background = StyleInk("clock"),
				Opacity = 0.3,
				Margin = new Thickness(0.0, 12.0, 0.0, 12.0)
			};
			Grid.SetColumn(border, 1);
			grid.Children.Add(border);
			Visibility visibility = (border.Visibility = ((!s.ShowDate) ? Visibility.Collapsed : Visibility.Visible));
			stackPanel.Visibility = visibility;
			if (!s.ShowDate)
			{
				grid.ColumnDefinitions[0].Width = new GridLength(0.0);
				grid.ColumnDefinitions[1].Width = new GridLength(0.0);
			}
			StackPanel stackPanel2 = new StackPanel
			{
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(8.0, 0.0, 0.0, 0.0)
			};
			Grid.SetColumn(stackPanel2, 2);
			weekday = ClockText((s.ClockStyle == 6) ? 17 : 13);
			weekday.FontWeight = FontWeights.Medium;
			stackPanel2.Children.Add(weekday);
			clock.FontSize = ((s.ClockStyle == 6) ? (s.ClockSize * 0.83) : (s.ClockSize * 0.7));
			stackPanel2.Children.Add(clock);
			stackPanel2.Children.Add(date);
			body.Children.Add(grid);
		}
		else if (s.ClockStyle == 7)
		{
			Grid grid2 = new Grid();
			clockColGrid = grid2;
			grid2.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = new GridLength(135.0)
			});
			grid2.ColumnDefinitions.Add(new ColumnDefinition());
			StackPanel stackPanel3 = new StackPanel();
			clockHours = ClockText(s.ClockSize * 1.55, text ?? "Segoe UI Light");
			clockMinutes = ClockText(s.ClockSize * 1.55, text ?? "Segoe UI Light");
			TextBlock textBlock2 = clockHours;
			double lineHeight = (clockMinutes.LineHeight = s.ClockSize * 1.5);
			textBlock2.LineHeight = lineHeight;
			stackPanel3.Children.Add(clockHours);
			stackPanel3.Children.Add(clockMinutes);
			clockSeconds = ClockText(s.ClockSize * 0.45, text ?? "Segoe UI Light");
			clockSeconds.HorizontalAlignment = HorizontalAlignment.Center;
			clockSeconds.Opacity = 0.6;
			stackPanel3.Children.Add(clockSeconds);
			grid2.Children.Add(stackPanel3);
			StackPanel stackPanel4 = new StackPanel
			{
				VerticalAlignment = VerticalAlignment.Bottom,
				Margin = new Thickness(16.0, 0.0, 0.0, 12.0)
			};
			Grid.SetColumn(stackPanel4, 1);
			weekday = ClockText(19.0);
			weekday.FontWeight = FontWeights.SemiBold;
			stackPanel4.Children.Add(weekday);
			stackPanel4.Children.Add(ClockRule(30.0));
			date.TextWrapping = TextWrapping.Wrap;
			stackPanel4.Children.Add(date);
			grid2.Children.Add(stackPanel4);
			body.Children.Add(grid2);
		}
		else if (s.ClockStyle == 8 || s.ClockStyle == 9)
		{
			Grid grid3 = new Grid
			{
				Width = 184.0,
				Height = 184.0,
				HorizontalAlignment = HorizontalAlignment.Center,
				Margin = new Thickness(0.0, 4.0, 0.0, 8.0)
			};
			clockTransformGrid = grid3;
			grid3.Children.Add(new Ellipse
			{
				Stroke = StyleInk("clock"),
				StrokeThickness = 1.0,
				Opacity = 0.25,
				Margin = new Thickness(5.0)
			});
			if (s.ClockStyle == 8)
			{
				Canvas canvas = new Canvas
				{
					Width = 184.0,
					Height = 184.0
				};
				for (int i = 0; i < 12; i++)
				{
					double num2 = (double)i * Math.PI / 6.0;
					double num3 = ((i % 3 == 0) ? 74 : 79);
					canvas.Children.Add(new Line
					{
						X1 = 92.0 + Math.Sin(num2) * num3,
						Y1 = 92.0 - Math.Cos(num2) * num3,
						X2 = 92.0 + Math.Sin(num2) * 84.0,
						Y2 = 92.0 - Math.Cos(num2) * 84.0,
						Stroke = StyleInk("clock"),
						StrokeThickness = ((i % 3 != 0) ? 1 : 2),
						Opacity = 0.65
					});
				}
				grid3.Children.Add(canvas);
				hourRotation = new RotateTransform(0.0, 92.0, 92.0);
				minuteRotation = new RotateTransform(0.0, 92.0, 92.0);
				Line element = new Line
				{
					X1 = 92.0,
					Y1 = 100.0,
					X2 = 92.0,
					Y2 = 45.0,
					Stroke = StyleInk("clock"),
					StrokeThickness = 3.0,
					StrokeStartLineCap = PenLineCap.Round,
					StrokeEndLineCap = PenLineCap.Round,
					RenderTransform = hourRotation
				};
				Line element2 = new Line
				{
					X1 = 92.0,
					Y1 = 103.0,
					X2 = 92.0,
					Y2 = 22.0,
					Stroke = StyleInk("clock"),
					StrokeThickness = 1.5,
					StrokeStartLineCap = PenLineCap.Round,
					StrokeEndLineCap = PenLineCap.Round,
					RenderTransform = minuteRotation
				};
				canvas.Children.Add(element);
				canvas.Children.Add(element2);
				grid3.Children.Add(new Ellipse
				{
					Width = 6.0,
					Height = 6.0,
					Fill = StyleInk("clock"),
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center
				});
				body.Children.Add(grid3);
				clock.FontSize = s.ClockSize * 0.62;
				clock.HorizontalAlignment = HorizontalAlignment.Center;
				body.Children.Add(clock);
			}
			else
			{
				orbitArc = new System.Windows.Shapes.Path
				{
					Stroke = StyleInk("clock"),
					StrokeThickness = 3.0,
					StrokeStartLineCap = PenLineCap.Round,
					StrokeEndLineCap = PenLineCap.Round
				};
				grid3.Children.Add(orbitArc);
				StackPanel stackPanel5 = new StackPanel
				{
					VerticalAlignment = VerticalAlignment.Center,
					HorizontalAlignment = HorizontalAlignment.Center,
					Tag = "fontFixed"
				};
				clock.FontSize = s.ClockSize * 1.15;
				clock.HorizontalAlignment = HorizontalAlignment.Center;
				orbitLabel = ClockText(18.0);
				orbitLabel.HorizontalAlignment = HorizontalAlignment.Center;
				stackPanel5.Children.Add(clock);
				stackPanel5.Children.Add(orbitLabel);
				Viewbox orbitBox = new Viewbox
				{
					Child = stackPanel5,
					Width = 150.0,
					Height = 95.0,
					Stretch = Stretch.Uniform,
					StretchDirection = StretchDirection.DownOnly,
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center,
					Tag = "fontFixed"
				};
				grid3.Children.Add(orbitBox);
				body.Children.Add(grid3);
			}
			date.HorizontalAlignment = HorizontalAlignment.Center;
			body.Children.Add(date);
		}
		else if (s.ClockStyle == 10)
		{
			clock.FontFamily = new FontFamily(text ?? "Georgia");
			clock.FontStyle = FontStyles.Italic;
			clock.FontSize = s.ClockSize * 1.15;
			clock.HorizontalAlignment = HorizontalAlignment.Center;
			body.Children.Add(ClockRule(80.0));
			body.Children.Add(clock);
			body.Children.Add(ClockRule(80.0));
			date.FontSize = 12.0;
			date.HorizontalAlignment = HorizontalAlignment.Center;
			body.Children.Add(date);
		}
		else
		{
			clock.FontFamily = new FontFamily(text ?? "Consolas");
			clock.FontSize = s.ClockSize * 1.08;
			body.Children.Add(clock);
			date.FontFamily = new FontFamily("Consolas");
			date.FontSize = 12.0;
			body.Children.Add(date);
		}
	}

	private void AdvancedClockTick(DateTime now, WidgetStyle style)
	{
		if (style.ClockStyle < 5)
		{
			return;
		}
		SetText(weekday, ClockCatalog.Weekday(now, style.ClockStyle));
		SetText(date, ClockCatalog.DateLabel(now, style.ClockStyle));
		SetText(posterDay, now.ToString("dd"));
		SetText(posterMonth, now.ToString("MMM yyyy", CultureInfo.GetCultureInfo("en-US")).ToUpperInvariant());
		string text = now.ToString("yyyyMMddHHmm");
		if (clockStamp == text)
		{
			return;
		}
		clockStamp = text;
		if (hourRotation != null)
		{
			hourRotation.Angle = ClockCatalog.HourAngle(now);
		}
		if (minuteRotation != null)
		{
			minuteRotation.Angle = ClockCatalog.MinuteAngle(now);
		}
		if (orbitArc != null)
		{
			double num = ClockCatalog.DayFraction(now);
			double num2 = num * Math.PI * 2.0;
			PathGeometry pathGeometry = new PathGeometry();
			if (num > 0.0)
			{
				PathFigure pathFigure = new PathFigure
				{
					StartPoint = new Point(92.0, 5.0),
					IsClosed = false
				};
				pathFigure.Segments.Add(new ArcSegment(new Point(92.0 + 87.0 * Math.Sin(num2), 92.0 - 87.0 * Math.Cos(num2)), new Size(87.0, 87.0), 0.0, num > 0.5, SweepDirection.Clockwise, isStroked: true));
				pathGeometry.Figures.Add(pathFigure);
			}
			orbitArc.Data = pathGeometry;
			SetText(orbitLabel, "DAY  " + Math.Floor(num * 100.0) + "%");
		}
	}

	internal void CheckAppearance()
	{
		string[] kinds = WidgetRules.Kinds;
		foreach (string text in kinds)
		{
			// 律动组件是独立无框装饰（无卡片/文字/编辑控件），不适用本组外观检查。
			if (text == "visualizer")
			{
				continue;
			}
			WidgetStyle widgetStyle = M.C.Prefs.Widgets.Style(text);
			widgetStyle.Frameless = true;
			widgetStyle.TextColor = "#33CCFF";
			if (text == "music" && M.Music == null)
			{
				M.Music = new MusicEngine(M.C);
			}
			for (int j = 0; j < ((text == "clock") ? ClockCatalog.Names.Length : ((!(text == "music")) ? 1 : 5)); j++)
			{
				widgetStyle.ClockStyle = (widgetStyle.MusicButtons = j);
				UpdateOptions(text);
				UpdateLayout();
				if (Surface.Visibility != Visibility.Collapsed || moveGrip.Visibility != Visibility.Collapsed)
				{
					throw new Exception("无框组件仍有外框或编辑控件");
				}
				Border border = stack.Children.OfType<Border>().Single();
				if (border.Background != null || border.BorderThickness.Left != 0.0 || border.Padding.Left > 4.0)
				{
					throw new Exception("无框组件仍有卡片底板或过多留白");
				}
				if (ContextMenu == null || ContextMenu.Items.Count == 0)
				{
					throw new Exception("无框组件缺少恢复入口");
				}
				if (!((text switch
				{
					"weather" => weatherPlace, 
					"music" => musicTitle, 
					"clock" => date, 
					"battery" => batteryStatus, 
					_ => noteStatus, 
				}).Foreground is SolidColorBrush { Color: { R: 51 }, Color: { G: 204 } }))
				{
					throw new Exception("文字配色未应用");
				}
				if (text == "clock" && j == 1 && (weekday == null || weekday.Opacity >= 0.5))
				{
					throw new Exception("星期叠字层次错误");
				}
			}
			widgetStyle.Frameless = false;
			UpdateOptions(text);
			if (Surface.Visibility != Visibility.Visible)
			{
				throw new Exception("组件外框无法恢复");
			}
		}
	}
}





