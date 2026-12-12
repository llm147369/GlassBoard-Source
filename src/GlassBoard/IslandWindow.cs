using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace GlassBoard;

// 灵动岛主窗口。继承 GlassWindow 复用毛玻璃底图（壁纸直读模糊）、材质与阴影管线。
// 三态：Collapsed（收起胶囊）/ Toast（短暂事件卡）/ Expanded（向下展开面板）。
// 关键行为：
//  - 收起/事件态用 WS_EX_NOACTIVATE + ShowActivated=false，被动提示绝不抢焦点；
//  - 展开态移除 NOACTIVATE 并激活，支持键盘导航；Esc 或点击外部收起；
//  - 进度变化只更新 UI，不改变模式；展开时事件不强制关闭面板（进列表）；
//  - 多显示器/DPI：工作区经 TransformFromDevice 换算；全屏应用按设置隐藏；
//  - 收起态内容全部按实际数据动态创建，无数据项不占任何布局空间。
public sealed class IslandWindow : GlassWindow
{
	public enum Mode { Hidden, Collapsed, Toast, Expanded }

	private const long WS_EX_NOACTIVATE = 0x08000000L;
	private const long WS_EX_TOOLWINDOW = 0x00000080L;
	private const long WS_EX_TOPMOST = 0x00000008L;
	private const int GWL_EXSTYLE = -20;
	private const int WM_MOUSEACTIVATE = 0x0021;

	private readonly Controller C;
	private IslandOptions O => C.Prefs.Island;
	private MusicEngine M => C.Music;

	private Mode mode = Mode.Hidden;
	private Mode modeBeforeHide = Mode.Collapsed;
	private bool draggingProgress;
	private bool suppressDeactivate;
	private bool wifiScanning;
	private bool btScanning;
// 文字/图标颜色按“实际渲染背景”自适应：true=背景偏亮用深色字，false=背景偏暗用浅色字??
private bool textLight = true;

// 收起态控件
private Grid collapsedRoot;
	private DockPanel collapsedStack;
	private Border coverBox;
	private TextBlock collapsedTitle;
	private Border bellBadge;
	private FrameworkElement equalizerBars;
	// 跳动条自愈看护：条被"点开→关闭"竞态弄丢或采集死亡时防抖重建；
	// sizeAnimStart 记录主过渡动画起始时刻，防动画令牌作废后 sizeAnimating 卡死（跳动条永久冻结）。
	private long lastEqHealTick;
	private long sizeAnimStart;
	private Border[] equalizerBarArr = new Border[7];
	private Ellipse[] eqCaps = new Ellipse[7];
	private double[] eqCap = new double[7];
	private double[] eqSpring = new double[7];
	private double[] eqVel = new double[7];
	private Path eqPath;
	private TextBlock collapsedSub;
	private Run collapsedDoneRun;
	private Run collapsedTodoRun;
	private string lastLyricText = "";
	private bool lyricTlDead;
	private Run collapsedMidRun;
	// 歌词同步锚点：锚定播放器位置 + 本地高精度时钟插值（GSMTC 轮询粒度太粗）
	private double lyricAnchorPos = -1.0;
	private DateTime lyricAnchorUtc = DateTime.MinValue;
	// 暂停冻结的歌词进度（无时间线秒表用；有时间线走 lyricAnchorPos 冻结）
	private double lyricPausedElapsed = 0.0;
	private DateTime lyricStartUtc = DateTime.MinValue;
	private string lastRealTrackKey = "";
	private bool lyricUntrusted;
	private TextBlock collapsedTime;
	private TextBlock collapsedDate;
	private TextBlock weatherText;
	private TextBlock refreshText;
	private DateTime lastClockTick = DateTime.MinValue;
	private DateTime lastSuggestionAt = DateTime.MinValue;
	private DateTime lastSuggestionPoolAt = DateTime.MinValue;
	private int suggestionIdx;
	private string[] suggestionPool = new string[0];
	private bool suggestTraced;
	// —— 灵动岛升级：收起态三段分区 / 铃铛徽标 / HUD / Toast 操作 / 番茄钟 ——
	private Ellipse bellDot;
	private Border toastReadBtn, toastMuteBtn;
	private Border hudBar;
	private TextBlock hudTitle, hudValue;
	private System.Windows.Controls.ProgressBar hudFill;
	private DispatcherTimer hudTimer;
	private double hudVolumeLast = -1.0;
	private DispatcherTimer focusTimer;
	private double focusRemainingSec;
	private string focusPreset = "专注";
	private DispatcherTimer hudPollTimer;
	private Border focusTile;
	private TextBlock focusStatus, focusName;
	private bool focusIsBreak;
	private System.Windows.Controls.Primitives.Popup focusPanel;
	private System.Windows.Controls.Slider focusSlider;
	private TextBlock focusPanelStatus;
	private FrameworkElement bellShell;
	private TextBlock focusChipText;
	private System.Windows.Controls.TextBox clipSearchBox;
	private string clipFilter = "";
	private HashSet<string> pinnedClips;
	private Border favBtn, sourceSwitchBtn;
	private List<string> musicFavs;
	private System.Windows.Controls.TextBox launcherBox;
	private Grid homePage;
	private TextBlock homeGreeting, homeMusicTitle, homeMusicArtist;
	private Border homePlayBtn;
	private Border homeMusicCard;
	private System.Windows.Controls.Image homeMusicCover;
	private Border homePrevBtn, homeNextBtn;
	private TextBlock homeWifiStatus, homeBtStatus, homeVolumeText, homeBrightnessText, homeFocusText;
	private StackPanel homeNotifStack, homeClipStack;

// —??事件??—??
private Border toastCard;
	private Border toastIcon;
	private TextBlock toastIconText;
	private Border toastViewBtn;
	private string notifFilter;
	private string toastFilterKey;
	private WrapPanel notifCats;
	private TextBlock toastApp;
	private TextBlock toastTitle;
	private TextBlock toastBody;

// —??展开??—??
private Grid expandedRoot;
	private StackPanel tabBar;
	private Grid pageHost;
	private Border closeBtn;
	private TextBlock pageHeading;
	private Border backBtn;
	private Border headerDivider;
	private Dictionary<int, Func<Brush, FrameworkElement>> tabIcons = new Dictionary<int, Func<Brush, FrameworkElement>>();

	private Grid musicPage, notificationsPage, clipboardPage, controlPage, wifiPage, btPage, notesPage;
	private Border clipToast;
	private int clipToastToken;
	private Border bigCover;
	private TextBlock musicTitle, musicArtist, musicStatus;
	private Slider progressSlider;
	private TextBlock positionText, durationText;
	private Border prevBtn, playBtn, nextBtn;
	private Grid musicProgressRow;
	private StackPanel musicButtonsRow;
	private StackPanel notifList, clipList;
	private Border wifiTile, btTile;
	private TextBlock wifiStatus, btStatus, wifiTileName, btTileName;
	private Border pcBatCard, mouseBatCard, kbBatCard;
	private TextBlock pcBatText, mouseBatText, kbBatText;
	private TextBlock outputLabel, controlNote;
	// 随手记：列表页 + 独立编辑页 + 查看页（与桌面小组件共用同一份 notes.json，两边编辑实时互通）
	private Grid noteEditPage, noteViewPage;
	private StackPanel noteList;
	private TextBox noteTitle, noteBody;
	private TextBlock noteStatus, editStatus, remindLabel;
	private Border remindPanel, saveBtn, editDelBtn;
	private TextBox remindCustom;
	private bool editingNotes;
	private NoteItem currentNote;
	private bool noteNewMode;
	private long pendingRemind = 0; // 新建模式下的提醒暂存（保存时写入新笔记）
	private string noteHeading = "随手记";
	private TextBlock noteViewTitle, noteViewBody;
	private TextBlock noteViewStatus;
	private int subBack = 3;

	// —— 文件暂存架 ——
	private Border shelfCard;
	private StackPanel shelfStack;
	private bool shelfDragActive;

	// —— 封面取色光晕 ——
private bool chromeShelfGlowState;
private bool collapsedContentDirty;
private System.Windows.Threading.DispatcherTimer adaptTimer;
private bool pagesDirty;
	private Border shelfGlowLayer;

	private TextBlock monChipCpu, monChipCpuVal, monChipMem, monChipMemVal;

	private Slider volumeSlider, brightnessSlider;
	private TextBlock volumeValue, brightnessValue;
	private Border volumeIconHost, brightnessIconHost, outputIconHost;
	private ComboBox outputCombo;
	private StackPanel networkList, btDeviceList;
	private PasswordBox passwordBox;
	private Border connectBtn;

	private readonly DispatcherTimer toastTimer;
	private readonly DispatcherTimer progressTimer;
	private readonly DispatcherTimer fullscreenTimer;
	private DispatcherTimer wallpaperRedo;

	private DateTime lastMusicTick;
	private string lastTrackKey = "";
	private bool lastPlaying;
	private bool expandEntrance;
	private string lastSessionKey = "";
	private ImageSource lastArtwork;
	private bool lowBatteryArmed = true;
	private int currentPage = -1;
	private bool volumeSyncing, brightnessSyncing;
	private bool _isClosed;
	// 显示桌面守护临时置顶标记：desktopRaised 为真时强制置顶（Win+D 免疫），
	// 平时跟随 O.AlwaysOnTop（默认不保持置顶，与其他窗口正常叠放）。
	private bool desktopRaised;
// 展开态高度随当前页面内容自适应；sizeAnimating 防止动画进行中被“无变化”判定提前终??
private double expandedHeight = 420.0;
	private double expandedWidth = 380.0;
	private bool sizeAnimating;
	// \u81ea\u9002\u5e94\u5bbd\u5ea6\u88c1\u526a\u6c60\uff1a\u5c4f\u5e55\u88c5\u4e0d\u4e0b\u65f6\u6309\u4f4e\u4f18\u5148\u7ea7\u6574\u4f53\u9690\u85cf\u82af\u7247\uff08weather \u2192 shelf \u2192 battery \u2192 monitor\uff09
	private List<FrameworkElement> _trimPool;

	private double animTargetW = double.NaN;
	private double animTargetH = double.NaN;
	private double animTargetL = double.NaN;
	private int syncToken;
// 丝滑过渡的代数令牌：新过渡开始即自增，旧过渡的完成回调凭令牌失效（防交错收尾）??
private int transitionToken;
	private bool backdropRetryArmed;
	private int backdropRetryAttempts;
	private DispatcherTimer backdropRetryTimer;
	// 控制页可见期间的轻量同步定时器：只在展开且停留在控制页时运行，收起/切页/隐藏立即停止（不影响使用速度）。
	private DispatcherTimer controlSyncTimer;
	private bool volumeMutedShown;
	// 展开态底图脏标记：收起期间若基类管线重捕（钩子/壁纸广播），展开区底图即被替换/过期，
	// 下次展开前必须重捕展开区域（含当时遮挡窗口的残留画面），否则残留随展开放大成"脏层"。
	private bool expandedBackdropStale = true;
	private string expandedBackdropSig = "";
	private string lastMaterialSig = "";
	// 三态裁决被动画守卫跳过时的待办登记：动画结束/被打断的 done 回调无条件补跑一次，
	// 任何路径（快速连点、中途 toast、改设置）最终都收敛到"展开面板后方无收起胶囊"。
	private bool pendingVisibilityEnforce;
	// 播放态宽度连续变化时的强制重烘节流：500ms 一次（材质一图到底——防抖只合并
	// 捕获请求，拉伸态不许成为常态）。
	private DateTime lastPlayForceBake = DateTime.MinValue;
	// —— 弹簧驱动展开/收回动画（Dynamic Island 无感形变引擎 v4）——
	// 窗口在动画全程锚定展开几何（矩形一步落位、动画期完全不动——透明窗口逐帧
	// resize 会被 DWM 每帧重合成，产生"收回一直抖"的闪烁）。"形状"=ShapeHost 容器的
	// 单一 Clip：Surface（玻璃 1:1 不缩放）、材质层、底图层、阴影、全部内容都在
	// ShapeHost 内，动画期每帧只改这一个 RoundedRect(w,h,r)——w/h/r 同相位弹簧插值，
	// 圆角从胶囊半径插值到面板半径；玻璃不缩放、LiveBlur 位图全程 1:1 锐利，Clip
	// 变化只触发布局系统外的重合成，不触发 Measure/Arrange。胶囊内容展开第一帧即
	// Collapsed，收回保持隐藏直到落位同帧出现（窗口一步落回胶囊尺寸：透明区消失、
	// 可见胶囊位置不变，零跳）。任何时刻最多一种内容可见，无叠影、无闪帧、无
	// 淡入淡出。物理积分逐帧（CompositionTarget.Rendering，质量 1，半隐式欧拉）：
	// 展开 k=260 c≈32.25 临界阻尼（零过冲）、收回 k=420 c≈41 临界阻尼——平滑放大
	// 缩小、先快后慢、落位干脆、无过冲无果冻回弹。中途反向继承弹簧速度与相位。
	private double springT;
	private double springV;
	private double springTarget = -1.0;
	private bool springActive;
	private bool springIsExpand;
	// 动画期暂停音乐进度 tick（进度条/进度文本是动态子树，动画期冻结、落位帧恢复）。
	private bool springResumeProgress;
	// 收回动画期间跳动条延后启动：Collapse() 里 RebuildCollapsed(true) 会触发
	// StartEqualizer（动画期每帧跑音频回调=帧预算浪费），FinishSpring 落位后补启动。
	private bool springPendingEq;
	// 预渲染阴影：玻璃层底下独立 Border，动画期不动它、永不摘除，消掉
	// DropShadowEffect 每帧光栅化开销。
	private Border shadowBorder;
	// 窗口布局脉冲计数：SizeChanged 触发一次 +1。FinishSpring 收尾段用它证明
	// "落位后布局次数=0"（精确落位前尺寸差 <0.5 不再赋值，收尾段零尺寸重排）。
	private int _sizeChangedPulse = 0;
	private double springW0, springW1, springH0, springH1, springL0, springL1;
	private double springTop;
	// 窗口锚定几何（R3：max(胶囊,面板)），动画期窗口矩形锚定它完全不动；
	// UpdateSpringVisuals 后段窗口插值从这里平滑过渡到胶囊几何，落位零跳。
	private double springAnchorW, springAnchorH, springAnchorL;
	private Action springOnDone;
	private System.Diagnostics.Stopwatch springSw;
	private int springFrames;
	private double springSumMs, springMaxMs;
	private TimeSpan springLastRt;
	public bool Expanded => mode == Mode.Expanded;
// 自愈看护用：窗口已被关闭（无法再 Show??
public bool IsClosedWindow => _isClosed;
	// 全屏策略主动隐藏（看护不得强行恢复）
	public bool HiddenByPolicy => mode == Mode.Hidden;

	public IslandWindow(Controller c) : base(20.0)
	{
		C = c;
		ShowActivated = false;
		// 计时器必须先??BuildUi 创建：BuildUi 末尾??ApplyStyle→CheckFullscreen 可能
// 触发 RestoreFromFullscreen→ShowCollapsed，??ShowCollapsed ??Stop 这些计时器??

toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
		toastTimer.Tick += (object s, EventArgs e) => { toastTimer.Stop(); CollapseFromToast(); };
		progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
		progressTimer.Tick += (object s, EventArgs e) => UpdateProgressTick();
		fullscreenTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		fullscreenTimer.Tick += (object s, EventArgs e) =>
		{
			CheckFullscreen();
			CheckForegroundCleanup();
		};
		// 音量 HUD 轮询：系统音量变化（键盘媒体键/其他软件）→ 弹出 HUD（2s 一次，开销可忽略）
		hudPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		hudPollTimer.Tick += (object s, EventArgs e) =>
		{
			HudPollVolume();
		};
		hudPollTimer.Start();
		// 监控页/芯片数值：MonitorService 每拍在 UI 线程回调刷新
		MonitorService.Updated += MonitorTick;
		// 天气/电量数据到达：收起态重建芯片并自适应宽度（冷启动数据晚到也能自动变宽）
		if (C.Weather != null)
		{
			C.Weather.Changed += OnDataChipRefresh;
		}
		BatteryCore.Changed += OnDataChipRefresh;
		BuildUi();
		SourceInitialized += OnSourceInitialized;
		SizeChanged += (object s, SizeChangedEventArgs e) =>
		{
			// 收回/展开布局动画期间每帧触发 SizeChanged；逐帧重建四层 Clip 几何是卡顿源。
			// 动画期跳过，done 回调（done2/doneGrow/steady done/aH.Completed）落位后统一补。
			_sizeChangedPulse++;
			if (!sizeAnimating)
			{
				RefreshClip();
			}
		};
		// 文件暂存架拖放：窗口级接收，收起/展开/Toast 三种形态均可拖入
		AllowDrop = true;
		DragEnter += OnShelfDragOver;
		DragOver += OnShelfDragOver;
		DragLeave += OnShelfDragLeave;
		Drop += OnShelfDrop;
		// 启动时清理暂存架：已不存在的文件自动消失（不落盘，下次启动自然不再显示）
		if (O.ShelfEnabled && O.ShelfPaths.Count > 0)
		{
			O.ShelfPaths.RemoveAll(delegate (string p)
			{
				try
				{
					return !System.IO.File.Exists(p);
				}
				catch
				{
					return true;
				}
			});
		}
// 音频采集回调：真实节奏驱动跳动条（构造期订阅，Closed 里退订）??

IslandAudio.AudioLevels += OnAudioLevels;
		// 展开态点击外部收起改为鼠标钩子驱动（不再依赖失焦）：Win+D 无鼠标点击，永不误收。
		// suppressDeactivate（GlassBoard 自己的设置窗口打开时置位）继续保护不收起。
		PanelDismissGuard.Track(this, () =>
		{
			if (mode == Mode.Expanded && !suppressDeactivate)
			{
				Store.Trace("ISLAND outside click");
				Collapse();
			}
		});
		// 显示桌面守护：AlwaysOnTop 关闭时，Win+D 会让 explorer 把桌面窗口抬到普通层顶部
		// 盖住小岛。注册后 DesktopCoverGuard 在桌面抬升期间临时置顶、恢复后复位。
		DesktopCoverGuard.Track(this, (bool raised) =>
		{
			desktopRaised = raised;
			ApplyTopmost();
		});
		PreviewKeyDown += (object s, KeyEventArgs e) =>
		{
			if (e.Key == Key.Escape && mode == Mode.Expanded)
			{
				Collapse();
				e.Handled = true;
			}
		};
		Closed += (object s, EventArgs e) =>
		{
			MonitorService.Updated -= MonitorTick;
			if (C.Weather != null)
			{
				C.Weather.Changed -= OnDataChipRefresh;
			}
			BatteryCore.Changed -= OnDataChipRefresh;
			MonitorService.Release();
			toastTimer.Stop();
			progressTimer.Stop();
			fullscreenTimer.Stop();
			if (hudTimer != null)
			{
				hudTimer.Stop();
			}
			if (hudPollTimer != null)
			{
				hudPollTimer.Stop();
			}
			if (focusTimer != null)
			{
				focusTimer.Stop();
			}
			IslandAudio.AudioLevels -= OnAudioLevels;
			StopEqualizer();
			_isClosed = true;
			Store.Trace("ISLAND window closed");
		};
	}

	// ———————————————————??构建 UI ———————————————————??
	private void BuildUi()
	{
// Transparent 背景参与命中测试（null 不参与）：否则点击收起条/展开面板的空白区??

// 会直接穿透到小岛下面的应????小岛失焦 ??Deactivated 误判为“点击外部”而自动收起??

collapsedRoot = new Grid { Background = Brushes.Transparent };
		// 内容居中容器：非播放态胶囊内容水平居中；播放态由 RebuildCollapsed 把
		// collapsedStack 拉满整条胶囊（封面贴左端、跳动条贴右端，中间留给歌词）。
		// 垂直保持 Center（收起态 24 高容器内居中）。收回动画期间文字位置由
		// UpdateSpringVisuals 的反向缩放钉在窗口顶部，不依赖这里的对齐方式。
		Grid collapsedCenter = new Grid
		{
			VerticalAlignment = VerticalAlignment.Center,
			// 内容内边距：收起态内容不再贴到窗口左右边缘（窗口宽度自适应后胶囊观感更协调）
			Margin = new Thickness(Math.Max(14.0, ModeCorner()), 0, Math.Max(14.0, ModeCorner()), 0)
		};
		collapsedStack = new DockPanel
		{
			LastChildFill = true,
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center
		};
		collapsedCenter.Children.Add(collapsedStack);
		collapsedRoot.Children.Add(collapsedCenter);
		// PreviewMouseLeftButtonDown：按下立即展开。收起态宽度自适应（音乐播放）时窗口逐 tick
		// 移动，MouseLeftButtonUp 依赖"按下与松开在同一位置命中"，窗口一动事件就丢，表现为"点击没反应"。
		collapsedRoot.PreviewMouseLeftButtonDown += (object s, MouseButtonEventArgs e) => Expand();
		collapsedRoot.Cursor = Cursors.Hand;

		// 展开面板（默认隐藏：收起态下必须不可见，否则会和收起态内容重叠）
		expandedRoot = new Grid { Visibility = Visibility.Collapsed, Background = Brushes.Transparent };
		expandedRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
		expandedRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		headerDivider = new Border { BorderThickness = new Thickness(0, 0, 0, 1), BorderBrush = LineBrush() };
		Grid.SetRow(headerDivider, 0);
		Grid headerGrid = new Grid();
		headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		tabBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 6, 0) };
		headerGrid.Children.Add(tabBar);
		closeBtn = IconButton(IslandIcons.Close(IconBrush(), 12), delegate { Collapse(); });
		closeBtn.Width = 26;
		closeBtn.Height = 26;
		closeBtn.CornerRadius = new CornerRadius(13);
		closeBtn.Margin = new Thickness(0, 0, 12, 0);
		Grid.SetColumn(closeBtn, 1);
		headerGrid.Children.Add(closeBtn);
		headerDivider.Child = headerGrid;
		expandedRoot.Children.Add(headerDivider);

		pageHost = new Grid { Margin = new Thickness(14, 6, 14, 14) };
		Grid.SetRow(pageHost, 1);
		expandedRoot.Children.Add(pageHost);

		homePage = BuildHomePage();
		musicPage = BuildMusicPage();
		notificationsPage = BuildNotificationsPage();
		clipboardPage = BuildClipboardPage();
		controlPage = BuildControlPage();
		wifiPage = BuildWifiPage();
		btPage = BuildBtPage();
		notesPage = BuildNotesPage();
		noteEditPage = BuildNoteEditPage();
		noteViewPage = BuildNoteViewPage();
		foreach (Grid page in new[] { homePage, musicPage, notificationsPage, clipboardPage, controlPage, wifiPage, btPage, notesPage, noteEditPage, noteViewPage })
		{
			page.Visibility = Visibility.Collapsed;
			pageHost.Children.Add(page);
		}
		pageHeading = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(56, 10, 24, 6), VerticalAlignment = VerticalAlignment.Top };
		pageHeading.Visibility = Visibility.Collapsed;
		pageHost.Children.Add(pageHeading);
		backBtn = IconButton(IslandIcons.Chevron(IconBrush(), 12), delegate { SetPage(subBack); });
		backBtn.Width = 26;
		backBtn.Height = 26;
		backBtn.CornerRadius = new CornerRadius(13);
		backBtn.Margin = new Thickness(14, 6, 0, 0);
		backBtn.HorizontalAlignment = HorizontalAlignment.Left;
		backBtn.VerticalAlignment = VerticalAlignment.Top;
		backBtn.Visibility = Visibility.Collapsed;
		pageHost.Children.Add(backBtn);

// 事件卡：图标 | 居中标题/内容 | 右侧“查看??

toastCard = new Border();
		Grid toastGrid = new Grid();
		toastGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		toastGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		toastGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		toastIcon = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 10, 0) };
		toastIconText = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
		toastIcon.Child = toastIconText;
		toastGrid.Children.Add(toastIcon);
		StackPanel toastTextStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
		toastApp = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Left };
		toastTitle = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Left, Margin = new Thickness(0, 1, 0, 0) };
		toastBody = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Left, MaxHeight = 20, Margin = new Thickness(0, 1, 0, 0) };
		toastTextStack.Children.Add(toastApp);
		toastTextStack.Children.Add(toastTitle);
		toastTextStack.Children.Add(toastBody);
		Grid.SetColumn(toastTextStack, 1);
		toastGrid.Children.Add(toastTextStack);
		toastViewBtn = TextButton("查看", delegate
		{
			toastTimer.Stop();
			// 「查看」直达来源应用：激活已运行窗口（或启动应用）→ 清掉该应用通知并收起；
			// 目标应用不可达时才回退到通知筛选页。
			string key = toastFilterKey;
			string aumid = key.StartsWith("name:", StringComparison.Ordinal) ? null : key;
			if (NotificationCenter.ActivateApp(aumid, toastApp.Text))
			{
				IslandNotifications.RemoveMatching(delegate (IslandNotification nn)
				{
					if (key.StartsWith("name:", StringComparison.Ordinal))
					{
						string name = key.Substring(5);
						return string.Equals(nn.AppName ?? "", name, StringComparison.OrdinalIgnoreCase);
					}
					return string.Equals(nn.Aumid ?? "", key, StringComparison.OrdinalIgnoreCase);
				});
				ShowCollapsed();
				return;
			}
			notifFilter = toastFilterKey;
			Expand(1);
		});
		toastViewBtn.VerticalAlignment = VerticalAlignment.Center;
		toastViewBtn.Margin = new Thickness(0, 0, 10, 0);
		Grid.SetColumn(toastViewBtn, 2);
		toastGrid.Children.Add(toastViewBtn);
		// 通知快捷操作（已读/静默该应用）——ToastActions 关闭时隐藏
		StackPanel toastActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
		toastReadBtn = TextButton("已读", delegate
		{
			toastTimer.Stop();
			string key = toastFilterKey;
			IslandNotifications.RemoveMatching(delegate (IslandNotification nn)
			{
				if (key.StartsWith("name:", StringComparison.Ordinal))
				{
					string name = key.Substring(5);
					return string.Equals(nn.AppName ?? "", name, StringComparison.OrdinalIgnoreCase);
				}
				return string.Equals(nn.Aumid ?? "", key, StringComparison.OrdinalIgnoreCase);
			});
			ShowCollapsed();
		});
		toastReadBtn.VerticalAlignment = VerticalAlignment.Center;
		toastActions.Children.Add(toastReadBtn);
		toastMuteBtn = TextButton("静默", delegate
		{
			toastTimer.Stop();
			string key = toastFilterKey;
			if (!O.MutedApps.Contains(key, StringComparer.OrdinalIgnoreCase))
			{
				O.MutedApps.Add(key.ToLowerInvariant());
				IslandSettings.Set(O);
			}
			ShowCollapsed();
		});
		toastMuteBtn.VerticalAlignment = VerticalAlignment.Center;
		toastMuteBtn.Margin = new Thickness(6, 0, 0, 0);
		toastActions.Children.Add(toastMuteBtn);
		toastGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetColumn(toastActions, 3);
		toastGrid.Children.Add(toastActions);
		toastCard.Child = toastGrid;
		toastCard.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			toastTimer.Stop();
			notifFilter = toastFilterKey;
Expand(1); // 点击事件卡→跳到该应用的筛选通知??

};
		toastCard.Cursor = Cursors.Hand;
		toastCard.Visibility = Visibility.Collapsed;
		Surface.Visibility = Visibility.Visible;

		// 音量/亮度 HUD：窗口内底部弹出的小条（HudEnabled 时可用，初始隐藏）
		hudBar = new Border
		{
			CornerRadius = new CornerRadius(14),
			Background = ChipBrush(),
			Padding = new Thickness(12, 6, 12, 6),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Bottom,
			Margin = new Thickness(0, 0, 0, 8),
			Visibility = Visibility.Collapsed
		};
		StackPanel hudRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		hudTitle = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		hudRow.Children.Add(hudTitle);
		hudFill = new System.Windows.Controls.ProgressBar { Width = 88, Height = 4, Minimum = 0, Maximum = 100, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = IconBrush() };
		hudRow.Children.Add(hudFill);
		hudValue = new TextBlock { FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
		hudRow.Children.Add(hudValue);
		hudBar.Child = hudRow;
		ContentGrid.Children.Add(hudBar);

		// 拖放反馈层：叠在玻璃面(Surface)之上、全部内容之下，只在 DragOver 期间显示；
		// 颜色跟随当前强调色 Accent。命中测试关闭，绝不挡点击。
		shelfGlowLayer = new Border
		{
			BorderBrush = new SolidColorBrush(IconPacks.AccentColor(O.Accent)),
			BorderThickness = new Thickness(2.5),
			IsHitTestVisible = false,
			Visibility = Visibility.Collapsed,
			Margin = new Thickness(1)
		};
		// 阴影预渲染 Border：玻璃层底下（ShapeHost 最底），BitmapCache 只栅格化一次。
		// 动画期不动它、永不摘除；DropShadow 外溢部分由 ShapeHost.Clip 自然裁切。
		shadowBorder = new Border
		{
			IsHitTestVisible = false,
			Margin = new Thickness(-8.0),
			CornerRadius = new CornerRadius(ModeCorner()),
			Effect = GlassWindow.BuildShadow(O == null ? 0.0 : Math.Max(0.0, Math.Min(1.0, O.ShadowStrength))),
			CacheMode = new BitmapCache(1.0)
		};
		ShapeHost.Children.Insert(0, shadowBorder);
		// 拖放光晕层：叠在玻璃面之上、全部内容之下（在形状容器内被同一 Clip 裁切）。
		int ccIdx = ShapeHost.Children.IndexOf(ContentGrid);
		ShapeHost.Children.Insert(ccIdx, shelfGlowLayer);

		ContentGrid.Children.Add(collapsedRoot);
		ContentGrid.Children.Add(toastCard);
		// v4：展开内容直接进 ContentGrid——全部层都在 ShapeHost 内被同一 Clip 裁切，
		// 无需独立裁剪容器。
		ContentGrid.Children.Add(expandedRoot);
		ApplyStyle(O);
	}

	// —??收起态内??—??
	// skipResize：收起动画开始前预重建内容用 true（只建内容不落位，窗口仍保持
	// 展开几何，新内容直接参与收缩动画）；常规路径 false（重建后按内容落位宽度）。
	private void RebuildCollapsed(bool skipResize = false)
	{
		collapsedStack.Children.Clear();
		_trimPool = new List<FrameworkElement>();
		collapsedTime = null;
		collapsedDate = null;
		weatherText = null;
		refreshText = null;
		bellBadge = null;
		bellDot = null;
		bellShell = null;
		focusChipText = null;
		bool light = LightTheme;
		Brush text = TextBrush;
		Brush muted = MutedBrush;
		double iconSize = O.IconSize;
		double gap = O.ItemGap;
		int layout = Math.Max(0, Math.Min(2, O.CollapsedLayout));
		bool playing = M != null && M.Playing;
		bool focusing = !playing && focusTimer != null && focusTimer.IsEnabled && focusRemainingSec > 0;
		// 三段分区胶囊（布局 0）：封面 | 主信息 ┊ 时钟/天气/电量芯片（细分隔线 + 独立底衬）；
		// 布局 1=极简；布局 2=信息优先（旧形态）。
		if (playing)
		{
			// Unified capsule shell: playing & idle share one dock layout
			// (same alignment, same margin, same width rule).
			collapsedStack.HorizontalAlignment = HorizontalAlignment.Center;
			collapsedStack.Margin = new Thickness(0);
		}
		else
		{
			StopEqualizer();
			if (layout == 0)
			{
				// 三段：时间块 ┊ 眼睛 ┊ 天气 电量 铃铛
				StackPanel timeStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
				collapsedTime = new TextBlock { Text = DateTime.Now.ToString("HH:mm"), FontSize = O.FontSize + 1.0, FontWeight = FontWeights.SemiBold, Foreground = text };
				collapsedDate = new TextBlock { Text = DateTime.Now.ToString("M月d日 ddd"), FontSize = Math.Max(10.0, O.FontSize - 3.0), Foreground = muted, Margin = new Thickness(0, 1, 0, 0) };
				timeStack.Children.Add(collapsedTime);
				timeStack.Children.Add(collapsedDate);
				if (focusing && layout != 0)
				{
					focusChipText = new TextBlock { Text = FormatFocusRemain(), FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = text, Margin = new Thickness(0, 1, 0, 0) };
					timeStack.Children.Add(focusChipText);
				}
				DockPanel.SetDock(timeStack, Dock.Left);
				collapsedStack.Children.Add(timeStack);
				// 眼睛紧贴时间右侧

				StackPanel right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
				bool first = true;
				if (focusing)
				{
					AddChipTo(right, ref first, FocusChip(gap));
				}
				AddChipTo(right, ref first, BellChip(iconSize, gap));
				// Budget trim: drop lowest-priority first (weather -> shelf -> battery -> monitor).
				List<FrameworkElement> extras = new List<FrameworkElement>();
				if (O.ShowMonitorChip)
				{
					FrameworkElement mc = MonitorChip(gap);
					if (mc != null)
					{
						extras.Add(mc);
					}
				}
				if (O.ShowBatteryChip)
				{
					extras.Add(CollapsedBatteryChip(iconSize, gap, muted));
				}
				if (O.ShelfEnabled && O.ShelfPaths.Count > 0)
				{
					extras.Add(ShelfChip(gap));
				}
				if (O.ShowWeatherChip && SafeWeather() != null && SafeWeather().Current != null)
				{
					extras.Add(CollapsedWeatherChip(gap));
				}
				StackPanel leftStack = collapsedStack.Children[0] as StackPanel;
				leftStack.Measure(new Size(double.PositiveInfinity, O.CollapsedHeight));
				double chipBudget = Math.Min(900.0, MonitorWorkArea().Width - 24.0) - 28.0 - leftStack.DesiredSize.Width - 28.0;
				for (int k = 0; k < extras.Count; k++)
				{
					AddChipTo(right, ref first, extras[k]);
					right.Measure(new Size(double.PositiveInfinity, O.CollapsedHeight));
				Store.Trace("ISLAND budget right=" + right.DesiredSize.Width + " budget=" + chipBudget + " left=" + leftStack.DesiredSize.Width);
				}
				DockPanel.SetDock(right, Dock.Right);
				collapsedStack.Children.Add(right);
				_trimPool = new List<FrameworkElement>();
				for (int k = extras.Count - 1; k >= 0; k--)
				{
					_trimPool.Add(extras[k]);
				}
			}
			else if (layout == 1)
			{
				// 极简：仅时间+日期（眼睛在时间右侧）
				StackPanel timeStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
				collapsedTime = new TextBlock { Text = DateTime.Now.ToString("HH:mm"), FontSize = O.FontSize + 1.0, FontWeight = FontWeights.SemiBold, Foreground = text };
				collapsedDate = new TextBlock { Text = DateTime.Now.ToString("M月d日 ddd"), FontSize = Math.Max(10.0, O.FontSize - 3.0), Foreground = muted, Margin = new Thickness(0, 1, 0, 0) };
				timeStack.Children.Add(collapsedTime);
				timeStack.Children.Add(collapsedDate);
				if (focusing && layout != 0)
				{
					focusChipText = new TextBlock { Text = FormatFocusRemain(), FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = text, Margin = new Thickness(0, 1, 0, 0) };
					timeStack.Children.Add(focusChipText);
				}
				DockPanel.SetDock(timeStack, Dock.Left);
				collapsedStack.Children.Add(timeStack);
			}
			else
			{
				// 信息优先（旧形态）：时间块 + 天气文本（眼睛在时间右侧）
				StackPanel timeStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
				collapsedTime = new TextBlock { Text = DateTime.Now.ToString("HH:mm"), FontSize = O.FontSize + 1.0, FontWeight = FontWeights.SemiBold, Foreground = text };
				collapsedDate = new TextBlock { Text = DateTime.Now.ToString("M月d日 ddd"), FontSize = Math.Max(10.0, O.FontSize - 3.0), Foreground = muted, Margin = new Thickness(0, 1, 0, 0) };
				timeStack.Children.Add(collapsedTime);
				timeStack.Children.Add(collapsedDate);
				if (focusing && layout != 0)
				{
					focusChipText = new TextBlock { Text = FormatFocusRemain(), FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = text, Margin = new Thickness(0, 1, 0, 0) };
					timeStack.Children.Add(focusChipText);
				}
				DockPanel.SetDock(timeStack, Dock.Left);
				collapsedStack.Children.Add(timeStack);

				WeatherSnapshot ws = SafeWeather();
				if (ws != null && ws.Current != null)
				{
					string desc = WeatherPresentation.Description(ws.Current.Code, ws.Current.Description);
					string wtext = ws.Current.Temperature.ToString("0") + "° " + desc;
					weatherText = new TextBlock { Text = wtext, FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(gap, 0, 0, 0), MaxWidth = 132, TextTrimming = TextTrimming.CharacterEllipsis };
					DockPanel.SetDock(weatherText, Dock.Right);
					collapsedStack.Children.Add(weatherText);
				}
			}
		}

		// 中部填充
		bool haveTitle = playing;
		if (haveTitle)
		{
			string sub = IslandLyrics.ActiveText;
			if (sub.Length == 0)
			{
				sub = string.IsNullOrEmpty(M.Artist) ? "" : M.Artist;
			}
			DockPanel mid = new DockPanel
			{
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(8, 0, 8, 0),
				// Unified capsule middle zone: cover docked left, equalizer docked
				// right, title fills the rest - equalizer keeps its natural width.
				MaxWidth = 300
			};
			double coverSize = Math.Min(96.0, Math.Max(28.0, (SnapTop() ? O.CollapsedHeight - 14.0 : O.CollapsedHeight) - 36.0));
			double coverRadius = Math.Min(O.CornerRadius, coverSize / 2.0);
			coverBox = new Border
			{
				Width = coverSize,
				Height = coverSize,
				CornerRadius = new CornerRadius(coverRadius),
				Margin = new Thickness(0, 0, 8, 0),
				VerticalAlignment = VerticalAlignment.Center,
				ClipToBounds = true
			};
			if (M.Artwork != null)
			{
				Image img = new Image { Source = M.Artwork, Stretch = Stretch.UniformToFill, Width = coverSize, Height = coverSize };
				img.Clip = new RectangleGeometry(new Rect(0, 0, coverSize, coverSize), coverRadius, coverRadius);
				coverBox.Child = img;
			}
			else
			{
				Brush placeholderBg = Brushes.Transparent;
				coverBox.Child = IslandIcons.MusicPlaceholder(text, placeholderBg, coverSize, coverRadius);
			}
			DockPanel.SetDock(coverBox, Dock.Left);
			mid.Children.Add(coverBox);
			StackPanel titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
			collapsedTitle = new TextBlock
			{
				Text = M.Title ?? "",
				FontSize = O.FontSize,
				FontWeight = FontWeights.Medium,
				Foreground = text,
				TextAlignment = O.MusicAlignCenter ? TextAlignment.Center : TextAlignment.Left,
				TextTrimming = TextTrimming.CharacterEllipsis
			};
			titleStack.Children.Add(collapsedTitle);
			collapsedSub = new TextBlock
			{
				FontSize = Math.Max(10.0, O.FontSize - 2.5),
				TextAlignment = O.MusicAlignCenter ? TextAlignment.Center : TextAlignment.Left,
				TextTrimming = TextTrimming.CharacterEllipsis,
				Margin = new Thickness(0, 1, 0, 0)
			};
			// Lyric runs: done (accent), mid (accent), todo (muted).
			collapsedDoneRun = new Run("");
			collapsedMidRun = new Run("");
			collapsedTodoRun = new Run("");
			Brush lyricBrush = string.IsNullOrEmpty(O.LyricColor)
				? (textLight ? new SolidColorBrush(Color.FromArgb(110, 60, 60, 70)) : new SolidColorBrush(Color.FromArgb(110, 190, 195, 210)))
				: new SolidColorBrush(IslandChrome.ParseColor(O.LyricColor, ""));
			Brush lyricActiveBrush = string.IsNullOrEmpty(O.LyricActiveColor)
				? new SolidColorBrush(IconPacks.AccentColor(O.Accent))
				: new SolidColorBrush(IslandChrome.ParseColor(O.LyricActiveColor, ""));
			collapsedDoneRun.Foreground = lyricActiveBrush;
			collapsedMidRun.Foreground = lyricActiveBrush;
			collapsedTodoRun.Foreground = lyricBrush;
			collapsedSub.Inlines.Add(collapsedDoneRun);
			collapsedSub.Inlines.Add(collapsedMidRun);
			collapsedSub.Inlines.Add(collapsedTodoRun);
			titleStack.Children.Add(collapsedSub);
			if (O.EqualizerEnabled)
			{
				equalizerBars = BuildEqualizer();
				equalizerBars.Margin = new Thickness(6, 0, 0, 0);
				DockPanel.SetDock(equalizerBars, Dock.Right);
				mid.Children.Add(equalizerBars);
				if (mode == Mode.Collapsed && !springPendingEq)
				{
					StartEqualizer();
				}
			}
			mid.Children.Add(titleStack);
			collapsedStack.Children.Add(mid);
		}
		else if (O.SuggestionEnabled)
		{
			// 中部填充：动态建议轮播（时间问候 + 天气建议 + 屏幕刷新率 + 今日随手记）
			suggestionPool = IslandSuggestions.Build(SafeWeather(), CurrentRefreshRate(), SafeNotes(), SafeUnread());
			lastSuggestionPoolAt = DateTime.Now;
			lastSuggestionAt = DateTime.Now;
			suggestionIdx = 0;
			string firstSuggestion = (suggestionPool.Length == 0) ? "" : suggestionPool[0];
			refreshText = new TextBlock { Text = firstSuggestion, FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = muted, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 };
			collapsedStack.Children.Add(refreshText);
		}
		collapsedStack.LastChildFill = haveTitle || refreshText != null;

		
		// 全部内容开关关闭或都没有有效数据：显示最小占位图标，避免出现空白胶囊
		if (collapsedStack.Children.Count == 0)
		{
			collapsedStack.Children.Add(IslandIcons.Gear(muted, iconSize));
			collapsedStack.LastChildFill = false;
		}
		if (!skipResize)
		{
			ResizeCollapsedToContent();
		}
		UpdateMonitorActive();
		collapsedContentDirty = false;
	}

	// 收起态宽度自适应：以设置宽度为基准，内容（角标数字/天气文本/专注倒计时）变多时
	// 自动加宽，上限 +160px；内容变少收回。轻量直接落位，不走长缩放动画。
	// 收起态实际需要的宽度（只算不改窗口）：供收起动画开始前一次算好目标矩形。
	// 收起态宽度自适应：以内容实际宽度为准（自定义宽度只作加宽上限基准），
	// 内容（角标数/天气文本/专注倒计时）变多自动加宽，变少自动收回。
	// 轻量直接落位，不走长缩放动画。
	// 收起态实际需要的宽度（只算不改窗口）：供收起动画开始前一次算好目标矩形。
	private double ComputeCollapsedWidth()
	{
		// 收起态宽度完全自适应内容：播放/非播放都按实际测量
		if (mode != Mode.Collapsed || collapsedStack == null || _isClosed)
		{
			return double.NaN;
		}
		return MeasureCollapsedWidth();
	}

	// 无模式守卫的测量版：ShowCollapsed 收起动画入口直接拿目标宽度
	private double MeasureCollapsedWidth()
	{
		// R1 尺寸预设化：播放态胶囊固定预设宽 340（与展开面板 380 差 ≤40px），
		// 不参与内容测量自适应——歌词/歌名超长由中部信息 MaxWidth=300 +
		// TextTrimming 省略号内部裁剪，任何数据变化都不许触发窗口宽变化。
		try
		{
			Rect wa = MonitorWorkArea();
			double pad = Math.Max(14.0, ModeCorner());
			collapsedStack.Measure(new Size(double.PositiveInfinity, O.CollapsedHeight));
			// Full content measured first, window width decided after. No fixed width, no cap squeezing.
			double need = Math.Ceiling(collapsedStack.DesiredSize.Width + pad * 2.0 + collapsedStack.Margin.Left + collapsedStack.Margin.Right);
			// Only when the screen cannot fit: hide lowest-priority chips whole (never clip half a chip).
			if (need > wa.Width - 24.0 && _trimPool != null)
			{
				for (int k = 0; k < _trimPool.Count; k++)
				{
					FrameworkElement el = _trimPool[k];
					if (el != null && el.Visibility == Visibility.Visible)
					{
						el.Visibility = Visibility.Collapsed;
						collapsedStack.Measure(new Size(double.PositiveInfinity, O.CollapsedHeight));
						need = Math.Ceiling(collapsedStack.DesiredSize.Width + pad * 2.0 + collapsedStack.Margin.Left + collapsedStack.Margin.Right);
						if (need <= wa.Width - 24.0)
						{
							break;
						}
					}
				}
			}
			return Math.Min(wa.Width - 24.0, Math.Max(96.0, need));
		}
		catch
		{
			return double.NaN;
		}
	}

	// 数据到达直达落位（无模式守卫）：RebuildCollapsed 尾部调用。冷启动（mode=Hidden）或
	// 收起态下天气/监控/通知数据异步到达时，内容已重建但窗口宽度必须同步落位——此前
	// AdaptiveCollapsedWidth 的 mode!=Collapsed 守卫在冷启动期把重测全丢弃，胶囊一直停在
	// "只有时间"的窄宽，直到用户手动展开收回一次才"长出"内容。展开/Toast 态跳过：
	// 面板在屏时不许把窗口拉成收起宽。
	private void ResizeCollapsedToContent()
	{
		if (_isClosed || collapsedStack == null)
		{
			return;
		}
		if (mode == Mode.Expanded || mode == Mode.Toast)
		{
			return;
		}
		RunAdaptWidth();
	}

private double CollapseTargetWidth()
	{
		double w = MeasureCollapsedWidth();
		return double.IsNaN(w) ? 320.0 : w;
	}

private void AdaptiveCollapsedWidth()
{
	// 收起态宽度完全自适应内容：无状态实现——每次调用现测目标宽度，
	// 变化 <2px 直接返回；否则 120ms 防抖合并连续调用，到时从当前值平滑动画到最新目标。
	// 无任何状态标志：动画被外部掐掉不会卡死，下次内容变化自然重新触发。
	if (mode != Mode.Collapsed || sizeAnimating || springActive || collapsedStack == null || _isClosed)
	{
		return;
	}
	// 播放态：歌词/标题逐 tick 变化，宽度必须与内容逐帧同步——动画期间窗口宽 < 内容宽
	// 会把右侧内容裁掉（用户反馈"有时候显示不全"），跳过防抖与动画直接到位。

	double target = ComputeCollapsedWidth();
	if (double.IsNaN(target) || Math.Abs(target - ActualWidth) < 2.0)
	{
		return;
	}
	if (adaptTimer == null)
	{
		adaptTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120.0) };
		adaptTimer.Tick += (object s, EventArgs e) =>
		{
			adaptTimer.Stop();
			RunAdaptWidth();
		};
	}
	adaptTimer.Stop();
	adaptTimer.Start();
}

private void RunAdaptWidth()
	{
		if (mode != Mode.Collapsed || collapsedStack == null || _isClosed || springActive || sizeAnimating)
		{
			return;
		}
		// 触发时重新现测：防抖窗口内的连续变化只落一次最终目标
		double target = ComputeCollapsedWidth();
		if (double.IsNaN(target) || Math.Abs(target - ActualWidth) < 2.0)
		{
			return;
		}

		BeginAnimation(WidthProperty, null);
		BeginAnimation(LeftProperty, null);
		Rect wa = MonitorWorkArea();
		double fromW = ActualWidth;
		double fromL = Left;
		double toL = wa.Left + (wa.Width - target) / 2.0;
		EasingFunctionBase ease = new SoftBezierEase { EasingMode = EasingMode.EaseOut };
		DoubleAnimation aW = new DoubleAnimation(fromW, target, TimeSpan.FromMilliseconds(200.0)) { From = fromW, EasingFunction = ease };
		DoubleAnimation aL = new DoubleAnimation(fromL, toL, TimeSpan.FromMilliseconds(200.0)) { From = fromL, EasingFunction = ease };
		aW.Completed += (object s, EventArgs e) =>
		{
			BeginAnimation(WidthProperty, null);
			BeginAnimation(LeftProperty, null);
			Width = target;
			Left = toL;
			RefreshClip();
			TraceLayerRects("adapt");
		};
		BeginAnimation(WidthProperty, aW);
		BeginAnimation(LeftProperty, aL);
		RefreshClip();
	}

	private void RunAdaptWidthInstant()
	{
		// R1 双守卫：弹簧动画期窗口锚定几何、普通过渡期 Width/Left 由动画持有——
		// 任何宽度直达都会撕开形变，两者任一进行中都不响应。
		if (springActive || sizeAnimating)
		{
			return;
		}
		double target = ComputeCollapsedWidth();
		if (double.IsNaN(target) || Math.Abs(target - ActualWidth) < 2.0)
		{
			return;
		}
		BeginAnimation(WidthProperty, null);
		BeginAnimation(LeftProperty, null);
		Rect wa = MonitorWorkArea();
		Width = target;
		Left = wa.Left + (wa.Width - target) / 2.0;
		RefreshClip();
		if (CurrentMaterial.LiveBlur)
		{
			// LiveBlur 100ms 循环按当前窗口矩形重烘，宽度连续变化时自带跟随重捕；
			// 此处不重复触发（否则与循环帧叠加成双份烘焙负载）。
			return;
		}
		// 宽度变化后旧烘焙图与窗口不同尺寸（已改为原尺寸锚定裁切显示，不再 Fill 拉伸）。
		// 防抖只合并捕获请求：宽度稳定 160ms 后按新宽重烘；
		// 播放态宽度连续变化时拉伸态不许成为常态——至少每 500ms 强制重烘一次，一图到底。
		if (M != null && M.Playing)
		{
			DateTime now = DateTime.UtcNow;
			if ((now - lastPlayForceBake).TotalMilliseconds >= 500.0)
			{
				lastPlayForceBake = now;
				Store.Trace("ISLAND play-force-bake w=" + target.ToString("0.#"));
				CaptureBackdropAllowDark();
				TraceLayerRects("play-bake");
				return; // 强制重烘已执行，本轮不再排防抖
			}
		}
		ScheduleBackdropRefresh(LightTheme, 160);
	}

	// 监控芯片托管（数据源 MonitorService）
	private void UpdateMonitorActive()
	{
		bool need = mode == Mode.Collapsed && O.ShowMonitorChip && Visibility == Visibility.Visible;
		MonitorService.SetActive("island", need);
	}


	// 监控芯片数值刷新（由 MonitorService.Updated 每拍驱动）
	private void MonitorTick()
	{
		try
		{
			if (monChipCpuVal != null)
			{
				monChipCpuVal.Text = string.Format("{0,3:0}%", MonitorService.CpuPercent);
				monChipMemVal.Text = string.Format("{0,3:0}%", MonitorService.MemPercent);
			}
		}
		catch (Exception ex)
		{
			Store.Trace("MON ui " + ex.Message);
		}
	}


	private FrameworkElement MonitorChip(double gap, double fsOverride = -1.0)
	{
		Border shell = ChipShell(new Thickness(gap, 0, 0, 0));
		StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		double fs = fsOverride > 0 ? fsOverride : Math.Max(10.0, O.FontSize - 1.5);
		// 数值用 Consolas 等宽 + %3d 定长格式（"--% 占位同为 4 字符）：CPU/内存刷新永不改变 chip 宽度，灵动岛不抖
		FontFamily mono = new FontFamily("Consolas");
		monChipCpu = new TextBlock { Text = "CPU", FontSize = fs, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		monChipCpuVal = new TextBlock { Text = " --%", FontSize = fs, FontFamily = mono, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		TextBlock sep = new TextBlock { Text = " · ", FontSize = fs, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		monChipMem = new TextBlock { Text = "内存", FontSize = fs, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		monChipMemVal = new TextBlock { Text = " --%", FontSize = fs, FontFamily = mono, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		row.Children.Add(monChipCpu);
		row.Children.Add(monChipCpuVal);
		row.Children.Add(sep);
		row.Children.Add(monChipMem);
		row.Children.Add(monChipMemVal);
		shell.Child = row;
		return shell;
	}

	// 监控页/芯片数值刷新（由 MonitorService.Updated 每拍驱动）


	// —— 三段分区芯片构建 ——
	// 芯片底衬：圆角半透明底 + hover 亮起（纯视觉，不拦截收起态点击展开）
	private Border ChipShell(Thickness margin)
	{
		Border b = new Border
		{
			CornerRadius = new CornerRadius(Math.Min(O.CornerRadius, 14.0)),
			Background = ChipBrush(),
			Padding = new Thickness(9, 3, 9, 3),
			VerticalAlignment = VerticalAlignment.Center,
			Margin = margin
		};
		b.MouseEnter += delegate
		{
			b.Background = new SolidColorBrush(textLight ? Color.FromArgb(64, 0, 0, 0) : Color.FromArgb(82, 255, 255, 255));
		};
		b.MouseLeave += delegate
		{
			b.Background = ChipBrush();
		};
		return b;
	}

	// 专注芯片（收起态无音乐时显示专注倒计时；图标由 FormatFocusRemain 自带 ??/?）
	private FrameworkElement FocusChip(double gap)
	{
		Border shell = ChipShell(new Thickness(gap, 0, 0, 0));
		StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		focusChipText = new TextBlock { Text = FormatFocusRemain(), FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		row.Children.Add(focusChipText);
		shell.Child = row;
		return shell;
	}

	private string FormatFocusRemain()
	{
		int m = (int)(Math.Max(0, focusRemainingSec) / 60.0);
		int s = (int)(Math.Max(0, focusRemainingSec) % 60.0);
		return (focusIsBreak ? "? " : "?? ") + m.ToString("00") + ":" + s.ToString("00");
	}

		// 段间细分隔线
	private FrameworkElement SegmentDivider()
	{
		Border d = new Border { Width = 1.0, Height = 18.0, Margin = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
		d.Background = textLight ? (Brush)new SolidColorBrush(Color.FromArgb(46, 0, 0, 0)) : (Brush)new SolidColorBrush(Color.FromArgb(54, 255, 255, 255));
		return d;
	}

	private void AddChipTo(StackPanel host, ref bool first, FrameworkElement chip)
	{
		// 隐藏的芯片（如无通知时的铃铛）不占位、不加分割线、不消费 first——
		// 否则可见芯片前会残留一根“孤儿”分割线。
		if (chip.Visibility == Visibility.Collapsed)
		{
			return;
		}
		first = false;
		host.Children.Add(chip);
	}

	private FrameworkElement CollapsedTimeChip(double gap)
	{
		Border shell = ChipShell(new Thickness(gap, 0, 0, 0));
		StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		collapsedTime = new TextBlock { Text = DateTime.Now.ToString("HH:mm"), FontSize = O.FontSize + 1.0, FontWeight = FontWeights.SemiBold, Foreground = TextBrush };
		collapsedDate = new TextBlock { Text = DateTime.Now.ToString("M月d日 ddd"), FontSize = Math.Max(10.0, O.FontSize - 3.0), Foreground = MutedBrush, Margin = new Thickness(5, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
		row.Children.Add(collapsedTime);
		row.Children.Add(collapsedDate);
		shell.Child = row;
		return shell;
	}

	private FrameworkElement CollapsedWeatherChip(double gap)
	{
		WeatherSnapshot ws = SafeWeather();
		string desc = WeatherPresentation.Description(ws.Current.Code, ws.Current.Description);
		string wtext = ws.Current.Temperature.ToString("0") + "° " + desc;
		Border shell = ChipShell(new Thickness(gap, 0, 0, 0));
		StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		weatherText = new TextBlock { Text = wtext, FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = TextBrush, Margin = new Thickness(2, 0, 0, 0), MaxWidth = 132, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
		row.Children.Add(weatherText);
		shell.Child = row;
		return shell;
	}

	private FrameworkElement CollapsedBatteryChip(double iconSize, double gap, Brush muted)
	{
		Border shell = ChipShell(new Thickness(gap, 0, 0, 0));
		StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		BatteryCore.BatteryState s = BatteryCore.Current;
		double level = s.PcLevel.HasValue ? s.PcLevel.Value : -1.0;
		bool charging = s.PcCharging == true;
		bool low = level >= 0 && !charging && level <= O.LowBatteryThreshold;
		// 充电：外壳/填充绿色、闪电用对比色；低电量：橙色。常态跟随主题前景色。
		Brush batteryBrush = charging ? new SolidColorBrush(Color.FromRgb(64, 200, 120)) : (low ? new SolidColorBrush(Color.FromRgb(255, 150, 60)) : IconBrush());
		Brush boltBrush = charging ? (textLight ? (Brush)new SolidColorBrush(Color.FromArgb(220, 30, 40, 34)) : (Brush)new SolidColorBrush(Color.FromArgb(235, 255, 255, 255))) : muted;
		row.Children.Add(IslandIcons.Battery(level >= 0 ? level : (double?)null, charging, batteryBrush, boltBrush, Math.Max(12.0, O.FontSize + 1)));
		TextBlock t = new TextBlock { Text = level >= 0 ? ((int)Math.Round(level) + "%") : "", FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = batteryBrush, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
		row.Children.Add(t);
		shell.Child = row;
		// 电源动效（ChargeAnim）：仅电池图标柔和呼吸，不闪烁整个芯片底衬
		if (O.ChargeAnim && charging)
		{
			FrameworkElement iconEl = row.Children[0] as FrameworkElement;
			if (iconEl != null)
			{
				DoubleAnimation pulse = new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(1300)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
				iconEl.BeginAnimation(OpacityProperty, pulse);
			}
		}
		return shell;
	}

	private FrameworkElement BellChip(double iconSize, double gap)
	{
		// 通知图标：只保留圆形底（无 ChipShell 长方形圆角外壳），未读时显示铃铛+红点
		Grid badgeGrid = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(gap, 0, 0, 0), Visibility = Visibility.Collapsed };
		bellBadge = new Border
		{
			Width = 28,
			Height = 28,
			CornerRadius = new CornerRadius(14),
			Background = ChipBrush()
		};
		bellShell = badgeGrid; // UpdateBellBadge 通过 bellShell 控制整个 chip（含占位）显隐
		bellBadge.MouseEnter += delegate
		{
			bellBadge.Background = new SolidColorBrush(textLight ? Color.FromArgb(64, 0, 0, 0) : Color.FromArgb(82, 255, 255, 255));
		};
		bellBadge.MouseLeave += delegate
		{
			bellBadge.Background = ChipBrush();
		};
		bellDot = new Ellipse
		{
			Width = 7,
			Height = 7,
			Fill = new SolidColorBrush(Color.FromRgb(230, 70, 70)),
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0, 4, 4, 0),
			Visibility = Visibility.Collapsed
		};
		Grid bellInner = new Grid();
		bellInner.Children.Add(IslandIcons.Bell(IconBrush(), 14.0));
		bellInner.Children.Add(bellDot);
		bellBadge.Child = bellInner;
		badgeGrid.Children.Add(bellBadge);
		UpdateBellBadge();
		return badgeGrid;
	}

	private void UpdateBellBadge()
	{
		int unread = SafeUnread();
		// 无通知时整个铃铛芯片隐藏（用户要求：没有通知就不要显示通知图标）
		if (bellShell != null)
		{
			bellShell.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
		}
		if (bellDot != null)
		{
			bellDot.Visibility = (O.NotifyArrivalStyle != 2 && unread > 0) ? Visibility.Visible : Visibility.Collapsed;
		}
		// 内容重建后宽度立即直达落位：AdaptiveCollapsedWidth 在非播放态走 120ms 防抖
		// +200ms 动画，期间新内容宽 > 窗口宽会被 ContentGrid.Clip 裁掉右侧（用户反馈
		// "内存右边被裁剪"正是这个瞬态）。RunAdaptWidthInstant 自带 mode 守卫与
		// 播放态 500ms 强制重烘节流，直接调用即安全。
		AdaptiveCollapsedWidth();
	}

	// —— 音量/亮度 HUD ——
	// 岛内弹出小条：HudEnabled 关闭时不显示；重复调用刷新倒计时；HudDurationSec 后淡出。
	private void ShowHud(string title, double pct, string value)
	{
		try
		{
			if (!O.HudEnabled || _isClosed || hudBar == null)
			{
				return;
			}
			hudTitle.Text = title;
			hudValue.Text = value;
			hudFill.Value = Math.Max(0, Math.Min(100, pct));
			hudBar.BeginAnimation(OpacityProperty, null);
			hudBar.Opacity = 1.0;
			hudBar.Visibility = Visibility.Visible;
			if (hudTimer == null)
			{
				hudTimer = new DispatcherTimer();
				hudTimer.Tick += delegate
				{
					hudTimer.Stop();
					DoubleAnimation fade = new DoubleAnimation(hudBar.Opacity, 0.0, TimeSpan.FromMilliseconds(280));
					fade.Completed += delegate
					{
						if (hudBar != null)
						{
							hudBar.Visibility = Visibility.Collapsed;
						}
					};
					hudBar.BeginAnimation(OpacityProperty, fade);
				};
			}
			hudTimer.Stop();
			hudTimer.Interval = TimeSpan.FromSeconds(O.HudDurationSec);
			hudTimer.Start();
		}
		catch
		{
		}
	}

	// 系统音量轮询：与滑杆拖动互不干扰（拖动期间由滑杆自己弹 HUD）
	private void HudPollVolume()
	{
		try
		{
			if (!O.HudEnabled)
			{
				return;
			}
			if (volumeSlider != null && (volumeSlider.IsMouseCaptureWithin || volumeSlider.IsKeyboardFocusWithin))
			{
				hudVolumeLast = -1.0;
				return;
			}
			if (!AudioCore.TryGetVolume(out float v, out bool muted))
			{
				return;
			}
			double cur = muted ? -1.0 : Math.Round(v * 100.0);
			if (hudVolumeLast >= 0.0 && Math.Abs(cur - hudVolumeLast) > 0.6)
			{
				ShowHud("?? 音量", cur, muted ? "静音" : ((int)cur).ToString());
			}
			hudVolumeLast = cur;
		}
		catch
		{
		}
	}

		// —— 文件暂存架 ——
	// 窗口级拖放：收起/展开/Toast 三形态均可拖入；只存路径引用，绝不复制文件本体。
	private int boardDragPinCount;

	// 大面板拖拽期间：岛临时置顶，保证拖拽指针能到达岛（大面板是全屏置顶窗，
	// 岛默认非置顶会被盖住导致 DragOver 永远不触发）。拖拽结束后恢复原置顶策略。
	public void BeginBoardDragPin()
	{
		boardDragPinCount++;
		if (IsVisible)
		{
			Topmost = true;
		}
	}

	public void EndBoardDragPin()
	{
		if (boardDragPinCount > 0)
		{
			boardDragPinCount--;
		}
		if (boardDragPinCount <= 0 && IsVisible)
		{
			ApplyTopmost();
		}
	}

	// 暂存架接受的拖放格式：外部文件（FileDrop）+ 大面板内部条目（Entries/Entry）。
	// DragOver 判定与 Drop 解析共用同一判断，避免“光标可放、松手没反应”。
	private bool ShelfAccepts(IDataObject data)
	{
		if (data == null)
		{
			return false;
		}
		return data.GetDataPresent(DataFormats.FileDrop)
			|| data.GetDataPresent("GlassBoard.Entries")
			|| data.GetDataPresent("GlassBoard.Entry");
	}

	private void OnShelfDragOver(object sender, DragEventArgs e)
	{
		try
		{
			bool hasFiles = ShelfAccepts(e.Data);
			if (!O.ShelfEnabled || !hasFiles)
			{
				e.Effects = DragDropEffects.None;
				e.Handled = true;
				if (!shelfDragActive)
				{
					Store.Trace("SHELF drag rejected: shelfEnabled=" + O.ShelfEnabled + " fileDrop=" + hasFiles);
				}
				return;
			}
			e.Effects = DragDropEffects.Copy;
			e.Handled = true;
			if (!shelfDragActive)
			{
				shelfDragActive = true;
				SetShelfDragGlow(true);
				Store.Trace("SHELF drag accepted (enter/over)");
			}
		}
		catch
		{
		}
	}

	private void OnShelfDragLeave(object sender, DragEventArgs e)
	{
		SetShelfDragGlow(false);
	}

	// 拖入反馈：岛面描边强调色高亮；仅在 DragOver 期间显示，离开/放下后隐藏
	private void SetShelfDragGlow(bool on)
	{
		if (shelfGlowLayer == null)
		{
			shelfDragActive = false;
			return;
		}
		if (on)
		{
			shelfGlowLayer.BorderBrush = new SolidColorBrush(IconPacks.AccentColor(O.Accent));
			shelfGlowLayer.Visibility = Visibility.Visible;
		}
		else
		{
			shelfDragActive = false;
			shelfGlowLayer.Visibility = Visibility.Collapsed;
		}
	}

	private void OnShelfDrop(object sender, DragEventArgs e)
	{
		try
		{
			shelfDragActive = false;
			SetShelfDragGlow(false);
			if (!O.ShelfEnabled || !ShelfAccepts(e.Data))
			{
				return;
			}
			// 三种格式统一取路径：FileDrop（外部）优先，其次大面板 Entries/Entry。
			// 解析逻辑与 BoardWindow.DraggedEntries 保持一致的格式名与类型。
			List<string> dropped = new List<string>();
			if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files != null)
			{
				dropped.AddRange(files);
			}
			else if (e.Data.GetDataPresent("GlassBoard.Entries") && e.Data.GetData("GlassBoard.Entries") is string[] entries && entries != null)
			{
				dropped.AddRange(entries);
			}
			else if (e.Data.GetDataPresent("GlassBoard.Entry") && e.Data.GetData("GlassBoard.Entry") is string single && !string.IsNullOrWhiteSpace(single))
			{
				dropped.Add(single);
			}
			if (dropped.Count > 0)
			{
				Store.Trace("SHELF drop: files=" + dropped.Count);
				AddShelfPaths(dropped);
			}
			e.Handled = true;
		}
		catch
		{
		}
	}

	private void AddShelfPaths(IEnumerable<string> paths)
	{
		if (!O.ShelfEnabled || paths == null)
		{
			return;
		}
		bool changed = false;
		foreach (string raw in paths)
		{
			if (string.IsNullOrWhiteSpace(raw))
			{
				continue;
			}
			string full;
			try
			{
				full = System.IO.Path.GetFullPath(raw);
			}
			catch
			{
				continue;
			}
			if (!System.IO.File.Exists(full))
			{
				continue;
			}
			bool dup = false;
			foreach (string p in O.ShelfPaths)
			{
				if (string.Equals(p, full, StringComparison.OrdinalIgnoreCase))
				{
					dup = true;
					break;
				}
			}
			if (dup)
			{
				continue;
			}
			if (O.ShelfPaths.Count >= 12)
			{
				ShowToast("暂存架", "暂存架已满", "先移除一些文件再继续添加。", null);
				return;
			}
			O.ShelfPaths.Add(full);
			changed = true;
		}
		if (changed)
		{
			C.Save();
			RebuildShelfUi();
			Store.Trace("SHELF added: total=" + O.ShelfPaths.Count);
		}
	}

	private void RebuildShelfUi()
	{
		if (shelfCard != null)
		{
			shelfCard.Visibility = (O.ShelfEnabled && O.ShelfPaths.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
			if (shelfStack != null)
			{
				shelfStack.Children.Clear();
				foreach (string path in O.ShelfPaths)
				{
					FrameworkElement item = ShelfItem(path);
					if (item != null)
					{
						shelfStack.Children.Add(item);
					}
				}
			}
		}
		// 收起态芯片显隐只由重建时的 O.ShelfPaths.Count 决定——与岛上其他状态变更
		// 走同一条重建路径，不再戳字段引用（字段与视觉树实例会脱节）。
		RebuildCollapsed();
		if (mode == Mode.Expanded && currentPage == -1)
		{
			SyncExpandedSize();
		}
		AdaptiveCollapsedWidth();
	}

	// 展开首页的暂存架区域：标题 + 文件条目横排；无文件时整卡隐藏
	private Border BuildShelfCard()
	{
		Border card = new Border
		{
			CornerRadius = new CornerRadius(14),
			Background = CardBrush(),
			Padding = new Thickness(12, 8, 12, 8),
			Margin = new Thickness(0, 0, 0, 10)
		};
		StackPanel sp = new StackPanel();
		sp.Children.Add(new TextBlock { Text = "暂存架", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, Margin = new Thickness(0, 0, 0, 6) });
		shelfStack = new StackPanel { Orientation = Orientation.Horizontal };
		sp.Children.Add(shelfStack);
		card.Child = sp;
		shelfCard = card;
		return card;
	}

	// 收起态数量芯片：有文件才显示（无文件不占位，AddChipTo 由 Visibility 控制）
	private FrameworkElement ShelfChip(double gap)
	{
		Border shell = ChipShell(new Thickness(gap, 0, 0, 0));
		StackPanel row = new StackPanel { Orientation = Orientation.Horizontal };
		row.Children.Add(IslandIcons.Paperclip(IconBrush(), Math.Max(11.0, O.FontSize - 1.5)));
		TextBlock chipText = new TextBlock { Text = O.ShelfPaths.Count.ToString(), FontSize = Math.Max(10.0, O.FontSize - 1.5), Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0) };
		row.Children.Add(chipText);
		shell.Child = row;
		Store.Trace("SHELF chip built: count=" + O.ShelfPaths.Count);
		shell.Visibility = (O.ShelfEnabled && O.ShelfPaths.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
		return shell;
	}

	private FrameworkElement ShelfItem(string path)
	{
		try
		{
			string name = System.IO.Path.GetFileName(path);
			Border item = new Border
			{
				CornerRadius = new CornerRadius(8),
				Background = ChipBrush(),
				Padding = new Thickness(7, 4, 7, 4),
				Margin = new Thickness(2),
				Cursor = Cursors.Hand,
				ToolTip = path
			};
			StackPanel row = new StackPanel { Orientation = Orientation.Horizontal };
			Image iconImage = new Image { Width = 18, Height = 18, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
			ImageSource cachedIcon = Native.IconCached(path);
			if (cachedIcon != null)
			{
				iconImage.Source = cachedIcon;
			}
			else
			{
				// IconCached 只查内存缓存、未命中返回 null——未预热过的文件先挂 ?? 兜底，
				// 同时在后台线程真实提取；拿到后回 UI 线程换图。元素被重建/移除时静默丢弃。
				TextBlock fallbackIcon = new TextBlock { Text = "??", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
				row.Children.Add(fallbackIcon);
				Task.Run(delegate
				{
					try
					{
						ImageSource extracted = Native.Icon(path);
						if (extracted == null)
						{
							return;
						}
						Dispatcher.BeginInvoke(new Action(delegate
						{
							if (ReferenceEquals(iconImage.Parent, row) && row.Parent != null && !ReferenceEquals(iconImage.Source, extracted))
							{
								iconImage.Source = extracted;
								row.Children.Remove(fallbackIcon);
							}
						}));
					}
					catch
					{
					}
				});
			}
			row.Children.Add(iconImage);
			row.Children.Add(new TextBlock { Text = name, FontSize = 11, Foreground = TextBrush, MaxWidth = 110, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
			item.Child = row;
			bool down = false;
			Point downPos = default(Point);
			item.MouseLeftButtonDown += (object o, MouseButtonEventArgs e) =>
			{
				if (e.ClickCount >= 2)
				{
					down = false;
					OpenShelfPath(path);
					e.Handled = true;
					return;
				}
				down = true;
				downPos = e.GetPosition(null);
			};
			item.MouseMove += (object o, MouseEventArgs e) =>
			{
				if (!down)
				{
					return;
				}
				if (e.LeftButton != MouseButtonState.Pressed)
				{
					down = false;
					return;
				}
				Point cur = e.GetPosition(null);
				if (Math.Abs(cur.X - downPos.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(cur.Y - downPos.Y) < SystemParameters.MinimumVerticalDragDistance)
				{
					return;
				}
				down = false;
				DragDrop.DoDragDrop(item, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy);
				// 默认保留在架上；按住 Ctrl 拖出则移除
				if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
				{
					RemoveShelfPath(path);
				}
			};
			ContextMenu menu = new ContextMenu();
			MenuItem miOpen = new MenuItem { Header = "打开" };
			miOpen.Click += delegate { OpenShelfPath(path); };
			MenuItem miLocate = new MenuItem { Header = "在资源管理器中定位" };
			miLocate.Click += delegate
			{
				try
				{
					Process.Start("explorer.exe", "/select,\"" + path + "\"");
				}
				catch
				{
				}
			};
			MenuItem miRm = new MenuItem { Header = "从架上移除" };
			miRm.Click += delegate { RemoveShelfPath(path); };
			MenuItem miClear = new MenuItem { Header = "清空暂存架" };
			miClear.Click += delegate { ClearShelf(); };
			menu.Items.Add(miOpen);
			menu.Items.Add(miLocate);
			menu.Items.Add(new Separator());
			menu.Items.Add(miRm);
			menu.Items.Add(miClear);
			item.ContextMenu = menu;
			return item;
		}
		catch
		{
			return null;
		}
	}

	private void OpenShelfPath(string path)
	{
		try
		{
			Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
		}
		catch
		{
		}
	}

	private void RemoveShelfPath(string path)
	{
		O.ShelfPaths.RemoveAll((string p) => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
		C.Save();
		RebuildShelfUi();
	}

	private void ClearShelf()
	{
		if (O.ShelfPaths.Count == 0)
		{
			return;
		}
		O.ShelfPaths.Clear();
		C.Save();
		RebuildShelfUi();
	}


// —— 番茄钟 ——
	// 专注面板：从首页专注磁贴弹出（不再藏在设置里）——选时长后开始/停止，一键直达。
	private void OpenFocusPanel()
	{
		if (focusPanel == null)
		{
			focusPanel = new System.Windows.Controls.Primitives.Popup
			{
				PlacementTarget = this,
				Placement = System.Windows.Controls.Primitives.PlacementMode.Center,
				StaysOpen = false,
				AllowsTransparency = true,
				PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade
			};
			Border panel = new Border
			{
				CornerRadius = new CornerRadius(16),
				Background = CardBrush(),
				Padding = new Thickness(16, 14, 16, 12),
				MinWidth = 240,
				Effect = IslandChrome.Shadow(O)
			};
			StackPanel sp = new StackPanel();
			TextBlock title = new TextBlock { Text = "?? 专注", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush };
			sp.Children.Add(title);
			focusPanelStatus = new TextBlock { Text = "", FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 4, 0, 2) };
			sp.Children.Add(focusPanelStatus);
			TextBlock lenLabel = new TextBlock { FontSize = 11, Foreground = TextBrush, Margin = new Thickness(0, 6, 0, 0) };
			sp.Children.Add(lenLabel);
			focusSlider = new System.Windows.Controls.Slider
			{
				Minimum = 5,
				Maximum = 90,
				TickFrequency = 5,
				IsSnapToTickEnabled = true,
				Value = Math.Max(5, Math.Min(90, O.FocusMinutes)),
				Margin = new Thickness(0, 2, 0, 8)
			};
			focusSlider.ValueChanged += delegate
			{
				lenLabel.Text = "时长：" + (int)focusSlider.Value + " 分钟";
			};
			lenLabel.Text = "时长：" + (int)focusSlider.Value + " 分钟";
			sp.Children.Add(focusSlider);
			// 休息时长（专注结束后自动休息倒计时）
			TextBlock breakLabel = new TextBlock { FontSize = 11, Foreground = TextBrush, Margin = new Thickness(0, 4, 0, 0) };
			sp.Children.Add(breakLabel);
			System.Windows.Controls.Slider breakSlider = new System.Windows.Controls.Slider
			{
				Minimum = 1,
				Maximum = 30,
				TickFrequency = 1,
				IsSnapToTickEnabled = true,
				Value = Math.Max(1, Math.Min(30, O.BreakMinutes)),
				Margin = new Thickness(0, 2, 0, 6)
			};
			breakSlider.ValueChanged += delegate
			{
				breakLabel.Text = "休息时长：" + (int)breakSlider.Value + " 分钟";
			};
			breakLabel.Text = "休息时长：" + (int)breakSlider.Value + " 分钟";
			sp.Children.Add(breakSlider);
			// 结束提醒方式：一行小按钮切换（Popup 内不用 ComboBox，避免下拉与 StaysOpen 冲突）
			StackPanel alertRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
			TextBlock alertLabel = new TextBlock { Text = "结束提醒：", FontSize = 11, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
			alertRow.Children.Add(alertLabel);
			int[] alertSel = { Math.Max(0, Math.Min(3, O.FocusEndAlert)) };
			string[] alertNames = { "通知", "声音", "两者", "不提醒" };
			Border[] alertBtns = new Border[4];
			for (int ai = 0; ai < alertNames.Length; ai++)
			{
				int idx = ai;
				TextBlock atb = new TextBlock { Text = alertNames[ai], FontSize = 11, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
				Border ab = new Border
				{
					Child = atb,
					Padding = new Thickness(4, 2, 4, 2),
					CornerRadius = new CornerRadius(4)
				};
				ab.MouseLeftButtonUp += delegate
				{
					alertSel[0] = idx;
					for (int j = 0; j < 4; j++)
					{
						TextBlock jtb = (TextBlock)alertBtns[j].Child;
						jtb.FontWeight = alertSel[0] == j ? FontWeights.Bold : FontWeights.Normal;
						jtb.TextDecorations = alertSel[0] == j ? TextDecorations.Underline : null;
					}
				};
				ab.Margin = new Thickness(8, 0, 0, 0);
				alertBtns[ai] = ab;
				if (alertSel[0] == ai)
				{
					atb.FontWeight = FontWeights.Bold;
					atb.TextDecorations = TextDecorations.Underline;
				}
				alertRow.Children.Add(ab);
			}
			sp.Children.Add(alertRow);
			StackPanel btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
			Border cancelBtn = TextButton("取消", delegate
			{
				if (focusPanel != null)
				{
					focusPanel.IsOpen = false;
				}
			});
			Border startBtn = TextButton("开始专注", delegate
			{
				try
				{
					O.FocusMinutes = (int)focusSlider.Value;
					O.BreakMinutes = (int)breakSlider.Value;
					O.FocusEndAlert = alertSel[0];
					IslandSettings.Set(O);
				}
				catch (Exception ex)
				{
					Store.LogError("IslandWindow.OpenFocusPanel", ex);
				}
				if (focusPanel != null)
				{
					focusPanel.IsOpen = false;
				}
				ToggleFocus();
			});
			Border stopBtn = TextButton("停止", delegate
			{
				if (focusPanel != null)
				{
					focusPanel.IsOpen = false;
				}
				StopFocus();
			});
			btns.Children.Add(cancelBtn);
			btns.Children.Add(startBtn);
			btns.Children.Add(stopBtn);
			sp.Children.Add(btns);
			panel.Child = sp;
			focusPanel.Child = panel;
		}
		bool running = focusTimer != null && focusTimer.IsEnabled;
		if (running)
		{
			int m = (int)(focusRemainingSec / 60.0);
			int s = (int)(focusRemainingSec % 60.0);
			focusPanelStatus.Text = focusPreset + "进行中，剩余 " + m.ToString("00") + ":" + s.ToString("00");
		}
		else
		{
			focusPanelStatus.Text = "选择时长，开始一段专注";
		}
		focusPanel.IsOpen = true;
	}

	// 控制页瓦片开关：专注倒计时结束→按 FocusEndAlert 提醒→自动进入休息；休息结束→提醒→停止。
	private void ToggleFocus()
	{
		if (focusTimer != null && focusTimer.IsEnabled)
		{
			StopFocus();
			return;
		}
		focusIsBreak = false;
		focusPreset = "专注";
		focusRemainingSec = O.FocusMinutes * 60.0;
		if (focusTimer == null)
		{
			focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
			focusTimer.Tick += delegate { FocusTick(); };
		}
		focusTimer.Start();
		try
		{
			O.FocusMode = true;
			IslandSettings.Set(O);
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.ToggleFocus", ex);
		}
		UpdateFocusTile();
	}

	private void StopFocus()
	{
		if (focusTimer != null)
		{
			focusTimer.Stop();
		}
		focusRemainingSec = 0;
		focusIsBreak = false;
		focusPreset = "专注";
		try
		{
			O.FocusMode = false;
			IslandSettings.Set(O);
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.StopFocus", ex);
		}
		UpdateFocusTile();
	}

	private static int focusSaveFailures;

	private void FocusTick()
	{
		focusRemainingSec -= 1.0;
		if (focusRemainingSec <= 0)
		{
			if (!focusIsBreak)
			{
				// 专注结束：提醒 + 进入休息
				FocusAlert("?? 专注结束", focusPreset + "完成，休息一下吧");
				focusIsBreak = true;
				focusPreset = "休息";
				focusRemainingSec = O.BreakMinutes * 60.0;
			}
			else
			{
				// 休息结束：提醒 + 停止
				FocusAlert("? 休息结束", "准备开始下一轮专注吧");
				if (focusTimer != null)
				{
					focusTimer.Stop();
				}
				focusRemainingSec = 0;
				focusIsBreak = false;
				focusPreset = "专注";
				try
				{
					O.FocusMode = false;
					IslandSettings.Set(O);
				}
				catch (Exception ex)
				{
					// 1s tick 高频路径：只记首次 + 计数，防写盘风暴
					if (focusSaveFailures++ == 0)
					{
						Store.LogError("IslandWindow.FocusTick", ex);
					}
					if (focusSaveFailures > 100000)
					{
						focusSaveFailures = 1;
					}
				}
			}
		}
		UpdateFocusTile();
	}

	// FocusEndAlert：0=通知 1=声音 2=两者 3=无
	private void FocusAlert(string title, string body)
	{
		if (O.FocusEndAlert == 0 || O.FocusEndAlert == 2)
		{
			try
			{
				ShowToast(title, body, null);
			}
			catch
			{
			}
		}
		if (O.FocusEndAlert == 1 || O.FocusEndAlert == 2)
		{
			try
			{
				System.Media.SystemSounds.Asterisk.Play();
			}
			catch
			{
			}
		}
	}

	private void UpdateFocusTile()
	{
		// 收起态专注芯片（每秒由 FocusTick 驱动）：直接更新文本，无需重建收起条
		if (focusChipText != null)
		{
			focusChipText.Text = FormatFocusRemain();
		}
		if (homeFocusText != null)
		{
			if (focusTimer != null && focusTimer.IsEnabled)
			{
				int hm = (int)(focusRemainingSec / 60.0);
				int hs = (int)(focusRemainingSec % 60.0);
				homeFocusText.Text = hm.ToString("00") + ":" + hs.ToString("00");
			}
			else
			{
				homeFocusText.Text = "点击开始";
			}
		}
		if (focusStatus == null)
		{
			AdaptiveCollapsedWidth();
			return;
		}
		if (focusTimer != null && focusTimer.IsEnabled)
		{
			int m = (int)(focusRemainingSec / 60.0);
			int s = (int)(focusRemainingSec % 60.0);
			focusStatus.Text = focusPreset + " " + m.ToString("00") + ":" + s.ToString("00");
			focusName.Text = focusIsBreak ? "休息中" : "专注中";
		}
		else
		{
			focusStatus.Text = "点击开始 " + O.FocusMinutes + " 分钟";
			focusName.Text = "专注";
		}
		AdaptiveCollapsedWidth();
	}

	private bool AnyPageEnabled() => O.ShowMusicPage || O.ShowNotificationsPage || O.ShowControlPage;

	private void OnDataChipRefresh()
	{
		if (_isClosed)
		{
			return;
		}
		try
		{
			Dispatcher.BeginInvoke(new Action(delegate
			{
				// 冷启动/全屏隐藏期（mode=Hidden）数据到达同样重建并落位——收起条内容
				// 必须先长好，首次显示就是完整胶囊，不许依赖"展开收回一次"当修复手段。
				if (_isClosed || (mode != Mode.Collapsed && mode != Mode.Hidden))
				{
					return;
				}
				if (O.ShowWeatherChip || O.ShowBatteryChip)
				{
					RebuildCollapsed(); // 尾部 ResizeCollapsedToContent 直达落位
				}
			}), DispatcherPriority.ApplicationIdle);
		}
		catch
		{
		}
	}

	private WeatherSnapshot SafeWeather()
	{
		try
		{
			return C.Weather?.Snapshot;
		}
		catch
		{
			return null;
		}
	}

	private NoteBook SafeNotes()
	{
		try
		{
			return C.Notes?.Book;
		}
		catch
		{
			return null;
		}
	}

	private int SafeUnread()
	{
		try
		{
			return IslandNotifications.Recent().Count;
		}
		catch
		{
			return 0;
		}
	}

// —— 音乐跳动条（均衡器动画）——
// 数据来自 IslandAudio ??WASAPI 回环采集 + FFT 24 频段（真实跟随音乐节奏，
// 不是合成正弦动画）；播放停止/离开收起态时停采集，不产生后台开销??
// 内置 5 套外观（O.EqualizerStyle），形态与运动方式各不相同??
//   0=霓虹辉光?? 柱强调色渐变+强辉光）
//   1=彩虹?? 柱各一??同色辉光??
//   2=极光描边?? 柱描??独立“峰值帽”二次运动）
	//   3=玻璃弹簧?? 柱物理弹簧，带弹性过冲）
	//   4=频谱曲线??4 频段平滑贝塞尔曲??底部渐变填充，随频谱起伏??
	private static Color RainbowColor(int i)
	{
		Color[] palette = {
			Color.FromRgb(255, 107, 107),
			Color.FromRgb(255, 201, 87),
			Color.FromRgb(107, 203, 119),
			Color.FromRgb(77, 150, 255),
			Color.FromRgb(185, 131, 255),
			Color.FromRgb(255, 128, 200),
			Color.FromRgb(90, 220, 200)
		};
		return palette[i % palette.Length];
	}

	private static Color LightenColor(Color c, float f)
	{
		return Color.FromRgb(
			(byte)Math.Min(255, c.R + (255 - c.R) * f),
			(byte)Math.Min(255, c.G + (255 - c.G) * f),
			(byte)Math.Min(255, c.B + (255 - c.B) * f));
	}

	private FrameworkElement BuildEqualizer(bool compressed = false)
	{
		Color accent = IconPacks.AccentColor(O.Accent);
		int style = Math.Max(0, Math.Min(4, O.EqualizerStyle));

// —??样式 4：频谱曲??—??

if (style == 4)
		{
			Canvas canvas = new Canvas
			{
				Width = 96,
				Height = compressed ? 12 : 18,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(10, 0, 0, 0),
				IsHitTestVisible = false,
				ClipToBounds = true
			};
			PathGeometry geometry = new PathGeometry();
			// 初始水平基线：采集尚未就绪或第一帧数据到达前也有一条可见的线，
			// 避免样式 4（频谱曲线）在启动/重启瞬间“凭空消失”。
			PathFigure flatLine = new PathFigure { StartPoint = new Point(1.0, 16.5), IsClosed = false };
			flatLine.Segments.Add(new LineSegment(new Point(95.0, 16.5), true));
			geometry.Figures.Add(flatLine);
			eqPath = new Path
			{
				Data = geometry,
				Stroke = new LinearGradientBrush(accent, LightenColor(accent, 0.55f), 0),
				StrokeThickness = 2,
				StrokeStartLineCap = PenLineCap.Round,
				StrokeEndLineCap = PenLineCap.Round,
				StrokeLineJoin = PenLineJoin.Round,
				Effect = new DropShadowEffect { Color = accent, BlurRadius = 7, ShadowDepth = 0, Opacity = 0.6 },
				IsHitTestVisible = false
			};
			canvas.Children.Add(eqPath);
			equalizerBarArr = null;
			return canvas;
		}

// —??样式 0-3：柱??—??

int count = style == 1 ? 7 : 5;
		equalizerBarArr = new Border[count];
		eqCaps = new Ellipse[count];
		StackPanel bars = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false
		};
		for (int i = 0; i < count; i++)
		{
			Brush fill;
			Brush borderBrush = null;
			Effect glow;
			switch (style)
			{
				case 1: // 彩虹：七柱各一??+ 同色辉光
				{
					Color c = RainbowColor(i);
					fill = new LinearGradientBrush(c, LightenColor(c, 0.45f), 90);
					glow = new DropShadowEffect { Color = c, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.6 };
					break;
				}
				case 2: // 极光描边：半透明填充 + 实色描边（中间提亮）
				{
					Color c = (i == 2) ? LightenColor(accent, 0.5f) : accent;
					fill = new SolidColorBrush(Color.FromArgb(30, c.R, c.G, c.B));
					borderBrush = new SolidColorBrush(Color.FromArgb((byte)(i == 2 ? 255 : 205), c.R, c.G, c.B));
					glow = new DropShadowEffect { Color = c, BlurRadius = 6, ShadowDepth = 0, Opacity = 0.5 };
					break;
				}
case 3: // 玻璃简约：随明暗的灰白??+ 通透渐变，无辉??



{
					Color c0 = textLight ? Color.FromArgb(200, 25, 28, 34) : Color.FromArgb(215, 255, 255, 255);
					Color c1 = textLight ? Color.FromArgb(150, 92, 96, 105) : Color.FromArgb(140, 208, 212, 220);
					fill = new LinearGradientBrush(c0, c1, 90);
					glow = null;
					break;
				}
default: // 0 霓虹辉光：强调色纵向渐变（由深到浅）+ 强辉??



{
					Color c = LightenColor(accent, i * 0.14f);
					fill = new LinearGradientBrush(accent, c, 90);
					glow = new DropShadowEffect { Color = accent, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.65 };
					break;
				}
			}
			Border bar = new Border
			{
				Width = 4,
				Height = compressed ? 12 : 18,
				CornerRadius = new CornerRadius(2),
				Background = fill,
				BorderThickness = new Thickness(style == 2 ? 1.5 : 0),
				BorderBrush = borderBrush,
				Margin = new Thickness(2, 0, 2, 0),
				// 垂直居中与封面/歌名同一视觉线：柱体从中心上下生长（原点中心），
				// 不再底部对齐——底部对齐让彩条视觉重心偏下、上沿贴胶囊中线以下。
				VerticalAlignment = VerticalAlignment.Center,
				RenderTransformOrigin = new Point(0.5, 0.5),
				RenderTransform = new ScaleTransform(1.0, 0.35),
				Effect = glow
			};
			bars.Children.Add(bar);
			equalizerBarArr[i] = bar;
		}

		// 样式 2：叠加峰值帽层（每根柱顶一??4px 圆点，随柱瞬间顶起、缓慢回落）
		if (style == 2)
		{
			Canvas caps = new Canvas
			{
				Width = count * 8,
				Height = compressed ? 15 : 22,
				VerticalAlignment = VerticalAlignment.Center,
				IsHitTestVisible = false
			};
			for (int i = 0; i < count; i++)
			{
				Ellipse dot = new Ellipse
				{
					Width = 4,
					Height = 4,
					Fill = new SolidColorBrush(i == 2 ? LightenColor(accent, 0.5f) : accent),
					Effect = new DropShadowEffect { Color = accent, BlurRadius = 5, ShadowDepth = 0, Opacity = 0.7 }
				};
				Canvas.SetLeft(dot, i * 8 + 2);
				Canvas.SetBottom(dot, 2);
				caps.Children.Add(dot);
				eqCaps[i] = dot;
			}
			Grid root = new Grid
			{
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(10, 0, 0, 0),
				IsHitTestVisible = false
			};
			root.Children.Add(bars);
			root.Children.Add(caps);
			root.Width = count * 8;
			return root;
		}

		bars.Margin = new Thickness(10, 0, 2, 0);
		return bars;
	}

	private bool equalizerHeld;
	private void StartEqualizer()
	{
		try
		{
			if (!equalizerHeld)
			{
				equalizerHeld = true;
				IslandAudio.Acquire();
			}
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.StartEqualizer", ex);
		}
	}

	private void StopEqualizer()
	{
		try
		{
			if (equalizerHeld)
			{
				equalizerHeld = false;
				IslandAudio.Release();
			}
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.StopEqualizer", ex);
		}
	}

// 采集线程回调（IslandAudio.AudioLevels??4 频段）→ UI 线程按当前样式驱动动画??
// 各样式运动不同：柱状平滑伸缩 / 峰值帽二次回落 / 弹簧物理过冲 / 频谱曲线起伏??
private void OnAudioLevels(double[] levels)
	{
		if (levels == null || levels.Length < IslandAudio.BandCount)
		{
			return;
		}
		try
		{
			Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)delegate
			{
				if (mode != Mode.Collapsed || M == null || !M.Playing)
				{
					return;
				}
				// —— 跳动条看护：点开→关闭的竞态可能把跳动条移出可视树、采集被停掉没重启，
				// 或动画令牌作废让 sizeAnimating 卡死。音频回调约每 100ms 一次，防抖 2s 重建一次；
				// RebuildCollapsed 会重建跳动条并重新 StartEqualizer 复活采集。 ——
				long nowTicks = Environment.TickCount;
				// 跳动条嵌在右侧芯片组（rightChips）内，不是 collapsedStack 直接子元素：
				// 用 IsAncestorOf 判定是否仍在可视树中（Contains 只查直接子级，重构后恒 false 会导致动画永不更新）
				bool barsAttached = equalizerBars != null && (collapsedStack.Children.Contains(equalizerBars) || collapsedStack.IsAncestorOf(equalizerBars));
				// 弹簧动画有自己的 1600ms 兜底收尾，且 sizeAnimStart 在 SpringTo 进入时
				// 已设——播放中收回超过 1.5s 属正常（iOS 参数展开约 0.8-1.0s 落位），
				// 看护只在普通过渡路径（非弹簧）判超时，弹簧期绝不误杀 sizeAnimating。
				if (sizeAnimating && !springActive && nowTicks - sizeAnimStart > 1500)
				{
					sizeAnimating = false; // 主过渡最长 600ms；超时说明完成回调被令牌作废，强制复位防永久冻结
				}
				if (!barsAttached || !IslandAudio.IsRunning)
				{
					if (nowTicks - lastEqHealTick > 2000)
					{
						lastEqHealTick = nowTicks;
						RebuildCollapsed();
					}
					return;
				}
				if (sizeAnimating)
				{
					return; // 过渡动画期间冻结跳动条：90ms 的柱体动画会与主过渡抢渲染帧，制造“抽帧”感
				}
				int style = Math.Max(0, Math.Min(4, O.EqualizerStyle));
				if (style == 4)
				{
					UpdateSpectrumPath(levels);
					return;
				}
				int count = style == 1 ? 7 : 5;
				double[] folded = FoldBands(levels, count);
				if (style == 3)
				{
// 玻璃弹簧：速度积分 + 欠阻????弹性过??




for (int i = 0; i < count; i++)
					{
						double target = 0.35 + 0.65 * folded[i];
						eqVel[i] = eqVel[i] * 0.80 + (target - eqSpring[i]) * 0.32;
						eqSpring[i] = Math.Max(0.35, Math.Min(1.0, eqSpring[i] + eqVel[i]));
						SetBarScale(i, eqSpring[i]);
					}
					return;
				}
				for (int i = 0; i < count; i++)
				{
					double target = 0.35 + 0.65 * folded[i];
					SetBarScale(i, target);
					if (style == 2 && eqCaps != null && i < eqCaps.Length && eqCaps[i] != null)
					{
// 峰值帽：瞬间顶到当前高度，随后缓慢回落（与柱体不同的第二层运动??





eqCap[i] = Math.Max(folded[i], eqCap[i] - 0.045);
						Canvas.SetBottom(eqCaps[i], 2.0 + 16.0 * eqCap[i]);
					}
				}
			});
		}
		catch
		{
		}
	}

	private void SetBarScale(int i, double target)
	{
		if (equalizerBarArr == null || i >= equalizerBarArr.Length || !(equalizerBarArr[i] is Border bar) || !(bar.RenderTransform is ScaleTransform st))
		{
			return;
		}
		if (!O.AnimationEnabled)
		{
			st.ScaleY = target;
		}
		else
		{
			st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(st.ScaleY, target, TimeSpan.FromMilliseconds(55)));
		}
	}

// ??24 频段折叠??N 根柱的能量（分组平均）??
private static double[] FoldBands(double[] levels, int count)
	{
		double[] folded = new double[count];
		double acc = 0.0;
		int n = 0;
		int group = 0;
		for (int i = 0; i < levels.Length; i++)
		{
			int g = Math.Min(count - 1, i * count / levels.Length);
			if (g != group)
			{
				if (n > 0)
				{
					folded[group] = acc / n;
				}
				group = g;
				acc = 0.0;
				n = 0;
			}
			acc += levels[i];
			n++;
		}
		if (n > 0)
		{
			folded[group] = acc / n;
		}
		return folded;
	}

// 样式 4??4 频段平滑曲线（中点二次贝塞尔），起伏完全跟随频谱形状??
private void UpdateSpectrumPath(double[] levels)
	{
		if (eqPath == null)
		{
			return;
		}
		try
		{
			double w = 96.0, h = 18.0;
			Point[] pts = new Point[IslandAudio.BandCount];
			for (int i = 0; i < IslandAudio.BandCount; i++)
			{
				double x = 1.0 + (w - 2.0) * i / (IslandAudio.BandCount - 1);
				double v = Math.Max(0.0, Math.Min(1.0, levels[i]));
				double y = h - 1.0 - (h - 2.0) * (0.15 + 0.85 * v);
				pts[i] = new Point(x, y);
			}
			PathFigure fig = new PathFigure { StartPoint = pts[0], IsClosed = false };
			for (int i = 1; i < pts.Length - 1; i++)
			{
				Point mid = new Point((pts[i].X + pts[i + 1].X) / 2.0, (pts[i].Y + pts[i + 1].Y) / 2.0);
				fig.Segments.Add(new QuadraticBezierSegment(pts[i], mid, true));
			}
			fig.Segments.Add(new LineSegment(pts[pts.Length - 1], true));
			PathGeometry geometry = new PathGeometry();
			geometry.Figures.Add(fig);
			geometry.Freeze();
			eqPath.Data = geometry;
		}
		catch
		{
		}
	}

	private FrameworkElement BatteryChip(string kind, double level, bool charging, Brush text, Brush muted, double iconSize, double gap)
	{
		StackPanel chip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(gap, 0, 0, 0) };
		Brush bar = IslandChrome.ParseColor("", LightTheme ? "#333A45" : "#DDE3EC") is Color c ? new SolidColorBrush(c) : text;
		Brush lowBrush = new SolidColorBrush(Color.FromRgb(229, 72, 77));
		bool low = level <= O.LowBatteryThreshold;
		FrameworkElement icon = kind == "pc"
			? IslandIcons.Battery(level / 100.0, charging, low ? lowBrush : text, bar, iconSize)
			: IslandIcons.Battery(level / 100.0, false, low ? lowBrush : text, bar, iconSize);
		chip.Children.Add(icon);
		TextBlock pct = new TextBlock
		{
			Text = ((int)Math.Round(level)) + "%",
			FontSize = Math.Max(10.5, O.FontSize - 1.5),
			Foreground = low ? lowBrush : text,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(3, 0, 0, 0)
		};
		chip.Children.Add(pct);
		return chip;
	}

	// —??展开面板页面 —??
	private Grid BuildMusicPage()
	{
		Grid g = new Grid();
		StackPanel root = new StackPanel
		{
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0, 6, 0, 0)
		};
		g.Children.Add(root);

		// 首行：封面靠左，曲目信息靠右
		Grid head = new Grid();
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

		Border coverShadow = new Border
		{
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Top,
			CornerRadius = new CornerRadius(16),
			Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.24, Color = Colors.Black }
		};
		bigCover = new Border { Width = 96, Height = 96, CornerRadius = new CornerRadius(Math.Min(O.CornerRadius, 48.0)), ClipToBounds = true, Clip = new RectangleGeometry(new Rect(0, 0, 96, 96), Math.Min(O.CornerRadius, 48.0), Math.Min(O.CornerRadius, 48.0)) };
		coverShadow.Child = bigCover;
		Grid.SetColumn(coverShadow, 0);
		head.Children.Add(coverShadow);

		StackPanel info = new StackPanel
		{
			Margin = new Thickness(16, 0, 0, 0),
			VerticalAlignment = VerticalAlignment.Center
		};
		musicTitle = new TextBlock
		{
			FontSize = 17,
			FontWeight = FontWeights.SemiBold,
			TextTrimming = TextTrimming.CharacterEllipsis,
			TextAlignment = TextAlignment.Left,
			HorizontalAlignment = HorizontalAlignment.Left,
			MaxWidth = 240
		};
		musicArtist = new TextBlock
		{
			FontSize = 12,
			TextTrimming = TextTrimming.CharacterEllipsis,
			TextAlignment = TextAlignment.Left,
			HorizontalAlignment = HorizontalAlignment.Left,
			Margin = new Thickness(0, 6, 0, 0),
			MaxWidth = 240
		};
		musicStatus = new TextBlock
		{
			FontSize = 11,
			TextAlignment = TextAlignment.Left,
			HorizontalAlignment = HorizontalAlignment.Left,
			Margin = new Thickness(0, 6, 0, 0)
		};
		info.Children.Add(musicTitle);
		info.Children.Add(musicArtist);
		info.Children.Add(musicStatus);
		Grid.SetColumn(info, 1);
		head.Children.Add(info);

		// 右列：收藏（MusicFavorite）+ 媒体源切换（MusicSourceSwitch）
		StackPanel side = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 0, 0, 0) };
		favBtn = new Border
		{
			Width = 34,
			Height = 34,
			CornerRadius = new CornerRadius(17),
			Background = ChipBrush(),
			Cursor = Cursors.Hand,
			Visibility = O.MusicFavorite ? Visibility.Visible : Visibility.Collapsed,
			ToolTip = "收藏",
			Child = new TextBlock { Text = "?", FontSize = 17, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
		};
		favBtn.MouseLeftButtonUp += delegate
		{
			ToggleMusicFavorite();
		};
		side.Children.Add(favBtn);
		sourceSwitchBtn = new Border
		{
			MinWidth = 34,
			Height = 28,
			CornerRadius = new CornerRadius(14),
			Background = ChipBrush(),
			Cursor = Cursors.Hand,
			Margin = new Thickness(0, 8, 0, 0),
			Padding = new Thickness(10, 0, 10, 0),
			Visibility = O.MusicSourceSwitch ? Visibility.Visible : Visibility.Collapsed,
			ToolTip = "切换音乐来源（本地 / 系统媒体会话）",
			Child = new TextBlock { Text = "本地", FontSize = 11, Foreground = TextBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
		};
		sourceSwitchBtn.MouseLeftButtonUp += delegate
		{
			try
			{
				M?.Mode(!M.Local);
				RefreshMusicPage();
			}
			catch (Exception ex)
			{
				Store.LogError("IslandWindow.SourceSwitch", ex);
			}
		};
		side.Children.Add(sourceSwitchBtn);
		Grid.SetColumn(side, 2);
		head.Children.Add(side);
		root.Children.Add(head);

// 进度行：横跨内容区，两端时间 + 大厂风细进度条（小圆点，悬停/拖动放大??

Grid progressRow = new Grid { Margin = new Thickness(0, 18, 0, 0) };
		progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		positionText = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MinWidth = 36, TextAlignment = TextAlignment.Left };
		durationText = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MinWidth = 36, TextAlignment = TextAlignment.Right };
		progressSlider = new Slider { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0), Style = BuildProgressSliderStyle() };
		progressSlider.PreviewMouseLeftButtonDown += (object s, MouseButtonEventArgs e) => { draggingProgress = true; };
		progressSlider.PreviewMouseLeftButtonUp += (object s, MouseButtonEventArgs e) => { draggingProgress = false; SeekProgress(); };
		progressSlider.LostMouseCapture += (object s, MouseEventArgs e) => { if (draggingProgress) { draggingProgress = false; SeekProgress(); } };
		// 进度悬停预览（MusicProgressPeek）：悬停位置即时显示对应时间
		progressSlider.MouseMove += delegate (object s, MouseEventArgs e)
		{
			try
			{
				if (!O.MusicProgressPeek || progressSlider.Maximum <= 1 || progressSlider.ActualWidth <= 0)
				{
					progressSlider.ToolTip = null;
					return;
				}
				Point p = e.GetPosition(progressSlider);
				double ratio = Math.Max(0, Math.Min(1, (p.X - 4) / (progressSlider.ActualWidth - 8)));
				TimeSpan t = TimeSpan.FromSeconds(ratio * progressSlider.Maximum);
				progressSlider.ToolTip = FormatTime(t.TotalSeconds);
			}
			catch
			{
			}
		};
		Grid.SetColumn(positionText, 0);
		Grid.SetColumn(progressSlider, 1);
		Grid.SetColumn(durationText, 2);
		progressRow.Children.Add(positionText);
		progressRow.Children.Add(progressSlider);
		progressRow.Children.Add(durationText);
		musicProgressRow = progressRow;
		root.Children.Add(progressRow);

// 控制按钮：三枚同尺寸??6px）等间距；播放键为高对比实心视觉中心，上一??下一首较??

StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
		prevBtn = IconButton(IslandIcons.Previous(IconBrush(), 18), delegate { M?.Action("previous"); });
		playBtn = IconButton(IslandIcons.Play(PlayIconBrush(), 20), delegate
		{
			if (M == null)
			{
				return;
			}
			if (M.Local && !M.Session.Available && !M.Playing)
			{
				M.Pick(this);
			}
			M.Action("toggle");
		});
		nextBtn = IconButton(IslandIcons.Next(IconBrush(), 18), delegate { M?.Action("next"); });
		foreach (Border b in new[] { prevBtn, playBtn, nextBtn })
		{
			b.Width = 46;
			b.Height = 46;
			b.CornerRadius = new CornerRadius(23);
		}
		prevBtn.Margin = new Thickness(0, 0, 7, 0);
		playBtn.Margin = new Thickness(7, 0, 7, 0);
		nextBtn.Margin = new Thickness(7, 0, 0, 0);
		playBtn.Background = PlayButtonBrush();
		playBtn.Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.22, Color = Colors.Black };
		buttons.Children.Add(prevBtn);
		buttons.Children.Add(playBtn);
		buttons.Children.Add(nextBtn);
		musicButtonsRow = buttons;
		root.Children.Add(buttons);
		// 滚轮音量（MusicWheelVolume）：在音乐页滚动滚轮调节系统音量并弹 HUD
		g.MouseWheel += delegate (object s, MouseWheelEventArgs e)
		{
			try
			{
				if (!O.MusicWheelVolume)
				{
					return;
				}
				if (!AudioCore.TryGetVolume(out float vol, out bool muted))
				{
					return;
				}
				double delta = e.Delta > 0 ? 4.0 : -4.0;
				double target = Math.Max(0, Math.Min(100, Math.Round(vol * 100.0) + delta));
				AudioCore.TrySetVolume((float)(target / 100.0));
				if (muted && target > 0)
				{
					AudioCore.TrySetMute(false);
				}
				ShowHud("?? 音量", target, ((int)target).ToString());
				RefreshControlQuick();
			}
			catch
			{
			}
		};
		return g;
	}

	private Brush PlayButtonBrush()
	{
		return new SolidColorBrush(textLight ? Color.FromArgb(235, 32, 36, 46) : Color.FromArgb(245, 255, 255, 255));
	}

	private Brush PlayIconBrush()
	{
		return new SolidColorBrush(textLight ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 40, 44, 52));
	}

// 大厂风细进度条：3px 圆头轨道 + 8px 小圆点；悬停放大 1.6×、拖动放??2.4×，点击任意位置跳??
// ??XamlReader 构建（Track 未实??IAddChild，FrameworkElementFactory 无法 AppendChild??
private Style BuildProgressSliderStyle()
	{
		try
		{
			string fill = textLight ? "#96000000" : "#E1FFFFFF";
			string track = textLight ? "#24000000" : "#30FFFFFF";
			string thumb = textLight ? "#FF282C34" : "#FFFFFFFF";
			string xaml =
				"<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"Slider\">" +
				"<Setter Property=\"Background\" Value=\"Transparent\"/>" +
				"<Setter Property=\"FocusVisualStyle\" Value=\"{x:Null}\"/>" +
				"<Setter Property=\"Template\"><Setter.Value>" +
				"<ControlTemplate TargetType=\"Slider\"><Grid Height=\"16\">" +
				"<Track x:Name=\"PART_Track\" VerticalAlignment=\"Center\" Value=\"{TemplateBinding Value}\" Maximum=\"{TemplateBinding Maximum}\" Minimum=\"{TemplateBinding Minimum}\" IsDirectionReversed=\"{TemplateBinding IsDirectionReversed}\">" +
				"<Track.DecreaseRepeatButton><RepeatButton Command=\"Slider.DecreaseLarge\"><RepeatButton.Template>" +
				"<ControlTemplate TargetType=\"RepeatButton\"><Border Background=\"" + fill + "\" Height=\"3\" CornerRadius=\"1.5\"/></ControlTemplate>" +
				"</RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>" +
				"<Track.Thumb><Thumb RenderTransformOrigin=\"0.5,0.5\"><Thumb.Template>" +
				"<ControlTemplate TargetType=\"Thumb\"><Ellipse Width=\"8\" Height=\"8\" Fill=\"" + thumb + "\"/></ControlTemplate>" +
				"</Thumb.Template><Thumb.Style><Style TargetType=\"Thumb\"><Style.Triggers>" +
				"<Trigger Property=\"IsMouseOver\" Value=\"True\"><Setter Property=\"RenderTransform\"><Setter.Value><ScaleTransform ScaleX=\"1.6\" ScaleY=\"1.6\"/></Setter.Value></Setter></Trigger>" +
				"<Trigger Property=\"IsDragging\" Value=\"True\"><Setter Property=\"RenderTransform\"><Setter.Value><ScaleTransform ScaleX=\"2.4\" ScaleY=\"2.4\"/></Setter.Value></Setter></Trigger>" +
				"</Style.Triggers></Style></Thumb.Style></Thumb></Track.Thumb>" +
				"<Track.IncreaseRepeatButton><RepeatButton Command=\"Slider.IncreaseLarge\"><RepeatButton.Template>" +
				"<ControlTemplate TargetType=\"RepeatButton\"><Border Background=\"" + track + "\" Height=\"3\" CornerRadius=\"1.5\"/></ControlTemplate>" +
				"</RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>" +
				"</Track></Grid></ControlTemplate>" +
				"</Setter.Value></Setter></Style>";
			return (Style)XamlReader.Parse(xaml);
		}
		catch (Exception ex)
		{
			Store.Trace("ISLAND slider style failed: " + ex.GetType().Name + " " + ex.Message);
			return new Style(typeof(Slider));
		}
	}

	private void SeekProgress()
	{
		if (M == null || !M.Session.Available || !M.CanSeek || progressSlider.Maximum <= 0)
		{
			return;
		}
		M.Seek(progressSlider.Value);
	}

	// 输出设备下拉框样式：跟随灵动岛深浅配色（textLight），圆角胶囊+圆角弹层，
	// 替换掉默认的 Aero 灰底 ComboBox（之前输出设备行是未样式化的原生控件，与岛风格割裂）。
	private Style BuildComboStyle()
	{
		try
		{
			string text = textLight ? "#FF282C34" : "#FFFFFFFF";
			string muted = textLight ? "#FF8A95A8" : "#FFC2CCDE";
			string card = textLight ? "#30000000" : "#24FFFFFF";
			string line = textLight ? "#28000000" : "#26FFFFFF";
			string popupBg = textLight ? "#F7FAFF" : "#222B3D";
			string xaml =
				"<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"ComboBox\">" +
				"<Setter Property=\"Foreground\" Value=\"" + text + "\"/>" +
				"<Setter Property=\"FocusVisualStyle\" Value=\"{x:Null}\"/>" +
				"<Setter Property=\"Template\"><Setter.Value>" +
				"<ControlTemplate TargetType=\"ComboBox\"><Grid>" +
				"<ToggleButton Focusable=\"False\" IsChecked=\"{Binding IsDropDownOpen, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}\">" +
				"<ToggleButton.Template><ControlTemplate TargetType=\"ToggleButton\"><Border Background=\"" + card + "\" BorderBrush=\"" + line + "\" BorderThickness=\"1\" CornerRadius=\"7\"/></ControlTemplate></ToggleButton.Template>" +
				"</ToggleButton>" +
				"<ContentPresenter Content=\"{TemplateBinding SelectionBoxItem}\" ContentTemplate=\"{TemplateBinding SelectionBoxItemTemplate}\" Margin=\"10,3,24,3\" VerticalAlignment=\"Center\" IsHitTestVisible=\"False\"/>" +
				"<TextBlock Text=\"?\" Foreground=\"" + muted + "\" FontSize=\"12\" HorizontalAlignment=\"Right\" VerticalAlignment=\"Center\" Margin=\"0,0,9,0\" IsHitTestVisible=\"False\"/>" +
				"<Popup x:Name=\"PART_Popup\" Placement=\"Bottom\" AllowsTransparency=\"True\" StaysOpen=\"False\" PopupAnimation=\"Fade\" IsOpen=\"{Binding IsDropDownOpen, RelativeSource={RelativeSource TemplatedParent}}\">" +
				"<Border Background=\"" + popupBg + "\" BorderBrush=\"" + line + "\" BorderThickness=\"1\" CornerRadius=\"10\" Margin=\"0,4,0,4\" MinWidth=\"170\">" +
				"<ScrollViewer MaxHeight=\"240\" VerticalScrollBarVisibility=\"Hidden\" HorizontalScrollBarVisibility=\"Disabled\"><ItemsPresenter/></ScrollViewer>" +
				"</Border></Popup>" +
				"</Grid></ControlTemplate>" +
				"</Setter.Value></Setter></Style>";
			return (Style)XamlReader.Parse(xaml);
		}
		catch (Exception ex)
		{
			Store.Trace("ISLAND combo style failed: " + ex.GetType().Name + " " + ex.Message);
			return new Style(typeof(ComboBox));
		}
	}

	private Style BuildComboItemStyle()
	{
		try
		{
			string text = textLight ? "#FF282C34" : "#FFFFFFFF";
			string muted = textLight ? "#FF7C8799" : "#FFB9C4D8";
			string itemHover = textLight ? "#D9E7FF" : "#3A5074";
			string xaml =
				"<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"ComboBoxItem\">" +
				"<Setter Property=\"Foreground\" Value=\"" + text + "\"/>" +
				"<Setter Property=\"Padding\" Value=\"12,7,12,7\"/>" +
				"<Setter Property=\"HorizontalContentAlignment\" Value=\"Stretch\"/>" +
				"<Setter Property=\"Template\"><Setter.Value>" +
				"<ControlTemplate TargetType=\"ComboBoxItem\"><Border x:Name=\"Bd\" Background=\"Transparent\" CornerRadius=\"8\" Margin=\"3,1,3,1\" Padding=\"{TemplateBinding Padding}\"><ContentPresenter/></Border>" +
				"<ControlTemplate.Triggers>" +
				"<Trigger Property=\"IsHighlighted\" Value=\"True\"><Setter TargetName=\"Bd\" Property=\"Background\" Value=\"" + itemHover + "\"/></Trigger>" +
				"<Trigger Property=\"IsSelected\" Value=\"True\"><Setter Property=\"FontWeight\" Value=\"SemiBold\"/></Trigger>" +
				"</ControlTemplate.Triggers></ControlTemplate>" +
				"</Setter.Value></Setter></Style>";
			return (Style)XamlReader.Parse(xaml);
		}
		catch (Exception ex)
		{
			Store.Trace("ISLAND combo item style failed: " + ex.GetType().Name + " " + ex.Message);
			return new Style(typeof(ComboBoxItem));
		}
	}

	private Grid BuildNotificationsPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Grid head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		TextBlock headTitle = new TextBlock { Text = "通知", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center };
		Border clearBtn = TextButton("清空", delegate { IslandNotifications.Clear(); RefreshNotificationsPage(); });
		Grid.SetColumn(clearBtn, 1);
		head.Children.Add(headTitle);
		head.Children.Add(clearBtn);
		Grid.SetRow(head, 0);
		g.Children.Add(head);
		notifCats = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
		Grid.SetRow(notifCats, 1);
		g.Children.Add(notifCats);
		ScrollViewer sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 320 };
		notifList = new StackPanel();
		sv.Content = notifList;
		Grid.SetRow(sv, 2);
		g.Children.Add(sv);
		return g;
	}

	// 输入框模板：纯底衬 + PART_ContentHost，不带任何状态触发器（聚焦/悬停不变背景）
	private Style SearchBoxStyle()
	{
		Style st = new Style(typeof(System.Windows.Controls.TextBox));
		st.Setters.Add(new Setter(System.Windows.Controls.Control.BackgroundProperty, InputBrush()));
		st.Setters.Add(new Setter(System.Windows.Controls.Control.ForegroundProperty, TextBrush));
		st.Setters.Add(new Setter(System.Windows.Controls.TextBox.CaretBrushProperty, TextBrush));
		st.Setters.Add(new Setter(System.Windows.Controls.Control.BorderThicknessProperty, new Thickness(0)));
		FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
		border.SetValue(Border.BackgroundProperty, InputBrush());
		border.SetValue(Border.PaddingProperty, new Thickness(8, 6, 8, 6));
		border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8.0));
		border.SetValue(Border.SnapsToDevicePixelsProperty, true);
		FrameworkElementFactory content = new FrameworkElementFactory(typeof(ScrollViewer));
		content.SetValue(ScrollViewer.NameProperty, "PART_ContentHost");
		content.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
		content.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
		content.SetValue(ScrollViewer.CanContentScrollProperty, true);
		border.AppendChild(content);
		ControlTemplate tpl = new ControlTemplate(typeof(System.Windows.Controls.TextBox));
		tpl.VisualTree = border;
		st.Setters.Add(new Setter(System.Windows.Controls.Control.TemplateProperty, tpl));
		return st;
	}

	private Grid BuildClipboardPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		Grid head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		// 搜索框（ClipSearch 开启时显示）：按文本过滤，输入即时刷新列表。
		// 用自绘模板（无状态触发器）：WPF 默认 TextBox 模板在悬停/聚焦时会把背景强制置白，
		// 深色面板下白底+浅字导致输入文字完全看不清。
		clipSearchBox = new System.Windows.Controls.TextBox
		{
			VerticalAlignment = VerticalAlignment.Center,
			MinHeight = 26,
			FontSize = 12,
			Background = InputBrush(),
			Foreground = TextBrush,
			CaretBrush = TextBrush,
			Style = SearchBoxStyle(),
			BorderThickness = new Thickness(0),
			Padding = new Thickness(8, 3, 8, 3),
			Visibility = O.ClipSearch ? Visibility.Visible : Visibility.Collapsed,
			ToolTip = "搜索剪贴板（回车/输入即时过滤）"
		};
		clipSearchBox.TextChanged += delegate
		{
			clipFilter = clipSearchBox.Text ?? "";
			RefreshClipboardPage();
		};
		Grid.SetColumn(clipSearchBox, 0);
		head.Children.Add(clipSearchBox);
		StackPanel right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
		Border pauseBtn = TextButton(IslandClipboard.IsPaused ? "继续" : "暂停", delegate
		{
			IslandClipboard.SetPaused(!IslandClipboard.IsPaused);
			(right.Children[0] as Border).Child = new TextBlock { Text = IslandClipboard.IsPaused ? "继续" : "暂停", FontSize = 12, Foreground = TextBrush, Margin = new Thickness(10, 4, 10, 4) };
		});
		Border clearBtn = TextButton("清空", delegate { IslandClipboard.Clear(); RefreshClipboardPage(); });
		right.Children.Add(pauseBtn);
		right.Children.Add(clearBtn);
		clipToast = new Border
		{
			CornerRadius = new CornerRadius(7),
			Background = CardBrush(),
			Padding = new Thickness(10, 3, 10, 3),
			Margin = new Thickness(8, 0, 0, 0),
			VerticalAlignment = VerticalAlignment.Center,
			Visibility = Visibility.Collapsed,
			Child = new TextBlock { Text = "复制成功 ?", FontSize = 11, Foreground = TextBrush }
		};
		right.Children.Add(clipToast);
		Grid.SetColumn(right, 1);
		head.Children.Add(right);
		Grid.SetRow(head, 0);
		g.Children.Add(head);
		ScrollViewer sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 320 };
		clipList = new StackPanel();
		sv.Content = clipList;
		Grid.SetRow(sv, 1);
		g.Children.Add(sv);
		return g;
	}

	// 剪贴板页顶部短暂显示“复制成功”提示（1.4 秒后自动消失）。
	private void ShowClipToast()
	{
		if (clipToast == null)
		{
			return;
		}
		clipToast.Visibility = Visibility.Visible;
		int token = ++clipToastToken;
		DispatcherTimer t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
		t.Tick += delegate
		{
			t.Stop();
			if (token == clipToastToken)
			{
				clipToast.Visibility = Visibility.Collapsed;
			}
		};
		t.Start();
	}

	private Grid BuildNotesPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		// 头行：全部随手记计数 + 新建按钮
		Grid head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		TextBlock count = new TextBlock
		{
			FontSize = 12,
			Foreground = MutedBrush,
			VerticalAlignment = VerticalAlignment.Center
		};
		Grid.SetColumn(count, 0);
		head.Children.Add(count);
		noteStatus = count;
		Border addBtn = TextButton("＋ 新建", delegate
		{
			NotesRepository repo = C.Notes;
			if (repo == null)
			{
				return;
			}
			OpenNoteEditor(null, true);
		});
		addBtn.Margin = new Thickness(8, 0, 0, 0);
		addBtn.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(addBtn, 1);
		head.Children.Add(addBtn);
		Grid.SetRow(head, 0);
		g.Children.Add(head);

		// 所有随手记列表
		ScrollViewer scroll = new ScrollViewer
		{
			VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
			MaxHeight = 320,
			Focusable = false
		};
		noteList = new StackPanel();
		scroll.Content = noteList;
		Grid.SetRow(scroll, 1);
		g.Children.Add(scroll);
		return g;
	}

	private Border NoteRow(NoteItem item)
	{
		Border card = new Border
		{
			CornerRadius = new CornerRadius(10),
			Background = CardBrush(),
			Padding = new Thickness(10, 8, 8, 8),
			Margin = new Thickness(0, 0, 0, 6),
			Cursor = Cursors.Hand
		};
		Grid g = new Grid();
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		StackPanel left = new StackPanel();
		TextBlock t = new TextBlock
		{
			Text = item.DisplayTitle,
			FontSize = 13.5,
			FontWeight = FontWeights.SemiBold,
			Foreground = TextBrush,
			TextWrapping = TextWrapping.Wrap,
			TextTrimming = TextTrimming.CharacterEllipsis
		};
		left.Children.Add(t);
		string remindText = item.RemindAt > 0 ? "提醒 " + FormatRemind(item.RemindAt) : "无提醒";
		string updateText = new DateTime(item.Updated, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm");
		left.Children.Add(new TextBlock
		{
			Text = remindText + " · 更新 " + updateText,
			FontSize = 10.5,
			Foreground = MutedBrush,
			Margin = new Thickness(0, 3, 0, 0)
		});
		Grid.SetColumn(left, 0);
		g.Children.Add(left);
		Border del = new Border
		{
			CornerRadius = new CornerRadius(8),
			Background = ChipBrush(),
			Cursor = Cursors.Hand,
			Margin = new Thickness(10, 0, 0, 0),
			VerticalAlignment = VerticalAlignment.Center
		};
		del.Child = new TextBlock { Text = "删除", FontSize = 11.5, Foreground = TextBrush, Margin = new Thickness(8, 3, 8, 3) };
		del.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			e.Handled = true; // 阻止冒泡到卡片：删除的同时绝不打开编辑页
			NotesRepository repo = C.Notes;
			if (repo == null)
			{
				return;
			}
			if (!(del.Child is TextBlock tb))
			{
				return;
			}
			if (tb.Text != "确认删除？")
			{
				tb.Text = "确认删除？";
				DispatcherTimer tmr = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
				tmr.Tick += delegate
				{
					tmr.Stop();
					if (tb.Text == "确认删除？")
					{
						tb.Text = "删除";
					}
				};
				tmr.Start();
				return;
			}
			repo.Select(item.Id);
			repo.Remove();
			RefreshNotesPage();
		};
		Grid.SetColumn(del, 1);
		g.Children.Add(del);
		card.Child = g;
		card.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) => OpenNoteViewer(item);
		return card;
	}

	private static string FormatRemind(long utcTicks)
	{
		DateTime t = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime();
		if (t.Date == DateTime.Today)
		{
			return "今天 " + t.ToString("HH:mm");
		}
		if (t.Date == DateTime.Today.AddDays(1))
		{
			return "明天 " + t.ToString("HH:mm");
		}
		return t.ToString("MM-dd HH:mm");
	}

	// —— 展开态聚合首页（卡片化布局，ClassicLayout=false 默认）——
	// 结构：问候头 → 正在播放卡 → 快捷开关 3×2 网格 → 通知预览卡 → 剪贴板预览卡
	private Grid BuildHomePage()
	{
		Grid g = new Grid();
		StackPanel root = new StackPanel
		{
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0, 6, 0, 0)
		};
		g.Children.Add(root);

		// 问候头：日期 + 问候语
		homeGreeting = new TextBlock
		{
			FontSize = 14,
			FontWeight = FontWeights.SemiBold,
			Foreground = TextBrush,
			Margin = new Thickness(0, 0, 0, 10)
		};
		root.Children.Add(homeGreeting);

		// 正在播放卡（首页唯一音乐入口：封面 + 曲目 + 上一首/播放暂停/下一首；无会话时整卡隐藏）
		homeMusicCard = new Border { CornerRadius = new CornerRadius(14), Background = CardBrush(), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
		Grid mc = new Grid();
		mc.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		mc.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		mc.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		homeMusicCover = new System.Windows.Controls.Image
		{
			Width = 46,
			Height = 46,
			Stretch = Stretch.UniformToFill,
			Margin = new Thickness(0, 0, 10, 0),
			VerticalAlignment = VerticalAlignment.Center,
			Clip = new RectangleGeometry(new Rect(0, 0, 46, 46), 10, 10)
		};
		Grid.SetColumn(homeMusicCover, 0);
		mc.Children.Add(homeMusicCover);
		StackPanel mt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
		TextBlock mtLabel = new TextBlock { Text = "正在播放", FontSize = 10.5, Foreground = MutedBrush };
		homeMusicTitle = new TextBlock { Text = "未在播放", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200, Margin = new Thickness(0, 2, 0, 0) };
		homeMusicArtist = new TextBlock { Text = "", FontSize = 11, Foreground = MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 200 };
		mt.Children.Add(mtLabel);
		mt.Children.Add(homeMusicTitle);
		mt.Children.Add(homeMusicArtist);
		Grid.SetColumn(mt, 1);
		mc.Children.Add(mt);
		StackPanel btnRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		homePrevBtn = new Border
		{
			Width = 26,
			Height = 26,
			CornerRadius = new CornerRadius(13),
			Background = Brushes.Transparent,
			Cursor = Cursors.Hand,
			VerticalAlignment = VerticalAlignment.Center,
			Child = IslandIcons.Previous(IconBrush(), 13)
		};
		homePrevBtn.MouseLeftButtonUp += delegate
		{
			try
			{
				if (M != null)
				{
					M.Action("previous");
				}
			}
			catch
			{
			}
		};
		btnRow.Children.Add(homePrevBtn);
		homePlayBtn = new Border
		{
			Width = 34,
			Height = 34,
			CornerRadius = new CornerRadius(17),
			Background = PlayButtonBrush(),
			Cursor = Cursors.Hand,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(4, 0, 4, 0),
			Child = IslandIcons.Play(PlayIconBrush(), 18)
		};
		homePlayBtn.MouseLeftButtonUp += delegate
		{
			try
			{
				if (M == null)
				{
					return;
				}
				if (M.Local && !M.Session.Available && !M.Playing)
				{
					M.Pick(this);
				}
				M.Action("toggle");
			}
			catch
			{
			}
		};
		btnRow.Children.Add(homePlayBtn);
		homeNextBtn = new Border
		{
			Width = 26,
			Height = 26,
			CornerRadius = new CornerRadius(13),
			Background = Brushes.Transparent,
			Cursor = Cursors.Hand,
			VerticalAlignment = VerticalAlignment.Center,
			Child = IslandIcons.Next(IconBrush(), 13)
		};
		homeNextBtn.MouseLeftButtonUp += delegate
		{
			try
			{
				if (M != null)
				{
					M.Action("next");
				}
			}
			catch
			{
			}
		};
		btnRow.Children.Add(homeNextBtn);
		Grid.SetColumn(btnRow, 2);
		mc.Children.Add(btnRow);
		homeMusicCard.Child = mc;
		root.Children.Add(homeMusicCard);

		// 暂存架：文件图标+文件名横排（复用首页磁贴视觉语言）；无文件时整卡隐藏
		root.Children.Add(BuildShelfCard());
		RebuildShelfUi();

		// 快捷开关：3×2 网格（WiFi/蓝牙/专注/音量/亮度/输出）。
		// WiFi/蓝牙磁贴点击只进对应列表页（开关在列表页内操作），不再“一点就关”造成误触。
		UniformGrid tiles = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 10) };
		Border hWifi = HomeTile("Wi-Fi", IslandIcons.PathIcon("M11.8 20 h0.4 M2 8.82 a15 15 0 0 1 20 0 M5 12.86 a10 10 0 0 1 14 0 M8.5 16.43 a5 5 0 0 1 7 0", IconBrush(), 16, fill: false, strokeWidth: 2.0), homeWifiStatus = new TextBlock { Text = "--", FontSize = 10, Foreground = MutedBrush }, delegate { SetPage(10); });
		Border hBt = HomeTile("蓝牙", IslandIcons.PathIcon("m7 7 l10 10 l-5 5 V2 l5 5 L7 17", IconBrush(), 16, fill: false, strokeWidth: 2.0), homeBtStatus = new TextBlock { Text = "--", FontSize = 10, Foreground = MutedBrush }, delegate { SetPage(11); });
		Border hFocus = HomeTile("专注", new TextBlock { Text = "??", FontSize = 14 }, homeFocusText = new TextBlock { Text = "点击开始", FontSize = 10, Foreground = MutedBrush }, delegate { OpenFocusPanel(); });
		Border hVol = HomeTile("音量", IslandIcons.Speaker(IconBrush(), 16), homeVolumeText = new TextBlock { Text = "--", FontSize = 10, Foreground = MutedBrush }, delegate { SetPage(3); });
		Border hBri = HomeTile("亮度", IslandIcons.PathIcon("M8 12 a4 4 0 1 1 8 0 a4 4 0 1 1 -8 0 M12 2 v2 M12 20 v2 M4.93 4.93 l1.41 1.41 M17.66 17.66 l1.41 1.41 M2 12 h2 M20 12 h2 M6.34 17.66 l-1.41 1.41 M19.07 4.93 l-1.41 1.41", IconBrush(), 16, fill: false, strokeWidth: 1.6), homeBrightnessText = new TextBlock { Text = "--", FontSize = 10, Foreground = MutedBrush }, delegate { SetPage(3); });
		Border hOut = HomeTile("输出", IslandIcons.PathIcon("M4 9.5 V14.5 H7.5 L12.5 19 V5 L7.5 9.5 Z M15.5 8.8 A3.8 3.8 0 0 1 15.5 15.2", IconBrush(), 16, fill: false, strokeWidth: 1.6), new TextBlock { Text = "设备", FontSize = 10, Foreground = MutedBrush }, delegate { SetPage(3); });
		tiles.Children.Add(hWifi);
		tiles.Children.Add(hBt);
		tiles.Children.Add(hFocus);
		tiles.Children.Add(hVol);
		tiles.Children.Add(hBri);
		tiles.Children.Add(hOut);
		root.Children.Add(tiles);

		// 通知预览卡
		Border notifCard = new Border { CornerRadius = new CornerRadius(14), Background = CardBrush(), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 10), Cursor = Cursors.Hand };
		StackPanel np = new StackPanel();
		Grid nh = new Grid();
		nh.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		nh.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		TextBlock nhTitle = new TextBlock { Text = "最近通知", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = TextBrush };
		Border moreNotif = TextButton("查看全部", delegate { SetPage(1); });
		Grid.SetColumn(moreNotif, 1);
		nh.Children.Add(nhTitle);
		nh.Children.Add(moreNotif);
		np.Children.Add(nh);
		homeNotifStack = new StackPanel();
		np.Children.Add(homeNotifStack);
		notifCard.Child = np;
		notifCard.MouseLeftButtonUp += delegate { SetPage(1); };
		root.Children.Add(notifCard);

		// 剪贴板预览卡
		Border clipCard = new Border { CornerRadius = new CornerRadius(14), Background = CardBrush(), Padding = new Thickness(12, 8, 12, 8), Cursor = Cursors.Hand };
		StackPanel cp = new StackPanel();
		Grid ch = new Grid();
		ch.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		ch.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		TextBlock chTitle = new TextBlock { Text = "剪贴板", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = TextBrush };
		Border moreClip = TextButton("查看全部", delegate { SetPage(2); });
		Grid.SetColumn(moreClip, 1);
		ch.Children.Add(chTitle);
		ch.Children.Add(moreClip);
		cp.Children.Add(ch);
		homeClipStack = new StackPanel();
		cp.Children.Add(homeClipStack);
		clipCard.Child = cp;
		clipCard.MouseLeftButtonUp += delegate { SetPage(2); };
		root.Children.Add(clipCard);

		return g;
	}

	private Border HomeTile(string title, FrameworkElement icon, TextBlock value, MouseButtonEventHandler click)
	{
		Border tile = new Border
		{
			CornerRadius = new CornerRadius(12),
			Background = CardBrush(),
			Cursor = Cursors.Hand,
			Padding = new Thickness(10, 8, 10, 8),
			Margin = new Thickness(3),
			ToolTip = title
		};
		StackPanel sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
		icon.HorizontalAlignment = HorizontalAlignment.Center;
		icon.VerticalAlignment = VerticalAlignment.Center;
		sp.Children.Add(icon);
		TextBlock name = new TextBlock { Text = title, FontSize = 10.5, Foreground = MutedBrush, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) };
		sp.Children.Add(name);
		value.HorizontalAlignment = HorizontalAlignment.Center;
		sp.Children.Add(value);
		tile.Child = sp;
		tile.MouseLeftButtonUp += delegate (object s, MouseButtonEventArgs e)
		{
			click(s, e);
			Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(RefreshHomePage));
		};
		return tile;
	}

	public void RefreshHomePage()
	{
		try
		{
			if (homeGreeting == null)
			{
				return;
			}
			DateTime now = DateTime.Now;
			string greet = now.Hour < 6 ? "夜深了" : now.Hour < 12 ? "早上好" : now.Hour < 18 ? "下午好" : "晚上好";
			homeGreeting.Text = now.ToString("M月d日 dddd") + " · " + greet;
			Store.Trace("ISLAND home title=" + homeGreeting.Text);
			// 正在播放卡：有媒体会话（音乐程序在运行）或本地播放器才显示，否则整卡隐藏
			bool musicVisible = M != null && (M.Session.Available || M.Local);
			homeMusicCard.Visibility = musicVisible ? Visibility.Visible : Visibility.Collapsed;
			if (musicVisible)
			{
				bool hasTrack = !string.IsNullOrEmpty(M.Title);
				homeMusicTitle.Text = hasTrack ? M.Title : "未在播放";
				homeMusicArtist.Text = hasTrack && !string.IsNullOrEmpty(M.Artist) ? M.Artist : "开始播放后这里会显示曲目";
				homePlayBtn.Child = M.Playing ? IslandIcons.Pause(PlayIconBrush(), 18) : IslandIcons.Play(PlayIconBrush(), 18);
				homeMusicCover.Source = M.Artwork;
			}
			// 音量/亮度
			try
			{
				AudioCore.TryGetVolume(out float vol, out bool muted);
				homeVolumeText.Text = muted ? "静音" : ((int)Math.Round(vol * 100.0)).ToString();
			}
			catch
			{
				homeVolumeText.Text = "--";
			}
			try
			{
				int? b = BrightnessCore.TryGet();
				homeBrightnessText.Text = b.HasValue ? b.Value.ToString() : "--";
			}
			catch
			{
				homeBrightnessText.Text = "--";
			}
			// 专注
			if (focusTimer != null && focusTimer.IsEnabled)
			{
				int m = (int)(focusRemainingSec / 60.0);
				int s = (int)(focusRemainingSec % 60.0);
				homeFocusText.Text = m.ToString("00") + ":" + s.ToString("00");
			}
			else
			{
				homeFocusText.Text = "点击开始";
			}
			// WiFi/蓝牙（异步）
			Task.Run(delegate
			{
				try
				{
					CcReply reply = Bridge.State();
					bool wifi = false, bt = false;
					string v = reply.Value ?? "";
					foreach (string part in v.Split('|'))
					{
						if (part.StartsWith("wifi:", StringComparison.OrdinalIgnoreCase))
						{
							wifi = part.EndsWith("on", StringComparison.OrdinalIgnoreCase);
						}
						else if (part.StartsWith("bt:", StringComparison.OrdinalIgnoreCase))
						{
							bt = part.EndsWith("on", StringComparison.OrdinalIgnoreCase);
						}
					}
					Dispatcher.BeginInvoke(new Action(delegate
					{
						homeWifiStatus.Text = wifi ? "已开启" : "已关闭";
						homeBtStatus.Text = bt ? "已开启" : "已关闭";
					}));
				}
				catch (Exception ex)
				{
					Store.LogError("IslandWindow.RefreshHomePage.WifiBt", ex);
				}
			});
			// 通知预览（最多 3 条）
			homeNotifStack.Children.Clear();
			List<IslandNotification> notifs = IslandNotifications.Recent();
			if (notifs.Count == 0)
			{
				homeNotifStack.Children.Add(new TextBlock { Text = "暂无通知", FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 4, 0, 0) });
			}
			else
			{
				bool hideBody = O.HideNotifyBody || IslandClipboard.PrivacyActive;
				foreach (IslandNotification n in notifs.Take(3))
				{
					Grid rg = new Grid();
					rg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
					rg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
					TextBlock dot = new TextBlock { Text = "?", FontSize = 12, Foreground = IconBrush(), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 6, 0) };
					Grid.SetColumn(dot, 0);
					rg.Children.Add(dot);
					string app = string.IsNullOrEmpty(n.AppName) ? "新通知" : n.AppName;
					string body = hideBody ? "" : ((n.Body ?? "").Replace("\r", " ").Replace("\n", " "));
					if (body.Length > 60)
					{
						body = body.Substring(0, 60) + "…";
					}
					TextBlock line = new TextBlock { Text = app + (body.Length > 0 ? " · " + body : ""), FontSize = 11, Foreground = TextBrush, TextTrimming = TextTrimming.CharacterEllipsis };
					Grid.SetColumn(line, 1);
					rg.Children.Add(line);
					rg.Margin = new Thickness(0, 4, 0, 0);
					homeNotifStack.Children.Add(rg);
				}
			}
			// 剪贴板预览（最多 3 条）
			homeClipStack.Children.Clear();
			List<IslandClipboard.ClipItem> clips = IslandClipboard.Items();
			if (clips.Count == 0)
			{
				homeClipStack.Children.Add(new TextBlock { Text = "剪贴板为空", FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 4, 0, 0) });
			}
			else
			{
				foreach (IslandClipboard.ClipItem ci in clips.Take(3))
				{
					string preview = ci.Kind == "image" ? "??? 图片" : (ci.Text ?? "").Replace("\r", " ").Replace("\n", " ");
					if (preview.Length > 60)
					{
						preview = preview.Substring(0, 60) + "…";
					}
					homeClipStack.Children.Add(new TextBlock { Text = preview, FontSize = 11, Foreground = TextBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) });
				}
			}
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.RefreshHomePage", ex);
		}
	}
	// —— 展开态聚合首页（完）——

	// 查看页（sub page 13）：点列表项先看标题与内容，右上角"编辑"才进编辑页。
	private Grid BuildNoteViewPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		Grid titleRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
		titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		noteViewTitle = new TextBlock
		{
			FontSize = 17,
			FontWeight = FontWeights.SemiBold,
			Foreground = TextBrush,
			TextWrapping = TextWrapping.Wrap,
			VerticalAlignment = VerticalAlignment.Center
		};
		titleRow.Children.Add(noteViewTitle);
		Border viewEditBtn = TextButton("编辑", delegate
		{
			if (currentNote != null)
			{
				OpenNoteEditor(currentNote, false);
			}
		});
		viewEditBtn.Margin = new Thickness(10, 0, 0, 0);
		viewEditBtn.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(viewEditBtn, 1);
		titleRow.Children.Add(viewEditBtn);
		Grid.SetRow(titleRow, 0);
		g.Children.Add(titleRow);

		noteViewBody = new TextBlock
		{
			FontSize = 13,
			Foreground = TextBrush,
			TextWrapping = TextWrapping.Wrap,
			LineHeight = 20,
			Margin = new Thickness(0, 0, 0, 10)
		};
		Grid.SetRow(noteViewBody, 1);
		g.Children.Add(noteViewBody);

		noteViewStatus = new TextBlock { FontSize = 11, Foreground = MutedBrush };
		Grid.SetRow(noteViewStatus, 2);
		g.Children.Add(noteViewStatus);
		return g;
	}

	private void OpenNoteViewer(NoteItem item)
	{
		NotesRepository repo = C.Notes;
		if (repo == null || item == null)
		{
			return;
		}
		currentNote = item;
		noteNewMode = false;
		noteViewTitle.Text = string.IsNullOrWhiteSpace(item.Title) ? item.DisplayTitle : item.Title;
		noteViewBody.Text = string.IsNullOrWhiteSpace(item.Body) ? "（空内容）" : item.Body;
		noteViewStatus.Text = "更新 " + new DateTime(item.Updated, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm") + (item.RemindAt > 0 ? " · 提醒 " + FormatRemind(item.RemindAt) : "");
		subBack = 4;
		SetPage(13);
	}

	// 编辑/新建随手记的独立页面（sub page 12）。标题与内容都不是必填项：
	// 空标题自动记为“未命名”，空内容也允许保存。
	private Grid BuildNoteEditPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		// 提醒行：状态 + 设置按钮
		Grid remindRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
		remindRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		remindRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		StackPanel remindInfo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		remindInfo.Children.Add(new TextBlock { Text = "提醒  ", FontSize = 11.5, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center });
		remindLabel = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, Text = "未设置" };
		remindInfo.Children.Add(remindLabel);
		Grid.SetColumn(remindInfo, 0);
		remindRow.Children.Add(remindInfo);
		Border remindToggle = TextButton("设置", delegate
		{
			if (remindPanel == null)
			{
				return;
			}
			remindPanel.Visibility = remindPanel.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
			SyncExpandedSize();
		});
		remindToggle.VerticalAlignment = VerticalAlignment.Center;
		Grid.SetColumn(remindToggle, 1);
		remindRow.Children.Add(remindToggle);
		Grid.SetRow(remindRow, 0);
		g.Children.Add(remindRow);

		// 提醒设置面板（默认收起）
		remindPanel = new Border
		{
			Visibility = Visibility.Collapsed,
			CornerRadius = new CornerRadius(10),
			Background = CardBrush(),
			Padding = new Thickness(10, 8, 10, 8),
			Margin = new Thickness(0, 0, 0, 8)
		};
		StackPanel remindBody = new StackPanel();
		StackPanel presets = new StackPanel { Orientation = Orientation.Horizontal };
		Border p30 = TextButton("30 分钟后", delegate { SetRemind(DateTime.Now.AddMinutes(30)); });
		p30.Margin = new Thickness(0, 0, 4, 0);
		Border p60 = TextButton("1 小时后", delegate { SetRemind(DateTime.Now.AddHours(1)); });
		p60.Margin = new Thickness(0, 0, 4, 0);
		Border p20 = TextButton("今晚 20:00", delegate
		{
			DateTime t2 = DateTime.Today.AddHours(20);
			if (t2 <= DateTime.Now)
			{
				t2 = t2.AddDays(1);
			}
			SetRemind(t2);
		});
		p20.Margin = new Thickness(0, 0, 4, 0);
		Border p9 = TextButton("明天 09:00", delegate { SetRemind(DateTime.Today.AddDays(1).AddHours(9)); });
		p9.Margin = new Thickness(0, 0, 4, 0);
		presets.Children.Add(p30);
		presets.Children.Add(p60);
		presets.Children.Add(p20);
		presets.Children.Add(p9);
		remindBody.Children.Add(presets);
		StackPanel quick = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
		Border q5 = TextButton("5 分钟后", delegate { SetRemind(DateTime.Now.AddMinutes(5)); });
		q5.Margin = new Thickness(0, 0, 4, 0);
		Border q15 = TextButton("15 分钟后", delegate { SetRemind(DateTime.Now.AddMinutes(15)); });
		q15.Margin = new Thickness(0, 0, 4, 0);
		Border q45 = TextButton("45 分钟后", delegate { SetRemind(DateTime.Now.AddMinutes(45)); });
		q45.Margin = new Thickness(0, 0, 4, 0);
		Border q2h = TextButton("2 小时后", delegate { SetRemind(DateTime.Now.AddHours(2)); });
		q2h.Margin = new Thickness(0, 0, 4, 0);
		quick.Children.Add(q5);
		quick.Children.Add(q15);
		quick.Children.Add(q45);
		quick.Children.Add(q2h);
		remindBody.Children.Add(quick);
		Grid custom = new Grid { Margin = new Thickness(0, 8, 0, 0) };
		custom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		custom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		custom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		custom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		remindCustom = RoundTextBox("自定义时间（HH:mm）");
		remindCustom.Width = 76;
		remindCustom.MaxLength = 5;
		remindCustom.FontSize = 12.5;
		remindCustom.VerticalContentAlignment = VerticalAlignment.Center;
		Grid.SetColumn(remindCustom, 0);
		custom.Children.Add(remindCustom);
		TextBlock hint = new TextBlock { Text = "  如 21:30", FontSize = 11.5, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center };
		Grid.SetColumn(hint, 1);
		custom.Children.Add(hint);
		Border setCustom = TextButton("设提醒", delegate
		{
			DateTime parsed;
			if (!DateTime.TryParseExact((remindCustom.Text ?? "").Trim(), "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out parsed))
			{
				remindCustom.Text = "";
				return;
			}
			DateTime target = DateTime.Today.Add(parsed.TimeOfDay);
			if (target <= DateTime.Now)
			{
				target = target.AddDays(1);
			}
			SetRemind(target);
			remindCustom.Text = "";
		});
		setCustom.Margin = new Thickness(10, 0, 0, 0);
		Grid.SetColumn(setCustom, 2);
		custom.Children.Add(setCustom);
		Border clearRemind = TextButton("清除", delegate { ClearRemind(); });
		clearRemind.Margin = new Thickness(6, 0, 0, 0);
		Grid.SetColumn(clearRemind, 3);
		custom.Children.Add(clearRemind);
		remindBody.Children.Add(custom);
		remindPanel.Child = remindBody;
		Grid.SetRow(remindPanel, 1);
		g.Children.Add(remindPanel);

		// 标题（可留空）
		noteTitle = RoundTextBox("标题（可留空）");
		noteTitle.FontSize = 14;
		noteTitle.MaxLength = 120;
		noteTitle.FontWeight = FontWeights.SemiBold;
		noteTitle.MinHeight = 34;
		noteTitle.TextWrapping = TextWrapping.Wrap;
		noteTitle.VerticalContentAlignment = VerticalAlignment.Center;
		noteTitle.Margin = new Thickness(0, 0, 0, 6);
		noteTitle.TextChanged += (object s, TextChangedEventArgs e) => NoteEdited();
		Grid.SetRow(noteTitle, 2);
		g.Children.Add(noteTitle);

		// 正文（可留空）
		noteBody = RoundTextBox("内容（可留空）");
		noteBody.Height = 170;
		noteBody.VerticalContentAlignment = VerticalAlignment.Top;
		noteBody.AcceptsReturn = true;
		noteBody.AcceptsTab = true;
		noteBody.TextWrapping = TextWrapping.Wrap;
		noteBody.FontSize = 13;
		noteBody.TextChanged += (object s, TextChangedEventArgs e) => NoteEdited();
		Grid.SetRow(noteBody, 3);
		g.Children.Add(noteBody);

		// 按钮行：保存（新建模式）/ 待办 / 导出 / 删除（编辑模式）
		StackPanel btns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
		saveBtn = TextButton("保存", delegate { SaveNewNote(); });
		saveBtn.Margin = new Thickness(0, 0, 4, 0);
		saveBtn.Visibility = Visibility.Collapsed;
		btns.Children.Add(saveBtn);
		btns.Children.Add(TextButton("? 待办", delegate
		{
			if (noteBody == null)
			{
				return;
			}
			noteBody.SelectedText = "? ";
			noteBody.Focus();
		}));
		btns.Children.Add(TextButton("导出", delegate { ExportCurrentNote(); }));
		Border delBtn = null;
		delBtn = TextButton("删除", delegate
		{
			NotesRepository repo = C.Notes;
			if (repo == null || currentNote == null)
			{
				return;
			}
			if (!(delBtn.Child is TextBlock tb))
			{
				return;
			}
			if (tb.Text != "确认删除？")
			{
				tb.Text = "确认删除？";
				DispatcherTimer tmr = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
				tmr.Tick += delegate
				{
					tmr.Stop();
					if (tb.Text == "确认删除？")
					{
						tb.Text = "删除";
					}
				};
				tmr.Start();
				return;
			}
			repo.Select(currentNote.Id);
			repo.Remove();
			RefreshNotesPage();
			SetPage(4);
		});
		delBtn.Visibility = Visibility.Collapsed;
		editDelBtn = delBtn;
		btns.Children.Add(delBtn);
		Grid.SetRow(btns, 4);
		g.Children.Add(btns);

		editStatus = new TextBlock
		{
			FontSize = 10.5,
			Foreground = MutedBrush,
			Margin = new Thickness(0, 8, 0, 0)
		};
		Grid.SetRow(editStatus, 5);
		g.Children.Add(editStatus);
		return g;
	}

	private void SetRemind(DateTime local)
	{
		NotesRepository repo = C.Notes;
		if (repo == null)
		{
			return;
		}
		long ticks = local.ToUniversalTime().Ticks;
		if (currentNote != null)
		{
			currentNote.RemindAt = ticks;
			repo.Changed();
		}
		else
		{
			pendingRemind = ticks; // 新建模式：保存时才落到新笔记
		}
		UpdateRemindLabel();
		remindPanel.Visibility = Visibility.Collapsed;
		SyncExpandedSize();
		if (editStatus != null)
		{
			editStatus.Text = repo.Status + " · 提醒 " + FormatRemind(ticks);
		}
	}

	private void ClearRemind()
	{
		NotesRepository repo = C.Notes;
		if (repo == null)
		{
			return;
		}
		if (currentNote != null)
		{
			currentNote.RemindAt = 0;
			repo.Changed();
		}
		pendingRemind = 0;
		UpdateRemindLabel();
		remindPanel.Visibility = Visibility.Collapsed;
		SyncExpandedSize();
		if (editStatus != null)
		{
			editStatus.Text = repo.Status + " · 已清除提醒";
		}
	}

	private void UpdateRemindLabel()
	{
		if (remindLabel == null)
		{
			return;
		}
		long ticks = currentNote != null ? currentNote.RemindAt : pendingRemind;
		remindLabel.Text = ticks > 0 ? FormatRemind(ticks) : "未设置";
	}

	private void SaveNewNote()
	{
		NotesRepository repo = C.Notes;
		if (repo == null || !noteNewMode)
		{
			return;
		}
		repo.Add();
		currentNote = repo.Book.Selected;
		currentNote.Title = (noteTitle.Text ?? "").Trim();
		currentNote.Body = noteBody.Text ?? "";
		currentNote.RemindAt = pendingRemind;
		pendingRemind = 0;
		repo.Changed();
		repo.Flush();
		RefreshNotesPage();
		SetPage(4);
	}

	private void ExportCurrentNote()
	{
		NotesRepository repo = C.Notes;
		if (repo == null || currentNote == null)
		{
			return;
		}
		repo.Flush();
		try
		{
			string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
			string safe = (currentNote.DisplayTitle ?? "随手记").Replace("\\", "_").Replace("/", "_").Replace(":", "_").Replace("*", "_").Replace("?", "_").Replace("\"", "_").Replace("<", "_").Replace(">", "_").Replace("|", "_");
			string dest = System.IO.Path.Combine(desktop, safe + "-" + DateTime.Now.ToString("MMdd-HHmm") + ".txt");
			repo.Export(dest);
			if (editStatus != null)
			{
				editStatus.Text = "已导出到桌面：" + System.IO.Path.GetFileName(dest);
			}
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.ExportCurrentNote", ex);
			if (editStatus != null)
			{
				editStatus.Text = "导出失败：" + ex.Message;
			}
		}
	}

	// 打开编辑页：isNew=true 时进入新建模式（标题/内容都可不填，保存才落盘）。
	private void OpenNoteEditor(NoteItem item, bool isNew = false)
	{
		NotesRepository repo = C.Notes;
		if (repo == null)
		{
			return;
		}
		noteNewMode = isNew;
		currentNote = isNew ? null : item;
		pendingRemind = isNew ? 0 : item.RemindAt;
		noteHeading = isNew ? "新建随手记" : "编辑随手记";
		editingNotes = true;
		noteTitle.Text = isNew ? "" : item.Title;
		noteBody.Text = isNew ? "" : item.Body;
		editingNotes = false;
		UpdateRemindLabel();
		remindPanel.Visibility = Visibility.Collapsed;
		saveBtn.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
		editDelBtn.Visibility = isNew ? Visibility.Collapsed : Visibility.Visible;
		subBack = 4;
		SetPage(12);
	}

	public void RefreshNotesPage()
	{
		NotesRepository repo = C.Notes;
		if (repo == null || noteList == null)
		{
			return;
		}
		noteList.Children.Clear();
		foreach (NoteItem item in repo.Book.Items.AsEnumerable().Reverse())
		{
			noteList.Children.Add(NoteRow(item));
		}
		if (noteStatus != null)
		{
			noteStatus.Text = "全部 " + repo.Book.Items.Count + " 条 · " + repo.Status;
		}
	}

	private void NoteEdited()
	{
		NotesRepository repo = C.Notes;
		if (repo == null || editingNotes || currentNote == null || noteNewMode)
		{
			return;
		}
		currentNote.Title = noteTitle.Text;
		currentNote.Body = noteBody.Text;
		repo.Changed();
		if (editStatus != null)
		{
			editStatus.Text = repo.Status;
		}
	}

	private Grid BuildControlPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

		// 快捷启动器（QuickLauncher）：回车呼出 GlassBoard 应用面板
		launcherBox = new System.Windows.Controls.TextBox
		{
			Margin = new Thickness(0, 0, 0, 0),
			MinHeight = 30,
			FontSize = 12,
			Background = ChipBrush(),
			Foreground = TextBrush,
			BorderThickness = new Thickness(0),
			CaretBrush = TextBrush,
			Padding = new Thickness(8, 4, 8, 4),
			Visibility = O.QuickLauncher ? Visibility.Visible : Visibility.Collapsed,
			ToolTip = "快捷启动器：输入应用名，回车打开 GlassBoard 应用面板"
		};
		launcherBox.KeyDown += delegate (object s, KeyEventArgs e)
		{
			if (e.Key != Key.Enter)
			{
				return;
			}
			e.Handled = true;
			try
			{
				C?.Toggle(true);
			}
			catch
			{
			}
			launcherBox.Clear();
			Collapse();
		};
		Grid.SetRow(launcherBox, 7);
		g.Children.Add(launcherBox);

		Grid tiles = new Grid();
		tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		wifiTile = SmallTile("Wi-Fi", b => IslandIcons.PathIcon("M11.8 20 h0.4 M2 8.82 a15 15 0 0 1 20 0 M5 12.86 a10 10 0 0 1 14 0 M8.5 16.43 a5 5 0 0 1 7 0", b, 18, fill: false, strokeWidth: 2.0), out wifiStatus, out wifiTileName, delegate { ToggleRadio("wifi"); }, delegate { SetPage(10); });
		btTile = SmallTile("蓝牙", b => IslandIcons.PathIcon("m7 7 l10 10 l-5 5 V2 l5 5 L7 17", b, 18, fill: false, strokeWidth: 2.0), out btStatus, out btTileName, delegate { ToggleRadio("bt"); }, delegate { SetPage(11); });
		// 番茄钟瓦片：点击开始/停止专注倒计时（FocusMode 设置持久化）
		focusTile = SmallTile("专注", b => new TextBlock { Text = "??", FontSize = 16, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center }, out focusStatus, out focusName, delegate { ToggleFocus(); });
		Grid.SetColumn(wifiTile, 0);
		Grid.SetColumn(btTile, 1);
		Grid.SetColumn(focusTile, 2);
		wifiTile.Margin = new Thickness(0, 0, 5, 0);
		btTile.Margin = new Thickness(5, 0, 5, 0);
		focusTile.Margin = new Thickness(5, 0, 0, 0);
		tiles.Children.Add(wifiTile);
		tiles.Children.Add(btTile);
		tiles.Children.Add(focusTile);
		Grid.SetRow(tiles, 0);
		g.Children.Add(tiles);

		Grid volumeRow = new Grid { Margin = new Thickness(2, 10, 2, 0) };
		volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		// 音量图标放在最前面，并兼作静音按钮：点击切换静音，静音时图标变暗。
		volumeIconHost = new Border
		{
			Width = 30,
			Height = 24,
			VerticalAlignment = VerticalAlignment.Center,
			Cursor = Cursors.Hand,
			ToolTip = "点击静音 / 取消静音",
			Child = IslandIcons.Speaker(TextBrush, 16)
		};
		volumeIconHost.MouseLeftButtonUp += delegate
		{
			AudioCore.TryGetVolume(out float vol, out bool m);
			AudioCore.TrySetMute(!m);
			RefreshControlQuick();
		};
		Grid.SetColumn(volumeIconHost, 0);
		volumeRow.Children.Add(volumeIconHost);
		volumeSlider = new Slider { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0), Style = BuildProgressSliderStyle() };
		volumeSlider.ValueChanged += delegate
		{
			if (volumeSyncing)
			{
				return;
			}
			// 修正音量刻度：滑杆 0-100，WASAPI 接口收 0-1
			AudioCore.TrySetVolume((float)(volumeSlider.Value / 100.0));
			volumeValue.Text = ((int)Math.Round(volumeSlider.Value)).ToString();
			ShowHud("?? 音量", volumeSlider.Value, volumeValue.Text);
		};
		Grid.SetColumn(volumeSlider, 1);
		volumeRow.Children.Add(volumeSlider);
		volumeValue = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MinWidth = 26, TextAlignment = TextAlignment.Right };
		Grid.SetColumn(volumeValue, 2);
		volumeRow.Children.Add(volumeValue);
		Grid.SetRow(volumeRow, 1);
		g.Children.Add(volumeRow);

		Grid outputRow = new Grid { Margin = new Thickness(2, 10, 2, 0) };
		outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		outputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		// 输出设备行图标：与音量行同宽的扬声器轮廓，保证各行图标左对齐（此前该行无图标）
		outputIconHost = new Border { Width = 30, Height = 24, VerticalAlignment = VerticalAlignment.Center, Child = IslandIcons.PathIcon("M4 9.5 V14.5 H7.5 L12.5 19 V5 L7.5 9.5 Z M15.5 8.8 A3.8 3.8 0 0 1 15.5 15.2 M17.5 6.8 A6.5 6.5 0 0 1 17.5 17.2", MutedBrush, 16, fill: false, strokeWidth: 1.6) };
		Grid.SetColumn(outputIconHost, 0);
		outputRow.Children.Add(outputIconHost);
		TextBlock outLabel = new TextBlock { Text = "输出设备", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), Foreground = TextBrush };
		outputLabel = outLabel;
		Grid.SetColumn(outLabel, 1);
		outputRow.Children.Add(outLabel);
		outputCombo = new ComboBox { VerticalAlignment = VerticalAlignment.Center, Height = 28, Style = BuildComboStyle(), ItemContainerStyle = BuildComboItemStyle(), Focusable = false };
		outputCombo.SelectionChanged += delegate
		{
			if (outputCombo.SelectedItem is AudioCore.AudioDevice d && !d.IsDefault)
			{
				AudioCore.TrySetDefault(d.Id);
			}
		};
		Grid.SetColumn(outputCombo, 2);
		outputRow.Children.Add(outputCombo);
		Grid.SetRow(outputRow, 2);
		g.Children.Add(outputRow);

		Grid brightnessRow = new Grid { Margin = new Thickness(2, 10, 2, 0) };
		brightnessRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		brightnessRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		brightnessRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		brightnessIconHost = new Border { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center, Child = IslandIcons.PathIcon("M8 12 a4 4 0 1 1 8 0 a4 4 0 1 1 -8 0 M12 2 v2 M12 20 v2 M4.93 4.93 l1.41 1.41 M17.66 17.66 l1.41 1.41 M2 12 h2 M20 12 h2 M6.34 17.66 l-1.41 1.41 M19.07 4.93 l-1.41 1.41", TextBrush, 16, fill: false, strokeWidth: 1.6) };
		Grid.SetColumn(brightnessIconHost, 0);
		brightnessRow.Children.Add(brightnessIconHost);
		brightnessSlider = new Slider { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0), Style = BuildProgressSliderStyle() };
		brightnessSlider.ValueChanged += delegate
		{
			if (brightnessSyncing)
			{
				return;
			}
			BrightnessCore.TrySet((int)Math.Round(brightnessSlider.Value));
			brightnessValue.Text = ((int)Math.Round(brightnessSlider.Value)).ToString();
			ShowHud("?? 亮度", brightnessSlider.Value, brightnessValue.Text);
		};
		Grid.SetColumn(brightnessSlider, 1);
		brightnessRow.Children.Add(brightnessSlider);
		brightnessValue = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, MinWidth = 26, TextAlignment = TextAlignment.Right };
		Grid.SetColumn(brightnessValue, 2);
		brightnessRow.Children.Add(brightnessValue);
		Grid.SetRow(brightnessRow, 3);
		g.Children.Add(brightnessRow);

		// 电量区：电脑 / 鼠标 / 键盘——只显示检测到有效电量的项目，无数据整卡隐藏。
		Grid batteryRow = new Grid { Margin = new Thickness(2, 12, 2, 0) };
		WrapPanel batteryWrap = new WrapPanel();
		pcBatCard = BuildBatteryCard(out pcBatText);
		mouseBatCard = BuildBatteryCard(out mouseBatText);
		kbBatCard = BuildBatteryCard(out kbBatText);
		batteryWrap.Children.Add(pcBatCard);
		batteryWrap.Children.Add(mouseBatCard);
		batteryWrap.Children.Add(kbBatCard);
		batteryRow.Children.Add(batteryWrap);
		Grid.SetRow(batteryRow, 4);
		g.Children.Add(batteryRow);

		// 电源行：电源（睡眠/重启/关机菜单）、锁屏、打开设置
		Grid powerRow = new Grid { Margin = new Thickness(0, 12, 0, 0) };
		powerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		powerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		powerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		TextBlock pst1, pst2, pst3, pnm1, pnm2, pnm3;
		Border powerTile = SmallTile("电源", b => new TextBlock { Text = "?", FontSize = 16, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center }, out pst1, out pnm1, (object s, MouseButtonEventArgs e) => OpenPowerMenu());
		Border lockTile = SmallTile("锁屏", b => new TextBlock { Text = "??", FontSize = 16, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center }, out pst2, out pnm2, (object s, MouseButtonEventArgs e) =>
		{
			try
			{
				Collapse();
				Native.Lock();
			}
			catch (Exception ex)
			{
				Store.LogError("IslandWindow.BuildControlPage.Lock", ex);
			}
		});
		Border settingsTile = SmallTile("设置", b => new TextBlock { Text = "?", FontSize = 16, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center }, out pst3, out pnm3, (object s, MouseButtonEventArgs e) =>
		{
			try
			{
				Collapse();
				C.Settings();
			}
			catch (Exception ex)
			{
				Store.LogError("IslandWindow.BuildControlPage.Settings", ex);
			}
		});
		Grid.SetColumn(powerTile, 0);
		Grid.SetColumn(lockTile, 1);
		Grid.SetColumn(settingsTile, 2);
		powerTile.Margin = new Thickness(0, 0, 5, 0);
		lockTile.Margin = new Thickness(5, 0, 5, 0);
		settingsTile.Margin = new Thickness(5, 0, 0, 0);
		powerRow.Children.Add(powerTile);
		powerRow.Children.Add(lockTile);
		powerRow.Children.Add(settingsTile);
		Grid.SetRow(powerRow, 5);
		g.Children.Add(powerRow);

		Grid note = new Grid { Margin = new Thickness(2, 12, 2, 0) };
		controlNote = new TextBlock
		{
			Text = "点磁贴开/关 Wi-Fi 与蓝牙，点磁贴右侧箭头进入网络列表与蓝牙设备页。",
			FontSize = 11,
			TextWrapping = TextWrapping.Wrap,
			Foreground = MutedBrush
		};
		note.Children.Add(controlNote);
		Grid.SetRow(note, 6);
		g.Children.Add(note);
		return g;
	}

	[DllImport("PowrProf.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.U1)]
	private static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWake);

	// 电源菜单：睡眠 / 重启 / 关机（两段式：点瓦片出菜单，点菜单项执行）
	private void OpenPowerMenu()
	{
		try
		{
			ContextMenu menu = MenuTheme.Create(LightTheme, C.Prefs.Dock.Accent, C.Prefs.Dock.Material.Tint, (int)C.Prefs.Dock.OpacityPercent);
			string[] names = new string[3] { "睡眠", "重启", "关机" };
			for (int i = 0; i < names.Length; i++)
			{
				int action = i;
				MenuItem item = new MenuItem
				{
					Header = names[i]
				};
				item.Click += (object s, RoutedEventArgs e) =>
				{
					try
					{
						Collapse();
						if (action == 0)
						{
							if (!SetSuspendState(hibernate: false, force: false, disableWake: false))
							{
								throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
							}
						}
						else
						{
							Process.Start(new ProcessStartInfo("shutdown.exe", (action == 1) ? "/r /t 0" : "/s /t 0")
							{
								UseShellExecute = false,
								CreateNoWindow = true
							});
						}
					}
					catch (Exception ex)
					{
						Store.Log(ex);
					}
				};
				menu.Items.Add(item);
			}
			menu.PlacementTarget = null;
			menu.Placement = PlacementMode.Bottom;
			menu.HorizontalOffset = 0.0;
			menu.VerticalOffset = 4.0;
			menu.IsOpen = true;
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	// 电量信息卡：图标 + 文本，默认隐藏，读到有效数据才显示（无数据不留空位）。
	private Border BuildBatteryCard(out TextBlock label)
	{
		Border card = new Border
		{
			CornerRadius = new CornerRadius(10),
			Background = CardBrush(),
			Padding = new Thickness(10, 7, 12, 7),
			Margin = new Thickness(0, 0, 8, 8),
			Visibility = Visibility.Collapsed
		};
		StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal };
		Border iconHost = new Border { Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center };
		sp.Children.Add(iconHost);
		label = new TextBlock
		{
			FontSize = 11,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(7, 0, 0, 0),
			Foreground = TextBrush,
			TextTrimming = TextTrimming.CharacterEllipsis,
			MaxWidth = 190
		};
		sp.Children.Add(label);
		card.Child = sp;
		card.Tag = iconHost;
		return card;
	}

	private static readonly string[] MouseIconPath = { "M8 3 H16 A6 6 0 0 1 22 9 V15 A6 6 0 0 1 16 21 H8 A6 6 0 0 1 2 15 V9 A6 6 0 0 1 8 3 Z M12 8 V11" };
	private static readonly string[] KeyboardIconPath = { "M2 7 H22 V17 H2 Z M6 10.2 H6.01 M10 10.2 H10.01 M14 10.2 H14.01 M18 10.2 H18.01 M6 13.8 H6.01 M10 13.8 H14 M18 13.8 H18.01" };

	private void FillBatteryCard(Border card, TextBlock label, double? level, bool charging, string deviceLabel, string iconPath)
	{
		card.Visibility = level.HasValue ? Visibility.Visible : Visibility.Collapsed;
		if (!level.HasValue || label == null)
		{
			return;
		}
		if (card.Tag is Border iconHost)
		{
			iconHost.Child = string.IsNullOrEmpty(iconPath)
				? IslandIcons.Battery(level.Value, charging, IconBrush(), MutedBrush, 16)
				: IslandIcons.PathIcon(iconPath, IconBrush(), 16, fill: false);
		}
		string text = string.IsNullOrWhiteSpace(deviceLabel) ? "" : deviceLabel + "  ";
		text += Math.Round(level.Value) + "%";
		if (charging)
		{
			text += "（充电中）";
		}
		label.Text = text;
	}

	// 控制页电量区刷新：仅在有有效数据时显示对应卡片。
	private void RefreshBatteryRow()
	{
		try
		{
			BatteryCore.BatteryState st = BatteryCore.Current;
			FillBatteryCard(pcBatCard, pcBatText, st.PcLevel, st.PcCharging == true, "电脑", null);
			string mouseLabel = string.IsNullOrWhiteSpace(st.MouseName) || st.MouseName == "HID 设备" ? "鼠标" : "鼠标 · " + st.MouseName;
			FillBatteryCard(mouseBatCard, mouseBatText, st.MouseLevel, false, mouseLabel, MouseIconPath[0]);
			string kbLabel = string.IsNullOrWhiteSpace(st.KeyboardName) || st.KeyboardName == "HID 设备" ? "键盘" : "键盘 · " + st.KeyboardName;
			FillBatteryCard(kbBatCard, kbBatText, st.KeyboardLevel, false, kbLabel, KeyboardIconPath[0]);
		}
		catch
		{
		}
	}

	private Border SmallTile(string title, Func<Brush, FrameworkElement> iconFactory, out TextBlock status, out TextBlock name, MouseButtonEventHandler click, Action onArrow = null)
	{
		Border b = new Border { CornerRadius = new CornerRadius(14), Background = CardBrush(), Cursor = Cursors.Hand, Padding = new Thickness(12, 10, 12, 10) };
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		Grid row = new Grid();
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		Grid.SetRow(row, 0);
		Grid iconHost = new Grid();
		iconHost.Children.Add(iconFactory(IconBrush()));
		row.Children.Add(iconHost);
		name = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
		Grid.SetColumn(name, 1);
		row.Children.Add(name);
		if (onArrow != null)
		{
			// 右侧小箭头：点磁贴本体=开/关，点箭头=进二级页面（网络列表/蓝牙设备）。
			// 无背景底色，悬停只提亮箭头本身；按下/抬起都拦截事件，防止误触到磁贴本体把 Wi-Fi/蓝牙关了。
			FrameworkElement chev = IslandIcons.Chevron(MutedBrush, 12);
			Border arrow = new Border
			{
				Width = 28,
				Height = 24,
				Background = Brushes.Transparent,
				VerticalAlignment = VerticalAlignment.Center,
				HorizontalAlignment = HorizontalAlignment.Right,
				Cursor = Cursors.Hand,
				Child = chev
			};
			arrow.MouseEnter += delegate
			{
				if (chev is Viewbox vb && vb.Child is Path cp)
				{
					cp.Stroke = TextBrush;
				}
			};
			arrow.MouseLeave += delegate
			{
				if (chev is Viewbox vb && vb.Child is Path cp)
				{
					cp.Stroke = MutedBrush;
				}
			};
			arrow.MouseLeftButtonDown += delegate (object s, MouseButtonEventArgs e)
			{
				e.Handled = true;
			};
			arrow.MouseLeftButtonUp += delegate (object s, MouseButtonEventArgs e)
			{
				e.Handled = true;
				try
				{
					onArrow();
				}
				catch
				{
				}
			};
			Grid.SetColumn(arrow, 2);
			row.Children.Add(arrow);
		}
		g.Children.Add(row);
		status = new TextBlock { FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
		Grid.SetRow(status, 1);
		g.Children.Add(status);
		b.Child = g;
		b.MouseLeftButtonUp += delegate (object s, MouseButtonEventArgs e)
		{
			// 防误触：箭头专属区（磁贴右侧 48px 内）的点击一律不触发开关，只交给箭头处理
			if (onArrow != null)
			{
				Point p = e.GetPosition(b);
				if (p.X >= Math.Max(0, b.ActualWidth - 48))
				{
					e.Handled = true;
					return;
				}
			}
			click(s, e);
		};
		return b;
	}

	private Grid BuildWifiPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		StackPanel head = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 6) };
		head.Children.Add(TextButton("刷新", delegate { LoadNetworks(true); }));
		Grid.SetRow(head, 0);
		g.Children.Add(head);
		ScrollViewer sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 320 };
		networkList = new StackPanel();
		sv.Content = networkList;
		Grid.SetRow(sv, 1);
		g.Children.Add(sv);
		return g;
	}

	private Grid BuildBtPage()
	{
		Grid g = new Grid();
		g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
		StackPanel head = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 6) };
		head.Children.Add(TextButton("刷新", delegate { LoadBtDevices(true); }));
		Grid.SetRow(head, 0);
		g.Children.Add(head);
		ScrollViewer sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = 320 };
		btDeviceList = new StackPanel();
		sv.Content = btDeviceList;
		Grid.SetRow(sv, 1);
		g.Children.Add(sv);
		return g;
	}

	// —??小部件构??—??
	private Brush ChipBrush()
	{
		// 自适应对比度：开启时底衬加深（浅色壁纸上文字/底衬对比更强）
		double strength = O.AdaptiveContrast ? 1.6 : 1.0;
		return new SolidColorBrush(textLight ? Color.FromArgb((byte)Math.Min(255.0, 26.0 * strength), 0, 0, 0) : Color.FromArgb((byte)Math.Min(255.0, 28.0 * strength), 255, 255, 255));
	}

// 覆盖基类文字画刷：不再跟随主??LightTheme，而是跟随“实际背景亮度”自适应对比度??
private new Brush TextBrush => IslandChrome.TextBrush(textLight);

	private new Brush MutedBrush => IslandChrome.MutedTextBrush(textLight);

	private Brush CardBrush()
	{
		return new SolidColorBrush(textLight ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(26, 255, 255, 255));
	}

	// 输入框专用：背景与文字保持强对比——浅色面板用白底深字，深色面板用深底亮字。
	private Brush InputBrush()
	{
		return new SolidColorBrush(textLight ? Color.FromArgb(125, 255, 255, 255) : Color.FromArgb(95, 0, 0, 0));
	}

	private Brush InputBorderBrush()
	{
		return new SolidColorBrush(textLight ? Color.FromArgb(90, 0, 0, 0) : Color.FromArgb(90, 255, 255, 255));
	}

	// 圆角输入框工厂：自定义模板 = 圆角 Border 壳 + PART_ContentHost，无系统原生外观。
	private TextBox RoundTextBox(string tooltip)
	{
		var tb = new TextBox
		{
			Foreground = TextBrush,
			CaretBrush = TextBrush,
			BorderThickness = new Thickness(1),
			Background = InputBrush(),
			BorderBrush = InputBorderBrush(),
			ToolTip = tooltip
		};
		var template = new ControlTemplate(typeof(TextBox));
		var shell = new FrameworkElementFactory(typeof(Border));
		shell.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
		shell.SetValue(Border.BorderThicknessProperty, new Thickness(1));
		shell.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		shell.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		shell.SetValue(Border.PaddingProperty, new Thickness(9, 5, 9, 5));
		var host = new FrameworkElementFactory(typeof(ScrollViewer));
		host.Name = "PART_ContentHost";
		host.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
		host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
		host.SetBinding(FrameworkElement.VerticalAlignmentProperty, new System.Windows.Data.Binding("VerticalContentAlignment") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
		shell.AppendChild(host);
		template.VisualTree = shell;
		tb.Template = template;
		return tb;
	}

	private Brush IconBrush()
	{
		return textLight ? (Brush)new SolidColorBrush(Color.FromRgb(40, 44, 52)) : (Brush)Brushes.White;
	}

// 页签区与主内容之间的分隔横线：极低透明度，深浅模式都有但都克制??
private Brush LineBrush()
	{
		return new SolidColorBrush(textLight ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255));
	}

// 文字颜色跟随岛的实际底色模式：跟随系统主题时按系统明暗，手动模式按岛深浅设置。
// 深色背景→白色文字，浅色背景→深色文字（不再按壁纸亮度判断）。
private void UpdateTextContrast()
	{
		try
		{
			bool sysLight = C.Prefs.Light;
			textLight = O.FollowSystemTheme ? sysLight : O.Light;
		}
		catch
		{
		}
	}

// 系统明暗切换时由 Hub 调用（即使岛不跟随系统主题，文字也跟随明暗）??
public void RefreshTextTheme()
	{
		try
		{
			bool before = textLight;
			UpdateTextContrast();
			Foreground = TextBrush;
			if (textLight != before)
			{
				RecolorTree(ContentGrid);
			}
			RestyleStatic();
// 跳动条颜色由 RebuildCollapsed ??IconBrush 重建；明暗翻转时顺手重建收起条??


if (textLight != before && mode == Mode.Collapsed)
			{
				RebuildCollapsed();
			}
			Store.Trace("ISLAND theme text light=" + textLight + " changed=" + (textLight != before));
		}
		catch
		{
		}
	}

// 对比度变化时整棵可视树重着色：只替换“旧主题画刷”颜色，保留低电量红点等语义色??
private void RecolorTree(DependencyObject node)
	{
		try
		{
			if (node is TextBlock tb && tb.Foreground is SolidColorBrush tbSc)
			{
				Color c = tbSc.Color;
				if (c.A == 230 && Math.Abs(c.R - 15) < 12 && Math.Abs(c.G - 15) < 12 && Math.Abs(c.B - 20) < 12)
				{
					tb.Foreground = TextBrush;
				}
				else if (c.A == 235 && Math.Abs(c.R - 245) < 12 && Math.Abs(c.G - 245) < 12 && Math.Abs(c.B - 250) < 12)
				{
					tb.Foreground = TextBrush;
				}
				else if (c.A == 170 && Math.Abs(c.R - 60) < 16 && Math.Abs(c.G - 60) < 16 && Math.Abs(c.B - 70) < 16)
				{
					tb.Foreground = MutedBrush;
				}
				else if (c.A == 160 && Math.Abs(c.R - 190) < 16 && Math.Abs(c.G - 195) < 16 && Math.Abs(c.B - 210) < 16)
				{
					tb.Foreground = MutedBrush;
				}
			}
			else if (node is System.Windows.Shapes.Shape shape)
			{
				if (shape.Fill is SolidColorBrush f)
				{
					Color c = f.Color;
					if (c.A == 255 && ((Math.Abs(c.R - 40) < 10 && Math.Abs(c.G - 44) < 10 && Math.Abs(c.B - 52) < 10) || (c.R > 250 && c.G > 250 && c.B > 250)))
					{
						shape.Fill = IconBrush();
					}
				}
				if (shape.Stroke is SolidColorBrush s)
				{
					Color c = s.Color;
					if (c.A == 255 && ((Math.Abs(c.R - 40) < 10 && Math.Abs(c.G - 44) < 10 && Math.Abs(c.B - 52) < 10) || (c.R > 250 && c.G > 250 && c.B > 250)))
					{
						shape.Stroke = IconBrush();
					}
				}
			}
			int count = VisualTreeHelper.GetChildrenCount(node);
			for (int i = 0; i < count; i++)
			{
				RecolorTree(VisualTreeHelper.GetChild(node, i));
			}
		}
		catch
		{
		}
	}

	private Border IconButton(FrameworkElement icon, Action click)
	{
		Border b = new Border
		{
			Width = 34,
			Height = 34,
			CornerRadius = new CornerRadius(17),
			Background = ChipBrush(),
			Cursor = Cursors.Hand,
			VerticalAlignment = VerticalAlignment.Center
		};
		Grid g = new Grid();
		icon.VerticalAlignment = VerticalAlignment.Center;
		icon.HorizontalAlignment = HorizontalAlignment.Center;
		g.Children.Add(icon);
		b.Child = g;
		if (click != null)
		{
			b.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) => click();
		}
		return b;
	}

	private Border TextButton(string label, Action click)
	{
		Border b = new Border
		{
			CornerRadius = new CornerRadius(8),
			Background = ChipBrush(),
			Cursor = Cursors.Hand,
			Margin = new Thickness(4, 0, 0, 0)
		};
		b.Child = new TextBlock { Text = label, FontSize = 12, Foreground = TextBrush, Margin = new Thickness(10, 4, 10, 4) };
		b.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) => click();
		return b;
	}

	private Border TabButton(string text, int page)
	{
		// 适中的内边距?? 个页签完整显示（不裁切），又尽量占满标签栏宽度，
// 避免与右侧叉号之间留出大段空白??

Border b = new Border { CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand, Padding = new Thickness(8, 5, 10, 5), Margin = new Thickness(0, 0, 1, 0), Tag = page };
// 页签按钮：Lucide 风格线条图标 + 文字（图标用 IconBrush 跟随明暗，文字用 TextBrush??

// 深浅两种模式下都统一，不再出现黑色页签）??

StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		sp.Children.Add(tabIcons[page](IconBrush()));
		TextBlock t = new TextBlock { Text = text, FontSize = 12.5, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
		sp.Children.Add(t);
		b.Child = sp;
		b.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) => SetPage(page);
		return b;
	}

	// —??模式切换 —??
	private void EnsureShown()
	{
		try
		{
// WPF 窗口首次显示必须调用 Show()；只设置 Visibility 不会让它出现??


if (PresentationSource.FromVisual(this) == null)
			{
				Show();
			}
		}
		catch
		{
		}
	}

	public void ShowCollapsed()
	{
		sizeAnimating = false; // 自愈：新过渡开始先复位动画态，防止卡帧
		toastTimer.Stop();
		mode = Mode.Collapsed;

		SetNoActivate(true);
// 三态互斥：收起态只显示收起条，事件卡与展开面板必须隐藏??

// 否则多个根节点同时可见会全部重叠在一起??

expandedRoot.Visibility = Visibility.Collapsed;
		toastCard.Visibility = Visibility.Collapsed;
		SetChromeVisible(true);
		collapsedRoot.Visibility = Visibility.Visible;
		EnsureShown();
		// sync-bake before first show to avoid blank flash
		int bcPre = Root.Children.OfType<Border>().Count((Border b) => b.Tag as string == "backdrop");
		if (bcPre == 0) { try { CaptureBackdropAllowDark(); } catch { } }
		Visibility = Visibility.Visible;
		// 启用/显示后把窗口提到 Z 序最顶（一次性、不置顶）：窗口 Show 后默认可能落
		// 在前台窗口（设置窗口/浏览器等）下方，用户看不到会误以为“启用没反应”。
		// SetNoActivate 里的 SetWindowPos 在 Show 之前调用、对未显示窗口不生效，
		// 这里等窗口真正入屏后再重排一次 Z。置顶与否仍由 AlwaysOnTop/ApplyTopmost 决定。
		Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
		{
			try
			{
				IntPtr hwnd = new WindowInteropHelper(this).Handle;
				SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
			}
			catch
			{
			}
		}));
		progressTimer.Start();
		fullscreenTimer.Start();
		RebuildCollapsed();
		PositionAnimated(CollapseTargetWidth(), O.CollapsedHeight, null, false);
		RefreshClip();
	}

	public void ShowToast(string app, string title, string body, string aumid = null)
	{
		// 全屏时仅消息弹出：通知到来先结束全屏隐藏、恢复收起态再显示
		if (mode == Mode.Hidden && modeBeforeHide != Mode.Hidden && O.NotifyOnFullscreen)
		{
			RestoreFromFullscreen();
		}
		if (mode == Mode.Expanded)
		{
			return; // 展开面板打开时事件不强行关闭面板
		}
		sizeAnimating = false; // 自愈：新过渡开始先复位动画态，防止卡帧
		bool hideBody = O.HideNotifyBody || IslandClipboard.PrivacyActive;
		StopEqualizer();
		toastIcon.Background = ChipBrush();
		ImageSource appIcon = AppIconResolver.Resolve(aumid, app);
		if (appIcon != null)
		{
			toastIcon.Child = new Image { Source = appIcon, Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
		}
		else
		{
			toastIconText.Text = FirstGlyph(app);
			toastIcon.Child = toastIconText;
		}
		toastApp.Text = app.Length > 0 ? app : "新通知";
		toastApp.Visibility = app.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		toastTitle.Text = title.Length > 0 ? title : "有新通知";
		toastTitle.Visibility = (title.Length > 0 || app.Length == 0) ? Visibility.Visible : Visibility.Collapsed;
		toastBody.Text = body;
		toastBody.Visibility = (!hideBody && body.Length > 0) ? Visibility.Visible : Visibility.Collapsed;
		toastTitle.FontWeight = FontWeights.SemiBold;
		toastFilterKey = string.IsNullOrEmpty(aumid) ? "name:" + (string.IsNullOrEmpty(app) ? "其他" : app) : aumid.ToLowerInvariant();
		if (toastViewBtn != null)
		{
			toastViewBtn.Visibility = Visibility.Visible; // 点击“查看”→ 跳转该应用的筛选页
		}
		if (toastReadBtn != null)
		{
			toastReadBtn.Visibility = O.ToastActions ? Visibility.Visible : Visibility.Collapsed;
		}
		if (toastMuteBtn != null)
		{
			toastMuteBtn.Visibility = O.ToastActions ? Visibility.Visible : Visibility.Collapsed;
		}
		mode = Mode.Toast;
		// 事件卡独占显示：收起条与展开面板隐藏，chrome 关闭——唯一裁决见 EnforceModeVisibility。
		EnforceModeVisibility();
		FadeInContent(toastCard);
		SetNoActivate(true);
		// 事件卡尺寸自适应：按三行文本（应用/昵称/内容）的实际高度加高窗口，
		// 标题过长时适度加宽（上限 +160px）——修复 QQ 类通知内容被截半的问题。
				double w = 240.0;
		double h = O.CollapsedHeight;
		try
		{
			toastCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
			double needW = toastCard.DesiredSize.Width + 28.0;
			w = Math.Min(MonitorWorkArea().Width - 24.0, Math.Max(96.0, needW));
			double needH = toastCard.DesiredSize.Height + 28.0;
			h = Math.Max(h, Math.Min(O.CollapsedHeight + 120.0, needH));
		}
		catch
		{
		}
		PositionAnimated(w, h, null, false);
		toastTimer.Interval = TimeSpan.FromSeconds(Math.Max(2, O.NotifyDurationSec));
		toastTimer.Stop();
		toastTimer.Start();
	}

	private static string FirstGlyph(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "?";
		}
		int i = 0;
		if (char.IsHighSurrogate(text[0]) && text.Length > 1 && char.IsLowSurrogate(text[1]))
		{
			i = 1;
		}
		return text.Substring(0, i + 1);
	}

// 内容淡入 + 轻微下滑：配合窗口尺寸动画，展开/事件卡出现不“一下弹出”??
private void FadeInContent(FrameworkElement el)
	{
		if (!O.AnimationEnabled || !IsVisible || (RenderCapability.Tier >> 16) < 2)
		{
			el.BeginAnimation(OpacityProperty, null);
			el.Opacity = 1.0;
			el.RenderTransform = null;
			return;
		}
// 纯透明度淡入：窗口矩形动画已经提供位移动感，内容再叠加位移会互相打架，
// 每帧整块内容相对窗口边缘移动，视觉上反而发“肉”不丝滑
		double dur = Math.Max(200.0, Math.Min(420.0, 300.0 / Math.Max(0.5, O.ExpandSpeed)));
		el.BeginAnimation(OpacityProperty, null);
		el.Opacity = 0.0;
		el.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(dur))
		{
			EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
		});
	}

	public void ShowBatteryToast(string title, string body)
	{
		sizeAnimating = false; // 自愈：新过渡开始先复位动画态，防止卡帧
		StopEqualizer();
		toastIconText.Text = "??";
		toastIcon.Child = toastIconText;
		toastIcon.Background = ChipBrush();
		if (toastViewBtn != null)
		{
toastViewBtn.Visibility = Visibility.Collapsed; // 低电量卡无“查看”目??

}
		toastApp.Visibility = Visibility.Collapsed;
		toastTitle.Text = title;
		toastTitle.Visibility = Visibility.Visible;
		toastTitle.FontWeight = FontWeights.SemiBold;
		toastBody.Text = body;
		toastBody.Visibility = Visibility.Visible;
		mode = Mode.Toast;
		EnforceModeVisibility();
		FadeInContent(toastCard);
		SetNoActivate(true);
				double w = 240.0;
		double h = O.CollapsedHeight;
		try
		{
			toastCard.Measure(new Size(double.PositiveInfinity, h));
			double need = toastCard.DesiredSize.Width + 28.0;
			w = Math.Min(MonitorWorkArea().Width - 24.0, Math.Max(96.0, need));
		}
		catch
		{
		}
		PositionAnimated(w, h, null, false);
		toastTimer.Interval = TimeSpan.FromSeconds(Math.Max(2, O.NotifyDurationSec));
		toastTimer.Stop();
		toastTimer.Start();
	}

	public void Expand()
	{
		Expand(-1);
	}

	public void Expand(int page)
	{
		sizeAnimating = false; // 自愈：新过渡开始先复位动画态，防止卡帧
		toastTimer.Stop();
		StopEqualizer();
		mode = Mode.Expanded;
		collapsedContentDirty = true;

		// 先切到目标页再测尺寸：展开区域按目标页面的实际宽高截取，底图与面板 1:1 对应。
		SetPage(page >= 0 ? page : PickDefaultPage(), false);
		Store.Trace("ISLAND expand page=" + page + " picked=" + currentPage);
		// 收起期间底图若被基类管线重捕过（窗口关闭/最小化/壁纸广播），展开底图已过期：
		// 面板显示前把展开区域重新截一遍，避免"过期残留/收起条小图拉伸"形成的脏层随展开放大。
		// 成功与否由 CaptureExpandedBackdrop 记录 stale 标记：失败保持过期，展开完成后兜底重捕。
		Store.Trace("ISLAND expand-bd stale=" + expandedBackdropStale + " sigMatch=" + (expandedBackdropSig == ExpandedBackdropSigNow()));
			if (expandedBackdropStale || expandedBackdropSig != ExpandedBackdropSigNow())
		{
			RefreshExpandedBackdrop();
		}
		SetNoActivate(false);
		EnsureShown();
		if (pagesDirty)
		{
			pagesDirty = false;
			RebuildTabs();
			RefreshMusicPage();
			RefreshNotificationsPage();
			RefreshClipboardPage();
			RefreshControlQuick();
		}
		else
		{
			RefreshMusicPage();
			RefreshControlQuick();
		}
// 展开高度按当前页面内容自适应（SetPage 已先切换到目标页??

expandEntrance = true;
		SyncExpandedSize();
		expandEntrance = false;
		EnforceModeVisibility();
		suppressDeactivate = true;
		Activate();
		suppressDeactivate = false;
	}

	public void Collapse()
	{
		if (mode != Mode.Expanded)
		{
			return;
		}
		sizeAnimating = false; // 自愈：新过渡开始先复位动画态，防止卡帧
		mode = Mode.Collapsed;
		EnsureControlSyncTimer(); // 收起即停同步定时器

		SetNoActivate(true);
		// 收起动画期间 expandedRoot 必须保持可见（幕布式收缩，面板从底部被裁掉），
		// 因此这里只清事件卡并恢复 chrome，三态唯一裁决延迟到动画完成
		// （done2 token 区 / FinishCollapse 的 EnforceModeVisibility 归位）。
		// 被打断路径（token 失效）依赖登记待办 + done 无条件补跑归位。
		pendingVisibilityEnforce = true;
		toastCard.Visibility = Visibility.Collapsed;
		SetChromeVisible(true);
		// 收起动画开始前重建收起内容（只建内容不落位，窗口保持展开几何）：
		// 新内容直接参与收缩动画，落位后无需重建，FinishCollapse 零重排。
		// 重建若触发 StartEqualizer 则延后：跳动条在动画期每帧跑音频回调纯浪费，
		// 落位帧（FinishSpring/FinishCollapse）再补启动。
		if (collapsedContentDirty)
		{
			springPendingEq = true;
			RebuildCollapsed(true);
		}
		// 收起时保留展开面板可见：窗口向上收缩，当前分页像幕布一样从底部被裁掉，
		// 收缩完成后再切换成收起条（FinishCollapse）——不再出现“下面一大片空白”。
		double targetW = CollapseTargetWidth();
		if (Math.Abs(ActualWidth - targetW) < 1.0 && Math.Abs(ActualHeight - O.CollapsedHeight) < 1.0)
		{
			FinishCollapse();
			return;
		}
		PositionAnimated(targetW, O.CollapsedHeight, FinishCollapse);
	}

	private void FinishCollapse()
	{
		if (mode != Mode.Collapsed)
		{
			return;
		}
		// 跳动条补启动：Collapse() 里 RebuildCollapsed(true) 的 StartEqualizer 被
		// springPendingEq 抑制（动画期零音频回调），同尺寸直达/动画收尾都在此补上。
		if (springPendingEq)
		{
			springPendingEq = false;
			if (O.EqualizerEnabled)
			{
				StartEqualizer();
			}
		}
		bool wasVisible = collapsedRoot.Visibility == Visibility.Visible;
		bool contentDirty = collapsedContentDirty;
		// 收起完成：三态唯一裁决（隐藏展开面板、显示收起胶囊、恢复 chrome）。
		EnforceModeVisibility();
		// 落位后零重排：收起胶囊已可见且内容未脏时，禁止 RebuildCollapsed、
		// 禁止再启动透明度动画、禁止重复 RefreshClip——落位几何已在动画第一帧
		// 确定（FinishSpring 里 RefreshClip 已按收起几何重建过），此处任何重建/
		// 刷新都会在落位瞬间再触发一次布局（"抖一下"的来源之一）。
		if (contentDirty)
		{
			// 内容重建移到下一空闲帧：动画期间新数据到达时内容已旧，
			// 空闲帧重建 + 底图刷新，重建触发的宽度变化由自适应动画接管，不闪。
			Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
			{
				if (mode == Mode.Collapsed && !sizeAnimating && collapsedContentDirty)
				{
					RebuildCollapsed();
					if (!CurrentMaterial.LiveBlur)
					{
						ScheduleBackdropRefresh(LightTheme, 200);
					}
				}
			}));
		}
		if (!wasVisible)
		{
			FadeInContent(collapsedRoot);
		}
		if (!wasVisible || contentDirty)
		{
			RefreshClip();
		}
		// 收起收尾底图策略：LiveBlur（Apple 玻璃）由 100ms 循环持续贴胶囊区域底图，
		// 低频重捕只会隐藏窗口（Sleep 90ms）造成"收回完成闪一下"——跳过；
		// 其他材质保留一次隐藏式重捕（交叉淡化贴图），同样移到下一空闲帧且不改几何。
		if (!contentDirty && !CurrentMaterial.LiveBlur && !BackdropKeyMatchesMaterial())
		{
			Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
			{
				if (mode == Mode.Collapsed && !sizeAnimating)
				{
					ScheduleBackdropRefresh(LightTheme, 200);
				}
			}));
		}
	}

	private void RebuildCollapsedIfDirty()
	{
		if (!collapsedContentDirty)
		{
			return;
		}
		RebuildCollapsed();
	}

	private void SetChromeVisible(bool show)
	{
		if (show)
		{
			Surface.Visibility = Visibility.Visible;
			foreach (Border b in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop"))
			{
				b.Visibility = Visibility.Visible;
			}
			if (shelfGlowLayer != null)
			{
				shelfGlowLayer.Visibility = chromeShelfGlowState ? Visibility.Visible : Visibility.Collapsed;
			}
		}
		else
		{
			if (shelfGlowLayer != null)
			{
				chromeShelfGlowState = shelfGlowLayer.Visibility == Visibility.Visible;
				shelfGlowLayer.Visibility = Visibility.Collapsed;
			}
			Surface.Visibility = Visibility.Collapsed;
			foreach (Border b in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop"))
			{
				b.Visibility = Visibility.Collapsed;
			}
		}
	}

	// 三态互斥唯一裁决：按 mode 一次性落位全部形态层可见性，任何时刻只显示一套
	// （收起胶囊 / 事件卡 / 展开面板）+ chrome（Surface 与底图层）。形态动画
	// （PositionAnimated 接力）接管期间跳过——动画自己的 preShrinking/snapshot/
	// crossFade 维护中间态；所有 done 回调在动画对象完成、sizeAnimating 清位后调用
	// 本函数归位（含 token 失效的被打断路径由新动画的 done 回调归位）。
	private void EnforceModeVisibility()
	{
		if (sizeAnimating || expandEntrance)
		{
			// 裁决被跳过必须登记待办：当前动画的 done 回调（含被打断路径）无条件补跑，
			// 禁止出现"Enforce 被跳过后无人补跑、收起胶囊压面板后方"。
			pendingVisibilityEnforce = true;
			Store.Trace("ISLAND visibility enforce deferred mode=" + mode + " anim=" + sizeAnimating + " entrance=" + expandEntrance);
			return; // 过渡动画接管形态层，完成回调负责落位
		}
		pendingVisibilityEnforce = false;
		switch (mode)
		{
			case Mode.Collapsed:
				toastCard.Visibility = Visibility.Collapsed;
				expandedRoot.Visibility = Visibility.Collapsed;
				collapsedRoot.Visibility = Visibility.Visible;
				SetChromeVisible(true);
				break;
			case Mode.Toast:
				collapsedRoot.Visibility = Visibility.Collapsed;
				expandedRoot.Visibility = Visibility.Collapsed;
				toastCard.Visibility = Visibility.Visible;
				SetChromeVisible(false);
				break;
			case Mode.Expanded:
				collapsedRoot.Visibility = Visibility.Collapsed;
				toastCard.Visibility = Visibility.Collapsed;
				expandedRoot.Visibility = Visibility.Visible;
				SetChromeVisible(true);
				break;
			default: // Hidden：全屏隐藏时不显示任何形态
				collapsedRoot.Visibility = Visibility.Collapsed;
				toastCard.Visibility = Visibility.Collapsed;
				expandedRoot.Visibility = Visibility.Collapsed;
				break;
		}
	}

	// 待办补跑：动画守卫已解除且确有登记时立即裁决。由各 done 回调的无条件区调用
	// （token 失效的被打断路径同样执行——清理与可见性落位无条件，token 只门控状态推进）。
	private void FlushPendingVisibility()
	{
		if (!pendingVisibilityEnforce || _isClosed || sizeAnimating || expandEntrance)
		{
			return; // 仍在新动画中：保持待办，等新动画 done 再补跑
		}
		pendingVisibilityEnforce = false;
		Store.Trace("ISLAND visibility enforce (flush) mode=" + mode);
		EnforceModeVisibility();
	}

	// done 回调自证日志：打印三态 Visibility 与 ContentGrid 子元素清单——
	// 展开落位后 collapsedRoot 必须 Collapsed、快照/占位层必须已摘除（验收证据）。
	private void DumpLayerState(string tag)
	{
		try
		{
			System.Text.StringBuilder kids = new System.Text.StringBuilder();
			foreach (System.Windows.UIElement c in ContentGrid.Children)
			{
				kids.Append(((c as System.Windows.FrameworkElement)?.Tag as string ?? c.GetType().Name) + ";");
			}
			Store.Trace("ISLAND done-vis tag=" + tag + " mode=" + mode + " collapsed=" + collapsedRoot.Visibility + " expanded=" + expandedRoot.Visibility + " toast=" + toastCard.Visibility + " surface=" + Surface.Visibility + " kids=[" + kids + "]");
		}
		catch
		{
		}
	}

	private void CollapseFromToast()
	{
		if (mode != Mode.Toast)
		{
			return;
		}
		sizeAnimating = false; // 自愈：新过渡开始先复位动画态，防止卡帧
		mode = Mode.Collapsed;
		toastTimer.Stop();
		// Unified spring collapse: same path as Expanded collapse (toastCard stays
		// visible through the spring; FinishCollapse swaps layers on done).
		double targetW = CollapseTargetWidth();
		if (Math.Abs(ActualWidth - targetW) < 1.0 && Math.Abs(ActualHeight - O.CollapsedHeight) < 1.0)
		{
			FinishCollapse();
			return;
		}
		pendingVisibilityEnforce = true;
		PositionAnimated(targetW, O.CollapsedHeight, FinishCollapse);
		RebuildCollapsed();
		RefreshClip();
	}

	public void HideForFullscreen()
	{
		if (mode == Mode.Hidden)
		{
			return;
		}
		Store.Trace("ISLAND hidden fullscreen=1 prevMode=" + mode);
		StopEqualizer();
		modeBeforeHide = mode;
		mode = Mode.Hidden;
		EnsureControlSyncTimer(); // 隐藏即停同步定时器
		ExternalHideAllowed = true; // 主动隐藏通行证：显示桌面拦截按主动 Hide 放行
		Visibility = Visibility.Hidden;
		toastTimer.Stop();
	}

	public void RestoreFromFullscreen()
	{
		if (mode != Mode.Hidden || modeBeforeHide == Mode.Hidden)
		{
			return;
		}
		Store.Trace("ISLAND restored fullscreen=0");
		ShowCollapsed();
	}

// 打开对应 APP 后，把该应用的“已看”通知从列表清掉（前台连续两轮 tick?? 秒才算“打开”）??
private string lastFgProc;
	private int lastFgTicks;

	private static int fgCleanupFailures;

	private void CheckForegroundCleanup()
	{
		try
		{
			IntPtr fg = GetForegroundWindow();
			if (fg == IntPtr.Zero)
			{
				lastFgTicks = 0;
				return;
			}
			uint pid;
			GetWindowThreadProcessId(fg, out pid);
			string proc = "";
			try
			{
				proc = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
			}
			catch (Exception ex)
			{
				// 2s tick 高频路径：只记首次 + 计数，防写盘风暴
				if (fgCleanupFailures++ == 0)
				{
					Store.LogError("IslandWindow.CheckForegroundCleanup.ProcessName", ex);
				}
				if (fgCleanupFailures > 100000)
				{
					fgCleanupFailures = 1;
				}
			}
			if (proc.Length == 0)
			{
				lastFgTicks = 0;
				return;
			}
			if (proc.Equals(lastFgProc, StringComparison.OrdinalIgnoreCase))
			{
				lastFgTicks++;
			}
			else
			{
				lastFgProc = proc;
				lastFgTicks = 1;
			}
			if (lastFgTicks < 2)
			{
				return;
			}
			if (proc.Equals("GlassBoard", StringComparison.OrdinalIgnoreCase))
			{
				return; // 灵动??设置窗口自己
			}
			string fgProc = proc.ToLowerInvariant();
			List<string> removedKeys = new List<string>();
			int removed = IslandNotifications.RemoveMatching(delegate (IslandNotification n)
			{
				if (MatchProc(n, fgProc))
				{
					removedKeys.Add(KeyFor(n));
					return true;
				}
				return false;
			});
			lastFgTicks = 0;
			if (removed > 0)
			{
				Store.Trace("ISLAND notif cleared-by-foreground count=" + removed);
				RefreshNotificationsPage();
				if (toastFilterKey != null && removedKeys.Contains(toastFilterKey) && mode == Mode.Toast)
				{
					toastTimer.Stop();
					CollapseFromToast();
				}
			}
		}
		catch (Exception ex)
		{
			// 2s tick 高频路径：只记首次 + 计数，防写盘风暴
			if (fgCleanupFailures++ == 0)
			{
				Store.LogError("IslandWindow.CheckForegroundCleanup", ex);
			}
			if (fgCleanupFailures > 100000)
			{
				fgCleanupFailures = 1;
			}
		}
	}

	private static bool MatchProc(IslandNotification n, string fgProc)
	{
		string aumid = (n.Aumid ?? "").ToLowerInvariant();
		if (aumid.StartsWith("popup:") && aumid.Substring(6) == fgProc)
		{
			return true;
		}
		string app = (n.AppName ?? "").Trim();
		string appLower = app.ToLowerInvariant();
		if (appLower.Length > 0)
		{
			if (appLower == fgProc)
			{
				return true;
			}
			if (appLower.Contains(fgProc) || fgProc.Contains(appLower))
			{
				return true;
			}
			string alias = FgAlias(fgProc);
			if (alias != null && appLower.Contains(alias))
			{
				return true;
			}
		}
		if (aumid.Length > 0 && aumid.Contains(fgProc))
		{
			return true;
		}
		return false;
	}

	private static string FgAlias(string proc)
	{
		if (proc == "weixin" || proc == "wechat")
		{
			return "微信";
		}
		if (proc == "qq")
		{
			return "qq";
		}
		if (proc == "dingtalk")
		{
			return "钉钉";
		}
		if (proc == "feishu" || proc == "lark")
		{
			return "飞书";
		}
		if (proc == "cloudmusic")
		{
			return "网易云音乐";
		}
		if (proc == "wxwork" || proc == "wework")
		{
			return "企业微信";
		}
		if (proc == "telegram" || proc == "discord" || proc == "slack" || proc == "whatsapp")
		{
			return proc;
		}
		return null;
	}

	private void SetNoActivate(bool value)
	{
		try
		{
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			long style = GetWindowLongW(hwnd, GWL_EXSTYLE);
			style |= WS_EX_TOOLWINDOW;
			if (value)
			{
				style |= WS_EX_NOACTIVATE;
			}
			else
			{
				style &= ~WS_EX_NOACTIVATE;
			}
			SetWindowLongW(hwnd, GWL_EXSTYLE, (int)style);
			// 注意：这里绝不能传 HWND_TOPMOST(-1)——会把岛塞进置顶层且绕过 WPF 的
			// Topmost 属性（ApplyTopmost 检测不到，置顶位永远不恢复，灵动岛就一直
			// 浮在窗口最上方）。用 HWND_TOP(0) 只重排 Z，置顶与否交给 ApplyTopmost。
			SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
			ApplyTopmost();
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.SetNoActivate", ex);
		}
	}

	private int PickDefaultPage()
	{
		if (!O.ClassicLayout)
		{
			return -1; // 卡片化布局：默认进聚合首页
		}
		if (O.ShowMusicPage)
		{
			// “正在播放”tab 已删除；ClassicLayout 回退到通知页（若无则控制中心）
			if (O.ShowNotificationsPage)
			{
				return 1;
			}
			if (O.ShowControlPage)
			{
				return 3;
			}
			return 1;
		}
		if (O.ShowNotificationsPage)
		{
			return 1;
		}
		if (O.ShowControlPage)
		{
			return 3;
		}
		return 0;
	}

	// 页面: 0=音乐 1=通知 2=剪贴??3=控制中心 10=Wi-Fi 11=蓝牙
	// syncSize：用户点页签/磁贴切换时立即按新页内容重测面板高度（瞬切，不播动画）；
// 展开流程内部??false，由 Expand 末尾统一做展开过渡??
private void SetPage(int page, bool syncSize = true)
	{
		currentPage = page;
		Store.Trace("ISLAND setpage page=" + page);
		bool sub = page >= 10;
		if (!sub)
		{
			subBack = 3; // 回到主页面后，二级页面返回键默认回控制中心
		}
		pageHeading.Visibility = sub ? Visibility.Visible : Visibility.Collapsed;
		backBtn.Visibility = sub ? Visibility.Visible : Visibility.Collapsed;
		pageHeading.Text = page switch
		{
			10 => "网络列表",
			11 => "蓝牙设备",
			12 => noteHeading,
			13 => "查看随手记",
			_ => ""
		};
		Grid target = page switch
		{
			-1 => homePage,
			0 => musicPage,
			1 => notificationsPage,
			2 => clipboardPage,
			4 => notesPage,
			10 => wifiPage,
			11 => btPage,
			12 => noteEditPage,
			13 => noteViewPage,
			_ => controlPage
		};
		// 页切换直接瞬切（用户要求切页不要动画），切换后按新页面内容重测展开高度
		foreach (Grid p in new[] { homePage, musicPage, notificationsPage, clipboardPage, controlPage, wifiPage, btPage, notesPage, noteEditPage, noteViewPage })
		{
			p.Visibility = Visibility.Collapsed;
		}
		target.Visibility = Visibility.Visible;
// 主页面顶部只??8px（原来是 26px，与 pageHost ??6px 叠加后和页签区隔??

// 一大段空白）；二级页面（网??蓝牙）需要给 pageHeading/backBtn 留位置，维持 26px??

target.Margin = sub ? new Thickness(0, 36, 0, 0) : new Thickness(0, 8, 0, 0);
// 页签高亮：只改背景芯片，不换字体权重、不重建图标——权重切换会让文字变宽??

// 图标重建会整行重绘，那一下瞬时位??重绘读起来就像“标题有动画”??

foreach (Border b in tabBar.Children.OfType<Border>())
		{
			int idx = (int)b.Tag;
			bool active = idx == page || (sub && idx == 3);
			b.Background = active ? ChipBrush() : Brushes.Transparent;
		}
		if (page == -1)
		{
			RefreshHomePage();
		}
		UpdateMonitorActive();
		if (page == 1)
		{
			RefreshNotificationsPage();
		}
		if (page == 2)
		{
			RefreshClipboardPage();
		}
		if (page == 4)
		{
			RefreshNotesPage();
		}
		if (page == 3)
		{
			RefreshControlQuick();
		}
		if (page == 10)
		{
			LoadNetworks(false);
		}
		if (page == 11)
		{
			LoadBtDevices(false);
		}
// 展开高度随页面内容自适应（用户点击切页时平滑过渡；Expand 内部??syncSize=false??

// 由展开主过渡统一负责尺寸动画，避免双重动画）
		if (syncSize)
		{
			SyncExpandedSize();
		}
		EnsureControlSyncTimer();
	}

	// —??页面数据刷新 —??
	public void RefreshMusicPage(bool animate = false)
	{
		if (M == null)
		{
			// 引擎销毁：音乐页回到占位态，避免残留旧曲目与可用按钮
			if (musicTitle != null)
			{
				musicTitle.Text = "未在播放";
				musicTitle.Foreground = TextBrush;
			}
			if (musicArtist != null)
			{
				musicArtist.Text = "打开音乐应用后这里会显示曲目";
				musicArtist.Foreground = MutedBrush;
			}
			if (musicStatus != null)
			{
				musicStatus.Text = "";
				musicStatus.Foreground = MutedBrush;
			}
			if (bigCover != null)
			{
				// 同收起态：占位底衬近透明，浅色壁纸上不出现白色大块
				Brush placeholderBg = (textLight ? new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(22, 0, 0, 0)));
				bigCover.Child = IslandIcons.MusicPlaceholder(TextBrush, placeholderBg, 96, 16);
			}
			if (musicProgressRow != null)
			{
				musicProgressRow.Visibility = Visibility.Collapsed;
			}
			if (musicButtonsRow != null)
			{
				musicButtonsRow.Visibility = Visibility.Collapsed;
			}
			return;
		}
		MediaSnapshot s = M.Session;
		bool has = s.Available || (M.Local && M.Playing) || !string.IsNullOrEmpty(M.Title);
		string newTitle = has && !string.IsNullOrEmpty(M.Title) ? M.Title : "未在播放";
		string newArtist = (has && !string.IsNullOrEmpty(M.Artist) ? M.Artist : "打开音乐应用后这里会显示曲目") + (has && !string.IsNullOrEmpty(M.Album) && M.Album != M.Artist ? " · " + M.Album : "");
		// 切歌时曲名/歌手/封面做一次柔和淡入淡出，其余状态（进度、按钮）直接更新
		if (animate && !string.Equals(musicTitle.Text, newTitle))
		{
			AnimateTextSwap(musicTitle, delegate { musicTitle.Text = newTitle; musicTitle.Foreground = TextBrush; });
		}
		else
		{
			musicTitle.Text = newTitle;
			musicTitle.Foreground = TextBrush;
		}
		if (animate && !string.Equals(musicArtist.Text, newArtist))
		{
			AnimateTextSwap(musicArtist, delegate { musicArtist.Text = newArtist; musicArtist.Foreground = MutedBrush; });
		}
		else
		{
			musicArtist.Text = newArtist;
			musicArtist.Foreground = MutedBrush;
		}
		musicStatus.Text = has ? (M.Playing ? "播放中" : "已暂停") + SourceSuffix(s) : "";
		musicStatus.Foreground = MutedBrush;
		// 封面
		Brush coverPlaceholderBg = (textLight ? new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(22, 0, 0, 0)));
		FrameworkElement newCover = M.Artwork == null
			? IslandIcons.MusicPlaceholder(TextBrush, coverPlaceholderBg, 96, 16)
			: (FrameworkElement)new Image { Source = M.Artwork, Stretch = Stretch.UniformToFill, Width = 96, Height = 96 };
		if (animate && bigCover.Child != newCover)
		{
			AnimateTextSwap(bigCover, delegate { bigCover.Child = newCover; });
		}
		else
		{
			bigCover.Child = newCover;
		}
		// 无曲目时隐藏进度行与控制键，只留居中占位信息
		if (musicProgressRow != null)
		{
			musicProgressRow.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
		}
		if (musicButtonsRow != null)
		{
			musicButtonsRow.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
		}
		// 控制能力
		bool available = s.Available;
		bool localPlaying = M.Local && M.Playing;
		bool canAny = available || localPlaying;
		SetBtnEnabled(prevBtn, available && s.CanPrevious);
		SetBtnEnabled(playBtn, canAny && (available ? s.CanToggle : true));
		SetBtnEnabled(nextBtn, available && s.CanNext);
		(playBtn.Child as Grid).Children.Clear();
		(playBtn.Child as Grid).Children.Add(M.Playing ? IslandIcons.Pause(PlayIconBrush(), 20) : IslandIcons.Play(PlayIconBrush(), 20));
		// 进度
		double duration = M.Duration > 0 ? M.Duration : s.Duration;
		double position = M.Position >= 0 ? M.Position : s.Position;
		bool seekable = available && (M.CanSeek || s.CanSeek);
		// 时长不可用时完全隐藏进度行，避免出现"坏掉的控??
		if (musicProgressRow != null)
		{
			musicProgressRow.Visibility = duration > 0 ? Visibility.Visible : Visibility.Collapsed;
		}
		progressSlider.IsEnabled = seekable && duration > 0;
		if (!draggingProgress)
		{
			progressSlider.Minimum = 0;
			progressSlider.Maximum = Math.Max(1, duration);
			progressSlider.Value = Math.Min(Math.Max(0, position), progressSlider.Maximum);
		}
		positionText.Text = FormatTime(position);
		durationText.Text = duration > 0 ? FormatTime(duration) : "--:--";
		positionText.Foreground = MutedBrush;
		durationText.Foreground = MutedBrush;
		// 收藏与媒体源状态
		if (favBtn != null && favBtn.Child is TextBlock favTb)
		{
			bool fav = IsMusicFav(M.Title, M.Artist);
			favTb.Text = fav ? "★" : "?";
			favTb.Foreground = fav ? new SolidColorBrush(Color.FromRgb(255, 196, 64)) : TextBrush;
			favBtn.ToolTip = fav ? "取消收藏" : "收藏";
		}
		if (sourceSwitchBtn != null && sourceSwitchBtn.Child is TextBlock srcTb)
		{
			srcTb.Text = M.Local ? "本地" : "系统";
		}
		lastMusicTick = DateTime.Now;
	}

	// —— 音乐收藏（本地 JSON：标题|歌手，每行一条）——
	private void LoadMusicFavs()
	{
		if (musicFavs != null)
		{
			return;
		}
		musicFavs = new List<string>();
		try
		{
			string file = System.IO.Path.Combine(Store.Folder, "island-music-favs.json");
			if (System.IO.File.Exists(file))
			{
				foreach (string line in System.IO.File.ReadAllLines(file))
				{
					if (!string.IsNullOrWhiteSpace(line))
					{
						musicFavs.Add(line);
					}
				}
			}
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.LoadMusicFavs", ex);
		}
	}

	private bool IsMusicFav(string title, string artist)
	{
		LoadMusicFavs();
		if (string.IsNullOrEmpty(title))
		{
			return false;
		}
		string key = (title ?? "") + "|" + (artist ?? "");
		foreach (string line in musicFavs)
		{
			if (string.Equals(line, key, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	private void ToggleMusicFavorite()
	{
		try
		{
			if (M == null)
			{
				return;
			}
			LoadMusicFavs();
			string key = (M.Title ?? "") + "|" + (M.Artist ?? "");
			if (string.IsNullOrEmpty(M.Title))
			{
				return;
			}
			if (IsMusicFav(M.Title, M.Artist))
			{
				musicFavs.RemoveAll(delegate (string line)
				{
					return string.Equals(line, key, StringComparison.OrdinalIgnoreCase);
				});
			}
			else
			{
				musicFavs.Insert(0, key);
				if (musicFavs.Count > 500)
				{
					musicFavs.RemoveRange(500, musicFavs.Count - 500);
				}
			}
			string file = System.IO.Path.Combine(Store.Folder, "island-music-favs.json");
			System.IO.File.WriteAllLines(file, musicFavs.ToArray(), new System.Text.UTF8Encoding(false));
			RefreshMusicPage();
			ShowClipToast();
			if (clipToast != null)
			{
				((TextBlock)clipToast.Child).Text = IsMusicFav(M.Title, M.Artist) ? "已收藏 ★" : "已取消收藏";
			}
		}
		catch
		{
		}
	}

	private static void SetBtnEnabled(Border b, bool enabled)
	{
		b.Opacity = enabled ? 1.0 : 0.35;		b.IsHitTestVisible = enabled;
	}

	// 切歌时文字/封面的柔和替换：快速淡出→替换内容→淡入。动画关闭或不可见时直接替换。
	private void AnimateTextSwap(FrameworkElement el, Action apply)
	{
		if (el == null)
		{
			apply();
			return;
		}
		// 打断自愈：新一次切换开始前无条件清除上一次遗留的透明度动画，并把基值归位到
		// 1.0——连续切歌时旧 fadeOut/fadeIn 的 HoldEnd 状态绝不残留成"半透明残影/白层"。
		el.BeginAnimation(OpacityProperty, null);
		el.Opacity = 1.0;
		if (!O.AnimationEnabled || !IsVisible || mode == Mode.Hidden)
		{
			apply();
			return;
		}
		double speed = Math.Max(0.5, O.ExpandSpeed);
		DoubleAnimation fadeOut = new DoubleAnimation(0.3, TimeSpan.FromMilliseconds(110.0 / speed));
		fadeOut.Completed += delegate
		{
			// 元素可能在淡出期间被 RebuildCollapsed/RebuildExpanded 摘出可视树
			// （如关闭建议轮播时 refreshText 被重建）：放弃替换，避免旧回调触碰新内容。
			if (PresentationSource.FromVisual(el) == null)
			{
				return;
			}
			apply();
			DoubleAnimation fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200.0 / speed))
			{
				EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
			};
			el.BeginAnimation(OpacityProperty, fadeIn);
		};
		el.BeginAnimation(OpacityProperty, fadeOut);
	}

	private static string FormatTime(double seconds)
	{
		if (double.IsNaN(seconds) || seconds < 0)
		{
			return "0:00";
		}
		long total = (long)Math.Floor(seconds);
		long m = total / 60;
		long sec = total % 60;
		return m + ":" + sec.ToString("00");
	}

	private static string SourceSuffix(MediaSnapshot s)
	{
		string src = MusicPlatforms.FriendlyName(s.Source);
		return string.IsNullOrWhiteSpace(src) ? "" : " · " + src;
	}

	// 取 Run 当前前景色的 RGB（用于正在唱的字颜色插值）
	private static Color LyricBrushColor(Run run)
	{
		SolidColorBrush b = run.Foreground as SolidColorBrush;
		return b != null ? b.Color : Colors.White;
	}

	private void UpdateProgressTick()
	{
		if (sizeAnimating)
		{
			return; // 过渡动画期间跳过进度/歌词刷新：文本重排会抢主过渡的渲染帧
		}
// 收起态中部歌词行：按当前播放位置推进。播放器发布进度时用真实位置??

// 不发布进度（如网易云桌面版）时用本曲开始播放至今的时长估算（可能轻微漂移）??

// 位置不可知（播放器内部跳转）时只显示歌手名，绝不显示错位歌词??

if (M != null && collapsedSub != null && mode == Mode.Collapsed)
		{
			string sub;
			double lyricElapsed = -1.0;
			if (M.Duration > 0 && !lyricTlDead)
			{
				// 播放器发布时间线：位置可信。采??桥接往返约滞后 0.3~0.8s
// （这就是“歌词比音乐慢半秒”的来源），给歌词时钟加 0.5s 提前量补偿??



lyricUntrusted = false;
				// 播放器发布时间线：锚点 + 本地高精度时钟插值（GSMTC 轮询粒度粗，直接读会跳变）。
				// 播放中锚点随本地时钟推进；暂停时冻结在锚点（拖动进度 rawPos 变化即重锚定）。
				DateTime utcNow = DateTime.UtcNow;
				double rawPos = M.Position;
				// 时间线死亡检测：播放中位置连续 6 秒不前进（如汽水音乐 GSMTC 位置长期冻结在 0），
				// 判定时间线不可用，切到本机秒表模式（以冻结位置为起点）推进歌词。
				if (M.Playing && lyricAnchorPos >= 0.0 && Math.Abs(rawPos - lyricAnchorPos) < 0.05 && (utcNow - lyricAnchorUtc).TotalSeconds > 6.0)
				{
					lyricTlDead = true;
					lyricStartUtc = DateTime.Now.AddSeconds(-rawPos);
					lyricPausedElapsed = 0.0;
				}
				if (lyricTlDead)
				{
					lyricElapsed = M.Playing
						? (lyricStartUtc == DateTime.MinValue ? rawPos : (DateTime.Now - lyricStartUtc).TotalSeconds)
						: lyricPausedElapsed;
					lyricElapsed += O.LyricOffset + IslandLyrics.LrcOffsetMs / 1000.0;
					if (lyricElapsed < 0.0)
					{
						lyricElapsed = 0.0;
					}
					IslandLyrics.Update(lyricElapsed);
					lyricUntrusted = false;
					if (lyricElapsed < 0.0)
					{
						lyricElapsed = 0.0;
					}
				}
				else
				{
				if (lyricAnchorPos < 0.0 || (utcNow - lyricAnchorUtc).TotalSeconds > 10.0)
				{
					lyricAnchorPos = rawPos;
					lyricAnchorUtc = utcNow;
				}
				else if (Math.Abs(rawPos - lyricAnchorPos) > 0.05 && (utcNow - lyricAnchorUtc).TotalSeconds > 0.25)
				{
					double drifted = M.Playing ? lyricAnchorPos + (utcNow - lyricAnchorUtc).TotalSeconds : lyricAnchorPos;
					if (Math.Abs(rawPos - drifted) > 0.35)
					{
						lyricAnchorPos = rawPos;
						lyricAnchorUtc = utcNow;
					}
				}
				lyricElapsed = (M.Playing ? lyricAnchorPos + (utcNow - lyricAnchorUtc).TotalSeconds : lyricAnchorPos) + O.LyricOffset + IslandLyrics.LrcOffsetMs / 1000.0;
				if (lyricElapsed < 0.0)
				{
					lyricElapsed = 0.0;
				}
				IslandLyrics.Update(lyricElapsed);
				}
			}
			else if (!lyricUntrusted)
			{
// 无时间线：本机秒表计时，时间精确，不加提前量??



lyricElapsed = M.Playing
					? (lyricStartUtc == DateTime.MinValue ? 0.0 : (DateTime.Now - lyricStartUtc).TotalSeconds)
					: lyricPausedElapsed;
				lyricElapsed += O.LyricOffset + IslandLyrics.LrcOffsetMs / 1000.0;
				if (lyricElapsed < 0.0)
				{
					lyricElapsed = 0.0;
				}
				IslandLyrics.Update(lyricElapsed);
			}
			if (lyricUntrusted && M.Duration <= 0)
			{
				sub = string.IsNullOrEmpty(M.Artist) ? "" : M.Artist;
			}
			else
			{
				sub = IslandLyrics.ActiveText;
				if (sub.Length == 0)
				{
					sub = string.IsNullOrEmpty(M.Artist) ? "" : M.Artist;
				}
			}
			// 歌词与歌手都为空时（汽水音乐等不报歌手的播放器 + 歌词尚未到达）显示占位符，
			// 避免歌词行整行空白，用户会误以为歌词功能坏了。
			if (sub.Length == 0)
			{
				sub = "?";
			}
			// 逐字卡拉OK：三 Run（已唱高亮 | 正在唱的字颜色插值 | 未唱普通色）。
			// 逐字时间轴（网易云 yrc）优先，无则按字数均分；位置不可信时整句普通色。
			string doneText = "";
			string midText = "";
			string todoText = sub;
			double midAnimDur = 0.35;
			if (lyricElapsed >= 0.0 && sub.Length > 0 && sub == IslandLyrics.ActiveText)
			{
				double t0 = IslandLyrics.LineStart;
				double t1 = IslandLyrics.LineEnd;
				if (t0 >= 0.0 && t1 > t0)
				{
					double within = Math.Max(0.0, lyricElapsed - t0);
					List<double> wordTimes = IslandLyrics.ActiveWordTimes;
					int n;
					double midProgress;
					if (wordTimes != null && wordTimes.Count > 0)
					{
						// 逐字时间轴：最后一个开始时间 <= within 的字为已唱；下一字为正在唱的字
						n = 0;
						for (int i = 0; i < wordTimes.Count && i < sub.Length; i++)
						{
							if (wordTimes[i] <= within)
							{
								n = i + 1;
							}
							else
							{
								break;
							}
						}
						if (n < sub.Length)
						{
							double wordStart = n < wordTimes.Count ? wordTimes[n] : wordTimes[wordTimes.Count - 1];
							double wordEnd = n + 1 < wordTimes.Count ? wordTimes[n + 1] : Math.Max(wordStart + 0.3, t1 - t0);
							midProgress = Math.Max(0.0, Math.Min(1.0, (within - wordStart) / Math.Max(0.15, wordEnd - wordStart)));
							midAnimDur = Math.Max(0.15, Math.Min(1.5, wordEnd - wordStart));
						}
						else
						{
							midProgress = 1.0;
						}
					}
					else
					{
						double frac = Math.Max(0.0, Math.Min(1.0, within / Math.Max(0.5, t1 - t0)));
						double pos = sub.Length * frac;
						n = (int)Math.Floor(pos);
						midProgress = pos - n;
						if (n >= sub.Length)
						{
							n = sub.Length;
							midProgress = 0.0;
						}
					}
					if (n > 0)
					{
						doneText = sub.Substring(0, n);
					}
					if (n < sub.Length)
					{
						midText = sub.Substring(n, 1);
						todoText = sub.Substring(n + 1);
					}
					else
					{
						todoText = sub;
					}
				}
			}
			bool lyricLineChanged = sub != lastLyricText;
			if (lyricLineChanged)
			{
				lastLyricText = sub;
			}
			if (collapsedDoneRun != null && collapsedTodoRun != null)
			{
				bool midWordChanged = collapsedMidRun != null && collapsedMidRun.Text != midText;
				if (collapsedDoneRun.Text != doneText)
				{
					collapsedDoneRun.Text = doneText;
				}
				if (collapsedMidRun != null && midWordChanged)
				{
					collapsedMidRun.Text = midText;
				}
				if (collapsedTodoRun.Text != todoText)
				{
					collapsedTodoRun.Text = todoText;
				}
				// 正在唱的字：颜色在字时长内由普通色渐变到高亮色——动画驱动，
				// 不再每 200ms 手工插值（逐帧步进感就是"变色时字会动"的来源之一）。
				if (midWordChanged && collapsedMidRun != null && midText.Length > 0)
				{
					Color fromC = LyricBrushColor(collapsedTodoRun);
					Color toC = LyricBrushColor(collapsedDoneRun);
					// TextElement.Foreground 是 Brush 类型，ColorAnimation 只能作用于
					// SolidColorBrush.Color（此前直接对 Foreground 播 ColorAnimation 会抛
					// ArgumentException 并中断整帧 UI 更新）。
					SolidColorBrush midBrush = new SolidColorBrush(fromC);
					collapsedMidRun.Foreground = midBrush;
					midBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(fromC, toC, new Duration(TimeSpan.FromSeconds(midAnimDur)))
					{
						FillBehavior = FillBehavior.HoldEnd
					});
				}
				// 歌词行切换：淡出旧行→换文本→淡入新行，消除整句位置突变的"跳"感。
				if (lyricLineChanged && sub.Length > 0)
				{
					AnimateTextSwap(collapsedSub, delegate { });
				}
			}
			else
			{
				collapsedSub.Inlines.Clear();
				collapsedDoneRun = new Run(doneText);
				collapsedMidRun = new Run(midText);
				collapsedTodoRun = new Run(todoText);
				collapsedSub.Inlines.Add(collapsedDoneRun);
				collapsedSub.Inlines.Add(collapsedMidRun);
				collapsedSub.Inlines.Add(collapsedTodoRun);
			}
		}
// 无音乐时的默认收起布局：时??日期每秒、屏幕刷新率??2 秒刷新一次??

if (collapsedTime != null && mode == Mode.Collapsed)
		{
			DateTime now = DateTime.Now;
			if ((now - lastClockTick).TotalSeconds >= 1.0)
			{
				lastClockTick = now;
				try
				{
					collapsedTime.Text = now.ToString("HH:mm");
					collapsedDate.Text = now.ToString("M月d日 ddd");
				}
				catch
				{
				}
			}
			if ((now - lastSuggestionAt).TotalSeconds >= 8.0)
			{
				lastSuggestionAt = now;
				if (suggestionPool.Length == 0 || (now - lastSuggestionPoolAt).TotalSeconds >= 60.0)
				{
					suggestionPool = IslandSuggestions.Build(SafeWeather(), CurrentRefreshRate(), SafeNotes(), SafeUnread());
					lastSuggestionPoolAt = now;
					suggestionIdx = 0;
				}
				if (refreshText != null && suggestionPool.Length > 0)
				{
					suggestionIdx = (suggestionIdx + 1) % suggestionPool.Length;
					string next = suggestionPool[suggestionIdx];
					if (!suggestTraced)
					{
						suggestTraced = true;
						Store.Trace("ISLAND suggest rotating n=" + suggestionPool.Length + " unread=" + SafeUnread());
					}
					AnimateTextSwap(refreshText, () => { if (refreshText != null) { refreshText.Text = next; } });
				}
			}
		}
		if (mode != Mode.Expanded || currentPage != 0 || draggingProgress || M == null)
		{
			return;
		}
		MediaSnapshot s = M.Session;
		if (!s.Available)
		{
			return;
		}
// M.Position 已由 MusicEngine 按媒体会话时间线外推（Session.Age + 本地流逝时间）??

// 这里不得再加本地 elapsed——旧实现双重外推导致进度超前、撞到时长后卡死??

// 也就是“无法获取音乐播放进度”。未提供 Seek 能力的播放器同样照常显示进度??

double position = M.Position;
		double duration = M.Duration > 0 ? M.Duration : s.Duration;
		if (duration > 0 && position > duration + 2)
		{
			position = duration;
		}
		if (musicProgressRow != null)
		{
			musicProgressRow.Visibility = duration > 0 ? Visibility.Visible : Visibility.Collapsed;
		}
		progressSlider.Maximum = Math.Max(1, duration);
		progressSlider.Value = Math.Min(Math.Max(0, position), progressSlider.Maximum);
		positionText.Text = FormatTime(position);
		durationText.Text = duration > 0 ? FormatTime(duration) : "--:--";
		lastMusicTick = DateTime.Now;
	}

	public void RefreshNotificationsPage()
	{
		notifList.Children.Clear();
		List<IslandNotification> items = IslandNotifications.Recent();
		if (items.Count == 0)
		{
			notifCats?.Children.Clear(); // 列表已空：分类计数必须一并清掉，避免“暂无通知”旁残留旧条数
			notifList.Children.Add(EmptyHint("暂无通知"));
			SyncExpandedSize();
			return;
		}
		bool hideBody = O.HideNotifyBody || IslandClipboard.PrivacyActive;
		Dictionary<string, List<IslandNotification>> groups = new Dictionary<string, List<IslandNotification>>();
		List<string> order = new List<string>();
		foreach (IslandNotification n in items.Take(30))
		{
			string key = KeyFor(n);
			if (!groups.ContainsKey(key))
			{
				groups[key] = new List<IslandNotification>();
				order.Add(key);
			}
			groups[key].Add(n);
		}
		if (notifFilter != null && !groups.ContainsKey(notifFilter))
		{
notifFilter = null; // 过滤键失效回退“全部??

}
		if (notifCats != null)
		{
			notifCats.Children.Clear();
			notifCats.Children.Add(CategoryChip(null, "全部", items.Take(30).Count(), notifFilter == null));
			foreach (string key in order)
			{
				IslandNotification first = groups[key][0];
				string appName = string.IsNullOrEmpty(first.AppName) ? "新通知" : first.AppName;
				notifCats.Children.Add(CategoryChip(first, appName, groups[key].Count, notifFilter == key));
			}
		}
		List<IslandNotification> shown = notifFilter == null ? items.Take(30).ToList() : groups[notifFilter].Take(30).ToList();
		if (!O.NotifyGrouping || notifFilter != null)
		{
			foreach (IslandNotification n in shown)
			{
				notifList.Children.Add(NotificationCard(n, hideBody));
			}
		}
		else
		{
			// 按应用分组：组头（应用名+条数+清空该组）下挂组内卡片
			foreach (string key in order)
			{
				List<IslandNotification> group = groups[key];
				IslandNotification first = group[0];
				string appName = string.IsNullOrEmpty(first.AppName) ? "新通知" : first.AppName;
				notifList.Children.Add(NotificationGroupHeader(first, appName, group.Count, key));
				foreach (IslandNotification n in group)
				{
					notifList.Children.Add(NotificationCard(n, hideBody));
				}
			}
		}
		SyncExpandedSize();
	}

	// 通知分组组头：应用图标+名称+条数+「清空该组」
	private Border NotificationGroupHeader(IslandNotification sample, string appName, int count, string key)
	{
		Border head = new Border { Margin = new Thickness(0, 4, 0, 4) };
		Grid g = new Grid();
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		StackPanel left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		ImageSource ic = AppIconResolver.Resolve(sample.Aumid, appName);
		if (ic != null)
		{
			left.Children.Add(new Image { Source = ic, Width = 14, Height = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
		}
		left.Children.Add(new TextBlock { Text = appName + " · " + count, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, VerticalAlignment = VerticalAlignment.Center });
		Grid.SetColumn(left, 0);
		g.Children.Add(left);
		Border clearGroup = TextButton("清空该组", delegate
		{
			try
			{
				string k = key;
				IslandNotifications.RemoveMatching(delegate (IslandNotification n)
				{
					return KeyFor(n) == k;
				});
				RefreshNotificationsPage();
			}
			catch
			{
			}
		});
		Grid.SetColumn(clearGroup, 1);
		g.Children.Add(clearGroup);
		head.Child = g;
		return head;
	}

	private static string KeyFor(IslandNotification n)
	{
		return string.IsNullOrEmpty(n.Aumid) ? "name:" + (string.IsNullOrEmpty(n.AppName) ? "其他" : n.AppName) : n.Aumid.ToLowerInvariant();
	}

	private Border CategoryChip(IslandNotification sample, string label, int count, bool selected)
	{
		Border chip = new Border
		{
			CornerRadius = new CornerRadius(Math.Min(12.0, Math.Max(4.0, O.CornerRadius))),
			Background = selected ? PlayButtonBrush() : ChipBrush(),
			Padding = new Thickness(8, 3, 8, 3),
			Margin = new Thickness(0, 0, 5, 0),
			Cursor = Cursors.Hand
		};
		StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal };
		Brush fg = selected ? PlayIconBrush() : TextBrush;
		if (sample != null)
		{
			ImageSource ic = AppIconResolver.Resolve(sample.Aumid, label);
			if (ic != null)
			{
				sp.Children.Add(new Image { Source = ic, Width = 13, Height = 13, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
			}
			else
			{
				sp.Children.Add(new TextBlock { Text = FirstGlyph(label), FontSize = 10, Foreground = fg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
			}
		}
		sp.Children.Add(new TextBlock { Text = count > 1 ? label + " " + count : label, FontSize = 11.5, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
		chip.Child = sp;
		chip.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			notifFilter = (selected || sample == null) ? null : KeyFor(sample);
			RefreshNotificationsPage();
		};
		return chip;
	}

	private FrameworkElement NotificationCard(IslandNotification n, bool hideBody)
	{
		Border card = new Border { CornerRadius = new CornerRadius(12), Background = CardBrush(), Padding = new Thickness(10, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6) };
		Grid g = new Grid();
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		Border chip = new Border
		{
			Width = 34,
			Height = 34,
			CornerRadius = new CornerRadius(9),
			Background = ChipBrush(),
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0, 0, 10, 0)
		};
		ImageSource appIcon = AppIconResolver.Resolve(n.Aumid, n.AppName);
		if (appIcon != null)
		{
			chip.Child = new Image { Source = appIcon, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
		}
		else
		{
			chip.Child = new TextBlock
			{
				Text = FirstGlyph(string.IsNullOrEmpty(n.AppName) ? "新通知" : n.AppName),
				FontSize = 15,
				FontWeight = FontWeights.SemiBold,
				Foreground = TextBrush,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center
			};
		}
		Grid.SetColumn(chip, 0);
		g.Children.Add(chip);
		StackPanel stack = new StackPanel();
		Grid head = new Grid();
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		TextBlock app = new TextBlock { Text = string.IsNullOrEmpty(n.AppName) ? "新通知" : n.AppName, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, TextTrimming = TextTrimming.CharacterEllipsis };
		Grid.SetColumn(app, 0);
		head.Children.Add(app);
		TextBlock time = new TextBlock { Text = RelativeTime(n.Stamp), FontSize = 10.5, Foreground = MutedBrush, Margin = new Thickness(8, 0, 0, 0) };
		Grid.SetColumn(time, 1);
		head.Children.Add(time);
		stack.Children.Add(head);
		if (!hideBody && !string.IsNullOrEmpty(n.Title))
		{
			stack.Children.Add(new TextBlock { Text = n.Title, FontSize = 13, Foreground = TextBrush, TextWrapping = TextWrapping.Wrap, LineHeight = 17, MaxHeight = 34, Margin = new Thickness(0, 2, 0, 0) });
		}
		if (!hideBody && !string.IsNullOrEmpty(n.Body))
		{
			stack.Children.Add(new TextBlock { Text = n.Body, FontSize = 12, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, LineHeight = 16, MaxHeight = 32, Margin = new Thickness(0, 1, 0, 0) });
		}
		Grid.SetColumn(stack, 1);
		g.Children.Add(stack);
		card.Child = g;
		return card;
	}

	private static string RelativeTime(DateTime stamp)
	{
		double s = (DateTime.Now - stamp).TotalSeconds;
		if (s < 60)
		{
			return "刚刚";
		}
		if (s < 3600)
		{
			return ((int)(s / 60)) + " 分钟前";
		}
		if (s < 86400)
		{
			return ((int)(s / 3600)) + " 小时前";
		}
		return stamp.ToString("MM-dd HH:mm");
	}

	public void RefreshClipboardPage()
	{
		clipList.Children.Clear();
		List<IslandClipboard.ClipItem> items = IslandClipboard.Items();
		if (items.Count == 0)
		{
			clipList.Children.Add(EmptyHint("剪贴板历史为空（需在设置中开启）"));
			SyncExpandedSize();
			return;
		}
		bool hideBody = IslandClipboard.PrivacyActive;
		string filter = (clipFilter ?? "").Trim();
		LoadClipPins();
		IEnumerable<IslandClipboard.ClipItem> source = items.Take(50);
		if (filter.Length > 0)
		{
			// 搜索：按文本内容匹配（图片按类型匹配）
			source = source.Where(delegate (IslandClipboard.ClipItem ci)
			{
				return (ci.Kind == "text" && (ci.Text ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) || (ci.Kind == "image" && "图片".IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
			}).ToList();
		}
		List<IslandClipboard.ClipItem> ordered = source.OrderByDescending(delegate (IslandClipboard.ClipItem ci)
		{
			return pinnedClips != null && pinnedClips.Contains(ClipPinKey(ci)) ? 1 : 0;
		}).ThenByDescending(delegate (IslandClipboard.ClipItem ci)
		{
			return ci.Stamp;
		}).ToList();
		if (ordered.Count == 0)
		{
			clipList.Children.Add(EmptyHint("没有匹配的剪贴板条目"));
			SyncExpandedSize();
			return;
		}
		foreach (IslandClipboard.ClipItem item in ordered)
		{
			Border card = new Border { CornerRadius = new CornerRadius(12), Background = CardBrush(), Padding = new Thickness(10, 6, 6, 6), Margin = new Thickness(0, 0, 0, 6), Cursor = Cursors.Hand };
			Grid g = new Grid();
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			int textCol = 0;
			bool isPinned = pinnedClips != null && pinnedClips.Contains(ClipPinKey(item));
// 图片项：左侧放图片本身的缩略图（是内容不是图标）；文本项显示类型图标（ClipTypeIcons）??


if (item.Kind == "image" && System.IO.File.Exists(item.ImagePath))
			{
				try
				{
					Image img = new Image { Width = 44, Height = 44, Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Center };
					System.Windows.Media.Imaging.BitmapImage bi = new System.Windows.Media.Imaging.BitmapImage();
					bi.BeginInit();
					bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
					bi.DecodePixelWidth = 88;
					bi.UriSource = new Uri(item.ImagePath);
					bi.EndInit();
					img.Source = bi;
					img.Clip = new RectangleGeometry(new Rect(0, 0, 44, 44), 8, 8);
					Grid.SetColumn(img, 0);
					g.Children.Add(img);
					textCol = 1;
				}
				catch
				{
				}
			}
			else if (O.ClipTypeIcons && item.Kind == "text")
			{
				// 类型图标：文本条目左侧小图标（统一排版，不改变复制行为）
				Border typeChip = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(9), Background = ChipBrush(), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Child = new TextBlock { Text = "??", FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
				Grid.SetColumn(typeChip, 0);
				g.Children.Add(typeChip);
				textCol = 1;
			}
			StackPanel textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
			if (hideBody)
			{
				textStack.Children.Add(new TextBlock { Text = "已隐藏预览（锁屏/隐私模式）", FontSize = 12, Foreground = MutedBrush });
			}
			else if (item.Kind == "text")
			{
				string preview = (item.Text ?? "").Replace("\r", " ").Replace("\n", " ");
				if (preview.Length > 120)
				{
					preview = preview.Substring(0, 120) + "…";
				}
				textStack.Children.Add(new TextBlock { Text = preview, FontSize = 12, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis });
				textStack.Children.Add(new TextBlock { Text = item.Stamp.ToString("HH:mm:ss"), FontSize = 10.5, Foreground = MutedBrush });
			}
			else
			{
				textStack.Children.Add(new TextBlock { Text = "图片", FontSize = 12 });
				textStack.Children.Add(new TextBlock { Text = item.Stamp.ToString("HH:mm:ss"), FontSize = 10.5, Foreground = MutedBrush });
			}
			Grid.SetColumn(textStack, textCol);
			g.Children.Add(textStack);
			// 置顶按钮：?? 切换；点击不触发卡片复制
			Border pinBtn = new Border
			{
				Width = 26,
				Height = 26,
				CornerRadius = new CornerRadius(8),
				VerticalAlignment = VerticalAlignment.Center,
				Cursor = Cursors.Hand,
				Tag = "noCopy",
				ToolTip = isPinned ? "取消置顶" : "置顶",
				Child = new TextBlock { Text = isPinned ? "??" : "??", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = isPinned ? 1.0 : 0.55 }
			};
			IslandClipboard.ClipItem captured = item;
			pinBtn.MouseLeftButtonUp += delegate
			{
				ToggleClipPin(captured);
			};
			Grid.SetColumn(pinBtn, 2);
			g.Children.Add(pinBtn);
			card.Child = g;
// click card body copies to clipboard; per-item copy button removed
card.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
			{
				DependencyObject src = e.OriginalSource as DependencyObject;
				while (src != null)
				{
					if (src is System.Windows.Controls.Button)
					{
						return;
					}
					if (src is FrameworkElement fe && fe.Tag is string tg && tg == "noCopy")
					{
						return;
					}
					src = VisualTreeHelper.GetParent(src);
				}
				if (IslandClipboard.WriteBack(item))
				{
					ShowClipToast();
				}
			};
			// 双击粘贴到前台窗口（ClipDoublePaste 开启时）：写回剪贴板后模拟 Ctrl+V
			card.MouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
			{
				try
				{
					if (!O.ClipDoublePaste || e.ClickCount != 2)
					{
						return;
					}
					DependencyObject src = e.OriginalSource as DependencyObject;
					while (src != null)
					{
						if (src is FrameworkElement fe && fe.Tag is string tg && tg == "noCopy")
						{
							return;
						}
						src = VisualTreeHelper.GetParent(src);
					}
					if (IslandClipboard.WriteBack(item))
					{
						ShowClipToast();
						Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(delegate
						{
							try
							{
								SystemMedia.Shortcut(0x11, 0x56);
							}
							catch
							{
							}
						}));
					}
				}
				catch
				{
				}
			};
			clipList.Children.Add(card);
		}
		SyncExpandedSize();
	}

	// 剪贴板条目稳定键：图片=内容 SHA256，文本=SHA256(文本)
	private static string ClipPinKey(IslandClipboard.ClipItem item)
	{
		try
		{
			string raw = item.Kind == "image" ? "img:" + item.Hash : "txt:" + item.Text;
			using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
			{
				byte[] bytes = System.Text.Encoding.UTF8.GetBytes(raw ?? "");
				byte[] hash = sha.ComputeHash(bytes);
				return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
			}
		}
		catch
		{
			return "";
		}
	}

	private void LoadClipPins()
	{
		if (pinnedClips != null)
		{
			return;
		}
		pinnedClips = new HashSet<string>();
		try
		{
			string file = System.IO.Path.Combine(Store.Folder, "island-clip-pins.json");
			if (System.IO.File.Exists(file))
			{
				string txt = System.IO.File.ReadAllText(file);
				if (!string.IsNullOrWhiteSpace(txt))
				{
					foreach (string part in txt.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
					{
						pinnedClips.Add(part.Trim());
					}
				}
			}
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.LoadClipPins", ex);
		}
	}

	private void ToggleClipPin(IslandClipboard.ClipItem item)
	{
		LoadClipPins();
		string key = ClipPinKey(item);
		if (key.Length == 0)
		{
			return;
		}
		if (pinnedClips.Contains(key))
		{
			pinnedClips.Remove(key);
		}
		else
		{
			pinnedClips.Add(key);
		}
		SaveClipPins();
		RefreshClipboardPage();
	}

	private void SaveClipPins()
	{
		try
		{
			string file = System.IO.Path.Combine(Store.Folder, "island-clip-pins.json");
			System.IO.File.WriteAllText(file, string.Join(",", pinnedClips.ToArray()), new System.Text.UTF8Encoding(false));
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.SaveClipPins", ex);
		}
	}

	private FrameworkElement EmptyHint(string text)
	{
		return new TextBlock
		{
			Text = text,
			FontSize = 12,
			Foreground = MutedBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			Margin = new Thickness(0, 24, 0, 0)
		};
	}

	// —??控制中心数据 —??
	private ControlCenterBridge bridge;

	private ControlCenterBridge Bridge => bridge ?? (bridge = new ControlCenterBridge());

	public void RefreshControlQuick()
	{
		if (mode != Mode.Expanded)
		{
			return;
		}
		try
		{
			AudioCore.TryGetVolume(out float vol, out bool muted);
			volumeSyncing = true;
			// 修正音量刻度：TryGetVolume 返回 0-1，滑杆是 0-100，此前直接赋值导致滑杆永远显示 0-1、形同失效
			volumeSlider.Value = Math.Max(0, Math.Min(100, vol * 100.0));
			volumeSyncing = false;
			volumeMutedShown = muted;
			volumeValue.Text = muted ? "静音" : ((int)Math.Round(vol * 100.0)).ToString();
			volumeIconHost.Child = muted ? IslandIcons.Speaker(MutedBrush, 16) : IslandIcons.Speaker(TextBrush, 16);
		}
		catch
		{
		}
		try
		{
			int? brightness = BrightnessCore.TryGet();
			if (brightness.HasValue)
			{
				brightnessSyncing = true;
				brightnessSlider.Value = brightness.Value;
				brightnessSyncing = false;
				brightnessValue.Text = brightness.Value.ToString();
				brightnessSlider.IsEnabled = true;
			}
			else
			{
				brightnessSlider.IsEnabled = false;
				brightnessValue.Text = "--";
			}
		}
		catch
		{
			brightnessSlider.IsEnabled = false;
			brightnessValue.Text = "--";
		}
		try
		{
			List<AudioCore.AudioDevice> devices = AudioCore.Devices();
			AudioCore.AudioDevice selected = outputCombo.SelectedItem as AudioCore.AudioDevice;
			outputCombo.Items.Clear();
			foreach (AudioCore.AudioDevice d in devices)
			{
				outputCombo.Items.Add(d);
				if (d.IsDefault)
				{
					outputCombo.SelectedItem = d;
				}
			}
			if (outputCombo.SelectedItem == null && devices.Count > 0)
			{
				outputCombo.SelectedItem = devices[0];
			}
		}
		catch
		{
		}
		RefreshBatteryRow();
		RefreshRadioTiles();
		UpdateFocusTile();
	}

	private void RefreshRadioTiles()
	{
		Task.Run(delegate
		{
			try
			{
				CcReply reply = Bridge.State();
				bool wifi = false, bt = false;
				string v = reply.Value ?? "";
				foreach (string part in v.Split('|'))
				{
					if (part.StartsWith("wifi:", StringComparison.OrdinalIgnoreCase))
					{
						wifi = part.EndsWith("on", StringComparison.OrdinalIgnoreCase);
					}
					else if (part.StartsWith("bt:", StringComparison.OrdinalIgnoreCase))
					{
						bt = part.EndsWith("on", StringComparison.OrdinalIgnoreCase);
					}
				}
				string ssid = null;
				if (wifi)
				{
					try
					{
						ssid = WirelessCore.CurrentSsid();
					}
					catch
					{
					}
				}
				Dispatcher.BeginInvoke(new Action(delegate
				{
					// Wi-Fi 磁贴下方显示已连接的 Wi-Fi 名称（未连接时显示状态提示）
					wifiStatus.Text = !wifi ? "已关闭" : (string.IsNullOrEmpty(ssid) ? "已开启 · 未连接" : ssid);
					btStatus.Text = bt ? "已开启" : "已关闭";
					wifiTile.Opacity = wifi ? 1.0 : 0.65;
					btTile.Opacity = bt ? 1.0 : 0.65;
				}));
			}
			catch
			{
			}
		});
	}

	private void ToggleRadio(string kind)
	{
		Task.Run(delegate
		{
			try
			{
				// 先读当前状态再翻转：此前固定传 false 只能关闭、永远开不了。
				CcReply reply = Bridge.State();
				string v = reply.Value ?? "";
				bool current = false;
				foreach (string part in v.Split('|'))
				{
					if (part.StartsWith(kind + ":", StringComparison.OrdinalIgnoreCase) && part.EndsWith("on", StringComparison.OrdinalIgnoreCase))
					{
						current = true;
						break;
					}
				}
				Bridge.SetRadio(kind, !current);
				WirelessCore.InvalidateSsidCache();
				Store.Trace("ISLAND radio toggle kind=" + kind + " to=" + (!current ? "on" : "off"));
				if (!current && kind.Equals("wifi", StringComparison.OrdinalIgnoreCase))
				{
					// Wi-Fi 刚打开：网卡需要 1~2 秒就绪，稍等后主动扫描，
					// 网络列表自动刷新（此前打开 Wi-Fi 后列表不更新，需手动点刷新）。
					System.Threading.Thread.Sleep(1600);
					Dispatcher.BeginInvoke(new Action(delegate
					{
						LoadNetworks(true);
					}));
				}
			}
			catch
			{
			}
		});
		Dispatcher.BeginInvoke(new Action(delegate
		{
			RefreshRadioTiles();
		}), DispatcherPriority.ApplicationIdle);
	}

	// —— 系统同步 ——
	// 控制页可见时每 1.5s 轻量拉一次系统音量与 Wi-Fi/蓝牙开关状态：
	// 音量走 WASAPI GetMasterVolumeLevelScalar（微秒级），开关状态走常驻 PowerShell 管道（毫秒级），
	// 都极轻量且只在页面可见期间运行——在系统设置/托盘改音量、在别处开关 Wi-Fi，灵动岛即时跟上。
	private void EnsureControlSyncTimer()
	{
		bool want = mode == Mode.Expanded && currentPage == 3;
		if (want)
		{
			if (controlSyncTimer == null)
			{
				controlSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
				controlSyncTimer.Tick += delegate
				{
					try
					{
						RefreshVolumeAndRadio();
					}
					catch
					{
					}
				};
			}
			if (!controlSyncTimer.IsEnabled)
			{
				RefreshVolumeAndRadio();
				controlSyncTimer.Start();
			}
		}
		else if (controlSyncTimer != null && controlSyncTimer.IsEnabled)
		{
			controlSyncTimer.Stop();
		}
	}

	private void RefreshVolumeAndRadio()
	{
		if (volumeSlider == null || volumeValue == null)
		{
			return;
		}
		// 用户正拖动滑杆时不覆盖其操作
		if (volumeSlider.IsMouseCaptureWithin || volumeSlider.IsKeyboardFocusWithin)
		{
			return;
		}
		if (AudioCore.TryGetVolume(out float vol, out bool muted))
		{
			double v = Math.Round(vol * 100);
			if (Math.Abs(volumeSlider.Value - v) > 0.5)
			{
				volumeSyncing = true;
				volumeSlider.Value = v;
				volumeSyncing = false;
			}
			volumeValue.Text = muted ? "静音" : ((int)Math.Round(vol * 100)).ToString();
			if (muted != volumeMutedShown && volumeIconHost != null)
			{
				volumeMutedShown = muted;
				volumeIconHost.Child = muted ? IslandIcons.Speaker(MutedBrush, 16) : IslandIcons.Speaker(TextBrush, 16);
			}
		}
		RefreshRadioTiles();
	}

	private void LoadNetworks(bool force)
	{
		if (wifiScanning)
		{
			return;
		}
		wifiScanning = true;
		WirelessCore.InvalidateSsidCache();
		networkList.Children.Clear();
		networkList.Children.Add(EmptyHint("正在读取网络列表…"));
		Task.Run(delegate
		{
			List<WirelessCore.WifiNetwork> networks = null;
			HashSet<string> known = null;
			try
			{
				if (force)
				{
					WirelessCore.Scan();
				}
				networks = WirelessCore.Networks();
			}
			catch
			{
			}
			try
			{
				// 已保存配置的 SSID 集合：列表中标记"已保存"，点击免密直连
				known = WirelessCore.KnownProfiles();
			}
			catch
			{
			}
			Dispatcher.BeginInvoke(new Action(delegate
			{
				RunWhenIdle(delegate
				{
					networkList.Children.Clear();
					if (networks == null || networks.Count == 0)
					{
						networkList.Children.Add(EmptyHint("未找到可用网络"));
					}
					else
					{
						foreach (WirelessCore.WifiNetwork n in networks)
						{
							networkList.Children.Add(NetworkRow(n, known));
						}
					}
					wifiScanning = false;
					SyncExpandedSize();
				});
			}));
		});
	}

	private FrameworkElement NetworkRow(WirelessCore.WifiNetwork n, HashSet<string> known)
	{
		Border card = new Border { CornerRadius = new CornerRadius(12), Background = CardBrush(), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6), Cursor = Cursors.Hand };
		Grid g = new Grid();
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
		g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
		StackPanel left = new StackPanel();
		left.Children.Add(new TextBlock { Text = n.Ssid, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
		bool saved = known != null && known.Contains(n.Ssid);
		TextBlock meta = new TextBlock { Text = (n.Connected ? "已连接" : saved ? "已保存" : n.Secured ? "需要密码" : "开放网络") + " · 信号 " + n.Signal + "%", FontSize = 11, Foreground = MutedBrush };
		left.Children.Add(meta);
		Grid.SetColumn(left, 0);
		g.Children.Add(left);
		// 信号条固定到右侧独立列：此前漏了 SetColumn，信号条落在第 0 列与 SSID 文字/状态重合
		FrameworkElement bars = SignalBars(n.Signal, TextBrush);
		bars.VerticalAlignment = VerticalAlignment.Center;
		bars.Margin = new Thickness(8, 0, 0, 0);
		Grid.SetColumn(bars, 1);
		g.Children.Add(bars);
		card.Child = g;
		card.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) => OnNetworkClick(n, card, saved);
		return card;
	}

	private void OnNetworkClick(WirelessCore.WifiNetwork n, Border card, bool saved)
	{
		if (n.Connected)
		{
			Task.Run(delegate { try { WirelessCore.Disconnect(); } catch { } });
			LoadNetworks(false);
			return;
		}
		if (n.Secured)
		{
			if (saved)
			{
				// 已保存的网络：系统配置里已有密码，直接按配置文件连接（免输密码）
				DoConnect(n, null, card);
				return;
			}
			// 内联密码输入（替换卡片内容）
			StackPanel p = new StackPanel();
			passwordBox = new PasswordBox { Height = 26, FontSize = 12, Margin = new Thickness(0, 4, 0, 4) };
			p.Children.Add(new TextBlock { Text = "输入 " + n.Ssid + " 的密码：", FontSize = 12 });
			p.Children.Add(passwordBox);
			connectBtn = TextButton("连接", delegate { DoConnect(n, passwordBox.Password, card); });
			connectBtn.HorizontalAlignment = HorizontalAlignment.Left;
			p.Children.Add(connectBtn);
			card.Child = p;
			passwordBox.Focus();
			return;
		}
		DoConnect(n, "", card);
	}

	private void DoConnect(WirelessCore.WifiNetwork n, string password, Border card)
	{
		card.IsHitTestVisible = false;
		card.Child = EmptyHint("正在连接 " + n.Ssid + " …");
		Task.Run(delegate
		{
			string err = null;
			try
			{
				err = WirelessCore.Connect(n.Ssid, password ?? "");
			}
			catch (Exception ex)
			{
				err = ex.Message;
			}
			Dispatcher.BeginInvoke(new Action(delegate
			{
				if (err == null)
				{
					LoadNetworks(false);
				}
				else
				{
					card.IsHitTestVisible = true;
					card.Child = EmptyHint("连接失败，请检查密码后重试");
				}
			}));
		});
	}

	private static FrameworkElement SignalBars(int signal, Brush brush)
	{
		StackPanel bars = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
		int filled = Math.Max(0, Math.Min(4, signal / 25));
		for (int i = 0; i < 4; i++)
		{
			bars.Children.Add(new Rectangle
			{
				Width = 3,
				Height = 5 + i * 3,
				Margin = new Thickness(1, 0, 1, 0),
				Fill = brush,
				Opacity = i < filled ? 1.0 : 0.22,
				VerticalAlignment = VerticalAlignment.Bottom
			});
		}
		return bars;
	}

	private void LoadBtDevices(bool force)
	{
		if (btScanning)
		{
			return;
		}
		btScanning = true;
		btDeviceList.Children.Clear();
		btDeviceList.Children.Add(EmptyHint("正在读取蓝牙设备…"));
		Task.Run(delegate
		{
			List<string> lines = null;
			try
			{
				CcReply reply = Bridge.BluetoothDevices();
				lines = (reply.Value ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
			}
			catch
			{
			}
			Dispatcher.BeginInvoke(new Action(delegate
			{
				RunWhenIdle(delegate
				{
					btDeviceList.Children.Clear();
					if (lines == null || lines.Count == 0)
					{
						btDeviceList.Children.Add(EmptyHint("未找到已配对设备"));
					}
					else
					{
						foreach (string line in lines)
						{
							btDeviceList.Children.Add(BtDeviceRow(line));
						}
					}
					btScanning = false;
					SyncExpandedSize();
				});
			}));
		});
	}

	private FrameworkElement BtDeviceRow(string line)
	{
		Border card = new Border { CornerRadius = new CornerRadius(12), Background = CardBrush(), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6), Cursor = Cursors.Hand };
		card.Child = new TextBlock { Text = line, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
		bool armed = false;
		card.MouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			if (!armed)
			{
				armed = true;
				card.Child = new TextBlock { Text = line + "（再次点击确认移除）", FontSize = 12.5, Foreground = MutedBrush };
				DispatcherTimer reset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
				reset.Tick += (object s2, EventArgs e2) => { reset.Stop(); card.Child = new TextBlock { Text = line, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis }; armed = false; };
				reset.Start();
				return;
			}
			string id = line.Split('\t')[0];
			Task.Run(delegate { try { Bridge.Unpair(id); } catch { } });
			Dispatcher.BeginInvoke(new Action(delegate { LoadBtDevices(false); }), DispatcherPriority.ApplicationIdle);
		};
		return card;
	}

	// —??定位 / 动画 / 全屏 —??
	private Rect MonitorWorkArea()
	{
		try
		{
			int idx = Math.Max(0, O.MonitorIndex);
			System.Windows.Forms.Screen[] screens = System.Windows.Forms.Screen.AllScreens;
			System.Windows.Forms.Screen screen = idx < screens.Length ? screens[idx] : System.Windows.Forms.Screen.PrimaryScreen;
			System.Drawing.Rectangle wa = screen.WorkingArea;
			PresentationSource source = PresentationSource.FromVisual(this);
			Matrix m;
			if (source != null && source.CompositionTarget != null)
			{
				m = source.CompositionTarget.TransformFromDevice;
			}
			else
			{
				using System.Drawing.Graphics graphics = System.Drawing.Graphics.FromHwnd(IntPtr.Zero);
				m = new Matrix(96.0 / graphics.DpiX, 0.0, 0.0, 96.0 / graphics.DpiY, 0.0, 0.0);
			}
			System.Windows.Point tl = m.Transform(new System.Windows.Point(wa.Left, wa.Top));
			System.Windows.Point br = m.Transform(new System.Windows.Point(wa.Right, wa.Bottom));
			return new Rect(tl, br);
		}
		catch
		{
			return SystemParameters.WorkArea;
		}
	}

// 展开高度自适应：按当前可见页面的内容测量所需高度（页面内部列表有 MaxHeight 上限??
// 测量值有界），再加头??46 + 页面上边??6 + 页面下边??14 + 根边??28；不超过工作区可用高度??
private double MeasureExpandedHeight()
	{
		try
		{
			pageHost.Measure(new Size(Math.Max(120, O.ExpandedWidth - 56), double.PositiveInfinity));
			double page = Math.Max(60, pageHost.DesiredSize.Height);
			Rect wa = MonitorWorkArea();
			double maxH = Math.Max(160, wa.Height - O.TopGap - 12);
			expandedHeight = Math.Min(86.0 + page, maxH);
		}
		catch
		{
		}
		return expandedHeight;
	}

	// 展开宽度自适应：剪贴板/通知内容放不下时小幅加宽（按内容自然宽度），
// 但不超过 ExpandedWidth+240 与工作区宽度；其他页面保持用户设置的宽度??
private double MeasureExpandedWidth()
	{
		try
		{
			double baseW = O.ExpandedWidth;
			Rect wa = MonitorWorkArea();
			double cap = Math.Min(Math.Max(baseW, wa.Width - 24.0), baseW + 240.0);
			if (cap <= baseW)
			{
				return baseW;
			}
			double natural = baseW;
			tabBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
			natural = Math.Max(natural, tabBar.DesiredSize.Width + 76.0);
			if (currentPage == 1 && notifCats != null && notifList != null)
			{
				notifCats.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
				double chipsW = notifCats.DesiredSize.Width;
				double cardsW = 0;
				foreach (object c in notifList.Children)
				{
					if (c is FrameworkElement fe)
					{
						fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
						cardsW = Math.Max(cardsW, fe.DesiredSize.Width);
					}
				}
				// 保留页签栏的自然宽度，避免通知内容较窄时把窗口压窄、
				// 右侧「随手记」页签被挤出可视区
				natural = Math.Max(natural, Math.Max(chipsW, cardsW) + 84.0);
			}
			else if (currentPage == 2 && clipList != null)
			{
				double cardsW = 0;
				foreach (object c in clipList.Children)
				{
					if (c is FrameworkElement fe)
					{
						fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
						cardsW = Math.Max(cardsW, fe.DesiredSize.Width);
					}
				}
				natural = Math.Max(natural, cardsW + 84.0);
			}
			else if (currentPage == 4 && noteList != null)
			{
				double cardsW = 0;
				foreach (object c in noteList.Children)
				{
					if (c is FrameworkElement fe)
					{
						fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
						cardsW = Math.Max(cardsW, fe.DesiredSize.Width);
					}
				}
				natural = Math.Max(natural, cardsW + 84.0);
			}
			expandedWidth = Math.Min(cap, natural);
		}
		catch
		{
		}
		return expandedWidth;
	}

// 展开态按内容重新测量并（在无变化时不动、有变化时）平滑过渡到新尺寸??
// 宽高都只动窗口矩形、不缩放内容（标??页签保持 1:1，边缘平滑伸缩）??
// 圆角裁切??SizeChanged→RefreshClip 逐帧同步??
	// —— 弹簧引擎：单值 t（0=收起、1=展开）映射 Root 缩放（顶部中心锚定），
	// 动画期窗口矩形一步落位后完全不动（纯 GPU 缩放，无逐帧 resize 抖动）。
	// 物理积分逐帧（质量 1，半隐式欧拉）：展开 k=170 c=20 轻微过冲（果冻感），
	// 收回 k=420 c=38 临界阻尼（干脆不弹）。中途反向继承当前速度，绝不从零重启；
	// 反向/同向更新时重算缩放基准，保证当前视觉像素连续。
	private void SpringTo(double target, double w0, double h0, double l0, double w1, double h1, double l1, double top, bool isExpand, Action onDone)
	{
		// 同向已在动画中：只更新目标几何，弹簧追新目标、继承当前速度。
		if (springActive && Math.Abs(springTarget - target) < 0.01)
		{
			springW1 = w1;
			springH1 = h1;
			springL1 = l1;
			springTop = top;
			springIsExpand = isExpand;
			// 锚定字段同步：展开场景面板（w1）恒为 max 端，锚定=新展开几何。
			springAnchorW = Math.Max(w0, w1);
			springAnchorH = Math.Max(h0, h1);
			springAnchorL = l1;
			// 同向切页（展开中换标题/页面）：窗口直接一步到新展开几何（一次 resize，
			// 切页场景允许），Clip 终点下一帧生效——没有"四角向外展开"的形变动画。
			// 收回中再收：窗口保持面板锚定不动（后段插值会把它收到胶囊）。
			Width = w1;
			Height = h1;
			Left = l1;
			Top = top;
			UpdateLayout();
			RefreshClip();
			// 已接近落位：直接收尾（切页后形状立即为新几何，不再拖尾）。
			if (Math.Abs(springT - 1.0) < 0.06 && Math.Abs(springV) < 0.1)
			{
				FinishSpring();
				return;
			}
			if (onDone != null)
			{
				springOnDone = onDone;
			}
			return;
		}
		// 首启几何无效（窗口尚未显示 / Actual 尺寸未知）：直接落位目标几何，无动画。
		if (double.IsNaN(w0) || double.IsNaN(h0) || double.IsNaN(l0) || w0 <= 0 || h0 <= 0)
		{
			double fw = isExpand ? w1 : w0;
			double fh = isExpand ? h1 : h0;
			double fl = isExpand ? l1 : l0;
			Width = fw;
			Height = fh;
			Left = fl;
			Top = top;
			UpdateLayout();
			RefreshClip();
			if (isExpand)
			{
				expandedRoot.Opacity = 1.0;
				expandedRoot.RenderTransform = null;
				expandedRoot.Visibility = Visibility.Visible;
				collapsedRoot.BeginAnimation(OpacityProperty, null);
				collapsedRoot.Opacity = 1.0;
				collapsedRoot.Visibility = Visibility.Collapsed;
			}
			else
			{
				expandedRoot.BeginAnimation(OpacityProperty, null);
				expandedRoot.Opacity = 1.0;
				expandedRoot.RenderTransform = null;
				expandedRoot.Visibility = Visibility.Collapsed;
				collapsedRoot.BeginAnimation(OpacityProperty, null);
				collapsedRoot.Opacity = 1.0;
				collapsedRoot.Visibility = Visibility.Visible;
			}
			EnforceModeVisibility();
			sizeAnimating = false;
			animTargetW = animTargetH = animTargetL = double.NaN;
			Action cb0 = onDone;
			onDone = null;
			cb0?.Invoke();
			return;
		}
		// 反向/重入：继承当前弹簧速度与相位（springT/springV 不动），几何从调用方
		// 传入的当前实际尺寸出发——形变连续不断。首启：t 从源端出发。v4：形状由
		// ShapeHost.Clip 单一几何驱动，反向时无需反推任何缩放基准，相位天然连续。
		if (!springActive)
		{
			springT = target > 0.5 ? 0.0 : 1.0;
			springV = 0.0;
		}
		springActive = true;
		springTarget = target;
		springIsExpand = isExpand;
		springW0 = w0;
		springH0 = h0;
		springL0 = l0;
		springW1 = w1;
		springH1 = h1;
		springL1 = l1;
		springTop = top;
		springOnDone = onDone;
		springSw = System.Diagnostics.Stopwatch.StartNew();
		springFrames = 0;
		springSumMs = 0.0;
		springMaxMs = 0.0;
		springLastRt = TimeSpan.Zero;
		// R3 单通道外壳：窗口锚定 max(胶囊几何, 展开几何)——播放态胶囊（340 固定预设）
		// 与展开面板（380）取最大，形状插值全程不被窗口边缘裁切（否则宽度"放大"
		// 段被裁、落位补全就跳一下）。锚定 Left 按屏幕居中取（锚定宽可能 ≠ 展开宽），
		// 动画期矩形完全不动（逐帧 resize 会被 DWM 每帧重合成=抖），形变只由
		// ShapeHost 单一 Clip 圆角矩形驱动。sizeAnimStart 立即设（音频回调 1500ms
		// 超时看护按它判活，弹簧路径漏设会把进行中的动画误杀）。
		sizeAnimStart = Environment.TickCount;
		if (M != null && M.Playing && mode == Mode.Collapsed && springTarget < 0.5)
		{
			springResumeProgress = true;
		}
		if (springTarget < 0.5)
		{
			progressTimer.Stop();
		}
		// R3：锚定 max(胶囊,面板)。收回第一帧窗口不跳变（后段插值平滑过渡到胶囊），
		// 展开第一帧窗口即面板。播放/未播放公式完全统一。
		Rect waA = MonitorWorkArea();
		springAnchorW = Math.Max(w0, w1);
		springAnchorH = Math.Max(h0, h1);
		springAnchorL = waA.Left + (waA.Width - springAnchorW) / 2.0 + O.HorizontalOffset;
		Width = springAnchorW;
		Height = springAnchorH;
		Left = springAnchorL;
		Top = top;
		UpdateLayout();
		RefreshClip();
		expandedRoot.Opacity = 1.0;
		expandedRoot.RenderTransform = null;
		if (isExpand)
		{
			// 展开：收起内容第一帧即 Collapsed（绝不残留）；展开内容立即显示，
			// 被 ShapeHost 胶囊小窗裁切，随形状放大自然露出——无淡入无叠影。
			collapsedRoot.Visibility = Visibility.Collapsed;
			expandedRoot.Visibility = Visibility.Visible;
		}
		else
		{
			// 收回：胶囊内容保持隐藏直到落位同帧出现；展开内容保持 Visible 被
			// ShapeHost 逐帧收拢裁切（内容 1:1，绝不挤压变形）。
			collapsedRoot.Visibility = Visibility.Collapsed;
			expandedRoot.Visibility = Visibility.Visible;
		}
		UpdateSpringVisuals(true);
		CompositionTarget.Rendering += SpringFrameTick;
	}

	private static double SmoothT(double t)
	{
		// R6 identity mapping (pure spring phase): iOS spring(response:dampingFraction:)
		// has no second easing curve. smoothstep adds zero-speed start (lag on click)
		// and a dragged-out tail; 30% overshoot decay flattens the jelly. Overshoot
		// is now self-limited by spring params (expand ~+4%, collapse ~-3.7%) with
		// hard clamps at 1.08 / -0.08 in the tick loop.
		return t;
	}

	private void SpringFrameTick(object sender, EventArgs e)
	{
		if (!springActive)
		{
			return;
		}
		TimeSpan rt = ((RenderingEventArgs)e).RenderingTime;
		double dt = springLastRt == TimeSpan.Zero ? 1.0 / 60.0 : (rt - springLastRt).TotalSeconds;
		springLastRt = rt;
		if (dt <= 0.0)
		{
			return;
		}
		dt = Math.Max(0.001, Math.Min(0.05, dt));
		double ms = dt * 1000.0;
		springSumMs += ms;
		if (ms > springMaxMs)
		{
			springMaxMs = ms;
		}
		springFrames++;
		// R6 pure spring phase (iOS-fitted): expand k=150 c=17.5 (zeta~0.715,
		// response~0.51s, overshoot ~4% jelly, settle ~0.64s); collapse k=230 c=22
		// (zeta~0.725, response~0.41s, undershoot ~3.7% bounce-back, settle ~0.53s).
		// Two-stage retarget removed (velocity jump breaks the seamless feel).
		// Reduced-motion: k=202 c=28 (zeta~0.985, no overshoot, 0.2s settle).
		double k, c;
		if (!O.AnimationEnabled)
		{
			k = 202.0;
			c = 28.0;
		}
		else if (springIsExpand)
		{
			k = 150.0;
			c = 17.5;
		}
		else
		{
			k = 230.0;
			c = 22.0;
		}
		double accel = k * (springTarget - springT) - c * springV;
		springV += accel * dt;
		springT += springV * dt;
		if (springTarget > 0.5 && springT > (O.AnimationEnabled ? 1.08 : 1.0))
		{
			springT = O.AnimationEnabled ? 1.08 : 1.0;
		}
		if (springTarget < 0.5 && springT < (O.AnimationEnabled ? -0.08 : 0.0))
		{
			springT = O.AnimationEnabled ? -0.08 : 0.0;
		}
		// v4：窗口矩形动画期完全不动（锚定展开几何），只驱动 ShapeHost 单一 Clip。
		UpdateSpringVisuals(false);
		if ((Math.Abs(springT - springTarget) < 0.02 && Math.Abs(springV) < 0.12) || springSw.ElapsedMilliseconds > 1100.0)
		{
			FinishSpring();
		}
	}

	private void UpdateSpringVisuals(bool initial)
	{
		// v4：窗口不动，"形状"=ShapeHost 的单一 Clip 圆角矩形——宽/高同相位弹簧插值、
		// 顶部中心锚定。玻璃（Surface/材质/底图/阴影）与全部内容 1:1 零缩放零重排，
		// LiveBlur 位图全程锐利；Clip 变化只触发重合成，不触发 Measure/Arrange。
		// R4 内容过渡独立于外壳：收回最后 30% 行程交叉淡化（展开内容淡出+微缩、
		// 胶囊内容在展开内容之下提前可见、从 0.9 缩放淡入），展开前 30% 展开内容
		// 淡入展开——任一帧内容区不空黑、两种内容不硬切。动画帧内不打 LAYERS 日志。
		double mt = Math.Min(1.06, SmoothT(springT));
		// 形状按"可见内径"插值（窗口宽-28 / 窗口高-顶部底边距）：动画期玻璃在
		// ShapeHost 内是展开内径尺寸被 Clip 裁出，插值终点必须等于落位后的可见
		// 玻璃高，否则收尾帧"胶囊 52 高→落位 24 高"会跳一档。
		double cw0 = Math.Max(1.0, springW0 - 28.0);
		double ch0 = Math.Max(1.0, springH0 - (SnapTop() ? 14.0 : 28.0));
		double cw1 = Math.Max(1.0, springW1 - 28.0);
		double ch1 = Math.Max(1.0, springH1 - (SnapTop() ? 14.0 : 28.0));
		// 收回：宽度恒=面板内径（不向中间靠拢！），只有高度向上收——面板整体被
		// "吸回"胶囊，落位同帧内容切换为胶囊（用户要求：未播放与播放态统一效果，
		// 都像播放态那样直接弹回去）。展开：宽度同相位胶囊→面板放大+高度向下长。
		// 高度始终同相位插值（先快后慢的弹簧相位）。
		double cw = springTarget < 0.5 ? cw1 : (cw0 + (cw1 - cw0) * mt);
		double ch = ch0 + (ch1 - ch0) * mt;
		// 单内容通道零切换（用户核心要求：布局无感放大缩小）：
		// 收回——窗口矩形全程锚定不动；胶囊内容全程 Collapsed（不提前淡入、不在面板
		// 中央"挤"出来）；面板内容全程 Opacity=1、零缩放、零变换，只被 ShapeHost.Clip
		// 逐帧上收的边界裁切（内容随面板一起收走）。落位帧由 FinishSpring 原子收尾
		// 同帧完成：窗口一步落胶囊尺寸 + expandedRoot.Collapsed + collapsedRoot.Visible
		// （两套布局相同，一帧切换无感）。
		// 展开——面板内容从第一帧即 Visible+Opacity=1（被 Clip 裁掉的部分随边界放大
		// 自然露出，不淡入）；胶囊内容第一帧已 Collapsed 不参与。
		// 全程零交叉淡化、零缩放、零内容形变——"挤""掺杂""闪帧"三个来源全部清除。
		if (springTarget >= 0.5)
		{
			// 展开：面板内容全程全亮（边界露出）。
			expandedRoot.Opacity = 1.0;
			if (expandedRoot.RenderTransform != null)
			{
				expandedRoot.RenderTransform = null;
			}
			if (collapsedRoot.Visibility != Visibility.Collapsed)
			{
				collapsedRoot.Visibility = Visibility.Collapsed;
			}
		}
		else
		{
			// 收回：面板内容全程全亮（边界裁切收走）；胶囊内容保持 Collapsed，
			// 落位帧才出现（FinishSpring 同帧切换）。
			expandedRoot.Opacity = 1.0;
			if (expandedRoot.RenderTransform != null)
			{
				expandedRoot.RenderTransform = null;
			}
			if (collapsedRoot.Visibility != Visibility.Collapsed)
			{
				collapsedRoot.Visibility = Visibility.Collapsed;
			}
			if (collapsedRoot.Opacity != 0.0)
			{
				collapsedRoot.Opacity = 0.0;
			}
		}
		// R5 圆角跟随：半径 = min(当前半高, 目标圆角)——形状变化期圆角始终与半高
		// 相当（胶囊感），内容永不被锐利矩形轮廓裁切；落位帧与静态 RefreshClip 的
		// ModeCorner 无缝衔接（O.Shape==0 时 ModeCorner 本身=收起半高，两值恒等）。
		double cr = Math.Min(ch * 0.5, ModeCorner());
		if (cr < 1.0)
		{
			cr = 1.0;
		}
		// 吸附模式（TopGap=0）顶角恒 0（贴屏幕顶），只插值底角。
		// 阴影预渲染层向外扩 8px：Clip 几何外扩 8px 并平移，阴影不被裁没。
		// RoundedRect 返回 Frozen 几何——Clone 出可变副本再挂 Transform。
		Geometry g = (SnapTop()
			? IslandChrome.RoundedRect(cw + 16.0, ch + 16.0, 0.0, 0.0, cr + 8.0, cr + 8.0)
			: IslandChrome.RoundedRect(cw + 16.0, ch + 16.0, cr + 8.0, cr + 8.0, cr + 8.0, cr + 8.0)).Clone();
		// 形状居中基准=玻璃区中心（ShapeHost 内 x∈[14, 14+anchorInner]），不是窗口
		// 中心——玻璃层 Margin 14 铺在 ShapeHost 内，几何若居中于窗口会偏左 14px，
		// 裁切不对称（展开时玻璃从右侧单侧露出=旧的"向一侧扩散"抖动源）。
		// 几何外扩 8px 补阴影，中心 = 14 + anchorInner/2。
		double anchorInner = Math.Max(1.0, ActualWidth - 28.0);
		g.Transform = new TranslateTransform((anchorInner - cw) * 0.5 + 14.0 - 8.0, -8.0);
		ShapeHost.Clip = g;
	}

	private void FinishSpring()
	{
		CompositionTarget.Rendering -= SpringFrameTick;
		springActive = false;
		// 精确落位
		springT = springTarget > 0.5 ? 1.0 : 0.0;
		springV = 0.0;
		int pulseBefore = _sizeChangedPulse;
		Store.Trace("ISLAND finishspring begin dir=" + (springIsExpand ? "expand" : "collapse") + " w=" + ActualWidth.ToString("0") + " h=" + ActualHeight.ToString("0"));
		if (!springIsExpand)
		{
			// 收回方向收尾顺序固定（原子收尾，同帧渲染最终状态）：
			// 步骤 1 —— 摘形状裁切（同帧最后渲染时窗口已落胶囊尺寸，摘除不产生
			// 任何可见帧）。
			ShapeHost.Clip = null;
			Store.Trace("ISLAND finishspring step1 clip-removed");
			// 步骤 2 —— 摘展开层（内容被形状窗收拢到胶囊大小，此刻摘除零闪）。
			expandedRoot.Visibility = Visibility.Collapsed;
			Store.Trace("ISLAND finishspring step2 expanded-hidden");
			// 步骤 3 —— 窗口一步落位胶囊几何：动画期锚定 max 几何，透明区随形状
			// 裁切收缩后消失，落位同帧可见胶囊位置不变、零跳。刻意不调 UpdateLayout
			// ——落位帧全树 Measure/Arrange 是"完成瞬间抖一下"的主源；玻璃层 Stretch
			// 自动跟随新窗口，收起条布局下一渲染帧自然到位。
			if (Math.Abs(ActualWidth - springW0) > 0.1 || Math.Abs(ActualHeight - springH0) > 0.1 || Math.Abs(Left - springL0) > 0.1 || Math.Abs(Top - springTop) > 0.1)
			{
				Width = springW0;
				Height = springH0;
				Left = springL0;
				Top = springTop;
			}
			Store.Trace("ISLAND finishspring step3 landed");
			// 步骤 4 —— 跳动条补启动（动画期被 springPendingEq 抑制，落位帧恢复）。
			if (springPendingEq)
			{
				springPendingEq = false;
				if (mode == Mode.Collapsed && O.EqualizerEnabled)
				{
					StartEqualizer();
				}
			}
			Store.Trace("ISLAND finishspring step4 content-unsized");
			// 步骤 5 —— 胶囊内容与落位同帧出现（与收回完成完全同步），随后复位视觉
			// 属性（纯状态复位不产生帧）。
			collapsedRoot.Visibility = Visibility.Visible;
			expandedRoot.BeginAnimation(OpacityProperty, null);
			expandedRoot.Opacity = 1.0;
			expandedRoot.RenderTransform = null;
			expandedRoot.RenderTransformOrigin = new Point(0.5, 0.5);
			collapsedRoot.BeginAnimation(OpacityProperty, null);
			collapsedRoot.Opacity = 1.0;
			collapsedRoot.RenderTransform = null;
			collapsedRoot.RenderTransformOrigin = new Point(0.5, 0.0);
			Store.Trace("ISLAND finishspring step5 capsule-revealed");
		}
		else
		{
			// 展开方向收尾顺序固定：窗口全程锚定展开几何（不动），收尾只摘形状裁切
			// 与复位视觉——全部同帧，零重排零跳。
			ShapeHost.Clip = null;
			if (Math.Abs(ActualWidth - springW1) > 0.1 || Math.Abs(ActualHeight - springH1) > 0.1 || Math.Abs(Left - springL1) > 0.1 || Math.Abs(Top - springTop) > 0.1)
			{
				Width = springW1;
				Height = springH1;
				Left = springL1;
				Top = springTop;
			}
			Store.Trace("ISLAND finishspring expand step1 landed");
			Store.Trace("ISLAND finishspring expand step2 content-unsized");
			expandedRoot.BeginAnimation(OpacityProperty, null);
			expandedRoot.Opacity = 1.0;
			expandedRoot.RenderTransform = null;
			expandedRoot.RenderTransformOrigin = new Point(0.5, 0.5);
			collapsedRoot.BeginAnimation(OpacityProperty, null);
			collapsedRoot.Opacity = 1.0;
			collapsedRoot.RenderTransform = null;
			collapsedRoot.RenderTransformOrigin = new Point(0.5, 0.0);
			Store.Trace("ISLAND finishspring expand step3 visuals-reset");
		}
		BeginAnimation(WidthProperty, null);
		BeginAnimation(HeightProperty, null);
		BeginAnimation(LeftProperty, null);
		BeginAnimation(OpacityProperty, null);
		Opacity = 1.0;
		Surface.BeginAnimation(OpacityProperty, null);
		Surface.Opacity = 1.0;
		if (springFrames > 0)
		{
			Store.Trace("ISLAND spring-frames ms=" + springSw.ElapsedMilliseconds + " frames=" + springFrames + " avgMs=" + (springSumMs / springFrames).ToString("0.0") + " maxMs=" + springMaxMs.ToString("0.0") + " dir=" + (springIsExpand ? "expand" : "collapse"));
		}
		sizeAnimating = false;
		animTargetW = animTargetH = animTargetL = double.NaN;
		// 最后一步：三态唯一裁决归位（expandedRoot/collapsedRoot/Surface 的最终可见性
		// 全部收敛到 EnforceModeVisibility，前面每步只做摘除与复位，不反向显示任何层）。
		EnforceModeVisibility();
		Store.Trace("ISLAND finishspring step-final enforce");
		TraceLayerRects(springIsExpand ? "expand-done" : "collapse-done");
		RefreshClip();
		FlushPendingVisibility();
		DumpLayerState(springIsExpand ? "expand-done" : "collapse-done");
		SchedulePostCheck();
		if (springIsExpand && (expandedBackdropStale || expandedBackdropSig != ExpandedBackdropSigNow()))
		{
			Store.Trace("ISLAND expanded backdrop stale after sync, recapturing");
			// 展开后底图重捕移下一空闲帧：RefreshExpandedBackdrop 会隐藏窗口 90ms
			// 捕屏，落位帧执行会造成"完成瞬间卡一帧"。Background 优先级=本次渲染
			// 完成后下一轮空闲才执行，动画收尾帧零干扰。
			Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
			{
				try
				{
					RefreshExpandedBackdrop();
				}
				catch
				{
				}
			}));
		}
		if (springResumeProgress)
		{
			springResumeProgress = false;
			progressTimer.Start();
		}
		int layouts = _sizeChangedPulse - pulseBefore;
		Store.Trace("ISLAND finishspring end layouts=" + layouts);
		Action cb = springOnDone;
		springOnDone = null;
		cb?.Invoke();
	}

	private void SyncExpandedSize()
	{
		if (mode != Mode.Expanded)
		{
			return;
		}
		double w = MeasureExpandedWidth();
		double h = MeasureExpandedHeight();
		double cw = ActualWidth;
		double ch = ActualHeight;
		// 同尺寸直接返回——但弹簧动画进行中必须接管（例如收回动画中再点展开：尺寸
		// 相同也不能 return，否则收回落稳会把窗口落回收起尺寸而面板已展开）。
		if (!springActive && Math.Abs(cw - w) < 0.5 && Math.Abs(ch - h) < 0.5)
		{
			return;
		}
		// 展开态同态尺寸变化（切标题页/设置面板变化）：窗口一步落位新几何，零形变零动画。
		// 弹簧从旧内径向新内径插值=“向四个方位向外扩散”，展开态切页绝不走弹簧。
		if (!springActive && expandedRoot.Visibility == Visibility.Visible)
		{
			Rect wa2 = MonitorWorkArea();
			Width = w;
			Height = h;
			Left = wa2.Left + (wa2.Width - w) / 2.0 + O.HorizontalOffset;
			Top = SnapTop() ? wa2.Top : wa2.Top + Math.Max(0, O.TopGap);
			UpdateLayout();
			RefreshClip();
			return;
		}
		// R2：动画开关关闭不再跳过弹簧——SpringFrameTick 按 O.AnimationEnabled 选
		// dismiss 参数（k=202/c=28 无过冲 0.2s 缓动），reduced-motion 语义：形状照变、
		// 去掉过冲、全程 0.2s。只有窗口不可见（冷启动直达）才走 else。
		if (IsVisible)
		{
			Rect wa = MonitorWorkArea();
			double left = wa.Left + (wa.Width - w) / 2.0 + O.HorizontalOffset;
			double top = SnapTop() ? wa.Top : wa.Top + Math.Max(0, O.TopGap);
			if (springActive)
			{
				// 动画中（收回中反向展开 / 展开中页面切换）：只更新目标几何，
				// 弹簧追新目标、继承当前速度与相位——形变连续不断。
				double w0 = ActualWidth > 0.0 ? ActualWidth : w;
				double h0 = ActualHeight > 0.0 ? ActualHeight : h;
				double l0 = double.IsNaN(Left) ? left : Left;
				SpringTo(1.0, w0, h0, l0, w, h, left, top, true, null);
				return;
			}
			// 展开：不拍快照、不预置收起条——收起内容第一帧即 Collapsed（Enforce
			// 已做），展开内容立即显示（SpringTo 里钉住展开内径+BitmapCache），
			// 窗口逐帧长大时内容 1:1 被形状圆角裁切自然露出，无淡入无叠影。
			if (expandedRoot.Visibility != Visibility.Visible)
			{
				expandedRoot.Visibility = Visibility.Visible;
			}
			sizeAnimating = true;
			Surface.Effect = null;
			double w0a = ActualWidth > 0.0 ? ActualWidth : w;
			double h0a = ActualHeight > 0.0 ? ActualHeight : h;
			double l0a = double.IsNaN(Left) ? left : Left;
			SpringTo(1.0, w0a, h0a, l0a, w, h, left, top, true, null);
		}
		else
		{
			// 窗口不可见的直达路径：若弹簧动画还在跑，先落位收尾
			// 摘除 Root 缩放，否则窗口落到展开尺寸但视觉仍被缩小。
			if (springActive)
			{
				FinishSpring();
			}
			sizeAnimating = false;
			Width = w;
			Height = h;
			expandedRoot.BeginAnimation(OpacityProperty, null);
			expandedRoot.Opacity = 1.0;
			expandedRoot.RenderTransform = null;
			expandedRoot.RenderTransformOrigin = new Point(0.5, 0.5);
			expandedRoot.CacheMode = null;
			UnpinContent(expandedRoot);
			RefreshClip();
		}
	}

	// 过渡动画期间把重活（列表填充/整树重建）推迟到动画结束后执行：
	// AllowsTransparency 窗口每帧都要整窗脏区拷贝，动画期间任何布局/文本重排都会吃掉
// 帧预算，直接??60fps 动画拖成“一帧一帧抽出来”??
private void RunWhenIdle(Action work)
	{
		if (!sizeAnimating)
		{
			try
			{
				work();
			}
			catch
			{
			}
			return;
		}
		DispatcherTimer retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
		retry.Tick += delegate
		{
			if (!sizeAnimating)
			{
				retry.Stop();
				try
				{
					work();
				}
				catch
				{
				}
			}
		};
		retry.Start();
	}

	private void PositionAnimated(double width, double height, Action onDone = null, bool allowHandoff = true)
	{
		// 三层接力（源内容遮罩/淡出 + 接力层交叉淡入）只由 allowHandoff 显式控制：
		// Expand/Collapse 传 true；toast、同态尺寸变化、ApplyStyle 传 false。
		// 有限性守卫：任何 NaN/Infinity 尺寸直接落位，绝不让无效值进入动画
		// （WPF 对 Window.Height 动画求值出 NaN 会抛 InvalidOperationException）。
		if (double.IsNaN(width) || double.IsInfinity(width) || double.IsNaN(height) || double.IsInfinity(height) || width <= 0 || height <= 0)
		{
			width = double.IsNaN(width) || width <= 0 ? CollapseTargetWidth() : width;
			height = double.IsNaN(height) || height <= 0 ? O.CollapsedHeight : height;
			BeginAnimation(WidthProperty, null);
			BeginAnimation(HeightProperty, null);
			BeginAnimation(LeftProperty, null);
			Width = width;
			Height = height;
			Left = MonitorWorkArea().Left + (MonitorWorkArea().Width - width) / 2.0;
			Top = SnapTop() ? MonitorWorkArea().Top : MonitorWorkArea().Top + Math.Max(0, O.TopGap);
			sizeAnimating = false;
			animTargetW = animTargetH = animTargetL = double.NaN;
			RefreshClip();
			return;
		}
		Rect wa = MonitorWorkArea();
		double left = wa.Left + (wa.Width - width) / 2.0 + O.HorizontalOffset;
		double top = SnapTop() ? wa.Top : wa.Top + Math.Max(0, O.TopGap);
// 吸附顶部??Root 顶边距为 0，Surface 比非吸附状态多??14px 高度—??

// 视觉上整条小岛会“被拉高”。窗口高度补??14px，保证两种模式下可见高度一致??

if (SnapTop())
		{
			height = Math.Max(40.0, height - 14.0);
		}
		bool anim = O.AnimationEnabled;
		double duration = anim ? 340.0 / Math.Max(0.5, O.ExpandSpeed) : 0.0;
		if (duration < 240.0)
		{
			duration = 240.0;
		}
		if (duration > 480.0)
		{
			duration = 480.0;
		}
		// 动画风格三档：0 平滑（默认时长）/ 1 弹跳 / 2 利落（0.7× 时长）
		if (O.MotionStyle == 2)
		{
			duration *= 0.7;
		}

// 在清除动画之前先读当前值（可能正处于上一次动画中??

double fromW = ActualWidth;
		double fromH = ActualHeight;
		double fromL = Left;
		bool firstShow = double.IsNaN(fromW) || fromW <= 0 || double.IsNaN(fromL);
		// 展开态同态尺寸变化（ApplyStyle/切页等残留路径）：窗口一步落位新几何，零形变零动画——
		// 已展开的面板绝不走任何缩放/弹簧路径（那会表现为"向四个方位向外扩散"）。
		if (mode == Mode.Expanded && expandedRoot.Visibility == Visibility.Visible && !firstShow)
		{
			BeginAnimation(WidthProperty, null);
			BeginAnimation(HeightProperty, null);
			BeginAnimation(LeftProperty, null);
			Width = width;
			Height = height;
			Left = left;
			Top = top;
			UpdateLayout();
			RefreshClip();
			onDone?.Invoke();
			return;
		}
		// Mid-flight reversal: if the previous transition (expand/collapse scale) is still
		// running, read the current visual scale and continue from it instead of jumping
		// back to 1.0 ("reverse mid-animation must not jump").
		double fromScale = 1.0;
		if (!firstShow)
		{
			if (Root.RenderTransform is ScaleTransform rst && rst.ScaleX > 0.05 && rst.ScaleX < 1.0001)
			{
				fromScale = rst.ScaleX;
			}
			else if (expandedRoot.RenderTransform is ScaleTransform est && est.ScaleX > 0.05 && est.ScaleX < 1.0001)
			{
				fromScale = est.ScaleX;
			}
			else if (collapsedRoot.RenderTransform is ScaleTransform cst && cst.ScaleX > 0.05 && cst.ScaleX < 1.0001)
			{
				fromScale = cst.ScaleX;
			}
		}

// 位置单独变化（设置里拖“顶部间距??换显示器）：窗口矩形直接落位??

// 不打断、不重播缩放过渡。此前这里的守卫只比较了宽度/高度/左缘，漏??Top—??

// 拖动间距时后??tick 全被 sameTarget 拦住，Top 永远不更新（“调??0 不在顶部”）??

if (!firstShow && !double.IsNaN(fromW) && fromW > 0 && Math.Abs(fromW - width) < 0.5 && Math.Abs(fromH - height) < 0.5)
		{
			Left = left;
			Top = top;
			animTargetL = left;
			RefreshClip();
			return;
		}

// 目标与当前动画目标一致：绝不打断进行中的动画，直接返回??

// （曾经在这里先清动画再返回，会把窗口冻在动画中间值——小岛“消失”的根因。）
		// —— 弹簧动画进行中：一切几何请求交给弹簧引擎（同向更新目标/反向继承速度与
		// 相位），绝不落进普通动画分支（那里会清变换/一步落位，打断弹簧形变）。
		if (springActive)
		{
			bool sc = mode == Mode.Collapsed && (expandedRoot.Visibility == Visibility.Visible || toastCard.Visibility == Visibility.Visible || springTarget > 0.5);
			if (allowHandoff && sc)
			{
				// 展开动画中反向收回 / 收回动画中再收：继承当前速度弹向收起目标
				// v3 参数语义：w0/h0/l0=胶囊起点（sx0 基准+收尾落位）、w1/h1/l1=展开
				// 几何（窗口锚定不动）。
				SpringTo(0.0, width, height, left, fromW, fromH, fromL, top, false, onDone);
				return;
			}
			if (springTarget > 0.5)
			{
				// 展开动画中目标更新（页面切换/设置变化）：弹簧追新目标
				SpringTo(1.0, fromW, fromH, fromL, width, height, left, top, true, onDone);
				return;
			}
			// 收回动画中且非收起场景：不打断，等落稳
			return;
		}
		bool sameTarget = sizeAnimating
			&& Math.Abs(animTargetW - width) < 0.5 && Math.Abs(animTargetH - height) < 0.5 && Math.Abs(animTargetL - left) < 0.5;
		if (!firstShow && (sameTarget || (!sizeAnimating && !double.IsNaN(fromW) && Math.Abs(fromW - width) < 0.5 && Math.Abs(fromH - height) < 0.5 && !double.IsNaN(fromL) && Math.Abs(fromL - left) < 0.5 && Math.Abs(Top - top) < 0.5)))
		{
			RefreshClip();
			return;
		}
		// —— 弹簧收回分支：展开→收起（fromExpanded）与收回动画中再收（更新目标）——
		// 展开动画中反向（springTarget=1）也走这里：SpringTo 保留 springT/springV
		// 继承当前速度与相位（绝不从零重启），形变连续。
		bool springCollapse = mode == Mode.Collapsed && (expandedRoot.Visibility == Visibility.Visible || toastCard.Visibility == Visibility.Visible || (springActive && springTarget > 0.5));
		if (allowHandoff && springCollapse)
		{
			if (springActive && springTarget < 0.5)
			{
				// 收回动画中再收：只更新目标几何，弹簧追新目标
				SpringTo(0.0, width, height, left, fromW, fromH, fromL, top, false, onDone);
				return;
			}
			// 收回：展开内容保持可见随窗口缩小（同一块形状在收，内容被圆角裁切），
			// 不拍快照、不预置胶囊——胶囊内容保持隐藏直到 FinishSpring 落位同帧出现，
			// 任何时刻最多一种内容可见。
			sizeAnimating = true;
			Surface.Effect = null;
			SpringTo(0.0, width, height, left, fromW, fromH, fromL, top, false, onDone);
			return;
		}

// 先把上一个动画持有值固化为基值，再清除动画——否则清除后窗口会瞬间跳??

// 基值（旧尺寸），收??退场动画就变成“先瞬移再放空动画”??

BeginAnimation(WidthProperty, null);
		BeginAnimation(HeightProperty, null);
		BeginAnimation(LeftProperty, null);
		BeginAnimation(OpacityProperty, null);
		if (Root.RenderTransform is ScaleTransform oldSt)
		{
			oldSt.BeginAnimation(ScaleTransform.ScaleXProperty, null);
			oldSt.BeginAnimation(ScaleTransform.ScaleYProperty, null);
		}
		Root.RenderTransform = null;
		ClearPinnedVisuals(expandedRoot);
		ClearPinnedVisuals(collapsedRoot);
		if (!double.IsNaN(fromW) && fromW > 0)
		{
			Width = fromW;
		}
		if (!double.IsNaN(fromH) && fromH > 0)
		{
			Height = fromH;
		}
		if (!double.IsNaN(fromL))
		{
			Left = fromL;
		}
		Top = top;

		if (!anim || duration <= 1)
		{
			sizeAnimating = false;
			animTargetW = animTargetH = animTargetL = double.NaN;
			Width = width;
			Height = height;
			Left = left;
			Opacity = 1.0;
			Surface.Effect = null; // v4：阴影由 ShapeHost 内 shadowBorder 预渲染承载
			UnpinContent(collapsedRoot);
			UnpinContent(expandedRoot);
			RefreshClip();
			onDone?.Invoke();
			return;
		}
		// 丝滑动效（参??WPF 官方“animate the size of a FrameworkElement”的推荐做法）：
		// 窗口矩形直接落到目标尺寸——逐帧??Width/Height 会让整棵可视树每帧重排，
// 这正是旧版动画卡顿的根源。视觉过渡完全交??GPU 合成??RenderTransform 缩放??

// 内容只排版一次；配合内容层自身的淡入（FadeInContent），观感平滑不重排??

		// 收起接力预置：展开面板保持可见（动画期间钉住 + 遮罩收拢 + 淡出），收起条在动画
		// 开始帧预置为可见（Opacity 0、Scale 1.05、顶部锚点），45%–100% 时间窗内交叉淡入——
		// 内容切换在动画中完成，Completed 只做清理与状态落位，不再出现"切一下"的 pop。
		bool preShrinking = !firstShow && allowHandoff && mode != Mode.Toast && (fromW > width + 0.5 || fromH > height + 0.5);
		// 收回重构后 collapsedRoot 不再预置可见：展开→收回走快照路径（动画期收起条保持
		// 隐藏，done 时 EnforceModeVisibility 一次落位，无交叉淡入两段感）；旧路径
		// （非展开收回的 shrinking）自己在分支内做接力预置。
		bool fromExpanded = preShrinking && expandedRoot.Visibility == Visibility.Visible;
		UnpinContent(collapsedRoot);
		UnpinContent(expandedRoot);
		animTargetW = width;
		animTargetH = height;
		animTargetL = left;
		sizeAnimStart = Environment.TickCount;
		sizeAnimating = true;
		// 缩放起点 = 上一尺寸/目标尺寸。统一为等比缩放（fx == fy）：
// 非等比缩放会把文??图标压扁再复原，视觉上就是“抖??水波纹”??

// 展开→从统一比例放大到位；收起→从统一比例压缩回来；首显→??70% 放大入场??

		double fx = (fromW > 0.0 && width > 0.0) ? Math.Max(0.35, Math.Min(1.6, fromW / width)) : 0.7;
		double fy = (fromH > 0.0 && height > 0.0) ? Math.Max(0.35, Math.Min(1.6, fromH / height)) : 0.7;
		bool growing = width > fromW + 0.5 || height > fromH + 0.5;
		bool shrinking = preShrinking;
		// 三层接力形变：玻璃（Surface 顶部锚点等比缩放，全程 0%–100%）+
		// 源内容（Clip 遮罩收拢 + 淡出 + 微缩，0%–55%）+ 接力内容（45%–100% 交叉淡入）。
		// 三层共用 SoftBezierEase（cubic-bezier(0.22,1.0,0.36,1.0)）；MotionStyle==1 时仅玻璃层
		// 改用 BackEase(Amplitude 0.35)——内容层永不回弹。窗口矩形属性仍一步落位、不用 BackEase。
		// DropShadowEffect rasterizes the subtree into an intermediate buffer every frame - the
		// classic WPF animation jank source: remove it for the transition, restore on completion.
		Surface.Effect = null;
		// Snapshot layer (collapse transition) - method scope so done2/doneGrow can both
		// remove it unconditionally on ANY completion path (interrupted tokens included).
		Image snapshotImg = null;
		// 旧路径（非展开收回的 shrinking / growing / steady）：窗口矩形先一步落位，
		// 视觉过渡由 Surface RenderTransform 缩放接力完成（零重排）。
		Width = width;
		Height = height;
		Left = left;
		if (shrinking)
		{
			// COLLAPSE 三层接力形变（窗口矩形已一步落位，全程零重排）：
			// ① 玻璃层 Surface：顶部锚点等比缩放，从展开态相对收起态的比例缩回 1.0，0%–100%；
			// ② 源内容（钉住的展开面板）：Clip 自上而下收拢（宽度同步按宽比）+ Opacity 1→0 + Scale 1→0.96，0%–55%；
			// ③ 接力层（收起条）：动画开始帧已预置可见（Opacity 0、Scale 1.05），45%–100% 淡入到位。
			FrameworkElement pinned = allowHandoff && fromExpanded && expandedRoot.Visibility == Visibility.Visible
				? expandedRoot
				: (allowHandoff && collapsedRoot.Visibility == Visibility.Visible ? collapsedRoot : null);
			bool crossFade = pinned != null && ReferenceEquals(pinned, expandedRoot);
			if (pinned != null && ReferenceEquals(pinned, expandedRoot))
		{
			try
			{
				double cw = pinned.ActualWidth > 0.0 ? pinned.ActualWidth : pinned.DesiredSize.Width;
				double ch = pinned.ActualHeight > 0.0 ? pinned.ActualHeight : pinned.DesiredSize.Height;
				if (cw <= 0.0 || ch <= 0.0)
				{
					throw new InvalidOperationException("pinned size");
				}
				pinned.Measure(new Size(cw, ch));
				pinned.Arrange(new Rect(0.0, 0.0, cw, ch));
				double dpiScale = VisualTreeHelper.GetDpi(pinned).PixelsPerDip;
				RenderTargetBitmap rtb = new RenderTargetBitmap((int)Math.Max(1.0, cw * dpiScale), (int)Math.Max(1.0, ch * dpiScale), 96.0 * dpiScale, 96.0 * dpiScale, PixelFormats.Pbgra32);
				rtb.Render(pinned);
				snapshotImg = new Image
				{
					Source = rtb,
					Width = cw,
					Height = ch,
					Stretch = Stretch.Fill,
					SnapsToDevicePixels = true,
					Margin = pinned.Margin
				};
				ContentGrid.Children.Add(snapshotImg);
				expandedRoot.Visibility = Visibility.Collapsed;
				pinned = snapshotImg;
			}
			catch
			{
				snapshotImg = null;
			}
		}
			double contentW = Math.Max(1.0, fromW - 28.0);
			double contentH = Math.Max(1.0, fromH - (SnapTop() ? 14.0 : 28.0));
			double collapsedH = Math.Max(1.0, height - (SnapTop() ? 14.0 : 28.0));
			double wRatio = fromW > 0.0 ? Math.Max(0.2, Math.Min(5.0, width / fromW)) : 1.0;
			EasingFunctionBase bezierEase = new SnapBezierEase { EasingMode = EasingMode.EaseOut };
			EasingFunctionBase glassEase = O.MotionStyle == 1
				? (EasingFunctionBase)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 }
				: bezierEase;
			transitionToken++;
			int tokShrink = transitionToken;
			// ① 玻璃层：与内容同曲线，从展开态相对比例缩回 1.0（中途反向时接续当前值）
			double surfFrom = Math.Max(0.35, Math.Min(1.6, 1.0 / wRatio));
			if (!firstShow && Surface.RenderTransform is ScaleTransform sst && sst.ScaleX > 0.05 && sst.ScaleX < 1.7 && Math.Abs(sst.ScaleX - 1.0) > 0.002)
			{
				surfFrom = sst.ScaleX;
			}
			Surface.RenderTransformOrigin = new Point(0.5, 0.0);
			ScaleTransform srf = new ScaleTransform(surfFrom, surfFrom);
			Surface.RenderTransform = srf;
			DoubleAnimation aGlassX = new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase };
			DoubleAnimation aGlassY = new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase };
			srf.BeginAnimation(ScaleTransform.ScaleXProperty, aGlassX);
			List<FrameworkElement> chromeEls = Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop").Cast<FrameworkElement>().ToList();
			if (shelfGlowLayer != null && shelfGlowLayer.Visibility == Visibility.Visible)
			{
				chromeEls.Add(shelfGlowLayer);
			}
			foreach (FrameworkElement ce in chromeEls)
			{
				ce.RenderTransformOrigin = new Point(0.5, 0.0);
				ScaleTransform cst = new ScaleTransform(surfFrom, surfFrom);
				ce.RenderTransform = cst;
				cst.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase });
				cst.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase });
			}
			srf.BeginAnimation(ScaleTransform.ScaleYProperty, aGlassY);
			// ② 源内容：保持原始尺寸，遮罩自上而下收拢 + 淡出 + 微缩（0%–55% 内完成）
			if (pinned != null)
			{
				if (double.IsNaN(pinned.Width) || pinned.Width <= 0.0)
				{
					PinContent(pinned, contentW, contentH);
				}
				pinned.HorizontalAlignment = HorizontalAlignment.Center;
				pinned.CacheMode = null; // ??? BitmapCache??3L ??????? Clip ????????????????????
				Rect fromRect = new Rect(0.0, 0.0, contentW, contentH);
				if (pinned.Clip is RectangleGeometry rg0 && !rg0.Rect.IsEmpty && rg0.Rect.Width > 0.0 && rg0.Rect.Height > 0.0 && (rg0.Rect.Height < contentH - 0.5 || rg0.Rect.Width < contentW - 0.5))
				{
					fromRect = rg0.Rect; // 中途反向：从当前遮罩接续
				}
				Rect toRect = new Rect(0.0, 0.0, Math.Max(1.0, contentW * wRatio), collapsedH);
				RectangleGeometry rg = new RectangleGeometry(fromRect);
				pinned.Clip = rg;
				double opFrom = pinned.Opacity > 0.0 && pinned.Opacity < 1.0 ? pinned.Opacity : 1.0;
				double scFrom = pinned.RenderTransform is ScaleTransform pst0 && pst0.ScaleX > 0.05 && pst0.ScaleX < 1.05 ? pst0.ScaleX : 1.0;
				ScaleTransform pst = new ScaleTransform(scFrom, scFrom);
				pinned.RenderTransformOrigin = new Point(0.5, 0.0);
				pinned.RenderTransform = pst;
				TimeSpan srcLen = TimeSpan.FromMilliseconds(duration * 0.70);
				// 交叉淡化时源内容完全隐去（接力层接档）；无接力（Toast 收起）保持 0.55 半透明收拢。
				double opTo = crossFade ? 0.0 : 0.55;
				pinned.BeginAnimation(OpacityProperty, new DoubleAnimation(opFrom, opTo, srcLen) { From = opFrom, EasingFunction = bezierEase });
				pst.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scFrom, 0.96, srcLen) { From = scFrom, EasingFunction = bezierEase });
				pst.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scFrom, 0.96, srcLen) { From = scFrom, EasingFunction = bezierEase });
				rg.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(fromRect, toRect, srcLen) { EasingFunction = bezierEase });
			}
			EventHandler done2 = (object s2, EventArgs e2) =>
			{
				// —— 无条件窗口树复位（令牌不门控任何清理）：只清本动画自己安装的变换实例；
				//    若已被新动画替换（快速连点打断），跳过 Surface/Root 的复位交给新动画 done。——
				Root.RenderTransform = null;
				srf.BeginAnimation(ScaleTransform.ScaleXProperty, null);
				srf.BeginAnimation(ScaleTransform.ScaleYProperty, null);
				if (ReferenceEquals(Surface.RenderTransform, srf))
				{
					Surface.RenderTransform = null;
					Surface.RenderTransformOrigin = new Point(0.5, 0.5);
				}
				Surface.BeginAnimation(OpacityProperty, null);
				Surface.Opacity = 1.0;
				// 窗口级透明度必须归位：firstShow 淡入动画是 HoldEnd 状态（基值 0），
				// 公共清理摘除动画后窗口会回落到基值 0 → 整窗 alpha=0 → 岛"消失"。
				BeginAnimation(OpacityProperty, null);
				Opacity = 1.0;
				// 接力层清理同样无条件：任何路径触发 done2 都必须把收起条复位到终态，防止
				// 预置的 Opacity 0 / Scale 1.05 残留成"整岛消失"。
				ClearPinnedVisuals(collapsedRoot);
				// 令牌只门控状态推进（内容切换/标志复位/阴影装回），不门控任何清理。
				if (tokShrink == transitionToken)
				{
					// 结束清理：摘遮罩/变换/缓存，展开内容 Unpin 并隐藏——接力已把收起条送到终态。
					if (pinned != null)
					{
						ClearPinnedVisuals(pinned);
						UnpinContent(pinned);
					}
					if (crossFade)
					{
						expandedRoot.Visibility = Visibility.Collapsed;
					}
					sizeAnimating = false;
					animTargetW = animTargetH = animTargetL = double.NaN;
					Surface.Effect = null; // v4：阴影由 ShapeHost 内 shadowBorder 预渲染承载
					// 800ms 后做 Win32 窗口层复查（可见性 / Cloak / Z 序），消失时自愈。
					foreach (FrameworkElement ce in chromeEls)
					{
						if (ce.RenderTransform is ScaleTransform cstNow2)
						{
							cstNow2.BeginAnimation(ScaleTransform.ScaleXProperty, null);
							cstNow2.BeginAnimation(ScaleTransform.ScaleYProperty, null);
						}
						ce.RenderTransform = null;
						ce.RenderTransformOrigin = new Point(0.5, 0.5);
					}
					// 动画结束：三态互斥唯一裁决落位（含 Toast 双隐藏）。
					EnforceModeVisibility();
					TraceLayerRects("collapse-done");
					SchedulePostCheck();
					onDone?.Invoke();
				}
				// 快照层无条件清理（被打断路径同样执行）：快照 Image 只在 shrink 专用，
				// 任何 done2 触发都必须摘除，标题/面板同一时刻只渲染一份。
				if (snapshotImg != null)
				{
					ContentGrid.Children.Remove(snapshotImg);
					UnpinContent(expandedRoot);
					snapshotImg = null;
				}
				DumpLayerState("collapse-done");
				FlushPendingVisibility();
				RefreshClip();

			};
			aGlassX.Completed += done2;
			// 兜底：极端情况下动画 Completed 不触发时，定时器按 duration+150ms 幂等补刀，
			// 保证清理与状态落位必然发生（token 守卫决定谁先执行）。
			DispatcherTimer doneBackstop = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(duration + 150.0) };
			doneBackstop.Tick += (object s, EventArgs e) =>
			{
				((DispatcherTimer)s).Stop();
				done2(s, e);
			};
			doneBackstop.Start();
			// ③ 接力层：收起条 45%–100% 交叉淡入（已预置 Opacity 0、Scale 1.05、顶部锚点）
			if (crossFade)
			{
				double copFrom = collapsedRoot.Opacity > 0.0 && collapsedRoot.Opacity < 1.0 ? collapsedRoot.Opacity : 0.0;
				double cscFrom = collapsedRoot.RenderTransform is ScaleTransform cstNow && cstNow.ScaleX > 0.05 && cstNow.ScaleX < 1.2 ? cstNow.ScaleX : 1.05;
				TimeSpan tgtLen = TimeSpan.FromMilliseconds(duration * 0.65);
				TimeSpan tgtStart = TimeSpan.FromMilliseconds(duration * 0.35);
				collapsedRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(copFrom, 1.0, tgtLen) { From = copFrom, BeginTime = tgtStart, EasingFunction = bezierEase });
				ScaleTransform cst = (ScaleTransform)collapsedRoot.RenderTransform;
				cst.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(cscFrom, 1.0, tgtLen) { From = cscFrom, BeginTime = tgtStart, EasingFunction = bezierEase });
				cst.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(cscFrom, 1.0, tgtLen) { From = cscFrom, BeginTime = tgtStart, EasingFunction = bezierEase });
			}
			// 收回时 Left 与宽高一样在动画开始帧一步落位（与展开完全对称）——全程零横向滑动。
			Left = left;
			RefreshClip();
			return;
		}
		if (growing)
		{
			// EXPAND 三层接力形变（收回的严格逆过程，窗口矩形已一步落位）：
			// ① 玻璃层 Surface：从收起态相对比例放大回 1.0，0%–100%；
			// ② 源内容（钉住的收起条）：Opacity 1→0 + Scale 1→1.05，0%–45% 后隐藏；
			// ③ 目标内容（展开面板）：Clip 从胶囊可见高展开到全高（宽度同步按宽比）+ Opacity 0→1 + Scale 0.96→1.0，45%–100%。
			double contentW = Math.Max(1.0, width - 28.0);
			double contentH = Math.Max(1.0, height - (SnapTop() ? 14.0 : 28.0));
			double collapsedH = Math.Max(1.0, fromH - (SnapTop() ? 14.0 : 28.0));
			double wRatio = fromW > 0.0 ? Math.Max(0.2, Math.Min(5.0, width / fromW)) : 1.0;
			EasingFunctionBase bezierEase = new SnapBezierEase { EasingMode = EasingMode.EaseOut };
			EasingFunctionBase glassEase = O.MotionStyle == 1
				? (EasingFunctionBase)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 }
				: bezierEase;
			FrameworkElement source = allowHandoff && collapsedRoot.Visibility == Visibility.Visible ? collapsedRoot : null;
			FrameworkElement target = allowHandoff && expandedRoot.Visibility == Visibility.Visible ? expandedRoot : null;
			bool crossFade = source != null && target != null && !ReferenceEquals(source, target);
			// 同态尺寸变化（如收起态样式切换加宽）target==null：源内容不许淡出到 0，保持可见。
			bool sourceLeaves = source != null && crossFade;
			transitionToken++;
			int tokGrow = transitionToken;
			// ① 玻璃层（中途反向接续当前值）
			double surfFrom = Math.Max(0.35, Math.Min(1.6, 1.0 / wRatio));
			if (!firstShow && Surface.RenderTransform is ScaleTransform sst && sst.ScaleX > 0.05 && sst.ScaleX < 1.7 && Math.Abs(sst.ScaleX - 1.0) > 0.002)
			{
				surfFrom = sst.ScaleX;
			}
			Surface.RenderTransformOrigin = new Point(0.5, 0.0);
			ScaleTransform srf = new ScaleTransform(surfFrom, surfFrom);
			Surface.RenderTransform = srf;
			DoubleAnimation aGlassX = new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase };
			DoubleAnimation aGlassY = new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase };
			srf.BeginAnimation(ScaleTransform.ScaleXProperty, aGlassX);
			srf.BeginAnimation(ScaleTransform.ScaleYProperty, aGlassY);
			// 底图/货架辉光与玻璃层完全同步缩放（与收起动画对称）：展开过渡期间底图与玻璃对齐，
			// 顶部不露出收起态玻璃带。
			List<FrameworkElement> chromeEls = Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop").Cast<FrameworkElement>().ToList();
			if (shelfGlowLayer != null && shelfGlowLayer.Visibility == Visibility.Visible)
			{
				chromeEls.Add(shelfGlowLayer);
			}
			foreach (FrameworkElement ce in chromeEls)
			{
				ce.RenderTransformOrigin = new Point(0.5, 0.0);
				ScaleTransform cst = new ScaleTransform(surfFrom, surfFrom);
				ce.RenderTransform = cst;
				cst.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase });
				cst.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(surfFrom, 1.0, TimeSpan.FromMilliseconds(duration)) { From = surfFrom, EasingFunction = glassEase });
			}
			EventHandler doneGrow = (object s, EventArgs e) =>
			{
				// —— 与 done2 对称：无条件窗口树复位（令牌不门控任何清理），但只清本动画
				//    自己安装的变换实例——若已被新动画替换（快速连点打断），跳过交给新动画 done。——
				Root.RenderTransform = null;
				srf.BeginAnimation(ScaleTransform.ScaleXProperty, null);
				srf.BeginAnimation(ScaleTransform.ScaleYProperty, null);
				if (ReferenceEquals(Surface.RenderTransform, srf))
				{
					Surface.RenderTransform = null;
					Surface.RenderTransformOrigin = new Point(0.5, 0.5);
				}
				Surface.BeginAnimation(OpacityProperty, null);
				Surface.Opacity = 1.0;
				// 窗口级透明度归位（与 done2 同一根因：firstShow 淡入 HoldEnd 基值 0）。
				BeginAnimation(OpacityProperty, null);
				Opacity = 1.0;
				// 目标层清理同样无条件（与 done2 对称）。
				if (target != null && crossFade)
				{
					ClearPinnedVisuals(target);
				}
				// 令牌只门控状态推进，不门控任何清理。
				if (tokGrow == transitionToken)
				{
					if (source != null)
					{
						ClearPinnedVisuals(source);
						UnpinContent(source);
						if (crossFade)
						{
							source.Visibility = Visibility.Collapsed;
						}
					}
					sizeAnimating = false;
					animTargetW = animTargetH = animTargetL = double.NaN;
					Surface.Effect = null; // v4：阴影由 ShapeHost 内 shadowBorder 预渲染承载
					foreach (FrameworkElement ce in chromeEls)
					{
						if (ce.RenderTransform is ScaleTransform cstNow2)
						{
							cstNow2.BeginAnimation(ScaleTransform.ScaleXProperty, null);
							cstNow2.BeginAnimation(ScaleTransform.ScaleYProperty, null);
						}
						ce.RenderTransform = null;
						ce.RenderTransformOrigin = new Point(0.5, 0.5);
					}
					// 动画结束：三态互斥唯一裁决落位（含 Toast 双隐藏）。
					EnforceModeVisibility();
					TraceLayerRects("expand-done");
					onDone?.Invoke();
				}
				// 展开落位兜底：无论令牌是否有效，展开动画 done 后收起胶囊必须 Collapsed，
				// 不依赖改设置触发 ApplyStyle 的间接归位。
			if (mode == Mode.Expanded)
			{
				collapsedRoot.Visibility = Visibility.Collapsed;
			}
			// snapshot cleanup on expand-done (unconditional, covers interrupted collapse)
			if (snapshotImg != null)
			{
				ContentGrid.Children.Remove(snapshotImg);
				UnpinContent(expandedRoot);
				snapshotImg = null;
			}
			DumpLayerState("expand-done");
				FlushPendingVisibility();
				RefreshClip();

			};
			aGlassX.Completed += doneGrow;
			// 兜底：与 shrinking 分支对称——Completed 不触发时定时器幂等补刀。
			DispatcherTimer growBackstop = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(duration + 150.0) };
			growBackstop.Tick += (object s, EventArgs e) =>
			{
				((DispatcherTimer)s).Stop();
				doneGrow(s, e);
			};
			growBackstop.Start();
			// ② 源内容（0%–45%）：钉住原始尺寸，淡出 + 微缩到 1.05
			if (sourceLeaves)
			{
				if (double.IsNaN(source.Width) || source.Width <= 0.0)
				{
					PinContent(source, Math.Max(1.0, fromW - 28.0), Math.Max(1.0, fromH - (SnapTop() ? 14.0 : 28.0)));
				}
				source.HorizontalAlignment = HorizontalAlignment.Center;
				source.CacheMode = null; // ??? BitmapCache??3L ??????? Clip ????????????????????
				double opFrom = source.Opacity > 0.0 && source.Opacity < 1.0 ? source.Opacity : 1.0;
				double scFrom = source.RenderTransform is ScaleTransform cst0 && cst0.ScaleX > 0.05 && cst0.ScaleX < 1.2 ? cst0.ScaleX : 1.0;
				ScaleTransform cst = new ScaleTransform(scFrom, scFrom);
				source.RenderTransformOrigin = new Point(0.5, 0.0);
				source.RenderTransform = cst;
				TimeSpan srcLen = TimeSpan.FromMilliseconds(duration * 0.35);
				source.BeginAnimation(OpacityProperty, new DoubleAnimation(opFrom, 0.0, srcLen) { From = opFrom, EasingFunction = bezierEase });
				cst.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scFrom, 1.05, srcLen) { From = scFrom, EasingFunction = bezierEase });
				cst.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scFrom, 1.05, srcLen) { From = scFrom, EasingFunction = bezierEase });
			}
			// ③ 目标内容（45%–100%）：遮罩从胶囊高展开到全高 + 淡入 + 微缩复位
			if (target != null && crossFade)
			{
				double opFrom = target.Opacity > 0.0 && target.Opacity < 1.0 ? target.Opacity : 0.0;
				double scFrom = target.RenderTransform is ScaleTransform est0 && est0.ScaleX > 0.05 && est0.ScaleX < 1.05 ? est0.ScaleX : 0.96;
				Rect fromRect = new Rect(0.0, 0.0, Math.Max(1.0, Math.Min(contentW, fromW - 28.0)), collapsedH);
				if (target.Clip is RectangleGeometry rg0 && !rg0.Rect.IsEmpty && rg0.Rect.Width > 0.0 && rg0.Rect.Height > 0.0 && rg0.Rect.Height < contentH - 0.5)
				{
					fromRect = rg0.Rect;
				}
				RectangleGeometry rg = new RectangleGeometry(fromRect);
				target.Clip = rg;
				target.Opacity = opFrom;
				target.RenderTransformOrigin = new Point(0.5, 0.0);
				ScaleTransform est = new ScaleTransform(scFrom, scFrom);
				target.RenderTransform = est;
				TimeSpan tgtLen = TimeSpan.FromMilliseconds(duration * 0.65);
				TimeSpan tgtStart = TimeSpan.FromMilliseconds(duration * 0.35);
				target.BeginAnimation(OpacityProperty, new DoubleAnimation(opFrom, 1.0, tgtLen) { From = opFrom, BeginTime = tgtStart, EasingFunction = bezierEase });
				est.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scFrom, 1.0, tgtLen) { From = scFrom, BeginTime = tgtStart, EasingFunction = bezierEase });
				est.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scFrom, 1.0, tgtLen) { From = scFrom, BeginTime = tgtStart, EasingFunction = bezierEase });
				rg.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(fromRect, new Rect(0.0, 0.0, contentW, contentH), tgtLen) { BeginTime = tgtStart, EasingFunction = bezierEase });
			}
			RefreshClip();
			return;
		}
		// steady（微调/Toast 独占等小幅变化）：保留 Root 缩放路径，曲线与时长沿用旧口径。
		EasingFunctionBase ease = O.MotionStyle == 1
			? (EasingFunctionBase)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 }
			: (EasingFunctionBase)new CubicEase { EasingMode = EasingMode.EaseOut };
		double expandScale = Math.Max(0.92, Math.Min(1.08, (fx + fy) / 2.0));
		double startScale = (fromScale > 0.05 && fromScale < 1.0001) ? fromScale : expandScale;
		// Base value 1.0: whether the animation ends naturally or is cleared, it converges to
		// the correct final state without snapping back.
		ScaleTransform st = new ScaleTransform(startScale, startScale, width / 2.0, 0.0);
		Root.RenderTransform = st;
		transitionToken++;
		int tok = transitionToken;
		EventHandler done = (object s, EventArgs e) =>
		{
			// —— 无条件复位：只清本动画自己安装的变换实例。若已被新动画替换（快速连点
			//    打断），跳过 Root 复位交给新动画 done——被打断路径不再残留 Root 缩放/窗口
			//    透明，收起胶囊永不叠在展开面板后方。令牌只门控状态推进。——
			st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
			st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
			if (ReferenceEquals(Root.RenderTransform, st))
			{
				Root.RenderTransform = null;
			}
			BeginAnimation(OpacityProperty, null);
			Opacity = 1.0;
			if (tok == transitionToken)
			{
				sizeAnimating = false;
				animTargetW = animTargetH = animTargetL = double.NaN;
				Surface.Effect = null; // v4：阴影由 ShapeHost 内 shadowBorder 预渲染承载
				// 动画结束：三态互斥唯一裁决落位（含 Toast 双隐藏）。
				EnforceModeVisibility();
				TraceLayerRects("steady-done");
				onDone?.Invoke();
			}
			DumpLayerState("steady-done");
			FlushPendingVisibility();
			RefreshClip();
		};
		DoubleAnimation aSX = new DoubleAnimation(startScale, 1.0, TimeSpan.FromMilliseconds(duration))
		{
			From = startScale,
			EasingFunction = ease
		};
		DoubleAnimation aSY = new DoubleAnimation(startScale, 1.0, TimeSpan.FromMilliseconds(duration))
		{
			From = startScale,
			EasingFunction = ease
		};
		aSX.Completed += done;
		st.BeginAnimation(ScaleTransform.ScaleXProperty, aSX);
		st.BeginAnimation(ScaleTransform.ScaleYProperty, aSY);
		if (firstShow)
		{
			Opacity = 0.0;
			DoubleAnimation aOp = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Math.Max(160.0, duration * 0.6)))
			{
				From = 0.0,
				EasingFunction = ease
			};
			BeginAnimation(OpacityProperty, aOp);
		}
		RefreshClip();
	}

// 启动阶段（窗口尚未显示）就位并读取壁纸底图：壁纸文件直读/壁纸层渲染全程原地完成，
// 无需移窗、无需 Visibility 变化，不会产生 DWM 闪烁帧。
// 收起条永远停在屏幕顶部居中，壁纸底图只需与位置对齐一次；之后壁纸变化由
// 基类的壁纸钩子负责重读。交互过程中绝不为取底图移动窗口。
public void PrepareStartup()
	{
		try
		{
			Rect wa = MonitorWorkArea();
			double left = wa.Left + (wa.Width - CollapseTargetWidth()) / 2.0 + O.HorizontalOffset;
			double top = SnapTop() ? wa.Top : wa.Top + Math.Max(0, O.TopGap);
			Root.Margin = SnapTop() ? new Thickness(14, 0, 14, 14) : new Thickness(14);
			// 停止 ctor 阶段可能已启动的入场动画：动画持有期间直接赋值 Width/Height
			// 会被动画值覆盖（窗口卡在半尺寸，高度不足导致 Backdrop 静默放弃）。


BeginAnimation(WidthProperty, null);
			BeginAnimation(HeightProperty, null);
			BeginAnimation(LeftProperty, null);
			BeginAnimation(OpacityProperty, null);
			sizeAnimating = false;
			animTargetW = animTargetH = animTargetL = double.NaN;
			Width = CollapseTargetWidth();
			Height = SnapTop() ? Math.Max(40.0, O.CollapsedHeight - 14.0) : O.CollapsedHeight;
			Left = left;
			Top = top;
			Opacity = 1.0;
			RefreshClip();
// ctor 阶段被提前 Show()（全屏检查的恢复路径）时窗口已在屏上：
// Backdrop 的可见分支会原地读壁纸，无需隐藏窗口。


// 启动阶段窗口从未被激活，读壁纸不会触发 Deactivated 级联。


// 之后交互过程中绝不为取底图移动窗口（闪烁根源）。


			Backdrop(LightTheme);
			expandedBackdropStale = !CaptureExpandedBackdrop(wa, top);
			int backdropCount = Root.Children.OfType<Border>().Count((Border b) => b.Tag as string == "backdrop");
			if (backdropCount == 0)
			{
				// 基类对“近黑帧”判定为黑屏异常而拒收；但壁纸顶部本身可能是深色区域
				// （实测用户壁纸顶部长条亮度≈6），灵动岛允许深色底图，仅拒绝纯黑帧。



CaptureBackdropAllowDark();
			}
			Store.Trace("ISLAND prepare done backdrops=" + backdropCount + " wh=" + ActualWidth + "x" + ActualHeight);
			// 启动瞬间 DWM/壁纸切换可能仍在过渡（纯黑帧被基类跳过）；
			// 安排最多 4 次、每 4 秒一次的延迟重读，拿到有效底图或超过次数即停。


bool hasBackdrop = Root.Children.OfType<Border>().Any((Border b) => b.Tag as string == "backdrop");
			if (!hasBackdrop && !backdropRetryArmed)
			{
				backdropRetryArmed = true;
				backdropRetryAttempts = 0;
				backdropRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
				backdropRetryTimer.Tick += (object s, EventArgs e) =>
				{
					try
					{
						backdropRetryAttempts++;
						bool has = Root.Children.OfType<Border>().Any((Border b) => b.Tag as string == "backdrop");
						if (has || mode == Mode.Hidden || !IsVisible || backdropRetryAttempts >= 4)
						{
							DispatcherTimer t = backdropRetryTimer;
							backdropRetryTimer = null;
							if (t != null)
							{
								t.Stop();
							}
							Store.Trace("ISLAND backdrop retry stop attempt=" + backdropRetryAttempts + " has=" + has + " mode=" + mode);
							return;
						}
						Store.Trace("ISLAND backdrop retry attempt=" + backdropRetryAttempts);
						RecaptureBackdrop(LightTheme);
// 基类仍拒收（壁纸深色长条）→ 允许深色底图的回退：原地重读原区域。





if (!Root.Children.OfType<Border>().Any((Border b) => b.Tag as string == "backdrop"))
						{
							IntPtr hwnd = new WindowInteropHelper(this).Handle;
							if (Native.GetWindowRect(hwnd, out Native.RECT rect))
							{
								// 只重试壁纸源；来源不可用时保留现有干净底图。
								CaptureBackdropAllowDark(rect);
							}
						}
					}
					catch (Exception ex)
					{
						Store.LogError("IslandWindow.PrepareStartup.BackdropRetry", ex);
					}
				};
				backdropRetryTimer.Start();
			}
// 入场：底图就绪后淡入（尺寸已就位，只做透明度过渡，不做缩放）。


if (O.AnimationEnabled)
			{
				Opacity = 0.0;
				BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(240)));
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

// 基类 CaptureRegion 把“近黑帧”当作黑屏异常拒收（防开始菜单过渡期涂黑）；
// 但用户壁纸顶部本身可能是深色长条（实测亮度≈6），灵动岛允许深色底图，
// 只拒绝 64 采样均值 < 4 的纯黑帧（显示器关闭/锁屏等真正异常）。
// 展开面板的背景预取：启动时（窗口尚未显示）把“未来展开后覆盖的区域”一次性
// 读成全尺寸壁纸底图。收起态是同一区域的下采样（清晰），展开态 1:1 对应，
// 避免用收起条的小图拉伸放大成“脏”背景。
// 展开前同步重读展开区域底图：壁纸文件直读/壁纸层渲染全程窗口原地不动，
// 无闪烁、无停顿，也不会把收起条自身烘进底图。
// 展开面板必须等到底图就绪才显示，避免小图拉伸的脏层闪现。
private void RefreshExpandedBackdrop()
{
	try
	{
		Rect wa = MonitorWorkArea();
		double top = SnapTop() ? wa.Top : wa.Top + Math.Max(0, O.TopGap);
		if (CaptureExpandedBackdrop(wa, top))
		{
			expandedBackdropStale = false;
		}
	}
	catch (Exception ex)
	{
		Store.Log(ex);
	}
}

// 基类管线重捕会把展开区底图替换成收起条小图（展开时小图拉伸=脏层）：
// 任何基类底图重捕后一律标记展开底图过期，由 Expand 在面板显示前重捕展开区域。
public override void Backdrop(bool light)
{
	// 动画期不触发基类低频重捕：LiveBlur 循环由 PauseLiveBlur 门控，而低频路径
	// 会隐藏窗口 Sleep(90ms) 抓壁纸——动画中段窗口消失=用户看到的"闪一下"。
	if (sizeAnimating || expandEntrance)
	{
		return;
	}
	base.Backdrop(light);
	if (mode != Mode.Expanded)
	{
		expandedBackdropStale = true;
	}
}

private bool CaptureExpandedBackdrop(Rect wa, double top)
	{
		try
		{
			double ew = MeasureExpandedWidth();
			double eh = MeasureExpandedHeight();
			if (ew < 40.0 || eh < 40.0)
			{
				return false;
			}
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			int dpi = Native.DpiOf(hwnd);
			double exLeft = wa.Left + (wa.Width - ew) / 2.0;
			Native.RECT er = new Native.RECT
			{
				Left = (int)Math.Round(exLeft * dpi / 96.0),
				Top = (int)Math.Round(top * dpi / 96.0),
				Right = (int)Math.Round((exLeft + ew) * dpi / 96.0),
				Bottom = (int)Math.Round((top + eh) * dpi / 96.0)
			};
			bool ok = CaptureBackdropAllowDark(er);
			if (ok)
			{
				// 记录底图键：区域+材质签名+展开尺寸，展开完成时用 ExpandedBackdropSigNow() 校验。
				expandedBackdropSig = BackdropKeyOfRect(er, dpi, LightTheme, MaterialBlur, GlassMaterials.ClampSaturation(CurrentMaterial.Saturation), CurrentMaterial.LiveBlur, GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb(), CurrentMaterial.Kind)
					+ "|" + ew.ToString("0.#") + "x" + eh.ToString("0.#") + "|" + MaterialSig(CurrentMaterial);
			}
			return ok;
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.CaptureExpandedBackdrop", ex);
			return false;
		}
	}

private bool CaptureBackdropAllowDark(Native.RECT? originalRect = null)
{
	try
	{
		if (Width < 40.0 || Height < 40.0 || GlassPercent == 0.0)
		{
			return false;
		}
		IntPtr hwnd = new WindowInteropHelper(this).Handle;
		Native.RECT rect = originalRect ?? default(Native.RECT);
		if (!originalRect.HasValue && (!Native.GetWindowRect(hwnd, out rect) || rect.Right - rect.Left < 56 || rect.Bottom - rect.Top < 56))
		{
			return false;
		}
		int dpi = Native.DpiOf(hwnd);
		int margin = (int)Math.Round(14.0 * dpi / 96.0);
		// 吸附模式窗口顶边贴屏：顶部无内缩（壁纸顶行就是窗口顶行），其余三边保持 14px。
		int marginTop = SnapTop() ? 0 : margin;
		int w = Math.Max(1, rect.Right - rect.Left - 2 * margin);
		int h = Math.Max(1, rect.Bottom - rect.Top - marginTop - margin);
		Native.RECT src = new Native.RECT
		{
			Left = rect.Left + margin,
			Top = rect.Top + marginTop,
			Right = rect.Right - margin,
			Bottom = rect.Bottom - margin
		};
		// 捕获瞬间隐藏本窗，等合成器撤出后截屏：屏幕兜底路径不会把自家玻璃拍进去
		// （自反馈→逐帧增亮/颜色漂移）。展开前预捕时窗口还是收起条，隐藏 90ms
		// 无可见闪烁（展开动画尚未开始）；低频路径（壁纸变更/启动补图）单次闪烁可接受。
		Visibility prevVis = Visibility;
		bool hidden = false;
		if (prevVis != Visibility.Hidden)
		{
			Visibility = Visibility.Hidden;
			hidden = true;
		}
		try
		{
			if (hidden)
			{
				System.Threading.Thread.Sleep(90); // 等合成器把窗口撤出屏幕捕获
			}
			System.Drawing.Bitmap bitmap = GlassCapture.Acquire(src, out bool fromFile, true);
			if (bitmap == null)
			{
				Store.Trace("ISLAND dark-fail src=" + src.Left + "," + src.Top + " " + w + "x" + h + " dyn=" + WallpaperSource.DynamicWallpaperActive() + " vid=" + VideoWallpaper.IsActive);
				return false;
			}
			using (bitmap)
			{
				bool pureBlack = !fromFile;
				for (int i = 0; i < 8 && pureBlack; i++)
				{
					for (int j = 0; j < 8; j++)
					{
						System.Drawing.Color c = bitmap.GetPixel(Math.Max(0, w - 1) * i / 7, Math.Max(0, h - 1) * j / 7);
						if (c.R >= 4 || c.G >= 4 || c.B >= 4)
						{
							pureBlack = false;
							break;
						}
					}
				}
				if (pureBlack)
				{
					return false;
				}
				// 诊断 dump：把烘焙前的捕获源原样落盘（覆盖写），用于排查"白雾/残留布局"
				// 是否来自捕获源本身（窗口隐藏失效 → 拍进自家玻璃）。
				try
				{
					string dbgDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "_diag");
					if (System.IO.Directory.Exists(dbgDir))
					{
						using (System.Drawing.Bitmap dump = new System.Drawing.Bitmap(bitmap))
						{
							dump.Save(System.IO.Path.Combine(dbgDir, "dbg_cap_last.png"), System.Drawing.Imaging.ImageFormat.Png);
						}
						Store.Trace("ISLAND dump-cap w=" + w + " h=" + h + " fromFile=" + fromFile);
					}
				}
				catch
				{
				}
				// 统一烘焙（与基类完全同配方：LiveBlur 走 BakeLive 双半径、静态走 Bake——
				// 饱和 1.4-1.7（灰化前）→ 灰化 → 模糊 → tint 染色一次完成），
				// 展开底图与收起底图共用同一 Bake 函数、同一材质签名，色调一致。
				double sat = GlassMaterials.ClampSaturation(CurrentMaterial.Saturation);
				System.Drawing.Color tint = GlassMaterials.TintColor(CurrentMaterial, LightTheme);
				System.Windows.Media.Imaging.BitmapImage img = CurrentMaterial.LiveBlur
					? GlassMaterials.BakeLive(bitmap, MaterialBlur, MaterialBlur / 4.0, sat, tint)
					: GlassMaterials.Bake(bitmap, MaterialBlur, MaterialBlur / 4.0, sat, tint);
				Store.Trace("ISLAND bake ok cls=IslandWindow src=" + w + "x" + h + " blur=" + MaterialBlur.ToString("0.#") + " sat=" + sat.ToString("0.#") + " tint=" + tint.ToArgb().ToString("X8") + " kind=" + CurrentMaterial.Kind + " live=" + CurrentMaterial.LiveBlur + " img=" + img.PixelWidth + "x" + img.PixelHeight);
				// 同步基类缓存键：展开态下基类 Backdrop 可见分支校验键匹配后只刷样式，
				// 不会因"基类缓存空/过期"而反复触发重捕（设置页实时预览会闪窗）。
				cachedBackdrop = img;
				backdropKey = BackdropKeyOfRect(rect, dpi, LightTheme, MaterialBlur, sat, CurrentMaterial.LiveBlur, tint.ToArgb(), CurrentMaterial.Kind);
				CacheCapture(bitmap);
				AddIslandBackdrop(img);
				return true;
			}
		}
		finally
		{
			if (hidden)
			{
				Visibility = prevVis;
			}
		}
	}
	catch (Exception ex)
	{
		Store.Log(ex);
	}
	return false;
}

// 前台窗口变化/壁纸广播触发的可见态重捕：展开态必须走灵动岛自己的底图管线
// （允许深色底图 + 烘焙模糊，运行时无 BlurEffect），收起态回退基类管线。
public override void RecaptureBackdrop(bool light)
{
	// 展开/收起动画进行中跳过重捕：动画全程保持同一底图，禁止中途硬切贴层
	// （"先旧后新"闪层的根源之一）。收尾重捕由 FinishCollapse 调度。
	if (sizeAnimating || expandEntrance)
	{
		return;
	}
	if (mode != Mode.Expanded)
	{
		base.RecaptureBackdrop(light);
		// 基类管线把展开区底图换成了收起条小图：标记过期，下次展开前重捕展开区域。
		expandedBackdropStale = true;
		return;
	}
	if (Width < 40.0 || Height < 40.0 || GlassPercent == 0.0)
	{
		base.RecaptureBackdrop(light);
		expandedBackdropStale = true;
		return;
	}
	try
	{
		IntPtr hwnd = new WindowInteropHelper(this).Handle;
		if (!Native.GetWindowRect(hwnd, out Native.RECT rect) || rect.Right - rect.Left < 56 || rect.Bottom - rect.Top < 56)
		{
			return;
		}
		if (CaptureBackdropAllowDark(rect))
		{
			expandedBackdropStale = false;
		}
	}
	catch (Exception ex)
	{
		Store.Log(ex);
	}
}
// 与基??AddBackdrop 相同的两层结构（内层模糊??+ 外层透明度），供深色壁纸回退使用??
	// 底图材质签名一致性校验：backdropKey 由基类 BackdropKeyOfRect 生成，
	// 格式 L_T_R_B_dpi_light_blur_sat_live（9 段，'_' 分隔）；尾 4 段为材质段
	// （主题/模糊半径/饱和/实时）。材质变化（切主题/调模糊/换玻璃）后签名不一致的
	// 旧图不许垫底显示——直接拒贴，交给捕获管线按新签名重烘。展开与收起共用同一
	// 捕获管线与材质签名：任何入口（展开预捕/低频重捕/LiveBlur 帧/壁纸广播）的
	// 底图都过同一校验，一图到底。
	private bool BackdropKeyMatchesMaterial()
	{
		if (string.IsNullOrEmpty(backdropKey))
		{
			return true; // 尚无底图键：放行首贴
		}
		string[] parts = backdropKey.Split('_');
		if (parts.Length != 11)
		{
			Store.Trace("ISLAND backdrop key-segments=" + parts.Length + " key=[" + backdropKey + "] (legacy key: 放行等重烘)");
			return true; // 旧格式键不拦截（等管线按新格式重烘）
		}
		try
		{
			bool kLight = bool.Parse(parts[5]);
			double kBlur = double.Parse(parts[6], System.Globalization.CultureInfo.InvariantCulture);
			double kSat = double.Parse(parts[7], System.Globalization.CultureInfo.InvariantCulture);
			bool kLive = bool.Parse(parts[8]);
			int kTint = int.Parse(parts[9], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
			int kKind = int.Parse(parts[10], System.Globalization.CultureInfo.InvariantCulture);
			int wantTint = GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb();
			bool lightOk = kLight == LightTheme;
			bool blurOk = Math.Abs(kBlur - MaterialBlur) < 0.01;
			bool satOk = Math.Abs(kSat - GlassMaterials.ClampSaturation(CurrentMaterial.Saturation)) < 0.5;
			bool liveOk = kLive == CurrentMaterial.LiveBlur;
			bool tintOk = kTint == wantTint;
			bool kindOk = kKind == CurrentMaterial.Kind;
			if (lightOk && blurOk && satOk && liveOk && tintOk && kindOk)
			{
				return true;
			}
			Store.Trace("ISLAND backdrop material-mismatch skip key=[" + backdropKey + "] want light=" + LightTheme + " blur=" + MaterialBlur.ToString("0.#") + " sat=" + GlassMaterials.ClampSaturation(CurrentMaterial.Saturation).ToString("0.#") + " live=" + CurrentMaterial.LiveBlur + " tint=" + wantTint.ToString("X8") + " kind=" + CurrentMaterial.Kind);
			return false;
		}
		catch
		{
			return true; // 解析失败不拦截
		}
	}

private void AddIslandBackdrop(System.Windows.Media.ImageSource image)
{
	if (mode == Mode.Toast)
	{
		return; // 事件卡独占显示：chrome 已隐藏，不贴底图
	}
	// 诊断 dump：把本管线实际贴入的图落盘，排查"贴的图本身含残留布局/白雾"。
	try
	{
		string dbgDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "_diag");
		if (System.IO.Directory.Exists(dbgDir) && image is System.Windows.Media.Imaging.BitmapSource bsd)
		{
			System.Windows.Media.Imaging.PngBitmapEncoder enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
			enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bsd));
			using (System.IO.FileStream fs = System.IO.File.Create(System.IO.Path.Combine(dbgDir, "dbg_brush_last.png")))
			{
				enc.Save(fs);
			}
			Store.Trace("ISLAND dump-brush img=" + bsd.PixelWidth + "x" + bsd.PixelHeight);
		}
	}
	catch
	{
	}
	// 材质一图到底：材质签名不一致的旧图不许垫底显示（拒贴，等待管线重烘）。
	if (!BackdropKeyMatchesMaterial())
	{
		return;
	}
	double w = Math.Max(1, ActualWidth - 28);
	double h = Math.Max(1, ActualHeight - (SnapTop() ? 14 : 28));
	// 尺寸守卫：底图烘焙键内的源矩形必须与当前窗口区域同量级（1:1 对应）。
	// 明显小于窗口的源（如收起条区域图）禁止贴到展开面板——小图 Fill 拉伸就是
	// "展开后收起状态残留在面板后面"的根源。烘焙图本身是 1/8 缩略图，不能拿
	// PixelWidth 与窗口尺寸比（否则正常图全被误杀），判据用烘焙键的矩形段。
	Border probeOuter = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "backdrop" && b.Child is Border);
	bool hasBackdropImage = probeOuter != null && probeOuter.Child is Border probeInner && probeInner.Background is ImageBrush;
	bool rectMatches = true;
	try
	{
		string[] kp = backdropKey.Split('_');
		if (kp.Length == 11)
		{
			int kw = int.Parse(kp[2]) - int.Parse(kp[0]);
			int kh = int.Parse(kp[3]) - int.Parse(kp[1]);
			rectMatches = kh >= Math.Max(1, ActualHeight) * 0.6 && kw >= Math.Max(1, ActualWidth) * 0.6;
		}
	}
	catch
	{
		rectMatches = true;
	}
	if (hasBackdropImage && !rectMatches)
	{
		Store.Trace("ISLAND backdrop size-mismatch skip key=[" + backdropKey + "] target=" + ActualWidth.ToString("0.#") + "x" + ActualHeight.ToString("0.#"));
		// 展开态旧小图（收起条底图）锚定在面板顶部=顶部白块/胶囊轮廓：
		// 拒贴的同时把旧层压到不可见，等新尺寸底图烘好后由 existing 分支恢复。
		if (mode == Mode.Expanded && probeOuter != null)
		{
			probeOuter.Opacity = 0.0;
			Store.Trace("ISLAND backdrop hide-stale-expanded");
		}
		return;
	}
	CornerRadii(out double tl, out double tr, out double br, out double bl);
	Geometry clip = IslandChrome.RoundedRect(w, h, tl, tr, br, bl);
	// 实时模糊（Apple 玻璃）时底图不透明：与基类 AddBackdrop 的 LiveBlur 分支
	// 保持一致（1.0），否则两条管线互相覆盖时透明度在 0.66/0.8?1.0 间跳变，
	// 灵动岛材质时深时浅、与全局玻璃不一致。
	double targetOpacity = (CurrentMaterial.LiveBlur ? 1.0 : (LightTheme ? 0.8 : 0.66));
	// 烘焙图是 1/8 缩略糊图，Fill 拉伸回窗口正是玻璃效果的设计（Dock 同款）；
	// 旧图与窗口不同尺寸时由尺寸守卫拦截（见上），绝不会出现"小图拉满大面板"。
	System.Windows.Media.ImageBrush MakeBrush(System.Windows.Media.ImageSource src)
	{
		return new System.Windows.Media.ImageBrush(src)
		{
			Stretch = Stretch.Fill,
			AlignmentX = AlignmentX.Center,
			AlignmentY = AlignmentY.Top
		};
	}
	// 交叉淡化替换：新底图以 overlay 淡入，完成后替换主层并移除 overlay——
	// 硬切贴层是"先旧后新"闪层的根源。LiveBlur 高频帧同尺寸时走直换不走本路径。
	void CrossFadeReplace(Border outer, Border innerB, System.Windows.Media.ImageBrush newBg, double ms)
	{
		Border ov = new Border
		{
			CornerRadius = new CornerRadius(tl, tr, br, bl),
			Background = newBg,
			Opacity = 0.0,
			IsHitTestVisible = false,
			Tag = "backdrop-fade"
		};
		foreach (Border stale in BackdropPanel.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop-fade").ToList())
		{
			BackdropPanel.Children.Remove(stale);
		}
		int outerIdx = BackdropPanel.Children.IndexOf(outer);
		BackdropPanel.Children.Insert(outerIdx < 0 ? 0 : outerIdx + 1, ov);
		BindLayerToSurface(ov);
		System.Windows.Media.Animation.DoubleAnimation fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(ms))
		{
			EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
		};
		fadeIn.Completed += delegate
		{
			try
			{
				if (!BackdropPanel.Children.Contains(outer))
				{
					return;
				}
				innerB.Background = newBg;
				BackdropPanel.Children.Remove(ov);
			}
			catch
			{
			}
		};
		ov.BeginAnimation(OpacityProperty, fadeIn);
		innerB.CornerRadius = new CornerRadius(tl, tr, br, bl);
		innerB.IsHitTestVisible = false;
		innerB.Opacity = targetOpacity;
		// LiveBlur（Apple 玻璃）底图必须不透明：烘焙图本身已是完整玻璃外观（模糊+透光），
		// 与基类 SetGlassOpacity 的 LiveBlur 分支一致（1.0）。用 GlassPercent/100 会把
		// 底图压到 10% 以下——展开面板"壁纸清晰透出、只剩透明壳"的根因。
		outer.Opacity = (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0);
		foreach (Border duplicate in BackdropPanel.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop" && b != outer).ToList())
		{
			BackdropPanel.Children.Remove(duplicate);
		}
	}
	Border existingOuter = BackdropPanel.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "backdrop" && b.Child is Border);
	if (existingOuter != null && existingOuter.Child is Border existingInner)
	{
		System.Windows.Media.ImageBrush nb = MakeBrush(image);
		if (CurrentMaterial.LiveBlur)
		{
			// 同尺寸高频帧直接换图：交叉淡化会把 10fps 帧叠成拖影。
			bool sameSize = existingInner.Background is System.Windows.Media.ImageBrush oldB && oldB.ImageSource is System.Windows.Media.Imaging.BitmapSource oldBs
				&& image is System.Windows.Media.Imaging.BitmapSource newBs
				&& Math.Abs(oldBs.PixelWidth - newBs.PixelWidth) < 3 && Math.Abs(oldBs.PixelHeight - newBs.PixelHeight) < 3;
			if (sameSize)
			{
				existingInner.Background = nb;
				existingInner.Opacity = targetOpacity;
				existingInner.CornerRadius = new CornerRadius(tl, tr, br, bl);
				existingOuter.Opacity = (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0);
				// 与基类 AddBackdrop 的 LiveBlur 分支对齐：绑定 Surface 矩形与 RenderTransform，
				// 展开/收起动画期间底图与玻璃层同缩放同平移（不绑会停原位露底）。
				BindLayerToSurface(existingInner);
				BindLayerToSurface(existingOuter);
				foreach (Border duplicate in BackdropPanel.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop" && b != existingOuter).ToList())
				{
					BackdropPanel.Children.Remove(duplicate);
				}
				return;
			}
			// 尺寸变化帧（展开/收起过渡、宽度自适应）：交叉淡化 150ms——快于 100ms
			// 帧间隔，新帧到来即接管，不叠拖影，且旧图不再被拉伸到新尺寸。
			CrossFadeReplace(existingOuter, existingInner, nb, 150.0);
			return;
		}
		CrossFadeReplace(existingOuter, existingInner, nb, 300.0);
		return;
	}
	foreach (Border b in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop").ToList())
	{
		Root.Children.Remove(b);
	}
	Border inner = new Border
	{
		Tag = "backdrop",
		CornerRadius = new CornerRadius(tl, tr, br, bl),
		IsHitTestVisible = false,
		Background = MakeBrush(image),
		Opacity = 0.0,
		Effect = null
	};
	Border outerNew = new Border
	{
		Tag = "backdrop",
		IsHitTestVisible = false,
		Opacity = (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0),
		Child = inner
	};
	BackdropPanel.Children.Insert(0, outerNew);
	// 首贴淡入（纯填充→底图的硬切同样会闪层）。
	inner.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(300.0))
	{
		EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
	});
	Store.Trace("ISLAND backdrop captured (dark wallpaper) w=" + w + "x" + h + " blur=" + MaterialBlur + (MaterialBlur < 6.0 ? "(full)" : "(baked)"));
}
// 动画期间把内容固定到最终尺寸：窗口逐帧变化时，内容不再逐帧 measure/arrange。
	// 逐帧重排是 AllowsTransparency 窗口“抽帧卡顿”的最大来源；固定后每帧只有裁剪+合成。
	private void PinContent(FrameworkElement el, double w, double h)
	{
		el.Width = Math.Max(1.0, w);
		el.Height = Math.Max(1.0, h);
		el.HorizontalAlignment = HorizontalAlignment.Left;
		el.VerticalAlignment = VerticalAlignment.Top;
	}

	private void UnpinContent(FrameworkElement el)
	{
		el.Width = double.NaN;
		el.Height = double.NaN;
		el.HorizontalAlignment = HorizontalAlignment.Stretch;
		el.VerticalAlignment = VerticalAlignment.Stretch;
	}


	// The collapse transition mounts ScaleTransform/opacity/bitmap-cache on the pinned content
	// root. Any new transition strips these first so a mid-flight reversal never leaves a stale
	// scale (content frozen half-shrunk) or stale cache/clip behind.
	private void ClearPinnedVisuals(FrameworkElement el)
	{
		if (el == null)
		{
			return;
		}
		el.BeginAnimation(OpacityProperty, null);
		el.Opacity = 1.0;
		if (el.RenderTransform is ScaleTransform pst)
		{
			pst.BeginAnimation(ScaleTransform.ScaleXProperty, null);
			pst.BeginAnimation(ScaleTransform.ScaleYProperty, null);
		}
		el.RenderTransform = null;
		el.RenderTransformOrigin = new Point(0.5, 0.5);
		if (el.Clip is RectangleGeometry crg)
		{
			crg.BeginAnimation(RectangleGeometry.RectProperty, null);
		}
		el.Clip = null;
		el.CacheMode = null;
	}
	// —— 收回动画结束后的 Win32 窗口层复查与自愈 ——
	// 三层动画只动 WPF 视觉树；若窗口在 Win32 层被隐藏 / DWM Cloak / Z 序压住，
	// WPF 状态看起来全对但整窗不可见。done2 完成后延迟 800ms 复查并自愈。
	private void SchedulePostCheck()
	{
		DispatcherTimer postTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800.0) };
		postTimer.Tick += (object s, EventArgs e) =>
		{
			((DispatcherTimer)s).Stop();
			PostCheckWin32();
		};
		postTimer.Start();
	}
	private void PostCheckWin32()
	{
		try
		{
			// 全屏抑制/关闭中不复查也不自愈——不许把隐藏中的岛拉出来。
			if (mode == Mode.Hidden || _isClosed)
			{
				return;
			}
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			bool wpfVis = IsVisible;
			Visibility wpfVisState = Visibility;
			bool winVis = IsWindowVisible(hwnd);
			int cloaked = 0;
			DwmGetWindowAttribute(hwnd, 14, out cloaked, sizeof(int));
			Native.RECT rect;
			Native.GetWindowRect(hwnd, out rect);
			IntPtr prev = Native.GetWindow(hwnd, 3u);
			string prevInfo = "none";
			if (prev != IntPtr.Zero)
			{
				System.Text.StringBuilder cls = new System.Text.StringBuilder(256);
				System.Text.StringBuilder title = new System.Text.StringBuilder(256);
				GetClassName(prev, cls, 256);
				GetWindowText(prev, title, 256);
				Native.RECT prevRect;
				Native.GetWindowRect(prev, out prevRect);
				prevInfo = cls + " | " + title + " | " + prevRect.Left + "," + prevRect.Top + "," + (prevRect.Right - prevRect.Left) + "x" + (prevRect.Bottom - prevRect.Top);
			}
			bool topmostBit = (GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
			bool needHeal = mode == Mode.Collapsed && (!winVis || cloaked != 0);
			if (needHeal)
			{
				Store.Trace("ISLAND 3L postcheck BEFORE winVis=" + winVis + " cloaked=" + cloaked + " topmostBit=" + topmostBit);
				if (PresentationSource.FromVisual(this) == null)
				{
					Show();
				}
				else
				{
					Visibility = Visibility.Visible;
				}
				SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
				ApplyTopmost();
				winVis = IsWindowVisible(hwnd);
				cloaked = 0;
				DwmGetWindowAttribute(hwnd, 14, out cloaked, sizeof(int));
				Store.Trace("ISLAND 3L postcheck AFTER winVis=" + winVis + " cloaked=" + cloaked);
			}
			// 渲染内容像素自检：区分“窗口在但内容空白/全透明”与“窗口被遮挡”。
			string pixelInfo = "skip";
			try
			{
				int wpx = Math.Max(1, (int)Math.Ceiling(ActualWidth));
				int hpx = Math.Max(1, (int)Math.Ceiling(ActualHeight));
				System.Windows.Media.Imaging.RenderTargetBitmap rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(wpx, hpx, 96.0, 96.0, System.Windows.Media.PixelFormats.Pbgra32);
				rtb.Render(Root);
				int[] px = new int[wpx * hpx];
				rtb.CopyPixels(px, wpx * 4, 0);
				int opaque = 0;
				for (int i = 0; i < px.Length; i++)
				{
					if ((px[i] & 0xFF000000) != 0)
					{
						opaque++;
					}
				}
				pixelInfo = opaque + "/" + px.Length;
			}
			catch (Exception ex)
			{
				pixelInfo = "err:" + ex.Message;
			}
			System.Windows.Media.Geometry cgClip = ContentGrid.Clip;
			string clipInfo = cgClip == null ? "null" : cgClip.GetType().Name + " " + cgClip.Bounds.Width.ToString("F0") + "x" + cgClip.Bounds.Height.ToString("F0");
			// 表面自证：WindowFromPoint 对本进程的玻璃 WPF 层窗口不可靠（Dock 可见也
			// 会返回 DefView），改用 PrintWindow 自证——抓窗口实际合成输出是否空白
			int pwOpaque = -1;
			try
			{
				System.Drawing.Bitmap pw = new System.Drawing.Bitmap(Math.Max(1, (int)rect.Right - (int)rect.Left), Math.Max(1, (int)rect.Bottom - (int)rect.Top));
				using (System.Drawing.Graphics pg = System.Drawing.Graphics.FromImage(pw))
				{
					IntPtr hdc = pg.GetHdc();
					PrintWindow(hwnd, hdc, 2u);
					pg.ReleaseHdc(hdc);
				}
				int op = 0;
				for (int y = 0; y < pw.Height; y += 4)
				{
					for (int x = 0; x < pw.Width; x += 4)
					{
						if (pw.GetPixel(x, y).A > 8)
						{
							op++;
						}
					}
				}
				pwOpaque = op;
				pw.Dispose();
			}
			catch (Exception ex)
			{
				pwOpaque = -2;
			}
			bool surfaceDead = mode == Mode.Collapsed && pwOpaque == 0;
			// 无条件防御：窗口级透明度残留 0（firstShow 淡入 HoldEnd 基值 0 被摘除动画触发）
			// 会让整窗 alpha=0 而 WPF/Win32 状态一切正常——直接归位。
			if (Opacity < 0.05)
			{
				Store.Trace("ISLAND 3L postcheck winOp=0 -> restore");
				BeginAnimation(OpacityProperty, null);
				Opacity = 1.0;
			}
			if (surfaceDead)
			{
				Store.Trace("ISLAND 3L postcheck SURFACE vacant pwOpaque=0 winOp=" + Opacity.ToString("F3") + " self=0x" + hwnd.ToString("X") + " -> rebuild");
				// 先修最可能的根因：Window.Opacity 被动画摘除残留 0（firstShow 淡入被中途摘掉，
				// WPF 会回到基值 0）。摘动画 + 回 1，整窗 alpha 即刻恢复。
				BeginAnimation(OpacityProperty, null);
				Opacity = 1.0;
				Surface.BeginAnimation(OpacityProperty, null);
				Surface.Opacity = 1.0;
				collapsedRoot.BeginAnimation(OpacityProperty, null);
				collapsedRoot.Opacity = 1.0;
				// 再底层重建：RootVisual 摘挂强制断连 + 窗口尺寸微动，强制 HwndTarget 重建 DWM 重定向表面。
				HwndSource src = (HwndSource)PresentationSource.FromVisual(this);
				if (src != null)
				{
					src.RootVisual = null;
				}
				Width += 1.0;
				UpdateLayout();
				Width -= 1.0;
				UpdateLayout();
				if (src != null)
				{
					src.RootVisual = Root;
				}
				InvalidateVisual();
				// 复检：再次 PrintWindow 验证
				pwOpaque = -3;
				try
				{
					System.Drawing.Bitmap pw2 = new System.Drawing.Bitmap(Math.Max(1, (int)rect.Right - (int)rect.Left), Math.Max(1, (int)rect.Bottom - (int)rect.Top));
					using (System.Drawing.Graphics pg2 = System.Drawing.Graphics.FromImage(pw2))
					{
						IntPtr hdc2 = pg2.GetHdc();
						PrintWindow(hwnd, hdc2, 2u);
						pg2.ReleaseHdc(hdc2);
					}
					int op2 = 0;
					for (int y = 0; y < pw2.Height; y += 4)
					{
						for (int x = 0; x < pw2.Width; x += 4)
						{
							if (pw2.GetPixel(x, y).A > 8)
							{
								op2++;
							}
						}
					}
					pwOpaque = op2;
					pw2.Dispose();
				}
				catch
				{
					pwOpaque = -4;
				}
				Store.Trace("ISLAND 3L postcheck SURFACE recheck pwOpaque=" + pwOpaque);
			}
			Store.Trace("ISLAND 3L postcheck wpfVis=" + wpfVis + "/" + wpfVisState + " winVis=" + winVis + " cloaked=" + cloaked
				+ " winOp=" + Opacity.ToString("F3") + " surfOp=" + Surface.Opacity.ToString("F3") + " collOp=" + collapsedRoot.Opacity.ToString("F3")
				+ " rect=" + rect.Left + "," + rect.Top + "," + (rect.Right - rect.Left) + "x" + (rect.Bottom - rect.Top)
				+ " prev=" + prevInfo + " topmostBit=" + topmostBit + " topmostProp=" + Topmost + " healed=" + needHeal
				+ " clip=" + clipInfo + " px=" + pixelInfo + " pwOpaque=" + pwOpaque);
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.PostCheckWin32", ex);
		}
	}
	private void RefreshClip(bool trace = true)
	{
		try
		{
			double w = Math.Max(1, ActualWidth - 28);
			double h = Math.Max(1, ActualHeight - (SnapTop() ? 14 : 28));
			CornerRadii(out double tl, out double tr, out double br, out double bl);
			// v4：形状裁切唯一挂在 ShapeHost（玻璃+材质+底图+阴影+内容一次裁齐）。
			// 阴影预渲染层向外扩 8px，Clip 几何同样外扩 8px 并平移，阴影不被裁没。
			// RoundedRect 返回 Frozen 几何——Clone 出可变副本再挂 Transform。
			Geometry clip = IslandChrome.RoundedRect(w + 16.0, h + 16.0, tl + 8.0, tr + 8.0, br + 8.0, bl + 8.0).Clone();
			clip.Transform = new TranslateTransform(-8.0, -8.0);
			// v4：形状裁切唯一挂在 ShapeHost（玻璃+材质+底图+阴影+内容一次裁齐）。
			// 动画期由 UpdateSpringVisuals 每帧接管 ShapeHost.Clip，这里不碰。
			if (!springActive)
			{
				ShapeHost.Clip = clip;
			}
			Surface.CornerRadius = new CornerRadius(tl, tr, br, bl);
			// 吸附模式（TopGap=0）：Surface 顶边贴屏幕顶。实时模糊（LiveBlur）会在 Surface
			// 边缘向外渗色 8–12px，顶角处形成“假圆角”——顶边与左右边齐平裁切，只放行
			// 底部（阴影/模糊向下扩散），贴顶时四个顶角就是硬直角。
			Surface.Clip = (SnapTop() ? new RectangleGeometry(new Rect(0.0, 0.0, w, h + 48.0)) : null);
			if (shelfGlowLayer != null)
			{
				shelfGlowLayer.CornerRadius = new CornerRadius(tl, tr, br, bl);
			}
			foreach (Border b in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop"))
			{
				// 岛底图由 AddIslandBackdrop 自建：兜底绑定 Surface 矩形。
				// 裁切由 ShapeHost 统一完成，层自身不再挂 Clip（重复裁切几何对象共享
				// 会让同一 Geometry 出现在多层的 Clip 上，动画帧替换 ShapeHost.Clip 时
				// 旧几何仍被别处引用，触发额外重栅格化）。
				BindLayerToSurface(b);
				if (b.Child is Border inner)
				{
					inner.CornerRadius = new CornerRadius(tl, tr, br, bl);
				}
			}
			// material layer must share the same corner geometry: its white gloss/specular
			// layers are the "white mist + rounded top corners" seen when TopGap=0.
			Border matLayer = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "material");
			if (matLayer != null)
			{
				matLayer.CornerRadius = new CornerRadius(tl, tr, br, bl);
				if (matLayer.Child is Grid matGrid)
				{
					foreach (Border mb in matGrid.Children.OfType<Border>())
					{
						mb.CornerRadius = new CornerRadius(tl, tr, br, bl);
					}
				}
			}
			// 动画帧内不打 LAYERS 日志（每帧一行会刷爆 session.log），只在落位/
			// 收尾等关键点留痕。
			if (trace)
			{
				TraceLayerRects("clip");
			}
		}
		catch
		{
		}
	}

	private Border FindMaterialLayer()
	{
		foreach (object child in BackdropPanel.Children)
		{
			if (child is Border b && ReferenceEquals(b.Tag, "material"))
			{
				return b;
			}
		}
		return null;
	}

	private double ModeCorner()
	{
		// Dynamic Island 无感形变：圆角恒定 = 收起高度/2（胶囊半径），展开/收回动画
		// 与展开态都用该值——靠窗口高度钳制自然形成"胶囊?圆角矩形"的形变
		// （高度小=胶囊，高度大=圆角矩形），不单独动画圆角。
		return O.Shape == 0 ? Math.Min(O.CollapsedHeight / 2.0, 48.0) : O.CornerRadius;
	}

	// 顶部间距??0 时吸附到屏幕顶边：窗口顶缘与屏幕边缘齐平（顶部圆??0），
// 两侧保留大圆角向下弧出，呈现“波浪滑下、连接底部”的悬挂状态??
private bool SnapTop()
	{
		return O.TopGap <= 0.5;
	}

	private void CornerRadii(out double tl, out double tr, out double br, out double bl)
	{
		// 圆角半径完全由用户开关（Shape/CornerRadius 设置）决定，动画不参与：
		// 动画期四层半径恒定取该值（不随帧变化）；顶部间距=0 吸附时顶角恒 0。
		double r = ModeCorner();
		if (SnapTop())
		{
			tl = 0.0;
			tr = 0.0;
			br = r;
			bl = r;
		}
		else
		{
			tl = tr = br = bl = r;
		}
	}

	public void CheckFullscreen()
	{
// 全屏判定要排除“最大化”窗口：任务栏隐??自动隐藏时，最大化窗口的矩形等于整??

// 显示器边界，会被 FullscreenState 误判为全屏，导致灵动岛一直隐藏（用户最常见现象）??

// 真正的全屏（F11、无边框全屏游戏）通常没有 WS_MAXIMIZE 样式??

bool full = FullscreenState.Active() && !ForegroundIsMaximized();
		// 游戏模式：手动开启或自动模式检测到全屏游戏时，岛同样避让（用户反馈：
		// 进入游戏模式后灵动岛还留在上面）。游戏模式下无视“全屏应用时显示”开关。
		bool game = C.Prefs.GameMode || (C.Prefs.AutoGameMode && FullscreenState.Active());
		if (full || game)
		{
// 用户主动展开的面板不因全屏策略强制隐藏（规格：展开面板打开时不被事件强行关闭）??


// 只有被动状态（收起??事件卡）在“全屏时隐藏”开启时避让??


if ((game || !O.ShowOnFullscreen) && mode != Mode.Hidden && (game || mode != Mode.Expanded) && mode != Mode.Toast)
			{
				HideForFullscreen();
			}
		}
		else if (mode == Mode.Hidden && modeBeforeHide != Mode.Hidden && O.Enabled)
		{
			RestoreFromFullscreen();
		}
	}

	private static bool ForegroundIsMaximized()
	{
		try
		{
			IntPtr h = GetForegroundWindow();
			if (h == IntPtr.Zero)
			{
				return false;
			}
			return (GetWindowLongW(h, GWL_STYLE) & WS_MAXIMIZE) != 0;
		}
		catch
		{
			return false;
		}
	}

	// —??外观应用（Hub / 设置页调用） —??
	// 置顶策略：显示桌面守护临时置顶优先；否则跟随"保持在窗口最上方"设置（默认关闭）。
	private void ApplyTopmost()
	{
		bool on = desktopRaised || (O != null && O.AlwaysOnTop);
		// 读 Win32 实际置顶位做同步：曾有代码绕过 WPF 直接 SetWindowPos(HWND_TOPMOST)
		// 改位（SetNoActivate 旧实现），WPF 属性不知道、永远不同步。这里以属性与
		// 实际位双重对比，任何不一致都强制拉回。
		bool actual = false;
		try
		{
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			actual = (GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.ApplyTopmost", ex);
		}
		if (Topmost != on || actual != on)
		{
			Store.Trace("ISLAND topmost on=" + on + " raised=" + desktopRaised + " setting=" + (O != null && O.AlwaysOnTop));
			Topmost = on;
		}
	}

	public void ApplyStyle(IslandOptions o)
	{
		if (o == null)
		{
			o = new IslandOptions();
		}
		bool light = IslandChrome.EffectiveLight(o, C.Prefs.Light);
		LightTheme = light;
		ApplyTopmost();
		AccentIndex = o.Accent;
		BlurRadius = o.BlurRadius;
		EdgeStrength = 1.0;
// 顶部吸附模式：Root 顶边距为 0，窗口顶缘与屏幕边缘齐平??

// 其余模式保持基类 14px 边距（背景快??裁切都按它对齐）??

Root.Margin = SnapTop() ? new Thickness(14, 0, 14, 14) : new Thickness(14);
// 灵动岛只用单层扁平底色：强制 Kind=0（纯色，无渐变）并去??

// 基类玻璃方案的高光渐??Gloss)与颗粒噪??Grain)覆盖层—??

// 那层噪点就是“磨砂质感”，高光+噪点叠在半透明底色上形成“两层背景”??

MaterialOptions m = FollowMaterial(o);
		// 全局材质统一（且岛跟随系统主题）时不再强制扁平填充：跟随 Dock/大面板/组件同一材质；
		// 未统一时保持历史行为——单层扁平底色（Kind=0 纯色，去高光与噪点）。
		bool unified = o.FollowSystemTheme && C.Prefs.GlobalStyle != null && C.Prefs.GlobalStyle.Unify;
		if (!unified)
		{
			m.Kind = 0;
			m.Gloss = 0.0;
			m.Grain = 0.0;
		}
		SetMaterial(m);
		string matSigNow = MaterialSig(m);
		if (matSigNow != lastMaterialSig)
		{
			// 材质签名变化（种类/模糊/饱和度/不透明度/主题）→ 展开底图立即过期，
			// 不依赖异步刷新回调：收起态切材质后马上展开也能拿到新材质的底图。
			lastMaterialSig = matSigNow;
			expandedBackdropStale = true;
		}
		SetGlassOpacity(o.OpacityPercent);
		IslandChrome.Apply(Surface, o, light, unified);
		// v4：Surface 自身不挂阴影（DropShadowEffect 每帧光栅化子树是动画卡顿来源），
		// 阴影由 ShapeHost 内 shadowBorder 预渲染承载，ApplyStyle 同步强度与圆角。
		Surface.Effect = null;
		if (shadowBorder != null)
		{
			shadowBorder.Effect = (SnapTop() ? null : IslandChrome.Shadow(o));
			shadowBorder.CornerRadius = new CornerRadius(ModeCorner());
		}
// 吸附模式：完全无边框线（顶边贴屏、两侧和底边都由玻璃填充和阴影界定形状）??

// 悬浮模式四边 1px??

Surface.BorderThickness = new Thickness(0); // 吸附与非吸附都不显示边框
		// 文字/图标颜色按实际背景亮度自适应（底??× 不透明??+ 壁纸亮度混合）；
// 对比度变化时对整棵可视树重着色，保证收起态与展开态用色一致??

bool textBefore = textLight;
		UpdateTextContrast();
// 全岛文字颜色统一：窗口级 Foreground 让所有未显式指定画刷的元素继承同一主题文字??

// （此前页签等元素继承的是默认黑色，深色模式下仍是黑字）??

Foreground = TextBrush;
		if (textLight != textBefore)
		{
			RecolorTree(ContentGrid);
		}
		// 构建期静态元素的主题重着色（LightTheme 变化后必须更新）
		RestyleStatic();
// 内边距：展开面板固定 24；收起态两侧固??8（标题填满中间，两侧自然紧凑）??

collapsedStack.Margin = new Thickness(8, 4, 8, 4);
		tabBar.Margin = new Thickness(24, 0, 6, 0);
		if (headerDivider != null)
		{
			headerDivider.BorderBrush = LineBrush();
		}
		pageHost.Margin = new Thickness(24, 8, 24, 4);
		pageHeading.Margin = new Thickness(56, 10, 24, 6);
		backBtn.Margin = new Thickness(16, 6, 0, 0);
// 事件卡样式完全跟随皮肤（圆角/字号/图标/间距/颜色），??RestyleStatic→RestyleToast 统一处理??

RestyleToast();
// 收起态按新样式重??

RebuildCollapsed();
		// 展开面板页面刷新按需执行：展开态即时刷新；收起态只置脏标记，
		// Expand 时再统一刷新（收起态反复改设置不触发整页重建，杜绝弹跳闪烁）。
		if (mode == Mode.Expanded)
		{
			RebuildTabs();
			RefreshMusicPage();
			RefreshNotificationsPage();
			RefreshClipboardPage();
			RefreshControlQuick();
			if (currentPage == 10)
			{
				LoadNetworks(false);
			}
			if (currentPage == 11)
			{
				LoadBtDevices(false);
			}
		}
		else
		{
			pagesDirty = true;
		}
		// 三态根节点互斥：收敛到唯一裁决 EnforceModeVisibility（样式热更新时防止两个根同时可见）。
		EnforceModeVisibility();
		RefreshClip();
		// 位置重算（显示器/间距可能已变）；展开态宽高按内容自适应。
		// 收起态样式应用只做内容重建+位置校正，不做尺寸过渡动画：宽度交给
		// AdaptiveCollapsedWidth 平滑处理，避免同态接力动画把收起内容淡出重现。
		if (mode == Mode.Expanded)
		{
			PositionAnimated(MeasureExpandedWidth(), MeasureExpandedHeight(), null, false);
		}
		else if (mode == Mode.Collapsed)
		{
			Rect waC = MonitorWorkArea();
			double nlC = waC.Left + (waC.Width - ActualWidth) / 2.0 + O.HorizontalOffset;
			double ntC = SnapTop() ? waC.Top : waC.Top + Math.Max(0, O.TopGap);
			if (Math.Abs(ActualHeight - O.CollapsedHeight) < 0.5)
			{
				// 尺寸未变：只校正位置，不发动任何动画（避免掐掉宽度自适应）
				Left = nlC;
				Top = ntC;
			}
			else
			{
				PositionAnimated(ActualWidth, O.CollapsedHeight, null, false);
			}
		}
		// 全屏策略即时生效
		CheckFullscreen();
	}

	// 材质签名：参与展开底图键比对的所有材质/主题参数（不含 Surface 圆角等纯视觉项）。
	private string MaterialSig(MaterialOptions m)
	{
		return m.Kind + "|" + m.Tint + "|" + m.Gloss.ToString("0.##") + "|" + m.Grain.ToString("0.##") + "|"
			+ GlassMaterials.ClampSaturation(m.Saturation).ToString("0.##") + "|" + m.BlurOverride.ToString("0.##") + "|" + m.LiveBlur
			+ "|" + LightTheme + "|" + (O == null ? "0" : O.OpacityPercent.ToString("0.##"));
	}

	// 当前展开尺寸+材质+区域下的期望底图键：展开完成/展开前用它校验已有底图是否仍然匹配。
	private string ExpandedBackdropSigNow()
	{
		try
		{
			double ew = MeasureExpandedWidth();
			double eh = MeasureExpandedHeight();
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			int dpi = Native.DpiOf(hwnd);
			Rect wa = MonitorWorkArea();
			double top = SnapTop() ? wa.Top : wa.Top + Math.Max(0, O.TopGap);
			double exLeft = wa.Left + (wa.Width - ew) / 2.0;
			Native.RECT er = new Native.RECT
			{
				Left = (int)Math.Round(exLeft * dpi / 96.0),
				Top = (int)Math.Round(top * dpi / 96.0),
				Right = (int)Math.Round((exLeft + ew) * dpi / 96.0),
				Bottom = (int)Math.Round((top + eh) * dpi / 96.0)
			};
			return BackdropKeyOfRect(er, dpi, LightTheme, MaterialBlur, GlassMaterials.ClampSaturation(CurrentMaterial.Saturation), CurrentMaterial.LiveBlur, GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb(), CurrentMaterial.Kind)
				+ "|" + ew.ToString("0.#") + "x" + eh.ToString("0.#") + "|" + MaterialSig(CurrentMaterial);
		}
		catch
		{
			return "";
		}
	}

	// 形态过渡（展开/收起/尺寸自适应/Toast）动画期间暂停实时模糊重捕：
	// 动画中间帧的窗口区域不是最终形态，烘进去再 Fill 拉伸就是"残留/脏层"。
	// 播放态收起宽度连续变化时保持 100ms 重烘跟随（宽度自适应要求），
	// 事件卡独占期窗口内容全换、chrome 隐藏，同样暂停。
	protected override bool PauseLiveBlur => mode == Mode.Toast || expandEntrance || springActive || (sizeAnimating && !(M != null && M.Playing && mode == Mode.Collapsed));

	// v4 形状容器：Surface/材质/底图/阴影/内容全部收纳进 ShapeHost，动画期每帧只改
	// ShapeHost.Clip 一个圆角矩形几何（玻璃 1:1 不缩放、模糊位图全程锐利）。
	protected override bool UseShapeHost => true;

	protected override System.Windows.Controls.Panel BackdropPanel => ShapeHost;

	// “跟随主题”时材质也跟随全局玻璃材质（面板与主题页所选，含 Apple 玻璃的
	// 模糊半径/饱和度/实时循环）；固定浅色/深色时用灵动岛自己的材质。
	private MaterialOptions FollowMaterial(IslandOptions o)
	{
		MaterialOptions m = (o.FollowSystemTheme && C.Prefs.Dock != null && C.Prefs.Dock.Material != null)
			? C.Prefs.Dock.Material.Copy()
			: (o.Material ?? new MaterialOptions()).Copy();
		return m;
	}

	// 全局材质变化时的轻量刷新：只重套材质/透明度/背景烘焙，不重建收起态与页面。
	protected override void PresentBaked(System.Windows.Media.Imaging.BitmapImage baked)
	{
		AddIslandBackdrop(baked);
	}

	public void RefreshMaterialOnly()
	{
		try
		{
			MaterialOptions m = FollowMaterial(O);
			bool unified = O.FollowSystemTheme && C.Prefs.GlobalStyle != null && C.Prefs.GlobalStyle.Unify;
			if (!unified)
			{
				m.Kind = 0;
				m.Gloss = 0.0;
				m.Grain = 0.0;
			}
			SetMaterial(m);
			string matSigNow = MaterialSig(m);
			if (matSigNow != lastMaterialSig)
			{
				lastMaterialSig = matSigNow;
				expandedBackdropStale = true;
			}
			SetGlassOpacity(O.OpacityPercent);
			// 透明度变化会改变“实际背景亮度”判定（全透明时背景=壁纸），同步重估文字颜色。
			bool before = textLight;
			UpdateTextContrast();
			if (before != textLight)
			{
				Foreground = TextBrush;
				RecolorTree(ContentGrid);
				RestyleStatic();
				if (mode == Mode.Collapsed)
				{
					RebuildCollapsed();
				}
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	private void RestyleStatic()
	{
		try
		{
			double coverRadius = Math.Min(O.CornerRadius, 48.0);
			if (bigCover != null)
			{
				bigCover.CornerRadius = new CornerRadius(coverRadius);
				bigCover.Clip = new RectangleGeometry(new Rect(0, 0, 96, 96), coverRadius, coverRadius);
			}
			pageHeading.Foreground = TextBrush;
			if (closeBtn.Child is Grid g1)
			{
				g1.Children.Clear();
				g1.Children.Add(IslandIcons.Close(IconBrush(), 12));
			}
			if (backBtn.Child is Grid g2)
			{
				g2.Children.Clear();
				g2.Children.Add(IslandIcons.Chevron(IconBrush(), 12));
			}
			if (prevBtn != null && prevBtn.Child is Grid g3)
			{
				g3.Children.Clear();
				g3.Children.Add(IslandIcons.Previous(IconBrush(), 18));
			}
			if (nextBtn != null && nextBtn.Child is Grid g4)
			{
				g4.Children.Clear();
				g4.Children.Add(IslandIcons.Next(IconBrush(), 18));
			}
			if (playBtn != null && playBtn.Child is Grid g5)
			{
				g5.Children.Clear();
				g5.Children.Add(M != null && M.Playing ? IslandIcons.Pause(PlayIconBrush(), 20) : IslandIcons.Play(PlayIconBrush(), 20));
			}
			if (prevBtn != null)
			{
				prevBtn.Background = ChipBrush();
			}
			if (nextBtn != null)
			{
				nextBtn.Background = ChipBrush();
			}
			if (playBtn != null)
			{
				playBtn.Background = PlayButtonBrush();
			}
			if (progressSlider != null)
			{
				progressSlider.Style = BuildProgressSliderStyle();
			}
			if (volumeSlider != null)
			{
				volumeSlider.Style = BuildProgressSliderStyle();
			}
			if (brightnessSlider != null)
			{
				brightnessSlider.Style = BuildProgressSliderStyle();
			}
			if (outputCombo != null)
			{
				outputCombo.Style = BuildComboStyle();
				outputCombo.ItemContainerStyle = BuildComboItemStyle();
			}
			if (pcBatCard != null)
			{
				pcBatCard.Background = CardBrush();
			}
			if (mouseBatCard != null)
			{
				mouseBatCard.Background = CardBrush();
			}
			if (kbBatCard != null)
			{
				kbBatCard.Background = CardBrush();
			}
			if (pcBatText != null)
			{
				pcBatText.Foreground = TextBrush;
			}
			if (mouseBatText != null)
			{
				mouseBatText.Foreground = TextBrush;
			}
			if (kbBatText != null)
			{
				kbBatText.Foreground = TextBrush;
			}
			RefreshBatteryRow();
			if (volumeIconHost != null)
			{
				volumeIconHost.Child = IslandIcons.Speaker(IconBrush(), 16);
			}
			if (brightnessIconHost != null)
			{
				// 亮度图标此前是局部变量，主题切换后不会被重新着色（"亮度图标颜色不对"根因）
				brightnessIconHost.Child = IslandIcons.PathIcon("M8 12 a4 4 0 1 1 8 0 a4 4 0 1 1 -8 0 M12 2 v2 M12 20 v2 M4.93 4.93 l1.41 1.41 M17.66 17.66 l1.41 1.41 M2 12 h2 M20 12 h2 M6.34 17.66 l-1.41 1.41 M19.07 4.93 l-1.41 1.41", IconBrush(), 16, fill: false, strokeWidth: 1.6);
			}
			if (outputIconHost != null)
			{
				outputIconHost.Child = IslandIcons.PathIcon("M4 9.5 V14.5 H7.5 L12.5 19 V5 L7.5 9.5 Z M15.5 8.8 A3.8 3.8 0 0 1 15.5 15.2 M17.5 6.8 A6.5 6.5 0 0 1 17.5 17.2", MutedBrush, 16, fill: false, strokeWidth: 1.6);
			}
			if (wifiTileName != null)
			{
				wifiTileName.Foreground = TextBrush;
			}
			if (btTileName != null)
			{
				btTileName.Foreground = TextBrush;
			}
			if (wifiStatus != null)
			{
				wifiStatus.Foreground = MutedBrush;
			}
			if (btStatus != null)
			{
				btStatus.Foreground = MutedBrush;
			}
			if (outputLabel != null)
			{
				outputLabel.Foreground = TextBrush;
			}
			if (controlNote != null)
			{
				controlNote.Foreground = MutedBrush;
			}
			RestyleToast();
		}
		catch
		{
		}
	}

// 事件卡样式完全跟随灵动岛外观：事件卡不再自带独立卡片背景与四个圆角—??
// 通知出现时是小岛“变身”，内容直接渲染在小岛自身的磨砂面板上，
// 外形（胶??圆角矩形、圆角值）??Surface 提供，尺寸与收起条一致??
private void RestyleToast()
	{
		try
		{
			double fs = O.FontSize;
			toastCard.Background = Brushes.Transparent;
			toastCard.CornerRadius = new CornerRadius(0);
			toastCard.Padding = new Thickness(0);
			double icon = Math.Max(24.0, Math.Min(O.IconSize + 8.0, O.CollapsedHeight - 30.0));
			toastIcon.Width = icon;
			toastIcon.Height = icon;
			toastIcon.CornerRadius = new CornerRadius(Math.Max(6.0, icon / 3.0));
			toastIcon.Margin = new Thickness(0, 0, 10, 0);
			toastIconText.FontSize = Math.Max(11.0, icon * 0.44);
			toastApp.FontSize = Math.Max(10.0, fs - 3.0);
			toastApp.FontWeight = FontWeights.SemiBold;
			toastTitle.FontSize = fs + 0.5;
			toastTitle.FontWeight = FontWeights.SemiBold;
			toastBody.FontSize = Math.Max(10.0, fs - 1.0);
			toastBody.MaxHeight = 20;
			if (toastCard.Child is Grid tg)
			{
				tg.Margin = new Thickness(8, 4, 8, 4);
			}
			toastIcon.Background = ChipBrush();
			toastIconText.Foreground = TextBrush;
			toastApp.Foreground = MutedBrush;
			toastTitle.Foreground = TextBrush;
			toastBody.Foreground = MutedBrush;
		}
		catch
		{
		}
	}

	private void RebuildTabs()
	{
		tabIcons = new Dictionary<int, Func<Brush, FrameworkElement>>
		{
			{ -1, br => IslandIcons.PathIcon("M3 10.5 L12 3 L21 10.5 V20 A1 1 0 0 1 20 21 H4 A1 1 0 0 1 3 20 Z", br, 12, fill: false, strokeWidth: 1.6) },
			{ 0, br => IslandIcons.TabMusic(br, 12) },
			{ 1, br => IslandIcons.TabBell(br, 12) },
			{ 2, br => IslandIcons.TabClipboard(br, 12) },
			{ 3, br => IslandIcons.TabControl(br, 12) },
			{ 4, br => IslandIcons.TabNote(br, 12) }
		};
		tabBar.Children.Clear();
		if (!O.ClassicLayout)
		{
			tabBar.Children.Add(TabButton("首页", -1));
		}
		// “正在播放”tab 已删除（用户要求）：音乐操控统一收进首页音乐卡。
		if (O.ShowNotificationsPage)
		{
			tabBar.Children.Add(TabButton("通知", 1));
		}
		if (O.ClipboardEnabled)
		{
			tabBar.Children.Add(TabButton("剪贴板", 2));
		}
		if (O.ShowControlPage)
		{
			tabBar.Children.Add(TabButton("控制中心", 3));
		}
		tabBar.Children.Add(TabButton("随手记", 4));
		if (tabBar.Children.Count == 0)
		{
			tabBar.Children.Add(TabButton("控制中心", 3));
		}
	}

	// —??Hub 驱动的数据更??—??
	public void RefreshBattery()
	{
		BatteryCore.BatteryState s = BatteryCore.Current;
		if (s.PcLevel.HasValue)
		{
			if (s.PcLevel.Value <= O.LowBatteryThreshold && s.PcCharging != true)
			{
				if (lowBatteryArmed && mode != Mode.Expanded)
				{
					lowBatteryArmed = false;
					ShowBatteryToast("电脑电量低", "剩余电量 " + (int)Math.Round(s.PcLevel.Value) + "%，请及时充电");
					return;
				}
			}
			else
			{
				lowBatteryArmed = true;
			}
		}
// 收起态已无电量显示：电量变化只驱动低电量事件卡与控制页电量区。
		if (mode == Mode.Expanded && currentPage == 3)
		{
			RunWhenIdle(delegate
			{
				if (mode == Mode.Expanded && currentPage == 3)
				{
					RefreshBatteryRow();
				}
			});
		}
	}

	public void RefreshMusic()
	{
		if (M == null)
		{
			// 音乐引擎已销毁（桌面组件与灵动岛都不再需要音乐）：
			// 清掉残留的收起条音乐区/展开音乐页，避免显示旧状态。
			if (mode == Mode.Collapsed)
			{
				RunWhenIdle(delegate { RebuildCollapsed(); });
			}
			else if (mode == Mode.Expanded)
			{
				RunWhenIdle(delegate
				{
					if (currentPage == -1)
					{
						RefreshHomePage();
					}
					else
					{
						RefreshMusicPage(animate: false);
					}
				});
			}
			return;
		}
		string key = M.Title + "|" + M.Artist;
		bool placeholder = string.IsNullOrEmpty(M.Title) || M.Title == "等待音乐" || M.Title == "选择本地音乐";
		bool changed = key != lastTrackKey;
		bool trackSwitched = false;
		bool playingChanged = M.Playing != lastPlaying;
		bool artworkChanged = !ReferenceEquals(M.Artwork, lastArtwork);
		lastArtwork = M.Artwork;
		lastPlaying = M.Playing;
		string sessKey = (M.Session != null && M.Session.Key != null) ? M.Session.Key : "";
		bool sessChanged = sessKey != lastSessionKey;
		lastTrackKey = key;
		lastSessionKey = sessKey;
		lastMusicTick = DateTime.Now;
		double lyricAge = (lyricStartUtc == DateTime.MinValue) ? 0.0 : (DateTime.Now - lyricStartUtc).TotalSeconds;
		if (changed && !placeholder)
		{
			if (key == lastRealTrackKey && lyricAge > 5.0)
			{
				// title lost then restored for same track: keep timeline anchor/stopwatch,
				// do NOT mark untrusted (mis-fires on players with flapping titles)
			}
			else
			{
				// 真正切歌：重置歌词与跳动条运动状态，重新计时（无时间线播放器用）
				lastRealTrackKey = key;
				trackSwitched = true;
				IslandLyrics.Reset(M.Artist, M.Title, M.Album, M.Duration);
				lyricStartUtc = DateTime.Now;
				lyricUntrusted = false;
				lyricAnchorPos = -1.0;
				lyricAnchorUtc = DateTime.MinValue;
				lyricPausedElapsed = 0.0;
				lyricTlDead = false;
				for (int i = 0; i < eqCap.Length; i++)
				{
					eqCap[i] = 0.0;
					eqSpring[i] = 0.35;
					eqVel[i] = 0.0;
				}
			}
		}
		if (sessChanged && !placeholder && !changed && M.Playing && M.Duration <= 0 && key == lastRealTrackKey && lyricAge > 5.0)
		{
			// 会话重启不再判 untrusted：汽水音乐等播放器切歌后 GSMTC 会话会多次重建，
			// 该判定会把正常切歌误伤为"位置不可知"，导致歌词行被清空（完全不显示）。
			// 拖动进度造成的错位由时间线死亡检测与锚点重锚定兜底。
		}
		if (playingChanged && !placeholder)
		{
			// 暂停/恢复：歌词时钟与播放状态严格同步，消除"恢复后数秒才继续"的滞后。
			if (M.Playing)
			{
				// 恢复播放：无时间线秒表从冻结点继续（有时间线走 lyricAnchorPos 冻结/重锚定，无需处理）
				if (M.Duration <= 0 && lyricPausedElapsed > 0.0)
				{
					lyricStartUtc = DateTime.Now.AddSeconds(-lyricPausedElapsed);
				}
				lyricPausedElapsed = 0.0;
			}
			else
			{
				// 暂停：冻结当前进度
				if (M.Duration <= 0)
				{
					lyricPausedElapsed = lyricStartUtc == DateTime.MinValue ? 0.0 : (DateTime.Now - lyricStartUtc).TotalSeconds;
				}
				else
				{
					lyricPausedElapsed = M.Position;
					lyricAnchorPos = M.Position;
					lyricAnchorUtc = DateTime.UtcNow;
				}
			}
		}
		if (mode == Mode.Collapsed)
		{
			// 只有布局类别真正变化（切歌/播放暂停切换）才重建收起条：
			// 媒体会话每次轮询都会发 Changed（位置推进），若每次都重建，
			// 会不断重置“动态建议”的轮播时钟导致其永远不切换。
			// 封面晚到（播放开始几秒后 Artwork 才就绪）也要重建收起条，
			// 否则封面永远停在占位图，只有展开才会刷新。
			if (trackSwitched || playingChanged || artworkChanged)
			{
				RunWhenIdle(delegate
				{
					RebuildCollapsed();
					FadeInContent(collapsedStack);
				});
			}
		}
		if (mode == Mode.Expanded)
		{
			RunWhenIdle(delegate
			{
				// “正在播放”tab 已删除：在首页时刷新首页音乐卡，否则仍刷新音乐页（保底路径）。
				if (currentPage == -1)
				{
					RefreshHomePage();
				}
				else
				{
					RefreshMusicPage(trackSwitched);
				}
			});
		}
		if (changed && coverBox != null && M.Artwork != null && O.AnimationEnabled)
		{
			coverBox.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(300 / O.ExpandSpeed)));
		}
	}

	public void NotifyArrived(IslandNotification n)
	{
		suggestionPool = new string[0]; // 未读数变化：建议池下轮立即重建
		// 收起态铃铛数字徽标 + 通知到达动画（红点已删除，只保留数字）。
		if (bellBadge != null)
		{
			RunWhenIdle(delegate
			{
				UpdateBellBadge();
				// 通知到达动画：0=铃铛摇+数字徽标 1=仅徽标 2=无
				if (O.AnimationEnabled && O.NotifyArrivalStyle == 0)
				{
					TransformGroup tg = new TransformGroup();
					ScaleTransform scale = new ScaleTransform(1, 1);
					RotateTransform rot = new RotateTransform(0);
					tg.Children.Add(scale);
					tg.Children.Add(rot);
					bellBadge.RenderTransform = tg;
					scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 1.3, TimeSpan.FromMilliseconds(140)) { AutoReverse = true });
					scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 1.3, TimeSpan.FromMilliseconds(140)) { AutoReverse = true });
					rot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-14.0, 14.0, TimeSpan.FromMilliseconds(140)) { AutoReverse = true });
				}
			});
		}
		if (mode == Mode.Expanded)
		{
			if (currentPage == 1)
			{
				RunWhenIdle(RefreshNotificationsPage);
			}
			return; // 展开时事件不强制关闭面板
		}
		if (n == null)
		{
			return;
		}
		bool muted = O.MutedApps.Any((string a) =>
		{
// MutedApps 存的??AUMID（设置页按应用控制）；优先精确匹??AUMID，其次按显示名匹??


string aumid = (n.Aumid ?? "").ToLowerInvariant();
			string key = (a ?? "").Trim().ToLowerInvariant();
			if (key.Length == 0)
			{
				return false;
			}
			if (aumid.Length > 0)
			{
				return aumid == key || aumid.StartsWith(key, StringComparison.Ordinal) || key.StartsWith(aumid, StringComparison.Ordinal);
			}
			return n.AppName.ToLowerInvariant().Contains(key) || key.Contains(n.AppName.ToLowerInvariant());
		});
		if (!muted)
		{
// 隐藏正文/隐私模式：不弹事件卡，只保留铃铛红点与通知页记录??


if (O.HideNotifyBody || IslandClipboard.PrivacyActive)
			{
				return;
			}
			Store.Trace("ISLAND notif mode=" + mode + " t=" + (n.Title ?? "").Length + " b=" + (n.Body ?? "").Length);
			ShowToast(n.AppName, n.Title, n.Body, n.Aumid);
		}
	}

	public void NotifyCleared()
	{
		suggestionPool = new string[0]; // 未读数变化：建议池下轮立即重建
		UpdateBellBadge();
		if (mode == Mode.Expanded && currentPage == 1)
		{
			RefreshNotificationsPage();
		}
	}

// 天气数据变化：仅在收起态且处于“无音乐默认布局”时重建（时??刷新??天气行）??
public void RefreshWeather()
	{
		if (mode == Mode.Collapsed && collapsedTime != null)
		{
			suggestionPool = new string[0];
			RunWhenIdle(delegate { RebuildCollapsed(); });
		}
	}

	public void DisposeBridge()
	{
		if (focusPanel != null)
		{
			focusPanel.IsOpen = false;
		}
		try
		{
			bridge?.Dispose();
		}
		catch (Exception ex)
		{
			Store.LogError("IslandWindow.DisposeBridge", ex);
		}
		bridge = null;
	}

	private void OnSourceInitialized(object sender, EventArgs e)
	{
		IntPtr hwnd = new WindowInteropHelper(this).Handle;
		SetNoActivate(true);
		// UIPI 放行：程序以管理员运行时，普通权限资源管理器的文件拖放会被系统静默拦截。
		// 放行 WM_DROPFILES / WM_COPYGLOBALDATA / WM_COPYDATA 让文件拖放恢复正常。
		AllowUiMessage(hwnd, 0x0233);
		AllowUiMessage(hwnd, 0x0049);
		AllowUiMessage(hwnd, 0x004A);
		// 额外的消息钩子：阻止鼠标点击激活（收起态），全屏/显示器变化时重新定位
		HwndSource source = HwndSource.FromHwnd(hwnd);
		source?.AddHook(WndProcHook);
	}

	private static void AllowUiMessage(IntPtr hwnd, uint msg)
	{
		try
		{
			CHANGEFILTERSTRUCT cfs = new CHANGEFILTERSTRUCT { cbSize = (uint)Marshal.SizeOf(typeof(CHANGEFILTERSTRUCT)) };
			ChangeWindowMessageFilterEx(hwnd, msg, 1, ref cfs); // MSGFLT_ALLOW
		}
		catch
		{
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct CHANGEFILTERSTRUCT
	{
		public uint cbSize;
		public uint ExtStatus;
	}

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, ref CHANGEFILTERSTRUCT changeInfo);

	private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
	{
		if (msg == WM_MOUSEACTIVATE && mode != Mode.Expanded)
		{
			handled = true;
			return new IntPtr(3); // MA_NOACTIVATE
		}
		if (msg == 0x007E || msg == 0x02E0)
		{
			// 显示器/DPI 变化：重新定位并原地重读壁纸（展开区域底图由 ArmWallpaperRedo 补齐）
			Dispatcher.BeginInvoke(new Action(delegate
			{
				if (mode != Mode.Hidden)
				{
					double w = mode == Mode.Expanded ? MeasureExpandedWidth() : CollapseTargetWidth();
					double h = mode == Mode.Expanded ? MeasureExpandedHeight() : O.CollapsedHeight;
					PositionAnimated(w, h, null, false);
					ArmWallpaperRedo();
				}
			}), DispatcherPriority.ApplicationIdle);
		}
		if (msg == 0x001A && wParam.ToInt64() == 0x14)
		{
			// 壁纸变化：基类约 1.2s 后按收起矩形原地重读壁纸；这里延后 4s 再把“展开区域”的
			// 全尺寸底图补回来（原地完成、不隐藏窗口），保证展开后背景仍是 1:1 清晰壁纸
			ArmWallpaperRedo();
		}
		return IntPtr.Zero;
	}

	private void ArmWallpaperRedo()
	{
		if (wallpaperRedo == null)
		{
			wallpaperRedo = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
			wallpaperRedo.Tick += delegate
			{
				wallpaperRedo.Stop();
				try
				{
					if (mode == Mode.Hidden)
					{
						return;
					}
					// 收起态：基类管线原地重读壁纸（不移窗、无闪烁）；
					// 展开态：灵动岛自身管线。展开区底图随基类重捕标记过期，展开前补齐。
					RecaptureBackdrop(LightTheme);
				}
				catch
				{
				}
			};
		}
		wallpaperRedo.Stop();
		wallpaperRedo.Start();
	}

	[DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
	private static extern int GetWindowLongW(IntPtr hwnd, int index);

	[DllImport("user32.dll")]
	private static extern bool IsWindowVisible(IntPtr hwnd);

	[DllImport("user32.dll")]
	private static extern IntPtr WindowFromPoint(int x, int y);

	[DllImport("user32.dll")]
	private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int maxCount);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int maxCount);

	[DllImport("dwmapi.dll")]
	private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

	[DllImport("user32.dll")]
	private static extern IntPtr GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

	private const int GWL_STYLE = -16;
	private const long WS_MAXIMIZE = 0x01000000;

	[DllImport("dwmapi.dll")]
	private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, IntPtr pTimingInfo);

// 实时屏幕刷新率：DWM 合成刷新率（uiNumerator/uiDenominator 分数，低 32 ??分子）??
// 跟随显示器与省电/VRR 策略实时变化；DWM 不可用时回退 GDI EnumDisplaySettings ??dmDisplayFrequency??
// 两者都不可用返??0（对应显示项隐藏）??
internal static double CurrentRefreshRate()
	{
		try
		{
			IntPtr buf = Marshal.AllocHGlobal(400);
			try
			{
				Marshal.WriteInt32(buf, 400);
				if (DwmGetCompositionTimingInfo(IntPtr.Zero, buf) != 0)
				{
					return FallbackRefreshRate();
				}
				long rate = Marshal.ReadInt64(buf, 4);
				uint num = (uint)(rate & 0xFFFFFFFF);
				uint den = (uint)(rate >> 32);
				if (num == 0 || den == 0)
				{
					return FallbackRefreshRate();
				}
				double hz = (double)num / (double)den;
				return hz >= 1.0 ? hz : FallbackRefreshRate();
			}
			finally
			{
				Marshal.FreeHGlobal(buf);
			}
		}
		catch
		{
			return FallbackRefreshRate();
		}
	}

	private static double FallbackRefreshRate()
	{
		try
		{
			var dm = new Native.DEVMODE
			{
				dmSize = (ushort)Marshal.SizeOf(typeof(Native.DEVMODE))
			};
			if (EnumDisplaySettingsW(null, -1, ref dm) && dm.dmDisplayFrequency > 1)
			{
				return dm.dmDisplayFrequency;
			}
		}
		catch
		{
		}
		return 0;
	}

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref Native.DEVMODE devMode);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
	private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}

// cubic-bezier(0.22, 1.0, 0.36, 1.0)：起步柔和、中段利落、结尾无弹跳的统一缓动曲线。
// 三层接力形变（玻璃/源内容/接力内容）共用这一条曲线，靠时间窗错开，不靠曲线差异。
// EaseInCore 实现该曲线的 180° 旋转（EaseIn 侧）；本类只配合 EasingMode.EaseOut 使用，
// 基类翻转后实际输出即目标曲线 y(solveT(u))（x(t)=0.66t(1-t)2+1.08t2(1-t)+t3 单调可逆）。
public class SoftBezierEase : EasingFunctionBase
{
	protected override Freezable CreateInstanceCore()
	{
		return new SoftBezierEase();
	}

	protected override double EaseInCore(double normalizedTime)
	{
		if (normalizedTime <= 0.0)
		{
			return 0.0;
		}
		if (normalizedTime >= 1.0)
		{
			return 1.0;
		}
		double t = SolveForT(1.0 - normalizedTime);
		double y = 3.0 * t * (1.0 - t) + t * t * t;
		return 1.0 - y;
	}

	// x(t) = 0.66t(1-t)2 + 1.08t2(1-t) + t3，解析导数 x'(t) = 0.66 - 0.48t + 1.74t2 恒正。
	// 牛顿迭代 8 轮内收敛到 1e-7；查表也可，但每次过渡只求百次量级的值，迭代足够便宜。
	private static double SolveForT(double x)
	{
		double t = x;
		for (int i = 0; i < 8; i++)
		{
			double omt = 1.0 - t;
			double xt = 0.66 * t * omt * omt + 1.08 * t * t * omt + t * t * t;
			if (Math.Abs(xt - x) < 1e-7)
			{
				break;
			}
			double dx = 0.66 - 0.48 * t + 1.74 * t * t;
			if (Math.Abs(dx) < 1e-12)
			{
				break;
			}
			t -= (xt - x) / dx;
			if (t < 0.0)
			{
				t = 0.0;
			}
			else if (t > 1.0)
			{
				t = 1.0;
			}
		}
		return t;
	}
}

	public class SnapBezierEase : EasingFunctionBase
	{
		protected override Freezable CreateInstanceCore()
		{
			return new SnapBezierEase();
		}

		protected override double EaseInCore(double normalizedTime)
		{
			// cubic-bezier(0.25, 0.8, 0.35, 1)
			double t = SolveForT(normalizedTime);
			double u = 1.0 - t;
			return 3.0 * u * u * t * 0.8 + 3.0 * u * t * t * 0.35 + t * t * t;
		}

		private static double SolveForT(double x)
		{
			double t = x;
			for (int i = 0; i < 12; i++)
			{
				double u = 1.0 - t;
				double bx = 3.0 * u * u * t * 0.25 + 3.0 * u * t * t * 0.35 + t * t * t;
				double dx = 3.0 * u * u * 0.25 + 6.0 * u * t * (0.35 - 0.25) + 3.0 * t * t * (1.0 - 0.35);
				if (Math.Abs(dx) < 1E-06)
				{
					break;
				}
				double t2 = t - (bx - x) / dx;
				if (Math.Abs(t2 - t) < 1E-05)
				{
					t = t2;
					break;
				}
				t = t2;
			}
			return Math.Max(0.0, Math.Min(1.0, t));
		}
	}
