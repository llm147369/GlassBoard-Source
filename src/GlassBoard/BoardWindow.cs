using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace GlassBoard;

public class BoardWindow : GlassWindow
{
	public bool ModalBusy;

	private Controller C;

	private TextBox Search;
	private Popup searchPopup;
	private ListBox searchList;
	private CancellationTokenSource searchCts;
	private int searchSerial;
	private List<SystemSearchResult> searchItems = new List<SystemSearchResult>();

	private UniformGrid Tiles;

	// 滚动模式：磁贴宿主滚动视图
	private ScrollViewer tileScroller;

	private TextBlock Status;

	private TextBlock Empty;

	private Grid layout;

	private int columns = 7;

	// 分页模式：page 当前页（0 起），capacity 每页容量 = 列数 × 可容纳行数
	private int page;
	private int capacity = 35;
	private TextBlock Pager;

	// 上次滚轮切页时刻（UTC），滚轮切页防抖：触控板/高分辨率滚轮一次手势会连发多个小 Delta 事件
	private DateTime lastPageWheelUtc = DateTime.MinValue;

	// 面板最近一次 Open 的时间戳（UTC）：桌面自动导入错峰——开启动画期间不执行导入刷新，避免抢 UI 线程抽帧
	public DateTime OpenStamp { get; private set; } = DateTime.MinValue;

	private Point dragStart;


	private Entry dragEntry;

	// 搜索栏宿主边框：设置里「隐藏大面板搜索栏」开关控制其可见性
	private FrameworkElement searchHost;

	private bool editing;

	private readonly HashSet<string> selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private WrapPanel bulkBar;

	private RowDefinition bulkRow;

	// 媒体悬浮预览：图片显示大图，视频静音播放（任务栏缩略图风格）
	private Popup mediaPreviewPopup;
	private DispatcherTimer mediaPreviewTimer;
	private Entry mediaPreviewEntry;
	private FrameworkElement mediaPreviewAnchor;
	private MediaElement mediaPreviewPlayer;

	// 图标拖动排序：插入位置指示条（渲染于 Tiles 之上的竖线）
	private Border insertMarker;
	private int insertIndex = -1;
	// 拖动实时预览：其他图标滑开让位，被拖图标半透明占位
	private bool livePreview;
	private int liveIndex = -1;

	private TextBlock selectionCount;

	private Button selectAll;

	private Button clearSelection;

	private Button deleteSelected;

	private Button editSelection;

	private ContextMenu iconMenu;

	private Thumb moveGrip;

	private Thumb resizeGrip;

	private int visibilitySerial;
	private DispatcherTimer trimTimer;

	private readonly DispatcherTimer idleRelease = new DispatcherTimer
	{
		Interval = TimeSpan.FromSeconds(2.0)
	};

	private bool preparingView;

	private string pendingStatus;

	private Border dragPreview;

	private Image dragPreviewIcon;

	private TextBlock dragPreviewText;

	private bool activeDrag;

	private readonly DispatcherTimer sizeRefresh = new DispatcherTimer(DispatcherPriority.Background)
	{
		Interval = TimeSpan.FromMilliseconds(100.0)
	};

	private bool resizingPanel;

	private bool refreshingSize;

	private bool iconsDirty = true;

	// 软件分组：currentGroup 为当前查看的分类（"全部"/"未分组"/自定义分组）
	internal WrapPanel groupChips;
	private List<string> lastGroups = new List<string>();
	private ComboBox moveGroup;
	private string currentGroup = "全部";
	private bool syncingGroups;
	private Border groupMore;
	private Border groupDragTarget;

	internal string CurrentGroup
	{
		get
		{
			return currentGroup;
		}
	}

	internal bool HasView => layout != null;

	public void ClearSearch()
	{
		if (Search != null)
		{
			Search.Clear();
		}
	}

	public BoardWindow(Controller c)
		: base(42.0)
	{
		C = c;
		Title = "GlassBoard-Source 应用启动台";
		AllowDrop = true;
		// 点击搜索框以外的区域时收起键盘焦点，输入光标不再一直闪烁
		Root.PreviewMouseDown += delegate
		{
			if (Search != null && Search.IsKeyboardFocusWithin && !Search.IsMouseOver)
			{
				Keyboard.ClearFocus();
			}
		};
		// 媒体预览打开期间：光标离开磁贴与预览的合并区域才收起，避免悬浮抖动反复开关
		MouseMove += delegate
		{
			if (mediaPreviewPopup != null && mediaPreviewPopup.IsOpen && !IsCursorOverMediaPreview())
			{
				CancelMediaPreview();
			}
		};
		InitDragExperience();
		IsVisibleChanged += (object s, DependencyPropertyChangedEventArgs e) =>
		{
			if (IsVisible)
			{
				idleRelease.Stop();
			}
			else if (layout != null)
			{
				idleRelease.Start();
			}
		};
		idleRelease.Tick += (object s, EventArgs e) =>
		{
			if (IsVisible)
			{
				idleRelease.Stop();
			}
			else if (ReleaseHiddenView())
			{
				idleRelease.Stop();
			}
		};
		Closed += (object s, EventArgs e) =>
		{
			idleRelease.Stop();
			sizeRefresh.Stop();
		};
		PreviewKeyDown += (object s, KeyEventArgs e) =>
		{
			if (Search != null)
			{
				if (e.Key == Key.Escape)
				{
					CollapseSmooth();
					e.Handled = true;
				}
				else if (!Search.IsKeyboardFocusWithin && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && (e.Key == Key.Z || e.Key == Key.Y))
				{
					if (e.Key == Key.Y || (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
					{
						C.RedoBoard();
					}
					else
					{
						C.UndoBoard();
					}
					e.Handled = true;
				}
				else if (editing && !Search.IsKeyboardFocusWithin && e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
				{
					SelectFiltered();
					e.Handled = true;
				}
				else if (editing && !Search.IsKeyboardFocusWithin && e.Key == Key.Delete)
				{
					C.RemoveMany(selected.ToArray());
					e.Handled = true;
				}
				else if (e.Key == Key.Next)
				{
					ChangePage(1);
					e.Handled = true;
				}
				else if (e.Key == Key.Prior)
				{
					ChangePage(-1);
					e.Handled = true;
				}
				else if (e.Key == Key.Return && Search.IsKeyboardFocusWithin && !editing)
				{
					if (searchItems.Count > 0)
					{
						OpenSearchResult(searchItems[0]);
						e.Handled = true;
					}
				}
			}
		};
		PreviewMouseWheel += (object s, MouseWheelEventArgs e) =>
		{
			// 分页模式：滚轮上/下切页（拖动进行中不切，防止拖拽落点页错乱）
			if (activeDrag || ModalBusy || Tiles == null)
			{
				return;
			}
			if (e.Delta == 0 || LayoutRules.Pages(Filtered().Count, capacity) <= 1)
			{
				return;
			}
			// 触控板/高分辨率滚轮一次手势会连发多个事件，200ms 防抖避免一次手势翻多页
			if ((DateTime.UtcNow - lastPageWheelUtc).TotalMilliseconds < 200.0)
			{
				e.Handled = true;
				return;
			}
			lastPageWheelUtc = DateTime.UtcNow;
			if (e.Delta > 0)
			{
				ChangePage(-1);
			}
			else
			{
				ChangePage(1);
			}
			e.Handled = true;
		};
		Drop += ExternalDrop;
		// 点击外部收起改为鼠标钩子驱动（不再依赖失焦）：Win+D 无鼠标点击，永不误收；
		// 收起前提沿用原失焦逻辑的判定（非弹窗/非拖拽/无打开菜单）。
		PanelDismissGuard.Track(this, () =>
		{
			if (C.Prefs.BoardDismissOnDeactivate && IsVisible && !ModalBusy && !activeDrag && !IsContextMenuOpen() && !ShellContextMenu.Active)
			{
				CollapseSmooth();
			}
		});
		moveGrip = new Thumb
		{
			Width = 60.0,
			Height = 8.0,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0.0, 8.0, 0.0, 0.0),
			Cursor = Cursors.SizeAll,
			ToolTip = "拖动面板位置"
		};
		Root.Children.Add(moveGrip);
		resizeGrip = new Thumb
		{
			Width = 20.0,
			Height = 20.0,
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Bottom,
			Margin = new Thickness(0.0, 0.0, 5.0, 5.0),
			Cursor = Cursors.SizeNWSE,
			ToolTip = "拖动调整面板大小"
		};
		Root.Children.Add(resizeGrip);
		moveGrip.Template = GlassWindow.GripTemplate();
		resizeGrip.Template = GlassWindow.GripTemplate(corner: true);
		Closing += (object s, CancelEventArgs e) =>
		{
			if (!C.ShuttingDown)
			{
				e.Cancel = true;
				CollapseSmooth();
			}
		};
		moveGrip.DragStarted += (object s, DragStartedEventArgs e) =>
		{
			ModalBusy = true;
		};
		moveGrip.DragDelta += (object s, DragDeltaEventArgs e) =>
		{
			if (!C.Prefs.Placement.PanelLocked)
			{
				Rect workArea = SystemParameters.WorkArea;
				Left = FeatureRules.Position(Left + e.HorizontalChange, workArea.Left, workArea.Width, Width);
				Top = FeatureRules.Position(Top + e.VerticalChange, workArea.Top, workArea.Height, Height);
			}
		};
		InitResizeRefresh();
		resizeGrip.DragStarted += (object s, DragStartedEventArgs e) =>
		{
			ModalBusy = true;
			resizingPanel = true;
			sizeRefresh.Stop();
		};
		resizeGrip.DragDelta += (object s, DragDeltaEventArgs e) =>
		{
			if (!C.Prefs.Placement.PanelLocked)
			{
				Rect workArea = SystemParameters.WorkArea;
				Width = Math.Max(Math.Min(860.0, workArea.Width - 32.0), Math.Min(workArea.Width - 32.0, Width + e.HorizontalChange));
				Height = Math.Max(Math.Min(560.0, workArea.Height - 32.0), Math.Min(workArea.Height - 32.0, Height + e.VerticalChange));
				Left = FeatureRules.Position(Left, workArea.Left, workArea.Width, Width);
				Top = FeatureRules.Position(Top, workArea.Top, workArea.Height, Height);
			}
		};
		moveGrip.DragCompleted += (object s, DragCompletedEventArgs e) =>
		{
			try
			{
				SavePlacement();
				Backdrop(C.Prefs.Light);
			}
			finally
			{
				ModalBusy = false;
			}
		};
		resizeGrip.DragCompleted += (object s, DragCompletedEventArgs e) =>
		{
			try
			{
				resizingPanel = false;
				SavePlacement();
				QueueSizeRefresh();
				Backdrop(C.Prefs.Light);
			}
			finally
			{
				ModalBusy = false;
			}
		};
	}

	private void SavePlacement()
	{
		PlacementOptions placement = C.Prefs.Placement;
		placement.PanelLeft = Left;
		placement.PanelTop = Top;
		placement.PanelWidth = Width;
		placement.PanelHeight = Height;
		C.Save();
	}

	private void BuildForSize()
	{
		string text = ((C.Prefs.BoardHideSearch || Search == null) ? "" : Search.Text);
		// 分组栏被隐藏时回到「全部」视图，避免分组过滤后图标"消失"的困惑
		if (C.Prefs.BoardHideGroups)
		{
			currentGroup = "全部";
		}
		columns = BoardIconRules.Columns(Width - 104.0, C.Prefs.BoardIconSize, C.Prefs.BoardIconGap);
		int rows = BoardIconRules.Rows(Height - PageChrome(), C.Prefs.BoardIconSize, C.Prefs.BoardIconGap);
		capacity = columns * rows;
		Build();
		Search.Text = text;
	}

	// 非磁贴区的垂直占用：外边距 42 + 搜索行 55 + 状态行 32 + 分组栏（可见时约 34）+ 批量操作栏（编辑时约 44）
	private double PageChrome()
	{
		double chrome = 42.0 + 55.0 + 32.0;
		if (!C.Prefs.BoardHideGroups)
		{
			chrome += 34.0;
		}
		if (editing)
		{
			chrome += 44.0;
		}
		return chrome;
	}

	public void RefreshIcons()
	{
		iconsDirty = true;
		QueueSizeRefresh();
	}

	private void IconSettings()
	{
		ContextMenu menu = MenuTheme.Create(C.Prefs.Light, C.Prefs.Dock.Accent, C.Prefs.BoardMaterial.Tint, (int)(C.Prefs.OpacityPercent ?? 72.0));
		iconMenu = menu;
		menu.Closed += (object s, RoutedEventArgs e) =>
		{
			if (iconMenu == menu)
			{
				iconMenu = null;
			}
		};
		Action<string, double, double, double, Action<double>> action = (string name, double min, double max, double value, Action<double> change) =>
		{
			StackPanel stackPanel = new StackPanel
			{
				Width = 230.0
			};
			TextBlock label = new TextBlock
			{
				Text = name + "：" + Math.Round(value) + " px",
				Foreground = TextBrush,
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
			};
			stackPanel.Children.Add(label);
			Slider slider = new Slider
			{
				Minimum = min,
				Maximum = max,
				Value = value,
				TickFrequency = 1.0,
				IsSnapToTickEnabled = true,
				Style = (Resources[typeof(Slider)] as Style)
			};
			stackPanel.Children.Add(slider);
			slider.ValueChanged += (object s, RoutedPropertyChangedEventArgs<double> e) =>
			{
				label.Text = name + "：" + Math.Round(slider.Value) + " px";
				change(slider.Value);
				RefreshIcons();
				C.Save();
			};
			menu.Items.Add(new MenuItem
			{
				Header = stackPanel,
				StaysOpenOnClick = true
			});
		};
		action("图标大小", 28.0, 80.0, C.Prefs.BoardIconSize, (double v) =>
		{
			C.Prefs.BoardIconSize = v;
		});
		action("图标间距", 0.0, 20.0, C.Prefs.BoardIconGap, (double v) =>
		{
			C.Prefs.BoardIconGap = v;
		});
		MenuItem menuItem = new MenuItem
		{
			Header = "恢复默认"
		};
		menuItem.Click += (object s, RoutedEventArgs e) =>
		{
			C.Prefs.BoardIconSize = 48.0;
			C.Prefs.BoardIconGap = 5.0;
			RefreshIcons();
			C.Save();
		};
		menu.Items.Add(menuItem);
		menu.PlacementTarget = this;
		menu.IsOpen = true;
	}

	public void CollapseSmooth()
	{
		if (!IsVisible)
		{
			return;
		}
		int serial = ++visibilitySerial;
		ScheduleTrim();
		if (!MotionEnabled)
		{
			Hide();
			return;
		}
		DoubleAnimation fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(110.0))
		{
			EasingFunction = new CubicEase
			{
				EasingMode = EasingMode.EaseIn
			}
		};
		fade.Completed += (object s, EventArgs e) =>
		{
			if (serial == visibilitySerial)
			{
				Hide();
			}
		};
		BeginAnimation(UIElement.OpacityProperty, fade);
	}

	// 折叠后延迟 3 秒再整理内存：避免刚收起又打开时 GC/TrimWorkingSet 卡住首帧
	private void ScheduleTrim()
	{
		if (trimTimer == null)
		{
			trimTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromSeconds(3.0)
			};
			trimTimer.Tick += (object s, EventArgs e) =>
			{
				trimTimer.Stop();
				try
				{
					GC.Collect(2, GCCollectionMode.Optimized, false);
					Native.TrimWorkingSet();
				}
				catch (Exception ex)
				{
					Store.Log(ex);
				}
			};
		}
		trimTimer.Stop();
		trimTimer.Start();
	}

	internal bool ReleaseHiddenView()
	{
		if (IsVisible || preparingView || ModalBusy || activeDrag || IsMouseCaptureWithin)
		{
			return false;
		}
		sizeRefresh.Stop();
		if (iconMenu != null)
		{
			iconMenu.IsOpen = false;
		}
		iconMenu = null;
		EndDragPreview();
		ContentGrid.Children.Clear();
		// 不释放 backdrop：保留旧底图垫底。若清掉，隔 2 秒再打开时 LiveBlur 第一帧
		// 需要重新捕获（隐藏期间跳帧），打开后几百毫秒内玻璃只有纯色 Fill = 用户看到的"灰底"。
		Search = null;
		Tiles = null;
		tileScroller = null;
		Status = (Empty = null);
		layout = null;
		bulkBar = null;
		bulkRow = null;
		selectionCount = null;
		selectAll = (clearSelection = (deleteSelected = (editSelection = null)));
		dragEntry = null;
		return true;
	}

	private bool IsContextMenuOpen()
	{
		if (iconMenu == null || !iconMenu.IsOpen)
		{
			if (Tiles != null)
			{
				return Tiles.Children.OfType<FrameworkElement>().Any((FrameworkElement x) => x.ContextMenu != null && x.ContextMenu.IsOpen);
			}
			return false;
		}
		return true;
	}

	// 大面板展开时不显示捕获的壁纸背景（纯玻璃）。基类会在壁纸变化/拖拽结束时
	// 自动重捕底图——全部屏蔽，面板始终保持干净。
	// 例外：Apple 玻璃（LiveBlur）需要实时背景模糊底图，此时转发给基类执行捕获；
	// 其他材质保持纯玻璃（无底图）。否则大面板选 Apple 玻璃也只有纯色透明、无模糊。
	// 大面板玻璃背景不掺强调色（统一模式下与 Dock / 组件背景一致）；
	// 强调色只作用于大面板内的界面元素（选中态 / 搜索焦点 / 指示等）
	protected override int AccentForFill => -1;

	public override void Backdrop(bool light)
	{
		if (C.Prefs.BoardMaterial.LiveBlur)
		{
			base.Backdrop(light);
		}
	}

	public override void RecaptureBackdrop(bool light)
	{
		if (C.Prefs.BoardMaterial.LiveBlur)
		{
			base.RecaptureBackdrop(light);
		}
	}

	protected override void AnimateOpen()
	{
		// 大面板窗口保持完全静止：不位移、不缩放、不淡入。
		// 入场动效全部交给图标（Render 的对角遮罩揭示），避免窗口动画与内容动画叠加造成"闪"与抽帧。
		BeginAnimation(UIElement.OpacityProperty, null);
		Root.RenderTransform = Transform.Identity;
		Opacity = 1.0;
	}

	public void Open()
	{
		OpenStamp = DateTime.UtcNow;
		idleRelease.Stop();
		if (trimTimer != null)
		{
			trimTimer.Stop();
		}
		preparingView = true;
		Stopwatch openTimer = Stopwatch.StartNew();
		long buildMs = 0L;
		long backdropMs = 0L;
		try
		{
			visibilitySerial++;
			Rect workArea = SystemParameters.WorkArea;
			double num = ((C.Prefs.PanelSize == 0) ? 980 : 1280);
			double num2 = ((C.Prefs.PanelSize == 0) ? 620 : 730);
			if (C.Prefs.PanelSize == 2)
			{
				num = workArea.Width - 32.0;
				num2 = workArea.Height - C.Dock.Height - 40.0;
			}
			PlacementOptions placement = C.Prefs.Placement;
			Width = Math.Min(placement.PanelWidth ?? num, workArea.Width - 32.0);
			Height = Math.Min(placement.PanelHeight ?? num2, workArea.Height - 32.0);
			Height = Math.Max(Math.Min(400.0, workArea.Height - 130.0), Height);
			Width = Math.Max(Math.Min(860.0, workArea.Width - 32.0), Width);
			Height = Math.Max(Math.Min(560.0, workArea.Height - 32.0), Height);
			Left = FeatureRules.Position(placement.PanelLeft ?? (workArea.Left + (workArea.Width - Width) / 2.0), workArea.Left, workArea.Width, Width);
			Top = FeatureRules.Position(placement.PanelTop ?? (workArea.Top + (workArea.Height - C.Dock.Height - Height) / 2.0), workArea.Top, workArea.Height, Height);
			Thumb thumb = moveGrip;
			Visibility visibility = (resizeGrip.Visibility = (placement.PanelLocked ? Visibility.Collapsed : Visibility.Visible));
			thumb.Visibility = visibility;
			editing = false;
			selected.Clear();
			LightTheme = C.Prefs.Light;
			MotionEnabled = C.Prefs.Dock.MotionEnabled;
			MotionLevel = C.Prefs.Dock.MotionLevel;
			ConfigureGlass(C.Prefs.Dock, C.Prefs.BoardMaterial);
			SetSurfaceRadius(C.Prefs.Dock.Radius);
			GlassPercent = C.Prefs.OpacityPercent ?? 72.0;
			// 玻璃表面在 Open() 之外从不主动重建：每次打开时按当前透明度/材质重绘，
			// 否则统一模式下改过的透明度要等到别处触发 SetGlassOpacity 才生效（迟一拍）
			SetGlassOpacity(GlassPercent);
			Polish.Apply(this, LightTheme);
			BuildForSize();
			buildMs = openTimer.ElapsedMilliseconds;
			Backdrop(C.Prefs.Light);
			backdropMs = openTimer.ElapsedMilliseconds - buildMs;
			Show();
			AnimateOpen();
			Keyboard.ClearFocus();
			// 激活窗口放到开启动画之后（下一空闲帧）：SetForegroundWindow 的 shell 往返
			// 在部分系统上会阻塞几十毫秒，原本夹在 Show 与动画之间正是"动画开头停一帧"的来源。
			Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
			{
				try
				{
					Activate();
					Native.SetForegroundWindow(new WindowInteropHelper(this).Handle);
				}
				catch
				{
				}
			}));
			// 打开耗时诊断：build 为 UI 树重建（含磁贴），backdrop 为背景捕获（缓存命中近 0）
			Store.Trace("BOARD open total=" + openTimer.ElapsedMilliseconds + "ms build=" + buildMs + "ms backdrop=" + backdropMs + "ms");
		}
		finally
		{
			preparingView = false;
		}
	}

	private void Build()
	{
		ContentGrid.Children.Clear();
		layout = new Grid
		{
			Margin = new Thickness(38.0, 22.0, 38.0, 20.0)
		};
		layout.RowDefinitions.Add(new RowDefinition
		{
			Height = new GridLength(55.0)
		});
		layout.RowDefinitions.Add(new RowDefinition
		{
			Height = GridLength.Auto
		});
		bulkRow = new RowDefinition
		{
			Height = new GridLength(0.0)
		};
		layout.RowDefinitions.Add(bulkRow);
		layout.RowDefinitions.Add(new RowDefinition
		{
			Height = new GridLength(1.0, GridUnitType.Star)
		});
		layout.RowDefinitions.Add(new RowDefinition
		{
			Height = new GridLength(32.0)
		});
		ContentGrid.Children.Add(layout);
		Grid grid = new Grid();
		grid.ColumnDefinitions.Add(new ColumnDefinition());
		grid.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(116.0)
		});
		grid.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(80.0)
		});
		grid.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(40.0)
		});
		grid.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(40.0)
		});
		grid.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(44.0)
		});
		layout.Children.Add(grid);
		Border border = new Border
		{
			CornerRadius = new CornerRadius(16.0),
			BorderThickness = new Thickness(1.0),
			BorderBrush = new SolidColorBrush(Color.FromArgb(90, byte.MaxValue, byte.MaxValue, byte.MaxValue)),
			Background = new SolidColorBrush(Color.FromArgb(25, byte.MaxValue, byte.MaxValue, byte.MaxValue)),
			HorizontalAlignment = HorizontalAlignment.Stretch,
			ClipToBounds = true,
			Height = 36.0,
			Margin = new Thickness(8.0, 4.0, 8.0, 4.0)
		};
		Grid grid2 = (Grid)(border.Child = new Grid());
		// 放大镜与提示文字放在同一个水平 StackPanel 里，紧贴输入框左侧：
		// 图标在前、文字在后，两者高度一致，彻底避免对齐歧义。
		StackPanel searchHint = new StackPanel
		{
			Orientation = System.Windows.Controls.Orientation.Horizontal,
			HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(15.0, 0.0, 0.0, 0.0),
			IsHitTestVisible = false
		};
		Viewbox magnifierBox = new Viewbox
		{
			Width = 14.0,
			Height = 14.0,
			Stretch = Stretch.Uniform,
			VerticalAlignment = VerticalAlignment.Center
		};
		magnifierBox.Child = new System.Windows.Shapes.Path
		{
			Data = Geometry.Parse("M 2.9,2.9 m -4.3,0 a 4.3,4.3 0 1 0 8.6,0 a 4.3,4.3 0 1 0 -8.6,0 M 8.0,8.0 L 13.4,13.4"),
			Stroke = MutedBrush,
			StrokeThickness = 1.9,
			StrokeStartLineCap = PenLineCap.Round,
			StrokeEndLineCap = PenLineCap.Round,
			Width = 16.0,
			Height = 16.0,
			Stretch = Stretch.Uniform
		};
		TextBlock hint = new TextBlock
		{
			Text = "搜索系统应用、文件、文件夹…",
			FontSize = 15.0,
			Foreground = MutedBrush,
			Margin = new Thickness(6.0, 0.0, 0.0, 0.0),
			VerticalAlignment = VerticalAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		searchHint.Children.Add(magnifierBox);
		searchHint.Children.Add(hint);
		grid2.Children.Add(searchHint);
		Search = new TextBox
		{
			FontSize = 15.0,
			Foreground = TextBrush,
			Background = Brushes.Transparent,
			BorderThickness = new Thickness(0.0),
			CaretBrush = TextBrush,
			VerticalContentAlignment = VerticalAlignment.Center,
			Padding = new Thickness(30.0, 0.0, 12.0, 0.0)
		};
		System.Windows.Media.Color idleBorder = Color.FromArgb(90, byte.MaxValue, byte.MaxValue, byte.MaxValue);
		System.Windows.Media.Color accentColor = IconPacks.AccentColor(C.Prefs.Dock.Accent);
		System.Windows.Media.Color focusBorder = Color.FromArgb(60, accentColor.R, accentColor.G, accentColor.B);
		Search.GotKeyboardFocus += delegate
		{
			border.BorderBrush = new SolidColorBrush(focusBorder);
		};
		Search.LostKeyboardFocus += delegate
		{
			border.BorderBrush = new SolidColorBrush(idleBorder);
		};
		Search.TextChanged += (object s, TextChangedEventArgs e) =>
		{
			hint.Visibility = ((Search.Text.Length != 0) ? Visibility.Hidden : Visibility.Visible);
			RunSearch();
		};
		grid2.Children.Add(Search);
		searchHost = border;
		searchHost.Visibility = (C.Prefs.BoardHideSearch ? Visibility.Collapsed : Visibility.Visible);
		Grid.SetColumn(border, 0);
		grid.Children.Add(border);
		BuildSearchPopup(border);
		Button element = Button("+ 批量添加", (object s, RoutedEventArgs e) =>
		{
			C.Choose();
		}, 106.0);
		Grid.SetColumn(element, 1);
		grid.Children.Add(element);
		editSelection = Button(editing ? "完成" : "多选", null, 68.0);
		editSelection.ToolTip = "跨页勾选，一次移除多个入口";
		editSelection.Click += (object s, RoutedEventArgs e) =>
		{
			SetSelectionMode(!editing);
			Search.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
			BuildForSize();
		};
		Grid.SetColumn(editSelection, 2);
		grid.Children.Add(editSelection);
		Button button = Button("\u2699", (object s, RoutedEventArgs e) =>
		{
			C.Settings();
		}, 30.0);
		System.Windows.Shapes.Path setPath = CustomIcons.Settings(18.0, TextBrush) as System.Windows.Shapes.Path;
		if (setPath != null && setPath.Data != null && setPath.Data.Bounds.Width > 0.0) { button.Content = setPath; }
		button.ToolTip = "外观、组件与快捷键";
		Grid.SetColumn(button, 3);
		grid.Children.Add(button);
		Button button2 = Button("\u00B7\u00B7\u00B7", (object s, RoutedEventArgs e) =>
		{
			MoreMenu();
		}, 32.0);
		button2.ToolTip = "更多与显示选项";
		Grid.SetColumn(button2, 4);
		grid.Children.Add(button2);
		Button element2 = Button("×", (object s, RoutedEventArgs e) =>
		{
			CollapseSmooth();
		}, 32.0);
		Grid.SetColumn(element2, 5);
		grid.Children.Add(element2);
		bulkBar = new WrapPanel
		{
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center
		};
		Grid.SetRow(bulkBar, 2);
		layout.Children.Add(bulkBar);
		// —— 分组栏（第 1 行）：分类切换 + 管理/自动分组入口；设置里可隐藏 ——
		WrapPanel groupBar = new WrapPanel
		{
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0.0, 4.0, 0.0, 0.0),
			Visibility = (C.Prefs.BoardHideGroups ? Visibility.Collapsed : Visibility.Visible)
		};
		Grid.SetRow(groupBar, 1);
		layout.Children.Add(groupBar);
		groupChips = new WrapPanel
		{
			VerticalAlignment = VerticalAlignment.Center
		};
		groupBar.Children.Add(groupChips);
		// 「操作」芯片：样式与分组芯片一致（无背景 + 细边框 + 同色文字），点开大面板主题菜单
		groupMore = new Border
		{
			CornerRadius = new CornerRadius(11.0),
			Padding = new Thickness(11.0, 4.0, 11.0, 4.0),
			Margin = new Thickness(0.0, 1.0, 6.0, 1.0),
			Background = Brushes.Transparent,
			BorderBrush = Polish.Line(LightTheme),
			BorderThickness = new Thickness(1.0),
			Cursor = Cursors.Hand,
			VerticalAlignment = VerticalAlignment.Center,
			Child = new TextBlock
			{
				Text = "操作",
				FontSize = 12.0,
				Foreground = Polish.Muted(LightTheme)
			}
		};
		groupMore.ToolTip = "自动分组 / 管理分组";
		groupMore.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			if (groupMore.ContextMenu != null)
			{
				groupMore.ContextMenu.PlacementTarget = groupMore;
				groupMore.ContextMenu.IsOpen = true;
			}
		};
		ContextMenu groupMenu = MenuTheme.Create(C.Prefs.Light, C.Prefs.Dock.Accent, C.Prefs.BoardMaterial.Tint, (int)(C.Prefs.OpacityPercent ?? 72.0));
		MenuItem miAuto = new MenuItem
		{
			Header = "自动分组未分组软件"
		};
		miAuto.Click += (object s, RoutedEventArgs e) =>
		{
			C.AutoGroupApps(this);
		};
		groupMenu.Items.Add(miAuto);
		MenuItem miManage = new MenuItem
		{
			Header = "管理分组"
		};
		miManage.Click += (object s, RoutedEventArgs e) =>
		{
			C.ManageGroups(this);
		};
		groupMenu.Items.Add(miManage);
		groupMore.ContextMenu = groupMenu;
		groupBar.Children.Add(groupMore);
		selectAll = Button("全选结果", (object s, RoutedEventArgs e) =>
		{
			SelectFiltered();
		}, 90.0);
		selectAll.ToolTip = "选中当前搜索结果的所有页；已有勾选会保留";
		bulkBar.Children.Add(selectAll);
		clearSelection = Button("取消全选", (object s, RoutedEventArgs e) =>
		{
			selected.Clear();
			Render();
		}, 90.0);
		bulkBar.Children.Add(clearSelection);
		deleteSelected = Button("移除已选", (object s, RoutedEventArgs e) =>
		{
			C.RemoveMany(selected.ToArray());
		}, 112.0);
		deleteSelected.Foreground = new SolidColorBrush(Color.FromRgb(byte.MaxValue, 155, 155));
		bulkBar.Children.Add(deleteSelected);
		selectionCount = new TextBlock
		{
			Foreground = MutedBrush,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(10.0, 0.0, 0.0, 0.0)
		};
		bulkBar.Children.Add(selectionCount);
		moveGroup = new ComboBox
		{
			Width = 112.0,
			Height = 30.0,
			Margin = new Thickness(12.0, 0.0, 4.0, 0.0),
			VerticalAlignment = VerticalAlignment.Center
		};
		bulkBar.Children.Add(moveGroup);
		Button moveSelected = Button("移动", (object s, RoutedEventArgs e) =>
		{
			if (moveGroup.SelectedItem is string to && selected.Count != 0)
			{
				C.TransferEntries(selected.ToArray(), currentGroup, to);
			}
		}, 100.0);
		bulkBar.Children.Add(moveSelected);
		// 每次 Build 都会新建空的 groupChips 面板：重置基线，保证 SyncGroups 重新填充芯片
		// （否则面板收起后 ReleaseHiddenView 清空视图、再次打开时 lastGroups 未变导致芯片丢失）
		lastGroups = new List<string>();
		SyncGroups();
		DockPanel dockPanel = new DockPanel
		{
			Margin = new Thickness(0.0, 10.0, 0.0, 4.0)
		};
		Grid.SetRow(dockPanel, 3);
		layout.Children.Add(dockPanel);
		Grid grid3 = new Grid();
		dockPanel.Children.Add(grid3);
		tileScroller = new ScrollViewer
		{
			VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			ClipToBounds = true,
			PanningMode = PanningMode.VerticalFirst,
			Background = Brushes.Transparent
		};
		grid3.Children.Add(tileScroller);
		Tiles = new UniformGrid
		{
			Columns = columns,
			// 顶部对齐：行数少时不把剩余高度均摊给行（否则少量磁贴会被拉伸成超高格子、图标居中悬空）
			VerticalAlignment = VerticalAlignment.Top,
			// Rows 不设 = 自动按内容延展，配合 ScrollViewer 实现纵向滚动
			// 透明背景让空格子也能命中拖放事件（否则空白处会穿透到窗口层）
			Background = Brushes.Transparent,
			AllowDrop = true
		};
		tileScroller.Content = Tiles;
		tileScroller.AllowDrop = true;
		tileScroller.DragOver += (object s, DragEventArgs e) =>
		{
			// 磁贴排满时网格没有空位，滚到内容下方空白处仍可作为落点（追加到末尾）
			if (DraggedEntries(e.Data).Length != 0 && e.OriginalSource == tileScroller)
			{
				e.Effects = DragDropEffects.Move;
				e.Handled = true;
			}
		};
		tileScroller.Drop += (object s, DragEventArgs e) =>
		{
			if (e.OriginalSource != tileScroller)
			{
				return;
			}
			if (DraggedEntries(e.Data).Length != 0)
			{
				HideInsertMarker();
				List<string> seq = CurrentPageSequence().Where((string p) => !DraggedEntries(e.Data).Any((string d) => string.Equals(d, p, StringComparison.OrdinalIgnoreCase))).ToList();
				seq.AddRange(DraggedEntries(e.Data));
				if (!CommitPageReorder(seq.ToArray()))
				{
					Render();
				}
				e.Handled = true;
			}
		};
		Tiles.SizeChanged += (object s, SizeChangedEventArgs e) =>
		{
			QueueSizeRefresh();
		};
		// 容器级拖放：任意空格 / 末尾都可落点，悬停时其他图标实时让位；贴边自动滚动
		Tiles.DragOver += (object s, DragEventArgs e) =>
		{
			if (e.OriginalSource != Tiles)
			{
				return;
			}
			if (DraggedEntries(e.Data).Length != 0)
			{
				AutoScrollFor(e.GetPosition(tileScroller));
				int idx = InsertIndexFor(e.GetPosition(Tiles));
				if (idx != liveIndex)
				{
					liveIndex = idx;
					ApplyLivePreview(DraggedEntries(e.Data), idx);
				}
				e.Effects = DragDropEffects.Move;
				e.Handled = true;
			}
		};
		Tiles.Drop += (object s, DragEventArgs e) =>
		{
			if (e.OriginalSource != Tiles)
			{
				return;
			}
			if (DraggedEntries(e.Data).Length != 0)
			{
				HideInsertMarker();
				if (!CommitPageReorder(CurrentPageSequence()))
				{
					Render();
				}
				e.Handled = true;
			}
		};
		Tiles.DragLeave += (object s, DragEventArgs e) =>
		{
			// 离开网格只收起指示线；让位布局保留，回到网格继续拖
			HideInsertMarker();
		};
		insertMarker = new Border
		{
			Width = 3.0,
			CornerRadius = new CornerRadius(1.5),
			Background = new SolidColorBrush(IconPacks.AccentColor(C.Prefs.Dock.Accent)),
			Visibility = Visibility.Collapsed,
			IsHitTestVisible = false,
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Top,
			RenderTransform = new TranslateTransform()
		};
		grid3.Children.Add(insertMarker);
		// 拖动期间禁用系统默认拖拽光标：每帧重画光标是拖拽「一帧一帧」感的主因之一，关掉后让位动画更跟手
		DragDrop.AddGiveFeedbackHandler(this, (object s, GiveFeedbackEventArgs e) =>
		{
			e.UseDefaultCursors = false;
			e.Handled = true;
		});
		Empty = new TextBlock
		{
			Text = "将软件、文档或文件夹拖到这里\n面板默认保持打开；按 Esc 收起，也可点击「批量添加」",
			TextAlignment = TextAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center,
			Foreground = MutedBrush,
			FontSize = 19.0,
			LineHeight = 32.0
		};
		grid3.Children.Add(Empty);
		Grid grid4 = new Grid();
		Grid.SetRow(grid4, 4);
		grid4.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = new GridLength(1.0, GridUnitType.Star)
		});
		grid4.ColumnDefinitions.Add(new ColumnDefinition
		{
			Width = GridLength.Auto
		});
		layout.Children.Add(grid4);
		Status = new TextBlock
		{
			Text = "图标可拖到 Dock 固定 · Esc 收起 · ··· 显示选项",
			Foreground = MutedBrush,
			FontSize = 11.0,
			TextTrimming = TextTrimming.CharacterEllipsis,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0.0, 0.0, 8.0, 0.0)
		};
		Grid.SetColumn(Status, 0);
		grid4.Children.Add(Status);
		Pager = new TextBlock
		{
			Text = "1 / 1",
			Foreground = MutedBrush,
			FontSize = 11.0,
			VerticalAlignment = VerticalAlignment.Center
		};
		Grid.SetColumn(Pager, 1);
		grid4.Children.Add(Pager);
		// 打开面板时窗口级入场动画（AnimateOpen）统一负责；内容不单独播动画，避免多层叠加不一致
		Render(animate: false);
	}

	// 同步分组栏：芯片显示 全部/未分组/全部自定义分组；分组集合变化时重建芯片
	public void SyncGroups()
	{
		if (groupChips == null)
		{
			return;
		}
		List<string> list = new string[2] { "全部", "未分组" }.Concat(C.Prefs.Groups).ToList();
		bool same = lastGroups.Count == list.Count;
		if (same)
		{
			for (int i = 0; i < list.Count; i++)
			{
				if (lastGroups[i] != list[i])
				{
					same = false;
					break;
				}
			}
		}
		if (!same || groupChips.Children.Count == 0)
		{
			lastGroups = new List<string>(list);
			groupChips.Children.Clear();
			foreach (string g in list)
			{
				string capture = g;
				Border chip = new Border
				{
					Tag = capture,
					CornerRadius = new CornerRadius(11.0),
					Padding = new Thickness(11.0, 4.0, 11.0, 4.0),
					Margin = new Thickness(0.0, 1.0, 6.0, 1.0),
					Cursor = Cursors.Hand,
					Child = new TextBlock
					{
						Text = capture,
						FontSize = 12.0
					}
				};
				chip.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
				{
					SelectGroup(capture);
				};
				// 拖图标到分组芯片 = 进入该分组（"全部"里拖=添加到该组；具体分组里拖=移动过去；拖到"未分组"=移出分组）
				chip.AllowDrop = true;
				chip.DragOver += (object s, DragEventArgs e) =>
				{
					if (DraggedEntries(e.Data).Length == 0)
					{
						return;
					}
					e.Effects = DragDropEffects.Move;
					e.Handled = true;
					if (!ReferenceEquals(groupDragTarget, chip))
					{
						ClearGroupDragHighlight();
						groupDragTarget = chip;
						chip.Background = new SolidColorBrush(IconPacks.AccentColor(C.Prefs.Dock.Accent));
						chip.BorderThickness = new Thickness(1.0);
						chip.BorderBrush = new SolidColorBrush(IconPacks.AccentColor(C.Prefs.Dock.Accent));
						if (chip.Child is TextBlock label)
						{
							label.Foreground = Brushes.White;
						}
					}
				};
				chip.DragLeave += (object s, DragEventArgs e) =>
				{
					if (ReferenceEquals(groupDragTarget, chip))
					{
						ClearGroupDragHighlight();
					}
				};
				chip.Drop += (object s, DragEventArgs e) =>
				{
					string[] dragged = DraggedEntries(e.Data);
					e.Handled = true;
					ClearGroupDragHighlight();
					if (dragged.Length == 0)
					{
						return;
					}
					if (capture == "全部")
					{
						SetStatus("「全部」是虚拟分类，请拖到具体分组");
						return;
					}
					if (string.Equals(capture, currentGroup, StringComparison.OrdinalIgnoreCase))
					{
						SetStatus("图标已在「" + capture + "」分组");
						return;
					}
					C.TransferEntries(dragged, currentGroup, capture);
				};
				groupChips.Children.Add(chip);
			}
		}
		if (!list.Contains(currentGroup))
		{
			currentGroup = "全部";
			selected.Clear();
		}
		foreach (object child in groupChips.Children)
		{
			Border chip2 = child as Border;
			if (chip2 == null)
			{
				continue;
			}
			bool sel = string.Equals(chip2.Tag as string, currentGroup);
			chip2.Background = (sel ? Polish.Card(LightTheme) : Brushes.Transparent);
			chip2.BorderBrush = (sel ? new System.Windows.Media.SolidColorBrush(IconPacks.AccentColor(C.Prefs.Dock.Accent)) : Polish.Line(LightTheme));
			chip2.BorderThickness = new Thickness(1.0);
			TextBlock label = chip2.Child as TextBlock;
			if (label != null)
			{
				label.Foreground = (sel ? Polish.Ink(LightTheme) : Polish.Muted(LightTheme));
			}
		}
		syncingGroups = true;
		if (moveGroup != null)
		{
			string text = moveGroup.SelectedItem as string;
			moveGroup.ItemsSource = list.Skip(1).ToList();
			moveGroup.SelectedItem = (list.Contains(text) ? text : "未分组");
		}
		syncingGroups = false;
	}

	// 点击分组芯片：切换当前分组视图
	private void SelectGroup(string g)
	{
		if (g != currentGroup)
		{
			selected.Clear();
		}
		currentGroup = g;
		page = 0;
		tileScroller?.ScrollToVerticalOffset(0.0);
		SyncGroups();
		Render(animate: true);
	}

	// 拖拽分组高亮复位：恢复芯片为当前选中态标准样式
	private void ClearGroupDragHighlight()
	{
		if (groupDragTarget == null)
		{
			return;
		}
		Border chip = groupDragTarget;
		groupDragTarget = null;
		bool sel = string.Equals(chip.Tag as string, currentGroup);
		chip.Background = (sel ? Polish.Card(LightTheme) : Brushes.Transparent);
		chip.BorderBrush = (sel ? new SolidColorBrush(IconPacks.AccentColor(C.Prefs.Dock.Accent)) : Polish.Line(LightTheme));
		if (chip.Child is TextBlock label)
		{
			label.Foreground = (sel ? Polish.Ink(LightTheme) : Polish.Muted(LightTheme));
		}
	}

	// 滚轮/键盘切页：delta +1 下一页、-1 上一页；越界或未变化时不重渲
	private void ChangePage(int delta)
	{
		if (Tiles == null)
		{
			return;
		}
		int pages = LayoutRules.Pages(Filtered().Count, capacity);
		int target = Math.Max(0, Math.Min(pages - 1, page + delta));
		if (target == page)
		{
			return;
		}
		page = target;
		tileScroller?.ScrollToVerticalOffset(0.0);
		Render(animate: true);
	}

	// 分页提交：把当前页的容器顺序写回完整视图序列（分组过滤后的 Path 列表），再交给 Controller 重排
	private bool CommitPageReorder(string[] pageSeq)
	{
		string[] full = BuildFullViewSequence(pageSeq);
		if (full == null)
		{
			return false;
		}
		return C.ReorderView(full);
	}

	// 以 Filtered() 视图为底，把当前页切片替换为拖放后的顺序；切片路径集合不一致时返回 null 放弃提交
	private string[] BuildFullViewSequence(string[] pageSeq)
	{
		List<Entry> view = Filtered();
		int start = page * capacity;
		if (start < 0 || start + pageSeq.Length > view.Count)
		{
			return null;
		}
		HashSet<string> seqSet = new HashSet<string>(pageSeq, StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < pageSeq.Length; i++)
		{
			if (!seqSet.Remove(view[start + i].Path))
			{
				return null;
			}
		}
		if (seqSet.Count != 0)
		{
			return null;
		}
		List<string> full = view.Select((Entry a) => a.Path).ToList();
		for (int j = 0; j < pageSeq.Length; j++)
		{
			full[start + j] = pageSeq[j];
		}
		return full.ToArray();
	}

	// 入口是否属于当前分组视图（分组栏隐藏或"全部"时恒真）
	private bool InCurrentGroup(Entry a)
	{
		if (C.Prefs.BoardHideGroups || currentGroup == "全部")
		{
			return true;
		}
		return FeatureRules.InGroup(a, currentGroup);
	}

	private List<Entry> Filtered()
	{
		return C.Prefs.Apps.Where((Entry a) => InCurrentGroup(a)).ToList();
	}


	// 拖拽贴边自动滚动（滚动视图边缘 56px 内触发）
	private void AutoScrollFor(Point p)
	{
		if (tileScroller == null || tileScroller.ScrollableHeight <= 0.0)
		{
			return;
		}
		if (p.Y > tileScroller.ViewportHeight - 56.0)
		{
			tileScroller.ScrollToVerticalOffset(Math.Min(tileScroller.ScrollableHeight, tileScroller.VerticalOffset + 12.0));
		}
		else if (p.Y < 56.0)
		{
			tileScroller.ScrollToVerticalOffset(Math.Max(0.0, tileScroller.VerticalOffset - 12.0));
		}
	}

	// 滚动模式下当前行数 = ceil(磁贴数 / 列数)，用于拖放让位与指示线的格网数学
	private int TileRowCount()
	{
		int count = Tiles.Children.Count;
		if (count <= 0)
		{
			return 0;
		}
		return (count + Math.Max(1, columns) - 1) / Math.Max(1, columns);
	}

	private void BuildSearchPopup(Border anchor)
	{
		searchPopup = new Popup
		{
			PlacementTarget = anchor,
			Placement = PlacementMode.Bottom,
			StaysOpen = false,
			AllowsTransparency = true,
			PopupAnimation = PopupAnimation.Fade,
			VerticalOffset = 2.0
		};
		// 背景跟随大面板材质：同一份玻璃填充叠加在模糊底图上（见 CaptureSearchBackdrop）；
		// 文字与描边按材质的实际明暗（含深色 tint）判定，杜绝“深色材质配黑字”。
		Brush popupBg = GlassMaterials.Fill(C.Prefs.BoardMaterial, C.Prefs.Light, 75.0);
		bool darkSurface = GlassMaterials.DarkSurface(C.Prefs.BoardMaterial, C.Prefs.Light);
		System.Windows.Media.Color ink = darkSurface ? System.Windows.Media.Color.FromRgb(244, 246, 252) : System.Windows.Media.Color.FromRgb(32, 38, 53);
		System.Windows.Media.Color line = darkSurface ? System.Windows.Media.Color.FromRgb(126, 136, 158) : System.Windows.Media.Color.FromRgb(210, 216, 226);
		line.A = 180;
		searchList = new ListBox
		{
			Background = Brushes.Transparent,
			BorderThickness = new Thickness(0.0),
			MaxHeight = 400.0
		};
		ScrollViewer.SetVerticalScrollBarVisibility(searchList, ScrollBarVisibility.Hidden);
		ScrollViewer.SetHorizontalScrollBarVisibility(searchList, ScrollBarVisibility.Disabled);
		// 双层结构：底层模糊背景图（遮住弹层后方透出的文字/图标）+ 上层材质 tint + 列表
		Image blurBackdrop = new Image
		{
			Stretch = Stretch.Fill,
			IsHitTestVisible = false,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch
		};
		Border tintLayer = new Border
		{
			Background = popupBg,
			Padding = new Thickness(6.0),
			Child = searchList
		};
		Grid containerGrid = new Grid();
		containerGrid.Children.Add(blurBackdrop);
		containerGrid.Children.Add(tintLayer);
		Border container = new Border
		{
			CornerRadius = new CornerRadius(14.0),
			BorderBrush = new SolidColorBrush(line),
			BorderThickness = new Thickness(1.0),
			ClipToBounds = true,
			Child = containerGrid
		};
		// 圆角裁切随实际尺寸更新（内容高度随结果数变化）
		container.SizeChanged += (object s, SizeChangedEventArgs e2) =>
		{
			if (container.ActualWidth > 1.0 && container.ActualHeight > 1.0)
			{
				container.Clip = new RectangleGeometry(new Rect(0.0, 0.0, container.ActualWidth, container.ActualHeight), 14.0, 14.0);
			}
		};
		searchPopup.Opened += delegate
		{
			CaptureSearchBackdrop(anchor, blurBackdrop, tintLayer);
		};
		// 结果面板宽度跟随搜索输入框：初始按当前宽度，输入框尺寸变化（窗口缩放/大面板尺寸切换）时同步
		Action syncWidth = delegate
		{
			if (anchor != null && container != null && anchor.ActualWidth > 20.0)
			{
				container.Width = anchor.ActualWidth;
			}
		};
		syncWidth();
		anchor.SizeChanged += (object s, SizeChangedEventArgs e2) => syncWidth();
		// Popup 内容不继承窗口隐式样式，这里自带一套：防止系统默认白色 hover/选中底色
		Style popupListStyle = new Style(typeof(System.Windows.Controls.ListBox));
		popupListStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
		popupListStyle.Setters.Add(new Setter(Control.ForegroundProperty, new SolidColorBrush(ink)));
		popupListStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0.0)));
		container.Resources[typeof(System.Windows.Controls.ListBox)] = popupListStyle;
		Style popupItemStyle = new Style(typeof(System.Windows.Controls.ListBoxItem));
		popupItemStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
		popupItemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10.0, 7.0, 10.0, 7.0)));
		popupItemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
		FrameworkElementFactory popupItemFrame = new FrameworkElementFactory(typeof(Border));
		popupItemFrame.SetValue(Border.CornerRadiusProperty, new CornerRadius(8.0));
		popupItemFrame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
		popupItemFrame.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
		popupItemStyle.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(System.Windows.Controls.ListBoxItem))
		{
			VisualTree = popupItemFrame
		}));
		container.Resources[typeof(System.Windows.Controls.ListBoxItem)] = popupItemStyle;
		searchPopup.Child = container;
	}

	// 弹层打开时抓取搜索框下方的屏幕区域并烘焙模糊，作为结果面板的背景层：
	// 后面透出的桌面/大面板文字被糊掉，再叠材质 tint（75%）保持可读。失败退回 92% 纯材质底。
	private void CaptureSearchBackdrop(Border anchor, Image blurBackdrop, Border tintLayer)
	{
		try
		{
			if (anchor == null || blurBackdrop == null || tintLayer == null || anchor.ActualWidth < 20.0)
			{
				return;
			}
			Point screenPoint = anchor.PointToScreen(new Point(0.0, anchor.ActualHeight + 2.0));
			double vsLeft = SystemParameters.VirtualScreenLeft;
			double vsTop = SystemParameters.VirtualScreenTop;
			double vsRight = vsLeft + SystemParameters.VirtualScreenWidth;
			double vsBottom = vsTop + SystemParameters.VirtualScreenHeight;
			double x = Math.Max(vsLeft, screenPoint.X);
			double y = Math.Max(vsTop, screenPoint.Y);
			double w = Math.Min(anchor.ActualWidth, vsRight - x);
			double h = Math.Min(420.0, vsBottom - y);
			if (w < 40.0 || h < 40.0)
			{
				return;
			}
			double scale = Native.DpiOf(new WindowInteropHelper(this).Handle) / 96.0;
			int px = (int)Math.Round(x * scale);
			int py = (int)Math.Round(y * scale);
			int pw = Math.Max(1, (int)Math.Round(w * scale));
			int ph = Math.Max(1, (int)Math.Round(h * scale));
			using (System.Drawing.Bitmap bitmap = new System.Drawing.Bitmap(pw, ph, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
			{
				using (System.Drawing.Graphics graphics = System.Drawing.Graphics.FromImage(bitmap))
				{
					graphics.CopyFromScreen(px, py, 0, 0, new System.Drawing.Size(pw, ph), System.Drawing.CopyPixelOperation.SourceCopy);
				}
				// 与基类/灵动岛同一烘焙管线与同一模糊值：三处玻璃色调与模糊观感必须一致
				blurBackdrop.Source = GlassMaterials.Bake(bitmap, MaterialBlur, MaterialBlur / 4.0, GlassMaterials.ClampSaturation(C.Prefs.BoardMaterial.Saturation));
			}
			// 底图就绪：tint 统一用材质自己的 GlassPercent（不再硬编码 75%——
			// 三处玻璃必须同一浓度，否则大面板颜色与 Dock/灵动岛对不上）
			tintLayer.Background = GlassMaterials.Fill(C.Prefs.BoardMaterial, C.Prefs.Light, GlassPercent);
		}
		catch
		{
			// 捕获失败（远程桌面/黑屏/无桌面合成等）：回退 92% 不透明材质底，保证可读
			tintLayer.Background = GlassMaterials.Fill(C.Prefs.BoardMaterial, C.Prefs.Light, 92.0);
		}
	}

	private void RunSearch()
	{
		int serial = ++searchSerial;
		if (searchCts != null)
		{
			searchCts.Cancel();
			searchCts.Dispose();
			searchCts = null;
		}
		string query = ((Search == null) ? "" : Search.Text.Trim());
		searchItems = new List<SystemSearchResult>();
		if (searchList != null)
		{
			searchList.ItemsSource = null;
		}
		if (query.Length == 0)
		{
			if (searchPopup != null)
			{
				searchPopup.IsOpen = false;
			}
			return;
		}
		if (searchPopup != null)
		{
			searchPopup.IsOpen = true;
		}
		searchCts = new CancellationTokenSource();
		CancellationToken ct = searchCts.Token;
		Task.Run(() =>
		{
			List<SystemSearchResult> instant = SystemSearch.Instant(query);
			if (serial != searchSerial || ct.IsCancellationRequested)
			{
				return;
			}
			Dispatcher.BeginInvoke(new Action(() =>
			{
				if (serial == searchSerial)
				{
					SetSearchResults(instant);
				}
			}));
			try
			{
				SystemSearch.Deep(query, (List<SystemSearchResult> batch2) =>
				{
					if (serial != searchSerial || ct.IsCancellationRequested)
					{
						return;
					}
					Dispatcher.BeginInvoke(new Action(() =>
					{
						if (serial == searchSerial)
						{
							SetSearchResults(batch2);
						}
					}));
				}, ct);
			}
			catch (OperationCanceledException)
			{
			}
			catch
			{
			}
		});
	}

	private void SetSearchResults(List<SystemSearchResult> incoming)
	{
		if (searchList == null)
		{
			return;
		}
		Dictionary<string, bool> seen = new Dictionary<string, bool>();
		foreach (SystemSearchResult item in searchItems)
		{
			seen[item.Path.ToLowerInvariant()] = true;
		}
		foreach (SystemSearchResult item in incoming)
		{
			string key = item.Path.ToLowerInvariant();
			if (!seen.ContainsKey(key))
			{
				seen[key] = true;
				searchItems.Add(item);
			}
		}
		searchItems.Sort((SystemSearchResult a, SystemSearchResult b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
		List<ListBoxItem> rows = new List<ListBoxItem>();
		int max = Math.Min(searchItems.Count, 60);
		for (int i = 0; i < max; i++)
		{
			rows.Add(MakeSearchRow(searchItems[i]));
		}
		searchList.ItemsSource = rows;
	}

	private ListBoxItem MakeSearchRow(SystemSearchResult r)
	{
		// 与弹层一致：文字按材质实际明暗判定；hover 用强调色
		bool darkSurface = GlassMaterials.DarkSurface(C.Prefs.BoardMaterial, C.Prefs.Light);
		System.Windows.Media.Color ink = darkSurface ? System.Windows.Media.Color.FromRgb(244, 246, 252) : System.Windows.Media.Color.FromRgb(32, 38, 53);
		System.Windows.Media.Color accent = IconPacks.AccentColor(C.Prefs.Dock.Accent);
		System.Windows.Media.Color hoverColor = darkSurface ? System.Windows.Media.Color.FromRgb(255, 255, 255) : accent;
		SolidColorBrush hoverBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(70, hoverColor.R, hoverColor.G, hoverColor.B));
		ListBoxItem row = new ListBoxItem
		{
			Background = Brushes.Transparent,
			Padding = new Thickness(10.0, 7.0, 10.0, 7.0),
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			Focusable = false
		};
		row.MouseEnter += delegate
		{
			row.Background = hoverBrush;
		};
		row.MouseLeave += delegate
		{
			row.Background = Brushes.Transparent;
		};
		StackPanel panel = new StackPanel
		{
			Orientation = Orientation.Horizontal
		};
		// 左：图标（36px），应用取真实图标、文件夹用原生文件夹样式；底衬用强调色弱染
		Border iconHost = new Border
		{
			Width = 36.0,
			Height = 36.0,
			VerticalAlignment = VerticalAlignment.Center,
			CornerRadius = new CornerRadius(8.0),
			Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(26, accent.R, accent.G, accent.B)),
			Child = new Image
			{
				Width = 30.0,
				Height = 30.0,
				Stretch = Stretch.Uniform,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			}
		};
		Image image = (Image)iconHost.Child;
		if (r.IsFolder)
		{
			image.Source = FolderGlyph();
		}
		else
		{
			LoadSearchIcon(image, r.Path);
		}
		panel.Children.Add(iconHost);
		// 右：两行——名称 + 类型/副标题（仿 Windows 搜索）
		StackPanel textColumn = new StackPanel
		{
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(12.0, 0.0, 0.0, 0.0),
			MaxWidth = 430.0
		};
		TextBlock nameBlock = new TextBlock
		{
			Text = r.Name,
			Foreground = new SolidColorBrush(ink),
			FontSize = 15.0,
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		textColumn.Children.Add(nameBlock);
		string subtitle;
		if (r.IsFolder)
		{
			subtitle = "文件夹";
		}
		else
		{
			string ext = ((r.Path.LastIndexOf('.') > r.Path.LastIndexOf('\\')) ? r.Path.Substring(r.Path.LastIndexOf('.') + 1) : "").ToLowerInvariant();
			subtitle = (ext == "exe" || ext == "lnk" || ext == "url" || ext == "appref-ms") ? "应用" : "文件";
		}
		TextBlock subBlock = new TextBlock
		{
			Text = subtitle,
			Foreground = new SolidColorBrush(System.Windows.Media.Color.FromArgb(160, ink.R, ink.G, ink.B)),
			FontSize = 12.5,
			Margin = new Thickness(0.0, 1.0, 0.0, 0.0),
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		textColumn.Children.Add(subBlock);
		panel.Children.Add(textColumn);
		row.Content = panel;
		row.MouseLeftButtonUp += (object s, MouseButtonEventArgs e2) =>
		{
			OpenSearchResult(r);
		};
		row.PreviewMouseRightButtonUp += (object s, MouseButtonEventArgs e2) =>
		{
			// 直接弹程序自带的系统右键菜单（打开方式/管理员运行/属性等）
			e2.Handled = true;
			if (searchPopup != null)
			{
				searchPopup.IsOpen = false;
			}
			Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
			{
				ShellContextMenu.ShowAtCursor(r.Path, this);
			}));
		};
		return row;
	}

	private void LoadSearchIcon(Image image, string path)
	{
		Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
		{
			try
			{
				ImageSource source = Native.Icon(path, false, true);
				if (source != null)
				{
					image.Source = source;
				}
			}
			catch
			{
			}
		}));
	}

	private ImageSource FolderGlyph()
	{
		DrawingGroup group = new DrawingGroup();
		group.Children.Add(new GeometryDrawing(new SolidColorBrush(System.Windows.Media.Color.FromArgb(255, 242, 193, 104)), null, Geometry.Parse("M 2,5 L 8,5 L 10,7 L 18,7 L 18,17 L 2,17 Z")));
		DrawingImage drawing = new DrawingImage(group);
		drawing.Freeze();
		return drawing;
	}

	private void OpenSearchResult(SystemSearchResult r)
	{
		if (searchPopup != null)
		{
			searchPopup.IsOpen = false;
		}
		Keyboard.ClearFocus();
		SystemSearch.Open(r);
	}

	public void SetStatus(string text)
	{
		pendingStatus = text;
		if (Status != null)
		{
			Status.Text = text;
		}
	}

	private void SetSelectionMode(bool enabled)
	{
		editing = enabled;
		selected.Clear();
		dragEntry = null;
		if (editSelection != null)
		{
			editSelection.Content = (enabled ? "完成" : "多选");
		}
	}

	public void FinishSelection()
	{
		SetSelectionMode(enabled: false);
	}

	private void SelectFiltered()
	{
		foreach (Entry item in Filtered())
		{
			selected.Add(item.Path);
		}
		Render();
	}

	private void UpdateSelectionBar()
	{
		selected.RemoveWhere((string p) => !C.Prefs.Apps.Any((Entry a) => string.Equals(a.Path, p, StringComparison.OrdinalIgnoreCase)));
		bool flag = editing;
		bulkBar.Visibility = ((!flag) ? Visibility.Collapsed : Visibility.Visible);
		bulkRow.Height = (flag ? GridLength.Auto : new GridLength(0.0));
		selectAll.IsEnabled = editing;
		clearSelection.IsEnabled = editing && selected.Count > 0;
		deleteSelected.IsEnabled = editing && selected.Count > 0;
		deleteSelected.Content = "移除已选（" + selected.Count + "）";
		selectionCount.Text = (editing ? ("已选 " + selected.Count + " · 滚动保留") : "可撤销最近操作");
	}

	public void Render(bool animate = false)
	{
		CloseMediaPreview();
		HideInsertMarker();
		if (Tiles == null || (!IsVisible && !preparingView))
		{
			return;
		}
		UpdateSelectionBar();
		Tiles.Children.Clear();
		List<Entry> list = Filtered();
		Empty.Visibility = ((list.Count != 0) ? Visibility.Collapsed : Visibility.Visible);
		if (!C.Prefs.BoardHideGroups && currentGroup != "全部")
		{
			Empty.Text = "「" + currentGroup + "」分组里还没有软件\n把图标拖到这里，即可加入当前分组";
		}
		else
		{
			Empty.Text = "将软件、文档或文件夹拖到这里\n面板默认保持打开；按 Esc 收起，也可点击「批量添加」";
		}
		if (pendingStatus != null)
		{
			Status.Text = pendingStatus;
		}
		Status.Text = "共 " + list.Count + " 个入口" + ((C.Prefs.BoardHideGroups || currentGroup == "全部") ? "" : (" · 分组「" + currentGroup + "」")) + " · 拖动图标可调整顺序 · Esc 收起";
		int pages = LayoutRules.Pages(list.Count, capacity);
		page = Math.Max(0, Math.Min(page, pages - 1));
		if (Pager != null)
		{
			Pager.Text = (page + 1) + " / " + pages;
		}
		List<Entry> pageList = list.Skip(page * capacity).Take(capacity).ToList();
		foreach (Entry item in pageList)
		{
			Tiles.Children.Add(Tile(item));
		}
		// 图标动效：整页图标沿"左上 → 右下"对角线依次刷出（OpacityMask 线性渐变遮罩扫描）。
		// 窗口静止；这里只有 2 条 GradientStop.Offset 动画，没有 per-tile 时钟，
		// 帧率稳定不抽帧，方向感清晰且每次打开/切页都一致。
		// 初始状态同步落位、动画延迟到下一渲染帧启动：打开面板时 Render 在 Show() 之前执行，
		// 若当场启动动画，等窗口显示出来动画已播完，用户先看到完整内容 → "闪一下"。
		Tiles.RenderTransform = null;
		LinearGradientBrush reveal = Tiles.OpacityMask as LinearGradientBrush;
		if (reveal == null || reveal.IsFrozen)
		{
			reveal = new LinearGradientBrush
			{
				StartPoint = new Point(0.0, 0.0),
				EndPoint = new Point(1.0, 1.0)
			};
			reveal.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.0));
			reveal.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.35));
			Tiles.OpacityMask = reveal;
		}
		GradientStop revealed = reveal.GradientStops[0];
		GradientStop hidden = reveal.GradientStops[1];
		revealed.BeginAnimation(GradientStop.OffsetProperty, null);
		hidden.BeginAnimation(GradientStop.OffsetProperty, null);
		if (animate && MotionEnabled)
		{
			// 起始：不透明区整体位于画面之外 → 图标全部隐藏，随遮罩扫过从左上方依次显现
			revealed.Offset = -0.4;
			hidden.Offset = -0.05;
			Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(delegate
			{
				CubicEase easing = new CubicEase
				{
					EasingMode = EasingMode.EaseOut
				};
				revealed.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240.0))
				{
					EasingFunction = easing
				});
				hidden.BeginAnimation(GradientStop.OffsetProperty, new DoubleAnimation(1.35, TimeSpan.FromMilliseconds(240.0))
				{
					EasingFunction = easing
				});
			}));
		}
		else
		{
			revealed.Offset = 1.0;
			hidden.Offset = 1.35;
		}
	}

	// —— 媒体悬浮预览：图片显示大图，视频静音循环播放（悬浮 450ms 触发）——

	private void QueueMediaPreview(Entry entry, FrameworkElement anchor)
	{
		if (editing || !MediaThumb.IsPreviewable(entry.Path))
		{
			return;
		}
		// 同一入口的预览已打开时不重开：悬浮动画抖动会反复触发 Enter，重开会闪
		if (mediaPreviewPopup != null && mediaPreviewPopup.IsOpen && ReferenceEquals(mediaPreviewAnchor, anchor))
		{
			return;
		}
		mediaPreviewEntry = entry;
		mediaPreviewAnchor = anchor;
		if (mediaPreviewTimer == null)
		{
			mediaPreviewTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(450.0)
			};
			mediaPreviewTimer.Tick += (object s, EventArgs e) =>
			{
				mediaPreviewTimer.Stop();
				Entry captured = mediaPreviewEntry;
				FrameworkElement capturedAnchor = mediaPreviewAnchor;
				if (captured != null && capturedAnchor != null)
				{
					OpenMediaPreview(captured, capturedAnchor);
				}
			};
		}
		mediaPreviewTimer.Stop();
		mediaPreviewTimer.Start();
	}

	private void CancelMediaPreview()
	{
		mediaPreviewTimer?.Stop();
		CloseMediaPreview();
	}

	// 悬浮动画的缩放/位移会让光标在磁贴边缘反复进出（Enter/Leave 抖动），
	// 预览已打开时不再因 Leave 立即关闭，改由窗口级 MouseMove 判断光标真正离开后收起。
	private void OnMediaTileLeave()
	{
		if (mediaPreviewPopup != null && mediaPreviewPopup.IsOpen)
		{
			return;
		}
		CancelMediaPreview();
	}

	private bool IsCursorOverMediaPreview()
	{
		System.Drawing.Point raw = System.Windows.Forms.Cursor.Position;
		System.Windows.Point cursor = new System.Windows.Point(raw.X, raw.Y);
		if (mediaPreviewAnchor != null && mediaPreviewAnchor.IsVisible)
		{
			System.Windows.Point tl = mediaPreviewAnchor.PointToScreen(new System.Windows.Point(0.0, 0.0));
			System.Windows.Rect anchorRect = new System.Windows.Rect(tl.X, tl.Y, Math.Max(1.0, mediaPreviewAnchor.ActualWidth), Math.Max(1.0, mediaPreviewAnchor.ActualHeight));
			if (anchorRect.Contains(cursor))
			{
				return true;
			}
		}
		if (mediaPreviewPopup != null && mediaPreviewPopup.IsOpen && mediaPreviewPopup.Child is FrameworkElement child && child.IsVisible)
		{
			System.Windows.Point tl2 = child.PointToScreen(new System.Windows.Point(0.0, 0.0));
			System.Windows.Rect popupRect = new System.Windows.Rect(tl2.X, tl2.Y, Math.Max(1.0, child.ActualWidth), Math.Max(1.0, child.ActualHeight));
			if (popupRect.Contains(cursor))
			{
				return true;
			}
		}
		return false;
	}

	private void OpenMediaPreview(Entry entry, FrameworkElement anchor)
	{
		CloseMediaPreview();
		mediaPreviewPopup = new Popup
		{
			PlacementTarget = anchor,
			Placement = PlacementMode.Top,
			VerticalOffset = -8.0,
			AllowsTransparency = true,
			PopupAnimation = PopupAnimation.Fade,
			IsHitTestVisible = true,
			StaysOpen = true,
			Child = BuildMediaCard(entry)
		};
		mediaPreviewPopup.Closed += (object s, EventArgs e) =>
		{
			if (mediaPreviewPlayer != null)
			{
				try
				{
					mediaPreviewPlayer.Stop();
				}
				catch
				{
				}
				mediaPreviewPlayer.Source = null;
				mediaPreviewPlayer = null;
			}
		};
		mediaPreviewPopup.IsOpen = true;
	}

	private FrameworkElement BuildMediaCard(Entry entry)
	{
		bool isVideo = MediaThumb.IsVideo(entry.Path);
		Grid host = new Grid
		{
			Width = 424.0,
			Height = 238.0,
			ClipToBounds = true
		};
		if (isVideo)
		{
			MediaElement player = new MediaElement
			{
				Stretch = Stretch.Uniform,
				LoadedBehavior = MediaState.Play,
				UnloadedBehavior = MediaState.Close,
				Volume = 0.0,
				ScrubbingEnabled = true
			};
			player.MediaFailed += (object s, ExceptionRoutedEventArgs e) =>
			{
				host.Children.Clear();
				host.Children.Add(new TextBlock
				{
					Text = "无法解码该视频（缺少系统解码器）",
					Foreground = new SolidColorBrush(Color.FromRgb(150, 155, 170)),
					FontSize = 13.0,
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center
				});
			};
			player.Source = new Uri(entry.Path);
			mediaPreviewPlayer = player;
			host.Children.Add(player);
		}
		else
		{
			ImageSource src = MediaThumb.LoadPreview(entry.Path, 480);
			if (src != null)
			{
				System.Windows.Controls.Image img = new System.Windows.Controls.Image
				{
					Source = src,
					MaxWidth = 424.0,
					MaxHeight = 238.0,
					Stretch = Stretch.Uniform
				};
				RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
				host.Children.Add(img);
			}
			else
			{
				// 缓存未命中：先放占位，后台线程解码大图，解码完成再替换——避免 UI 线程冻结抽帧
				TextBlock loading = new TextBlock
				{
					Text = "预览加载中…",
					Foreground = new SolidColorBrush(Color.FromRgb(150, 155, 170)),
					FontSize = 13.0,
					HorizontalAlignment = HorizontalAlignment.Center,
					VerticalAlignment = VerticalAlignment.Center
				};
				host.Children.Add(loading);
				System.Windows.Controls.Image pendingImg = new System.Windows.Controls.Image
				{
					MaxWidth = 424.0,
					MaxHeight = 238.0,
					Stretch = Stretch.Uniform
				};
				RenderOptions.SetBitmapScalingMode(pendingImg, BitmapScalingMode.HighQuality);
				host.Children.Add(pendingImg);
				string previewPath = entry.Path;
				ThreadPool.QueueUserWorkItem(delegate
				{
					ImageSource loaded = MediaThumb.LoadPreview(previewPath, 480);
					System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
					{
						// 预览已关闭或已切换到别的磁贴则丢弃结果
						if (mediaPreviewPopup != null && mediaPreviewPopup.IsOpen && ReferenceEquals(mediaPreviewPopup.Child, host))
						{
							if (loaded == null)
							{
								loading.Text = "无法生成预览";
							}
							else
							{
								loading.Visibility = Visibility.Collapsed;
								pendingImg.Source = loaded;
							}
						}
					}));
				});
			}
		}
		string sizeText = "—";
		try
		{
			sizeText = FormatBytes(new FileInfo(entry.Path).Length);
		}
		catch
		{
		}
		StackPanel caption = new StackPanel
		{
			Margin = new Thickness(12.0, 9.0, 12.0, 11.0)
		};
		caption.Children.Add(new TextBlock
		{
			Text = entry.Name,
			FontSize = 13.0,
			FontWeight = FontWeights.SemiBold,
			Foreground = Brushes.White,
			TextTrimming = TextTrimming.CharacterEllipsis
		});
		caption.Children.Add(new TextBlock
		{
			Text = ((isVideo ? "视频 · " : "图片 · ") + sizeText + " · 点击磁贴用默认应用打开"),
			FontSize = 11.0,
			Foreground = new SolidColorBrush(Color.FromRgb(150, 155, 170)),
			Margin = new Thickness(0.0, 3.0, 0.0, 0.0)
		});
		StackPanel layout = new StackPanel();
		layout.Children.Add(host);
		layout.Children.Add(caption);
		Border cardBorder = new Border
		{
			CornerRadius = new CornerRadius(10.0),
			Background = new SolidColorBrush(Color.FromArgb(247, 32, 35, 45)),
			BorderBrush = new SolidColorBrush(Color.FromArgb(40, byte.MaxValue, byte.MaxValue, byte.MaxValue)),
			BorderThickness = new Thickness(1.0),
			Child = layout,
			SnapsToDevicePixels = true
		};
		// 点击预览卡片：关闭悬浮预览并用默认应用打开（此前点击会穿透到桌面导致预览残留）
		cardBorder.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			e.Handled = true;
			CloseMediaPreview();
			C.Launch(entry);
		};
		// 光标离开预览卡片且不在磁贴上时收起，避免预览悬浮残留
		cardBorder.MouseLeave += (object s, MouseEventArgs e) =>
		{
			if (!IsCursorOverMediaPreview())
			{
				CancelMediaPreview();
			}
		};
		return cardBorder;
	}

	private void CloseMediaPreview()
	{
		mediaPreviewTimer?.Stop();
		if (mediaPreviewPopup != null)
		{
			mediaPreviewPopup.IsOpen = false;
			mediaPreviewPopup = null;
		}
		if (mediaPreviewPlayer != null)
		{
			// LoadedBehavior 为自动模式时调用 Stop() 会抛 NotSupportedException，直接置空 Source 即可停止并释放文件句柄
			MediaElement player = mediaPreviewPlayer;
			mediaPreviewPlayer = null;
			try
			{
				player.Stop();
			}
			catch
			{
			}
			player.Source = null;
		}
	}

	private static string FormatBytes(long bytes)
	{
		string[] units = { "B", "KB", "MB", "GB", "TB" };
		double value = bytes;
		int unit = 0;
		while (value >= 1024.0 && unit < units.Length - 1)
		{
			value /= 1024.0;
			unit++;
		}
		return value.ToString((unit == 0) ? "0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[unit];
	}

	// 后台图标回填：把磁贴占位符（?）换成真图标；磁贴已被重建（脱离可视树）时放弃
	private void TileSetIcon(StackPanel panel, ImageSource source)
	{
		if (source == null || panel == null || panel.Parent == null)
		{
			return;
		}
		System.Windows.Controls.Image image = new System.Windows.Controls.Image
		{
			Source = source,
			Width = C.Prefs.BoardIconSize,
			Height = C.Prefs.BoardIconSize,
			Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
		};
		RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
		if (panel.Children.Count > 0)
		{
			// WPF 的 Children[i]=x 赋值会抛「索引已经在使用」；必须先移除再插入。
			panel.Children.RemoveAt(0);
		}
		panel.Children.Insert(0, image);
		// 图标回填加 120ms 淡入：异步回调逐个替换占位块时不再"突突"跳动
		image.Opacity = 0.0;
		image.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120.0)));
	}

	private FrameworkElement Tile(Entry a)
	{
		bool isSelected = editing && selected.Contains(a.Path);
		SolidColorBrush selectedBrush = new SolidColorBrush(Color.FromArgb(48, 111, 167, byte.MaxValue));
		Border tile = new Border
		{
			Tag = a,
			Background = (isSelected ? selectedBrush : Brushes.Transparent),
			BorderThickness = new Thickness(1.0),
			BorderBrush = (isSelected ? new SolidColorBrush(Color.FromArgb(150, 146, 187, byte.MaxValue)) : Brushes.Transparent),
			CornerRadius = new CornerRadius(18.0),
			Margin = new Thickness(C.Prefs.BoardIconGap),
			Padding = new Thickness(4.0),
			Cursor = Cursors.Hand,
			ToolTip = a.Name,
			AllowDrop = true
		};
		// 右键直接弹系统原生菜单（资源管理器同款：打开/管理员运行/属性/固定等）。
		// 不再使用内置菜单，也避免 ContextMenuOpening 惰性赋值导致的“第一次右键不弹”问题。
		tile.PreviewMouseRightButtonUp += (object s, MouseButtonEventArgs e2) =>
		{
			e2.Handled = true;
			if (editing)
			{
				return; // 多选模式下不弹右键菜单（与原逻辑一致）
			}
			CloseMediaPreview();
			Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate
			{
				ShellContextMenu.ShowAtCursor(a.Path, this, delegate
				{
					// 原生菜单构建失败（路径不可解析/无 Shell 菜单）时回退内置菜单，保证右键永远有响应
					System.Windows.Controls.ContextMenu menu = C.Menu(a, C.Prefs.BoardMaterial.Tint, (int)(C.Prefs.OpacityPercent ?? 72.0));
					menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
					menu.PlacementTarget = tile;
					menu.Closed += delegate
					{
						// 内置菜单关闭后收起面板（无论点没点项）：回退菜单本身是兜底路径，直接收起最直观
						CollapseSmooth();
					};
					menu.IsOpen = true;
				}, delegate
				{
					// 点击了系统菜单动作：面板自动收起（与 Dock 打开应用后面板收起的体验一致）
					CollapseSmooth();
				});
			}));
		};
		Grid grid = new Grid();
		tile.Child = grid;
		StackPanel stackPanel = new StackPanel
		{
			VerticalAlignment = VerticalAlignment.Center
		};
		grid.Children.Add(stackPanel);
		// 磁贴图标走后台管线：缓存未命中先渲染 ? 占位符，提取完成后回填
		ImageSource imageSource = IconPipeline.Request(a, C.Prefs.Dock.ShowShortcutOverlays, true, true, img => TileSetIcon(stackPanel, img));
		if (imageSource != null)
		{
			System.Windows.Controls.Image image = new System.Windows.Controls.Image
			{
				Source = imageSource,
				Width = C.Prefs.BoardIconSize,
				Height = C.Prefs.BoardIconSize,
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
			};
			RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
			stackPanel.Children.Add(image);
		}
		else
		{
			// 占位用无字体灰块（圆角方块）：? 字符会触发 Segoe UI Symbol 字体 fallback，
			// 首次渲染字体加载/替换帧会造成面板首开抽帧；灰块与真图标同尺寸，回填时视觉平滑
			stackPanel.Children.Add(new Border
			{
				Width = C.Prefs.BoardIconSize * 0.72,
				Height = C.Prefs.BoardIconSize * 0.72,
				CornerRadius = new CornerRadius(C.Prefs.BoardIconSize * 0.16),
				Background = TextBrush,
				Opacity = 0.28,
				HorizontalAlignment = HorizontalAlignment.Center,
				Margin = new Thickness(0.0, 0.0, 0.0, 8.0)
			});
		}
		stackPanel.Children.Add(new TextBlock
		{
			Text = a.Name,
			Foreground = TextBrush,
			FontSize = 12.0,
			TextAlignment = TextAlignment.Center,
			TextTrimming = TextTrimming.CharacterEllipsis,
			MaxWidth = Math.Max(20.0, ((Tiles.ActualWidth > 0.0) ? Tiles.ActualWidth : (Width - 104.0)) / (double)columns - 2.0 * C.Prefs.BoardIconGap - 10.0)
		});
		grid.Children.Add(new Border
		{
			Tag = "running",
			Width = 5.0,
			Height = 5.0,
			CornerRadius = new CornerRadius(3.0),
			Background = new SolidColorBrush(Color.FromRgb(135, 205, byte.MaxValue)),
			VerticalAlignment = VerticalAlignment.Bottom,
			HorizontalAlignment = HorizontalAlignment.Center,
			Margin = new Thickness(0.0, 0.0, 0.0, 1.0),
			ToolTip = "正在运行，点击切回窗口",
			// 大面板不再显示运行指示圆点（Dock 的运行指示不受影响）
			Visibility = Visibility.Collapsed
		});
		if (editing)
		{
			CheckBox element = new CheckBox
			{
				IsChecked = isSelected,
								IsHitTestVisible = false,
				Focusable = false,
				HorizontalAlignment = HorizontalAlignment.Right,
				VerticalAlignment = VerticalAlignment.Top,
				Margin = new Thickness(2.0)
				};
				element.Style = Polish.CheckStyle();
			grid.Children.Add(element);
		}
		ScaleTransform scale = new ScaleTransform(1.0, 1.0);
		TranslateTransform lift = new TranslateTransform();
		TransformGroup transformGroup = new TransformGroup();
		transformGroup.Children.Add(scale);
		transformGroup.Children.Add(lift);
		tile.RenderTransform = transformGroup;
		tile.RenderTransformOrigin = new Point(0.5, 0.5);
		Action<bool> hover = (bool over) =>
		{
			Border border = tile;
			// 用户要求：悬浮磁贴不显示背景板；编辑模式选中态背景保留
			border.Background = (isSelected ? selectedBrush : Brushes.Transparent);
			if (MotionEnabled)
			{
				CubicEase easingFunction2 = new CubicEase
				{
					EasingMode = EasingMode.EaseOut
				};
				scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(over ? (1.0 + 0.025 * MotionLevel) : 1.0, TimeSpan.FromMilliseconds(170.0))
				{
					EasingFunction = easingFunction2
				});
				scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(over ? (1.0 + 0.025 * MotionLevel) : 1.0, TimeSpan.FromMilliseconds(170.0))
				{
					EasingFunction = easingFunction2
				});
				lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(over ? (-3.0 * MotionLevel) : 0.0, TimeSpan.FromMilliseconds(170.0))
				{
					EasingFunction = easingFunction2
				});
			}
		};
		tile.MouseEnter += (object s, MouseEventArgs e) =>
		{
			if (activeDrag)
			{
				return;
			}
			hover(obj: true);
			QueueMediaPreview(a, tile);
		};
		tile.MouseLeave += (object s, MouseEventArgs e) =>
		{
			hover(obj: false);
			OnMediaTileLeave();
		};
		tile.MouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
		{
			dragStart = e.GetPosition(this);
			dragEntry = a;
		};
		tile.MouseMove += (object s, MouseEventArgs e) =>
		{
			if (e.LeftButton == MouseButtonState.Pressed && dragEntry == a)
			{
				Point position = e.GetPosition(this);
				if (Math.Abs(position.X - dragStart.X) + Math.Abs(position.Y - dragStart.Y) > 10.0)
				{
					dragEntry = null;
					StartEntryDrag(tile, a);
				}
			}
		};
		tile.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			if (dragEntry == a)
			{
				dragEntry = null;
				CloseMediaPreview();
				if (editing)
				{
					if (!selected.Remove(a.Path))
					{
						selected.Add(a.Path);
					}
					Render();
					e.Handled = true;
				}
				else
				{
					C.Launch(a);
				}
			}
		};
		tile.DragOver += (object s, DragEventArgs e) =>
		{
			if (RecycleBin.IsEntry(a))
			{
				if (DraggedEntries(e.Data).Length != 0 || e.Data.GetDataPresent(DataFormats.FileDrop))
				{
					e.Effects = DragDropEffects.Move;
					e.Handled = true;
				}
				return;
			}
			if (DraggedEntries(e.Data).Length != 0)
			{
				AutoScrollFor(e.GetPosition(tileScroller));
				int idx = Tiles.Children.IndexOf(tile);
				if (e.GetPosition(tile).X > tile.ActualWidth / 2.0)
				{
					idx++;
				}
				if (idx != liveIndex)
				{
					liveIndex = idx;
					ApplyLivePreview(DraggedEntries(e.Data), idx);
				}
				e.Effects = DragDropEffects.Move;
				e.Handled = true;
			}
		};
		tile.Drop += (object s, DragEventArgs e) =>
		{
			if (RecycleBin.IsEntry(a))
			{
				e.Handled = true;
				if (e.Data.GetDataPresent(DataFormats.FileDrop))
				{
					C.DeleteToRecycleBin((string[])e.Data.GetData(DataFormats.FileDrop));
					return;
				}
				string[] dropped = DraggedEntries(e.Data);
				if (dropped.Length != 0 && !dropped.Any((string p) => RecycleBin.IsPath(p)))
				{
					// 拖应用入口到回收站 = 把入口指向的真实文件/文件夹送入系统回收站（可恢复），
					// 与文件拖入行为一致，不再做自定义确认/撤销。
					string[] real = (from p in dropped
						let a = C.Prefs.Apps.FirstOrDefault((Entry x) => string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase))
						where a != null && !string.IsNullOrEmpty(a.Path)
						&& !a.Path.Contains("://") && !a.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) && !a.Path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase)
						select a.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
					C.DeleteToRecycleBin(real);
				}
				return;
			}
			string[] array = DraggedEntries(e.Data);
			if (array.Length != 0)
			{
				HideInsertMarker();
				if (!CommitPageReorder(CurrentPageSequence()))
				{
					Render();
				}
				e.Handled = true;
			}
		};
		return tile;
	}


	private string[] DraggedEntries(IDataObject data)
	{
		if (data.GetDataPresent("GlassBoard.Entries"))
		{
			return (string[])data.GetData("GlassBoard.Entries");
		}
		if (data.GetDataPresent("GlassBoard.Entry"))
		{
			return new string[1] { (string)data.GetData("GlassBoard.Entry") };
		}
		return new string[0];
	}




	// 按落点（相对 Tiles 的坐标）换算插入位置：行优先，越界时取末尾（追加）
	private int InsertIndexFor(Point p)
	{
		if (columns <= 0 || Tiles.ActualWidth <= 0.0)
		{
			return Tiles.Children.Count;
		}
		double cellW = Tiles.ActualWidth / (double)columns;
		double cellH = (TileRowCount() > 0 && Tiles.ActualHeight > 0.0) ? Tiles.ActualHeight / (double)TileRowCount() : 96.0;
		int col = Math.Max(0, Math.Min((int)(p.X / cellW), columns - 1));
		int row = Math.Max(0, Math.Min((int)(p.Y / cellH), Math.Max(0, TileRowCount() - 1)));
		return Math.Min(row * columns + col, Tiles.Children.Count);
	}

	// 在目标格左侧画一条插入指示线；idx == 数量时画在最后一个图标右侧（追加）
	private void ShowInsertMarker(int idx)
	{
		if (Tiles == null || columns <= 0 || Tiles.ActualWidth <= 0.0)
		{
			HideInsertMarker();
			return;
		}
		int count = Tiles.Children.Count;
		int cell = Math.Min(idx, count);
		double cellW = Tiles.ActualWidth / (double)columns;
		int rowCount = TileRowCount();
		double cellH = (rowCount > 0 && Tiles.ActualHeight > 0.0) ? Tiles.ActualHeight / (double)rowCount : 96.0;
		int col = cell % columns;
		int row = cell / columns;
		double x = col * cellW + ((cell >= count) ? cellW : 0.0) - 1.5;
		double y = row * cellH + 6.0 - ((tileScroller != null) ? tileScroller.VerticalOffset : 0.0);
		if (tileScroller != null && (y < 0.0 || y > tileScroller.ViewportHeight))
		{
			HideInsertMarker();
			return;
		}
		TranslateTransform t = (TranslateTransform)insertMarker.RenderTransform;
		t.X = x;
		t.Y = y;
		insertMarker.Height = Math.Max(24.0, cellH - 12.0);
		insertMarker.Visibility = Visibility.Visible;
		insertIndex = idx;
	}

	private void HideInsertMarker()
	{
		if (insertMarker != null)
		{
			insertMarker.Visibility = Visibility.Collapsed;
		}
		insertIndex = -1;
		liveIndex = -1;
		livePreview = false;
	}

	// 当前视图磁贴按容器顺序取出的路径序列（拖放落点以它为准提交）
	private string[] CurrentPageSequence()
	{
		List<string> list = new List<string>();
		foreach (Border b in Tiles.Children.OfType<Border>())
		{
			if (b.Tag is Entry entry)
			{
				list.Add(entry.Path);
			}
		}
		return list.ToArray();
	}

	// 拖动实时让位：其余图标即时滑开（纯格网数学，不做视觉树测量），被拖图标半透明放到目标位置。
	// 位移叠加到磁贴当前的动画位移上，避免拖动中频繁重排产生跳动；落点确认后由 Render 播放收尾动画。
	private void ApplyLivePreview(string[] paths, int idx)
	{
		if (Tiles == null)
		{
			return;
		}
		List<Border> items = Tiles.Children.OfType<Border>().ToList();
		if (items.Count == 0)
		{
			return;
		}
		int cols = Math.Max(1, Tiles.Columns);
		int rowCount = Math.Max(1, TileRowCount());
		double cellW = (Tiles.ActualWidth > 0.0 ? Tiles.ActualWidth : Width) / cols;
		double cellH = (Tiles.ActualHeight > 0.0 ? Tiles.ActualHeight : Height) / rowCount;
		Dictionary<Border, int> oldIndex = new Dictionary<Border, int>();
		for (int i = 0; i < items.Count; i++)
		{
			oldIndex[items[i]] = i;
		}
		List<Border> draggedTiles = new List<Border>();
		foreach (string p in paths)
		{
			Border border = items.FirstOrDefault((Border b) => b.Tag is Entry entry && string.Equals(entry.Path, p, StringComparison.OrdinalIgnoreCase));
			if (border != null && !draggedTiles.Contains(border))
			{
				draggedTiles.Add(border);
			}
		}
		List<Border> rest = items.Except(draggedTiles).ToList();
		List<Border> order = new List<Border>(rest);
		int insert = Math.Max(0, Math.Min(idx, order.Count));
		for (int i = 0; i < draggedTiles.Count; i++)
		{
			order.Insert(insert + i, draggedTiles[i]);
		}
		for (int i = 0; i < order.Count; i++)
		{
			if (Tiles.Children.IndexOf(order[i]) != i)
			{
				Tiles.Children.Remove(order[i]);
				Tiles.Children.Insert(i, order[i]);
			}
		}
		CubicEase ease = new CubicEase
		{
			EasingMode = EasingMode.EaseOut
		};
		Dictionary<Border, int> newIndex = new Dictionary<Border, int>();
		for (int i = 0; i < order.Count; i++)
		{
			newIndex[order[i]] = i;
		}
		foreach (Border b in order)
		{
			int from = oldIndex[b];
			int to = newIndex[b];
			double dx = ((double)(from % cols) - (to % cols)) * cellW;
			double dy = ((double)(from / cols) - (to / cols)) * cellH;
			if (b.Child is FrameworkElement content)
			{
				TranslateTransform slide = content.RenderTransform as TranslateTransform;
				if (slide == null || slide.IsFrozen)
				{
					slide = new TranslateTransform();
					content.RenderTransform = slide;
				}
				// 叠加未收尾的动画位移，消除重复重排时的跳动
				slide.X += dx;
				slide.Y += dy;
				if (Math.Abs(slide.X) > 0.5 || Math.Abs(slide.Y) > 0.5)
				{
					slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120.0))
					{
						EasingFunction = ease
					});
					slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120.0))
					{
						EasingFunction = ease
					});
				}
			}
			b.Opacity = (draggedTiles.Contains(b) ? 0.3 : 1.0);
		}
		ShowInsertMarker(insert);
		livePreview = true;
	}

	private void ExternalDrop(object s, DragEventArgs e)
	{
		if (e.Data.GetDataPresent(DataFormats.FileDrop))
		{
			C.Add((string[])e.Data.GetData(DataFormats.FileDrop), manual: true);
			ClearSearch();
			e.Handled = true;
		}
	}

	public void UpdateRunning()
	{
		if (Tiles == null || !IsVisible)
		{
			return;
		}
		foreach (Border item in Tiles.Children.OfType<Border>())
		{
			Entry entry = item.Tag as Entry;
			Grid grid = item.Child as Grid;
			if (entry == null || grid == null)
			{
				continue;
			}
			foreach (Border item2 in from b in grid.Children.OfType<Border>()
				where b.Tag as string == "running"
				select b)
			{
				// 大面板运行指示圆点恒隐藏（仅 Dock 显示运行指示），避免周期性刷新把它重新点亮
				item2.Visibility = Visibility.Collapsed;
			}
		}
	}

	private void InitDragExperience()
	{
		StackPanel stackPanel = new StackPanel
		{
			Orientation = Orientation.Horizontal
		};
		dragPreviewIcon = new Image
		{
			Width = 28.0,
			Height = 28.0,
			Stretch = Stretch.Uniform,
			Margin = new Thickness(0.0, 0.0, 10.0, 0.0)
		};
		dragPreviewText = new TextBlock
		{
			Foreground = Brushes.White,
			VerticalAlignment = VerticalAlignment.Center,
			MaxWidth = 230.0,
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		stackPanel.Children.Add(dragPreviewIcon);
		stackPanel.Children.Add(dragPreviewText);
		dragPreview = new Border
		{
			Child = stackPanel,
			Padding = new Thickness(12.0, 9.0, 12.0, 9.0),
			CornerRadius = new CornerRadius(14.0),
			Background = Polish.Color("#E52A3447"),
			BorderBrush = Polish.Color("#80B8CEEF"),
			BorderThickness = new Thickness(1.0),
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Top,
			IsHitTestVisible = false,
			Visibility = Visibility.Collapsed
		};
		Root.Children.Add(dragPreview);
		PreviewDragOver += (object s, DragEventArgs e) =>
		{
			string[] array = DraggedEntries(e.Data);
			bool dataPresent = e.Data.GetDataPresent(DataFormats.FileDrop);
				if (array.Length != 0 || dataPresent)
			{
				activeDrag = true;
				Point position = e.GetPosition(Root);
				if (dragPreviewText.Text.Length == 0)
				{
					if (dataPresent)
					{
						string[] array2 = (string[])e.Data.GetData(DataFormats.FileDrop);
						dragPreviewText.Text = ((array2.Length == 1) ? Path.GetFileName(array2[0]) : ("添加 " + array2.Length + " 个文件"));
					}
					else
					{
						dragPreviewText.Text = "正在移动图标";
					}
				}
				dragPreview.RenderTransform = new TranslateTransform(position.X + 16.0, position.Y + 16.0);
				dragPreview.Visibility = Visibility.Visible;
			}
		};
		PreviewDragLeave += (object s, DragEventArgs e) =>
		{
			Point position = e.GetPosition(Root);
			if (position.X < 0.0 || position.Y < 0.0 || position.X > ActualWidth || position.Y > ActualHeight)
			{
				EndDragPreview();
				Render();
			}
		};
		PreviewDrop += (object s, DragEventArgs e) =>
		{
			EndDragPreview();
			Dispatcher.BeginInvoke((Action)(() =>
			{
				if (!activeDrag && IsVisible)
				{
					Render();
				}
			}));
		};
	}

	private void EndDragPreview()
	{
		activeDrag = false;
		dragPreview.Visibility = Visibility.Collapsed;
		dragPreviewText.Text = "";
		dragPreviewIcon.Source = null;
	}

	private void StartEntryDrag(FrameworkElement tile, Entry entry)
	{
		string[] array = ((editing && selected.Contains(entry.Path)) ? selected.ToArray() : new string[1] { entry.Path });
		DataObject dataObject = new DataObject();
		dataObject.SetData("GlassBoard.Entry", entry.Path);
		dataObject.SetData("GlassBoard.Entries", array);
		dragPreviewText.Text = ((array.Length == 1) ? entry.Name : (entry.Name + " 等 " + array.Length + " 个"));
		CloseMediaPreview();
		// 拖拽气泡图标走后台管线：缓存未命中不阻塞拖拽启动（同步取图标是拖起瞬间卡一下的元凶）
		ImageSource previewIcon = IconPipeline.Request(entry, C.Prefs.Dock.ShowShortcutOverlays, true, true, delegate (ImageSource img)
		{
			if (img != null)
			{
				dragPreviewIcon.Source = img;
			}
		});
		dragPreviewIcon.Source = previewIcon;
		bool modalBusy = ModalBusy;
		ModalBusy = true;
		activeDrag = true;
		C.Dock.BeginBoardPinDrag();
		C.Island?.BeginBoardDragPin();
		try
		{
			DragDrop.DoDragDrop(tile, dataObject, DragDropEffects.Copy | DragDropEffects.Move);
		}
		finally
		{
			C.Island?.EndBoardDragPin();
			C.Dock.EndBoardPinDrag();
			EndDragPreview();
			ModalBusy = modalBusy;
			Render();
		}
	}

	public void ApplyDisplayOptions()
	{
		if (C.Prefs.BoardHideSearch && Search != null)
		{
			Search.Clear();
			if (searchPopup != null)
			{
				searchPopup.IsOpen = false;
			}
		}
		if (searchHost != null)
		{
			searchHost.Visibility = (C.Prefs.BoardHideSearch ? Visibility.Collapsed : Visibility.Visible);
		}
		if (IsVisible)
		{
			BuildForSize();
			QueueSizeRefresh();
		}
	}

	private void MoreMenu()
	{
		ContextMenu menu = MenuTheme.Create(C.Prefs.Light, C.Prefs.Dock.Accent, C.Prefs.BoardMaterial.Tint, (int)(C.Prefs.OpacityPercent ?? 72.0));
		iconMenu = menu;
		menu.Closed += (object s, RoutedEventArgs e) =>
		{
			if (iconMenu == menu)
			{
				iconMenu = null;
			}
		};
		Action<string, Action, bool> action = (string label, Action action2, bool enabled) =>
		{
			MenuItem menuItem = new MenuItem
			{
				Header = label,
				IsEnabled = enabled
			};
			menuItem.Click += (object s, RoutedEventArgs e) =>
			{
				bool modalBusy = ModalBusy;
				ModalBusy = true;
				try
				{
					menu.IsOpen = false;
					action2();
				}
				finally
				{
					ModalBusy = modalBusy;
				}
			};
			menu.Items.Add(menuItem);
		};
		action("撤销 · Ctrl+Z", () =>
		{
			C.UndoBoard();
		}, C.CanUndoRemoval);
		action("重做 · Ctrl+Y", () =>
		{
			C.RedoBoard();
		}, C.CanRedoBoard);
		menu.Items.Add(new Separator());
		action("图标间距与默认大小", () =>
		{
			IconSettings();
		}, arg3: true);
		action(C.Prefs.BoardHideGroups ? "显示分组栏" : "隐藏分组栏 · 显示全部图标", () =>
		{
			C.Prefs.BoardHideGroups = !C.Prefs.BoardHideGroups;
			C.Save();
			ApplyDisplayOptions();
		}, arg3: true);
		action("自动分组未分组软件", () =>
		{
			C.AutoGroupApps(this);
		}, arg3: true);
		action("管理分组", () =>
		{
			C.ManageGroups(this);
		}, arg3: true);
		action("工作区", () =>
		{
			C.ManageWorkspaces();
		}, arg3: true);
		action("外观方案", () =>
		{
			C.ManageSchemes();
		}, arg3: true);
		menu.Items.Add(new Separator());
		action("导出完整备份", () =>
		{
			C.ExportFullBackup();
		}, arg3: true);
		action("恢复完整备份", () =>
		{
			C.RestoreFullBackup();
		}, arg3: true);
		menu.PlacementTarget = this;
		menu.IsOpen = true;
	}

	private void InitResizeRefresh()
	{
		sizeRefresh.Tick += (object s, EventArgs e) =>
		{
			sizeRefresh.Stop();
			ApplySizeRefresh();
		};
	}

	private void QueueSizeRefresh()
	{
		if (Tiles != null && !resizingPanel && !refreshingSize && (IsVisible || preparingView) && !sizeRefresh.IsEnabled)
		{
			sizeRefresh.Start();
		}
	}

	private void ApplySizeRefresh()
	{
		if (Tiles == null || resizingPanel || refreshingSize || (!IsVisible && !preparingView))
		{
			return;
		}
		refreshingSize = true;
		try
		{
			int num = BoardIconRules.Columns((Tiles.ActualWidth > 0.0) ? Tiles.ActualWidth : (Width - 104.0), C.Prefs.BoardIconSize, C.Prefs.BoardIconGap);
			if (iconsDirty || columns != num)
			{
				iconsDirty = false;
				columns = num;
				// 图标大小/间距变化会同时改变每页容量（行数），必须整重建：BuildForSize 重算 capacity，
				// Render 内会钳制 page，分页立即生效，不必等下次打开面板
				BuildForSize();
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			SetStatus("面板刷新未完成，请重新打开面板。");
		}
		finally
		{
			refreshingSize = false;
		}
	}

	internal void CheckResizeRefresh()
	{
		Open();
		string text = Search.Text;
		TextBox search = Search;
		UniformGrid tiles = Tiles;
		double[] array = new double[4] { 900.0, 1200.0, 920.0, 1260.0 };
		foreach (double width in array)
		{
			Width = width;
			Height = 620.0;
			UpdateLayout();
			QueueSizeRefresh();
			ApplySizeRefresh();
			UpdateLayout();
		}
		sizeRefresh.Stop();
		if (search != Search || tiles != Tiles || Search.Text != text)
		{
			throw new Exception("缩放不应重建搜索框或图标宿主");
		}
		Hide();
	}
}
