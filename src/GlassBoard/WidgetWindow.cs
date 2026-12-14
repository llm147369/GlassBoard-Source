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

	private readonly Thumb moveGrip;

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
	private bool dragMoved;
	private bool capturedForDrag;
	private int dragFrameNo;
	private Rect dragWa;
	private System.Windows.Media.Effects.Effect dragSavedShadow;
	private bool dragFrameHooked;
	private double prevDragLeft;
	private double prevDragTop;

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

	// —— 日历卡片 ——
	private DateTime calCardMonth = DateTime.MinValue;
	private TextBlock[] calWeekCells;
	private List<Grid> calCardCells;
	private bool calCardStale;

	private DateTime calCardSelected = DateTime.MinValue;

	private TextBlock calCardTitle;

	private Grid calCardGrid;

	private StackPanel calCardList;

	private TextBlock calCardHint;

	private DateTime lastCalCardCheck = DateTime.MinValue;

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

	private ComboBox notePicker;

	private TextBox noteTitle;

	private TextBox noteBody;

	private NoteItem currentNote;

	// 待办区（todo 入口在 Header 右上角“+”；默认收起，展开后显示输入行+今日/历史列表）
	private StackPanel todoZone;

	private TextBox todoInput;

	private StackPanel todoTodayList;

	private StackPanel todoHistoryList;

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

	private bool BareShell => (Kind == "visualizer" || StyleFor(Kind).Frameless || M.C.Prefs.Widgets.KindPos(Kind).BgPreset == 3);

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
				HookDragFrame();
				if (!capturedForDrag)
				{
					capturedForDrag = true;
					try
					{
						Root.CaptureMouse();
					}
					catch
					{
					}
				}
				Store.Trace("WIDGET DRAG move1 kind=" + Kind + " dx=" + Math.Round(dx) + " dy=" + Math.Round(dy));
			}
			else if (++dragFrameNo % 25 == 0)
			{
				Store.Trace("WIDGET DRAG moveN kind=" + Kind + " frame=" + dragFrameNo + " dx=" + Math.Round(dx) + " at=" + Math.Round(Left) + "," + Math.Round(Top));
			}
			// 热路径就这一行位置计算：鼠标屏幕坐标 ? 抓取偏移，仅工作区钳制。
			// 吸附/冲突解算全部留到 MouseUp 落位时一次执行。
			Rect wa = dragWa;
			double prevDragLeft = Left;
			double prevDragTop = Top;
			Left = FeatureRules.Position(current.X - dragOffsetX, wa.Left, wa.Width, Width);
			Top = FeatureRules.Position(current.Y - dragOffsetY, wa.Top, wa.Height, Height);
			if (Math.Abs(prevDragTop - Top) > 60.0 || Math.Abs(prevDragLeft - Left) > 60.0)
			{
				Store.Trace("WIDGET DRAG jump kind=" + Kind + " frame=" + dragFrameNo + " before=" + Math.Round(prevDragLeft) + "," + Math.Round(prevDragTop) + " set=" + Math.Round(Left) + "," + Math.Round(Top) + " size=" + Math.Round(Width) + "x" + Math.Round(Height) + " mouse=" + Math.Round(current.X) + "," + Math.Round(current.Y));
			}
			// 强制整窗重绘：无框透明窗口快速移动时 DWM 会在旧位置留残影（"闪出另一个组件"），
			// 标脏让 WPF 每帧重合成。
			Root.InvalidateVisual();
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
		};
		Root.PreviewMouseLeftButtonUp += (object a, MouseButtonEventArgs e) =>
		{
			Store.Trace("WIDGET DRAG up-event kind=" + Kind + " active=" + dragActive + " moved=" + dragMoved + " at=" + Math.Round(Left) + "," + Math.Round(Top));
			if (!dragActive)
			{
				return;
			}
			FinishDrag();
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
		UnhookDragFrame();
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
		Point p = Mouse.GetPosition(null);
		dragActive = true;
				GlassWindow.GlobalDragPaused = true;
		dragMoved = false;
		capturedForDrag = true;
		dragFrameNo = 0;
		dragDownPoint = p;
			dragWa = DesktopWindowPolicy.WorkArea(this);
		dragOffsetX = p.X - Left;
		dragOffsetY = p.Y - Top;
		try
		{
			Root.CaptureMouse();
		}
		catch
		{
		}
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

	// 渲染帧驱动主循环：每渲染帧恰移动一次，窗口位置与合成帧率严格同步。
	// MouseMove 事件与渲染线程不同步时，事件采样会呈阶梯式落位（一抽一抽），
	// 由渲染帧统一取最新鼠标位置可完全消除；MouseMove 路径保留作兜底。
	private void HookDragFrame()
	{
		if (dragFrameHooked)
		{
			return;
		}
		dragFrameHooked = true;
		CompositionTarget.Rendering += DragFrameTick;
	}

	private void UnhookDragFrame()
	{
		if (!dragFrameHooked)
		{
			return;
		}
		dragFrameHooked = false;
		CompositionTarget.Rendering -= DragFrameTick;
	}

	private void DragFrameTick(object sender, EventArgs e)
	{
		if (!dragActive)
		{
			UnhookDragFrame();
			return;
		}
		if ((Native.GetAsyncKeyState(1) & 0x8000) == 0)
		{
			FinishDrag();
			dragActive = false;
				GlassWindow.GlobalDragPaused = gripDragging || dragActive;
			return;
		}
		if (!dragMoved)
		{
			return;
		}
		Point p = Mouse.GetPosition(null);
		Rect wa = dragWa;
		double prevDragLeft = Left;
		double prevDragTop = Top;
		Left = FeatureRules.Position(p.X - dragOffsetX, wa.Left, wa.Width, Width);
		Top = FeatureRules.Position(p.Y - dragOffsetY, wa.Top, wa.Height, Height);
		if (Math.Abs(prevDragTop - Top) > 60.0 || Math.Abs(prevDragLeft - Left) > 60.0)
		{
			Store.Trace("WIDGET DRAG fjump kind=" + Kind + " before=" + Math.Round(prevDragLeft) + "," + Math.Round(prevDragTop) + " set=" + Math.Round(Left) + "," + Math.Round(Top) + " size=" + Math.Round(Width) + "x" + Math.Round(Height) + " mouse=" + Math.Round(p.X) + "," + Math.Round(p.Y));
		}
		// 整窗标脏重合成：透明窗口快速移动时 DWM 会在旧位置留残影（闪出另一个组件）。
		Root.InvalidateVisual();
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
		if (BareShell)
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
			FontWeight = FontWeights.Light,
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
			weekday = new TextBlock
			{
				FontFamily = new FontFamily("Segoe Script"),
				FontSize = 70.0,
				FontStyle = FontStyles.Italic,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			};
			grid.Children.Add(new Viewbox
			{
				Child = weekday,
				Stretch = Stretch.Uniform,
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0),
				MaxHeight = 112.0
			});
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
				FontWeight = FontWeights.Light
			};
			clockMinutes = new TextBlock
			{
				FontSize = widgetStyle.ClockSize,
				FontFamily = clock.FontFamily,
				FontWeight = FontWeights.Light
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
		});
		moveGrip = new Thumb
		{
			Width = 48.0,
			Height = 5.0,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0.0, 9.0, 0.0, 0.0),
			Cursor = Cursors.SizeAll,
			ToolTip = "拖动组件面板"
		};
		moveGrip.Template = GlassWindow.GripTemplate();
		Root.Children.Add(moveGrip);
		moveGrip.DragStarted += (object s, DragStartedEventArgs e) =>
		{
			if (M.C.Prefs.Widgets.Locked)
			{
				return;
			}
			// 拖动守卫：grip 拖动期间与裸拖同等对待，任何位置/尺寸/重烘焙入口都被跳过。
			// 位置由渲染帧驱动 + MouseMove 兜底接管（DragDelta 增量与帧驱动绝对坐标会打架，弃用）。
			gripDragging = true;
			dragActive = true;
					GlassWindow.GlobalDragPaused = true;
			dragMoved = true;
			capturedForDrag = false;
			dragFrameNo = 0;
			Point p = Mouse.GetPosition(null);
			dragDownPoint = p;
			dragWa = DesktopWindowPolicy.WorkArea(this);
			dragOffsetX = p.X - Left;
			dragOffsetY = p.Y - Top;
			DragShadowOff();
			HookDragFrame();
			Store.Trace("WIDGET GRIP drag start kind=" + Kind + " off=" + Math.Round(dragOffsetX) + "," + Math.Round(dragOffsetY));
		};
		moveGrip.DragDelta += (object s, DragDeltaEventArgs e) =>
		{
			// 位置已由渲染帧驱动 + MouseMove 兜底接管，DragDelta 弃用。
		};
		moveGrip.DragCompleted += (object s, DragCompletedEventArgs e) =>
		{
			gripDragging = false;
			GlassWindow.GlobalDragPaused = dragActive;
			// 与裸拖共用 FinishDrag：落位解算/落盘/重烘/提 Dock 全部幂等，LostMouseCapture 先触发时第二次调用安全早退。
			FinishDrag();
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
				Native.SetWindowPos(hwnd, dockHwnd, 0, 0, 0, 0, 0x0013u);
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
		GlassPercent = (BareShell ? 0.0 : WidgetSizing.PresetGlass(widgets.KindPos(Kind).BgPreset));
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
		}
		else
		{
			Width = Math.Max(Math.Min(240.0, rect.Width - 30.0), Math.Min(widgets.KindPos(Kind).Width ?? WidgetSizing.SuggestedWidth(Kind, Math.Min(450.0, rect.Width * 0.32)), rect.Width - 30.0));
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
	// 律动除外：它的 Z 序由 SinkBelow(Dock) 链管理。
	internal void SinkToBottom()
	{
		if (Kind == "visualizer")
		{
			return;
		}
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
			double num2 = Math.Ceiling(stack.DesiredSize.Height);
			// 日历数据未到：按 4 行日程预留占位高度，禁止先小后大跳变
			if (Kind == "calendar" && !CalendarService.Loaded)
			{
				num2 += 80.0;
			}
			// 日历优先把窗口撑到自然尺寸（工作区上限内），不落盘。
			if (Kind == "calendar")
			{
				double natural = Math.Min(rect.Width - 30.0, Math.Max(num, Math.Ceiling(stack.DesiredSize.Width) + 28.0));
				if (Math.Abs(natural - Width) > 0.5 && !double.IsNaN(natural))
				{
					Width = natural;
					num = Math.Max(100.0, natural - 28.0);
					if (IsVisible)
					{
						Left = FeatureRules.Position(Left, rect.Left, rect.Width, Width);
					}
				}
			}
			minimumWidgetHeight = WidgetSizing.MinimumHeight(num2, rect.Height - 30.0);
			double num3 = num2 * (num / measureW) + 28.0;
			WidgetKindPosition widgetPanelPosition = M.C.Prefs.Widgets.KindPos(Kind);
			// 日历恒按自然高度定窗高：不参与最小高度公式、不被存量 Height 压小。
			double num4 = (Kind == "calendar" ? Math.Min(rect.Height - 30.0, Math.Max(72.0, num3)) : (BareShell ? Math.Min(rect.Height - 30.0, Math.Max(72.0, num3)) : Math.Max(minimumWidgetHeight, Math.Min(rect.Height - 30.0, widgetPanelPosition.Height ?? num3))));
			contentScale.Width = num;
			contentScale.Height = Math.Max(BareShell ? 44 : 100, num4 - 28.0);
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

	// Viewbox 的 RenderTransform 缩放会把文字“栅格化后再放大”导致越放越糊；
	// LayoutTransform 在布局阶段缩放，文字按新尺寸重新布局+重新栅格化，永远清晰。
	private void RescaleContent()
	{
		if (stack == null || contentScale == null || building)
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
		// 用自然尺寸（摘掉 LayoutTransform）算目标比例：带变换测量会让比例
		// 依赖上一次的缩放值，与 FitContent 互喂形成极限环。
		System.Windows.Media.Transform savedLayoutTransform = stack.LayoutTransform;
		stack.LayoutTransform = null;
		try
		{
			stack.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
		}
		finally
		{
			stack.LayoutTransform = savedLayoutTransform;
		}
		double sw = stack.DesiredSize.Width;
		double sh = stack.DesiredSize.Height;
		if (sw <= 0.0 || sh <= 0.0)
		{
			return;
		}
		double s = Math.Min(aw / sw, ah / sh);
		// 日历无框：缩放比下限 1.0——放得下就不许缩，FitContent 负责把窗口撑到自然尺寸。
		if (Kind == "calendar" && BareShell && s < 1.0)
		{
			s = 1.0;
		}
		// 比例未变就不动 LayoutTransform：重复赋值新 ScaleTransform 会触发整树重排，
		// 文字被重新栅格化（ClearType 相位变化）——周期性 SizeChanged 会让文字“隔几秒跳一下”。
		double cur = ((stack.LayoutTransform as System.Windows.Media.ScaleTransform) != null) ? ((System.Windows.Media.ScaleTransform)stack.LayoutTransform).ScaleX : 1.0;
		if (Math.Abs(s - cur) < 0.005)
		{
			return;
		}
		stack.LayoutTransform = (Math.Abs(s - 1.0) < 0.005) ? null : new System.Windows.Media.ScaleTransform(s, s);
	}

	// 轻量玻璃重绘（不重建窗口）：设置页/右键透明度滑杆拖动中实时调用。
	internal void ApplyWidgetGlass()
	{
		SetGlassOpacity(BareShell ? 0.0 : WidgetSizing.PresetGlass(M.C.Prefs.Widgets.KindPos(Kind).BgPreset));
		Surface.BorderBrush = ((GlassPercent == 0.0) ? Brushes.Transparent : Polish.Line(LightTheme));
		ApplyCardAppearance();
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
			todoOpen = false;
			refreshingTodos = false;
			if (Kind == "visualizer")
			{
				BuildVisualizerPanel();
			}
			else
			{
				stack = new StackPanel
				{
					Margin = (BareShell ? new Thickness(2.0) : new Thickness(16.0, Kind == "clock" ? 16 : 25, 16.0, 16.0))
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
				if (!StyleFor(kind).Frameless)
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
				default:
					Notes(stackPanel);
					break;
				}
				PaintCard(border, kind);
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
		Viewbox box = new Viewbox
		{
			Stretch = Stretch.Fill,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			Child = vizCanvas
		};
		contentScale.Children.Add(box);
		viewport = new ScrollViewer
		{
			Content = contentScale,
			VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
		};
		ContentGrid.Children.Add(viewport);
		BuildVizScene();
		StartVizLoop();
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
		MenuItem newItem = new MenuItem
		{
			Header = "背景预设",
			IsEnabled = false
		};
		contextMenu.Items.Add(newItem);
		string[] presetNames = new string[]
		{
			"标准",
			"浓郁",
			"轻透",
			"无框"
		};
		for (int i = 0; i < presetNames.Length; i++)
		{
			int preset = i;
			MenuItem presetItem = new MenuItem
			{
				Header = presetNames[i],
				IsCheckable = true,
				IsChecked = (M.C.Prefs.Widgets.KindPos(Kind).BgPreset == preset)
			};
			presetItem.Click += (object ss, RoutedEventArgs ee) =>
			{
				M.C.Prefs.Widgets.KindPos(Kind).BgPreset = preset;
				M.C.Save();
				ApplyWidgetGlass();
			};
			contextMenu.Items.Add(presetItem);
		}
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
		int num = Array.IndexOf(WidgetRules.Kinds, kind);
		Grid grid = new Grid
		{
			Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
		};
		TextBlock textBlock = new TextBlock
		{
			Text = WidgetRules.Names[num],
			Foreground = new System.Windows.Media.SolidColorBrush(IconPacks.AccentColor(AccentIndex)),
			FontSize = 11.0,
			FontWeight = FontWeights.SemiBold,
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Left,
			Cursor = Cursors.SizeAll,
			ToolTip = "拖动标题移动组件"
		};
		textBlock.MouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
		{
			if (!M.C.Prefs.Widgets.Locked && e.ButtonState == MouseButtonState.Pressed)
			{
				BeginManualDrag();
			}
		};
		grid.Children.Add(textBlock);
		if (kind == "notes")
		{
			// 待办入口：右上角加号（右上角控件组已删除，加号即顶替其位置）。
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
			FontWeight = FontWeights.Light,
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

	// 日历卡片：紧凑月网格（7 列、周一开头）+ 今天的日程（最多 4 条）。
	// 数据走 CalendarService（与灵动岛共用整月缓存），切月直接查该月，
	// 跨天/跨月与 30 分钟兜底由 TickCalendarCard 驱动。
	private void Calendar(StackPanel parent)
	{
		Grid head = new Grid
		{
			Margin = new Thickness(0.0, 0.0, 0.0, 6.0)
		};
		head.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(36.0)
		});
		head.ColumnDefinitions.Add(new ColumnDefinition());
		head.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(36.0)
		});
		Border prev = new Border
		{
			Width = 36.0,
			Height = 36.0,
			CornerRadius = new CornerRadius(10.0),
			Background = System.Windows.Media.Brushes.Transparent,
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center,
			Cursor = Cursors.Hand,
			Child = new TextBlock
			{
				Text = "\u2039",
				FontSize = 17.0,
				Foreground = TextBrush,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			}
		};
		prev.MouseEnter += delegate
		{
			prev.Background = Polish.Card(!LightTheme);
		};
		prev.MouseLeave += delegate
		{
			prev.Background = System.Windows.Media.Brushes.Transparent;
		};
		prev.MouseLeftButtonUp += delegate
		{
			calCardMonth = calCardMonth.AddMonths(-1);
			RefreshCalendarCard();
		};
		head.Children.Add(prev);
		Grid.SetColumn(prev, 0);
		calCardTitle = new TextBlock
		{
			FontSize = 14.0,
			FontWeight = FontWeights.SemiBold,
			Foreground = TextBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			Background = System.Windows.Media.Brushes.Transparent
		};
		calCardTitle.MouseLeftButtonUp += delegate
		{
			// 点月份标题回到今天
			DateTime now = DateTime.Now;
			calCardMonth = new DateTime(now.Year, now.Month, 1);
			calCardSelected = now.Date;
			RefreshCalendarCard();
		};
		head.Children.Add(calCardTitle);
		Grid.SetColumn(calCardTitle, 1);
		Border next = new Border
		{
			Width = 36.0,
			Height = 36.0,
			CornerRadius = new CornerRadius(10.0),
			Background = System.Windows.Media.Brushes.Transparent,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Cursor = Cursors.Hand,
			Child = new TextBlock
			{
				Text = "\u203A",
				FontSize = 17.0,
				Foreground = TextBrush,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			}
		};
		next.MouseEnter += delegate
		{
			next.Background = Polish.Card(!LightTheme);
		};
		next.MouseLeave += delegate
		{
			next.Background = System.Windows.Media.Brushes.Transparent;
		};
		next.MouseLeftButtonUp += delegate
		{
			calCardMonth = calCardMonth.AddMonths(1);
			RefreshCalendarCard();
		};
		head.Children.Add(next);
		Grid.SetColumn(next, 2);
		parent.Children.Add(head);
		// 星期行（周一开头，与网格 offset 口径一致）
		Grid weekRow = new Grid
		{
			Margin = new Thickness(6.0, 0.0, 6.0, 2.0)
		};
		calWeekCells = new TextBlock[7];
		string[] weekNames = new string[]
		{
			"一",
			"二",
			"三",
			"四",
			"五",
			"六",
			"日"
		};
		for (int w = 0; w < 7; w++)
		{
			weekRow.ColumnDefinitions.Add(new ColumnDefinition());
			TextBlock wt = new TextBlock
			{
				Text = weekNames[w],
				FontSize = 10.0,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center,
				Foreground = ((w >= 5) ? MutedBrush : TextBrush)
			};
			weekRow.Children.Add(wt);
			Grid.SetColumn(wt, w);
			calWeekCells[w] = wt;
		}
		parent.Children.Add(weekRow);
		calCardGrid = new Grid
		{
			Margin = new Thickness(6.0, 0.0, 6.0, 6.0)
		};
		parent.Children.Add(calCardGrid);
		calCardList = new StackPanel
		{
			Margin = new Thickness(0.0, 2.0, 0.0, 0.0)
		};
		parent.Children.Add(calCardList);
		calCardHint = new TextBlock
		{
			Text = "未获得日历权限",
			Foreground = MutedBrush,
			FontSize = 10.0,
			Margin = new Thickness(0.0, 4.0, 0.0, 0.0),
			Visibility = Visibility.Collapsed,
			TextWrapping = TextWrapping.Wrap,
			Background = System.Windows.Media.Brushes.Transparent
		};
		calCardHint.MouseLeftButtonUp += delegate
		{
			CalendarService.OpenSystemCalendar();
		};
		parent.Children.Add(calCardHint);
		DateTime now2 = DateTime.Now;
		calCardMonth = new DateTime(now2.Year, now2.Month, 1);
		calCardSelected = now2.Date;
		RefreshCalendarCard();
	}

	private void RefreshCalendarCard()
	{
		if (building || calCardGrid == null)
		{
			return;
		}
		calCardTitle.Text = calCardMonth.ToString("yyyy年M月");
		calCardTitle.FontSize = (BareShell ? 15.0 : 14.0);
		calCardGrid.Children.Clear();
		calCardGrid.ColumnDefinitions.Clear();
		calCardGrid.RowDefinitions.Clear();
		for (int i = 0; i < 7; i++)
		{
			calCardGrid.ColumnDefinitions.Add(new ColumnDefinition());
		}
		for (int j = 0; j < 6; j++)
		{
			calCardGrid.RowDefinitions.Add(new RowDefinition
			{
				Height = new GridLength(40.0)
			});
		}
		DateTime first = calCardMonth;
		int offset = ((int)first.DayOfWeek + 6) % 7; // 周一开头
		DateTime gridStart = first.AddDays(-offset);
		DateTime today = DateTime.Now.Date;
		// 星期行：周末弱化、今天所在列加粗强调
		if (calWeekCells != null)
		{
			int dow = ((int)today.DayOfWeek + 6) % 7;
			for (int w = 0; w < 7; w++)
			{
				bool isDow = (w == dow);
				calWeekCells[w].FontSize = (BareShell ? 11.5 : 10.0);
				calWeekCells[w].FontWeight = (isDow ? FontWeights.Bold : FontWeights.Normal);
				calWeekCells[w].Foreground = (isDow ? new SolidColorBrush(IconPacks.AccentColor(M.C.Prefs.Dock.Accent)) : ((w >= 5) ? MutedBrush : TextBrush));
			}
		}
		calCardCells = new List<Grid>();
		for (int d = 0; d < 42; d++)
		{
			DateTime day = gridStart.AddDays(d);
			bool inMonth = day.Month == calCardMonth.Month && day.Year == calCardMonth.Year;
			bool isToday = day == today;
			bool selected = day == calCardSelected;
			Grid cell = new Grid
			{
				Background = System.Windows.Media.Brushes.Transparent
			};
			SolidColorBrush accentBrush = new SolidColorBrush(IconPacks.AccentColor(M.C.Prefs.Dock.Accent));
			if (isToday)
			{
				// 今天标记：细线圆角正方形圈起。无框=纯描边无背景；有框=描边+强调色背景填充，数字反白。
				Border todayCircle = new Border
				{
					Width = 34.0,
					Height = 34.0,
					CornerRadius = new CornerRadius(6.0),
					BorderThickness = new Thickness(1.0),
					BorderBrush = accentBrush,
					Background = (BareShell ? System.Windows.Media.Brushes.Transparent : accentBrush),
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center
				};
				cell.Children.Add(todayCircle);
			}
			else if (selected)
			{
				Border fill = new Border
				{
					CornerRadius = new CornerRadius(6.0),
					Background = Polish.Card(!LightTheme),
					Margin = new Thickness(1.0)
				};
				cell.Children.Add(fill);
			}
			TextBlock dayText = new TextBlock
			{
				Text = day.Day.ToString(),
				FontSize = (BareShell ? 14.0 : 11.0),
				FontWeight = (isToday ? FontWeights.SemiBold : FontWeights.Normal),
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Top,
				Foreground = (isToday ? (BareShell ? accentBrush : System.Windows.Media.Brushes.White) : ((inMonth ? TextBrush : MutedBrush))),
				Opacity = (isToday || inMonth ? 1.0 : 0.45),
				Margin = new Thickness(0.0, 2.0, 0.0, 0.0),
				Background = System.Windows.Media.Brushes.Transparent
			};
			cell.Children.Add(dayText);
			// 农历小字（节日 > 节气 > 初一显示月名 > 日名）
			string lunarText = CalendarService.LunarText(day);
			if (lunarText != null)
			{
				TextBlock lunar = new TextBlock
				{
					Text = lunarText,
					FontSize = (BareShell ? 10.5 : 9.5),
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Bottom,
					Foreground = (isToday ? (BareShell ? accentBrush : System.Windows.Media.Brushes.White) : MutedBrush),
					Opacity = (isToday || inMonth ? (isToday ? 0.9 : 0.75) : 0.45),
					Margin = new Thickness(0.0, 0.0, 0.0, 3.0),
					Background = System.Windows.Media.Brushes.Transparent
				};
				cell.Children.Add(lunar);
			}
			DateTime captured = day;
			cell.MouseLeftButtonUp += delegate
			{
				calCardSelected = captured;
				RefreshCalendarCard();
			};
			Grid.SetColumn(cell, d % 7);
			Grid.SetRow(cell, d / 7);
			calCardGrid.Children.Add(cell);
			calCardCells.Add(cell);
		}
		// 圆点与日程列表走局部补刷（骨架不依赖数据，切月即时渲染）
		RefreshCalendarData();
	}

	// 局部补刷：只更新网格圆点与今日列表，不整卡重建（数据到达/选中日变化时调用）。
	private void RefreshCalendarData()
	{
		if (building || calCardGrid == null || calCardCells == null)
		{
			return;
		}
		HashSet<DateTime> dots = CalendarService.DaysWithEvents(calCardMonth);
		DateTime first = calCardMonth;
		int offset = ((int)first.DayOfWeek + 6) % 7;
		DateTime gridStart = first.AddDays(-offset);
		for (int d = 0; d < 42 && d < calCardCells.Count; d++)
		{
			DateTime day = gridStart.AddDays(d);
			bool inMonth = day.Month == calCardMonth.Month && day.Year == calCardMonth.Year;
			bool hasDot = dots != null && dots.Contains(day) && inMonth;
			Grid cell = calCardCells[d];
			Ellipse old = cell.Children.OfType<Ellipse>().FirstOrDefault();
			if (hasDot)
			{
				if (old == null)
				{
					Ellipse dot = new Ellipse
					{
						Width = 3.5,
						Height = 3.5,
						Fill = new SolidColorBrush(IconPacks.AccentColor(M.C.Prefs.Dock.Accent)),
						HorizontalAlignment = HorizontalAlignment.Center,
						VerticalAlignment = VerticalAlignment.Bottom,
						Margin = new Thickness(0.0, 0.0, 0.0, 1.0)
					};
					cell.Children.Add(dot);
				}
			}
			else if (old != null)
			{
				cell.Children.Remove(old);
			}
		}
		RebuildCalList();
		FitContent();
	}

	// 今日日程列表（局部重建，只动 calCardList）
	private void RebuildCalList()
	{
		calCardList.Children.Clear();
		calCardHint.Visibility = Visibility.Collapsed;
		if (!CalendarService.Authorized)
		{
			calCardHint.Visibility = Visibility.Visible;
		}
		List<CalendarService.CalEntry> items = CalendarService.ForDay(calCardSelected);
		if (items == null && CalendarService.CacheMonth != DateTime.MinValue)
		{
			// 缓存里已有数据（哪怕不是当前月）：切换模式/重建窗口时首帧用现有缓存渲染，
			// 不显示"正在读取日历…"，跨月查询完成回调会再刷新一次。
			items = new List<CalendarService.CalEntry>();
		}
		if (items == null)
		{
			TextBlock loading = new TextBlock
			{
				Text = "正在读取日历…",
				Foreground = MutedBrush,
				FontSize = 11.0,
				Margin = new Thickness(0.0, 2.0, 0.0, 0.0)
			};
			calCardList.Children.Add(loading);
		}
		else if (items.Count == 0)
		{
			// 空状态不显示任何文字（去掉"今天没有日程/当天没有日程"）。
		}
		else
		{
			int shown = 0;
			foreach (CalendarService.CalEntry e in items)
			{
				if (shown >= 4)
				{
					break;
				}
				Grid row = new Grid
				{
					Margin = new Thickness(0.0, 2.0, 0.0, 2.0)
				};
				row.ColumnDefinitions.Add(new ColumnDefinition
				{
					Width = new GridLength(46.0)
				});
				row.ColumnDefinitions.Add(new ColumnDefinition());
				TextBlock time = new TextBlock
				{
					Text = (e.AllDay ? "全天" : e.Start.ToString("HH:mm")),
					Foreground = MutedBrush,
					FontSize = 11.0,
					VerticalAlignment = VerticalAlignment.Center
				};
				row.Children.Add(time);
				TextBlock subject = new TextBlock
				{
					Text = ((e.Subject ?? "").Length == 0 ? "（无标题）" : e.Subject),
					Foreground = TextBrush,
					FontSize = 12.0,
					VerticalAlignment = VerticalAlignment.Center,
					TextTrimming = TextTrimming.CharacterEllipsis,
					Margin = new Thickness(4.0, 0.0, 0.0, 0.0)
				};
				Grid.SetColumn(subject, 1);
				row.Children.Add(subject);
				CalendarService.CalEntry captured = e;
				row.MouseLeftButtonUp += delegate
				{
					CalendarService.Open(captured);
				};
				calCardList.Children.Add(row);
				shown++;
			}
			if (items.Count > shown)
			{
				TextBlock more = new TextBlock
				{
					Text = "还有 " + (items.Count - shown) + " 条",
					Foreground = MutedBrush,
					FontSize = 10.0,
					Margin = new Thickness(0.0, 2.0, 0.0, 0.0)
				};
				calCardList.Children.Add(more);
			}
		}
		// 跨月数据：查询该月（在飞则完成回调里统一刷新）
		if (CalendarService.CacheMonth != calCardMonth)
		{
			CalendarService.LoadMonthAsync(calCardMonth, delegate
			{
				if (M != null && M.AnyDragActive())
				{
					// 拖动期：月网格重建是 UI 重活，标记待补，拖动结束下一拍 Tick 自动补刷。
					calCardStale = true;
					return;
				}
				if (!building && calCardGrid != null && CalendarService.CacheMonth == calCardMonth)
				{
					RefreshCalendarData();
				}
				else
				{
					// 守卫失败（组件重建/隐藏期）：标记待补，TickCalendarCard 下一拍立即补刷，不依赖 30 秒节流
					calCardStale = true;
				}
			});
		}
	}

	private void TickCalendarCard()
	{
		if (calCardTitle == null || !IsVisible)
		{
			return;
		}
		DateTime now = DateTime.Now;
		// 补偿刷新：数据到达时回调守卫失败（组件重建/隐藏期）→ 下一拍立即补刷，不依赖 30 秒节流
		if (calCardStale && !building && calCardGrid != null && CalendarService.CacheMonth == calCardMonth)
		{
			calCardStale = false;
			RefreshCalendarData();
			return;
		}
		if ((now - lastCalCardCheck).TotalSeconds < 30.0)
		{
			return;
		}
		lastCalCardCheck = now;
		// 跨天：选中日与网格高亮自动跟随
		if (calCardSelected != now.Date)
		{
			calCardSelected = now.Date;
			RefreshCalendarCard();
			return;
		}
		// 跨月自动回当前月 + 30 分钟兜底重查
		DateTime month0 = new DateTime(now.Year, now.Month, 1);
		if (calCardMonth != month0)
		{
			calCardMonth = month0;
			RefreshCalendarCard();
			return;
		}
		CalendarService.EnsureFresh(delegate
		{
			if (M != null && M.AnyDragActive())
			{
				// 拖动期：整卡重建让路，标记待补，拖动结束下一拍 Tick 自动补刷。
				calCardStale = true;
				return;
			}
			if (!building && calCardGrid != null)
			{
				RefreshCalendarCard();
			}
		});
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
		return row;
	}

	private void TickMonitorCard(bool dragging)
	{
		if (monCpuText == null)
		{
			return;
		}
		// 需求上报永远执行（采样表启停由引用计数决定）；UI 刷新在任一组件拖动期间让路。
		MonitorService.SetActive("widget:" + Kind, Kind == "monitor" && IsVisible);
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
		Grid grid = new Grid();
		grid.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(72.0)
		});
		grid.ColumnDefinitions.Add(new ColumnDefinition());
		cover = new Border
		{
			Width = 72.0,
			Height = 72.0,
			CornerRadius = new CornerRadius(16.0),
			Background = Polish.Card(LightTheme),
			Clip = new RectangleGeometry(new Rect(0.0, 0.0, 72.0, 72.0), 16.0, 16.0)
		};
		grid.Children.Add(cover);
		StackPanel stackPanel = new StackPanel
		{
			Margin = new Thickness(14.0, 2.0, 0.0, 0.0),
			VerticalAlignment = VerticalAlignment.Center
		};
		Grid.SetColumn(stackPanel, 1);
		grid.Children.Add(stackPanel);
		musicTitle = new TextBlock
		{
			Foreground = TextBrush,
			FontSize = 17.0,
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
		stackPanel.Children.Add(musicTitle);
		stackPanel.Children.Add(musicArtist);
		parent.Children.Add(grid);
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
		Viewbox box = new Viewbox
		{
			Stretch = Stretch.Fill,
			Child = vizCanvas
		};
		parent.Children.Add(box);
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
			Margin = new Thickness(0.0, 0.0, 0.0, 10.0),
			HorizontalContentAlignment = HorizontalAlignment.Stretch
		};
		FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(typeof(TextBlock));
		frameworkElementFactory.SetBinding(TextBlock.TextProperty, new Binding("DisplayTitle"));
		frameworkElementFactory.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
		frameworkElementFactory.SetValue(TextBlock.ForegroundProperty, StyleInk("notes"));
		frameworkElementFactory.SetValue(TextBlock.FontSizeProperty, 14.0);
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
		todoRow.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = GridLength.Auto
		});
		todoInput = new TextBox
		{
			FontSize = 13.0,
			MinHeight = 36.0,
			Padding = new Thickness(10.0, 6.0, 10.0, 6.0),
			VerticalContentAlignment = VerticalAlignment.Center,
			ToolTip = "输入待办，回车添加"
		};
		Grid.SetColumn(todoInput, 0);
		todoRow.Children.Add(todoInput);
		todoInput.KeyDown += (object s, KeyEventArgs e) =>
		{
			if (e.Key == Key.Enter)
			{
				AddTodo();
			}
		};
		Button todoOk = Small("添加", () =>
		{
			AddTodo();
		}, 51.0);
		Grid.SetColumn(todoOk, 1);
		todoRow.Children.Add(todoOk);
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
				todoTodayList.Children.Add(TodoRow(item));
			}
			foreach (TodoItem item in M.Todos.History())
			{
				todoHistoryList.Children.Add(TodoRow(item));
			}
		}
		finally
		{
			refreshingTodos = false;
		}
	}

	private FrameworkElement TodoRow(TodoItem item)
	{
		CheckBox check = new CheckBox
		{
			Content = item.Text,
			IsChecked = (item.Done > 0),
			Margin = new Thickness(0.0, 2.0, 0.0, 2.0),
			FontSize = 13.0
		};
		check.Click += (object s, RoutedEventArgs e) =>
		{
			if (refreshingTodos || check.IsChecked == null)
			{
				return;
			}
			bool done = (check.IsChecked == true);
			M.Todos.SetDone(item.Id, done);
			UpdateTodos();
			FitContent();
		};
		return check;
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
		if (devices.Count == 0)
		{
			TextBlock empty = new TextBlock
			{
				Text = "未检测到无线设备",
				Foreground = StyleInk("battery"),
				FontSize = 12.0,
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
				Width = new GridLength(34.0)
			});
			row.ColumnDefinitions.Add(new ColumnDefinition());
			row.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = GridLength.Auto
			});
			TextBlock icon = new TextBlock
			{
				Text = BatteryGlyph(d.Kind),
				FontSize = 16.0,
				VerticalAlignment = VerticalAlignment.Center,
				Opacity = (d.Asleep ? 0.45 : 1.0)
			};
			row.Children.Add(icon);
			TextBlock name = new TextBlock
			{
				Text = d.Name + (string.IsNullOrWhiteSpace(d.Via) ? "" : ("\n" + d.Via)),
				Foreground = StyleInk("battery"),
				FontSize = 12.0,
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
				FontSize = 12.0,
				FontWeight = FontWeights.SemiBold,
				VerticalAlignment = VerticalAlignment.Center,
				Opacity = (d.Asleep ? 0.45 : 1.0)
			};
			Grid.SetColumn(percent, 2);
			row.Children.Add(percent);
			batteryList.Children.Add(row);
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
					text2 = ((friendlyName.Length == 0) ? "系统媒体会话" : (friendlyName + " · 媒体会话"));
				}
			}
			else
			{
				text2 = music.Status;
			}
			textBlock.Text = text2;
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
			}
			FitContent();
		}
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
			FontWeight = FontWeights.Light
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
			body.Children.Add(new Viewbox
			{
				Child = weekday,
				Stretch = Stretch.Uniform,
				MaxHeight = 45.0,
				Margin = new Thickness(0.0, 4.0, 0.0, 4.0)
			});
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
					HorizontalAlignment = HorizontalAlignment.Center
				};
				clock.FontSize = s.ClockSize * 0.65;
				clock.HorizontalAlignment = HorizontalAlignment.Center;
				orbitLabel = ClockText(10.0);
				orbitLabel.HorizontalAlignment = HorizontalAlignment.Center;
				stackPanel5.Children.Add(clock);
				stackPanel5.Children.Add(orbitLabel);
				grid3.Children.Add(new Viewbox
				{
					Child = stackPanel5,
					Width = 150.0,
					Height = 95.0,
					Stretch = Stretch.Uniform,
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center
				});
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
