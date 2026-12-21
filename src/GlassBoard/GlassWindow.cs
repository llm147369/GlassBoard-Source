using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Threading.Tasks;

namespace GlassBoard;

public class GlassWindow : Window
{
	protected Grid Root = new Grid();

	protected Border Surface = new Border();

	protected Grid ContentGrid = new Grid();

	protected Grid ShapeHost;

	protected bool LightTheme;

	protected double GlassPercent = 72.0;

	// 软件渲染（RenderCapability.Tier < 2）时整窗阴影/背景模糊极贵，自动降级保证动画流畅
	private static readonly bool SlowRender = (RenderCapability.Tier >> 16) < 2;

	// 阴影效果实例复用：每次打开面板不再重建 Effect（重建会强制整窗重新栅格化，造成首帧卡顿）
	private DropShadowEffect surfaceShadow;

	// 材质规范 v1：阴影参数唯一来源（GlassWindow 与 IslandChrome 共用，禁止各写一份）。
	// 上限 BlurRadius≤12 / ShadowDepth≤4 / Opacity≤0.32，方向向下为主；
	// 在 Root 14px 边距内衰减到零（σ≈4 → 2σ=8，偏移 4，向下最大 12px），不被窗口边缘截成直边框。
	// strength 为滑杆强度 0–1（IslandChrome 传入），GlassWindow 自身恒 1。
	internal static DropShadowEffect BuildShadow(double strength)
	{
		double s = Math.Max(0.0, Math.Min(1.0, strength));
		return new DropShadowEffect
		{
			BlurRadius = 12.0 * s,
			ShadowDepth = 4.0 * s,
			Opacity = 0.32 * s,
			Direction = 270.0,
			Color = Colors.Black
		};
	}

	// Win11 DWM 会给所有顶层窗口强制加 8px 圆角（DWMWA_WINDOW_CORNER_PREFERENCE=33 默认
	// DWMWCP_ROUND）。玻璃窗口全部自绘圆角（Surface.CornerRadius + 四层裁切），DWM 圆角会
	// 把 TopGap=0 吸附态的直角顶角重新裁成圆角缺口（透出壁纸）——显式请求 DONOTROUND。
	// Win10（无此属性）调用失败，忽略即可。
	[DllImport("dwmapi.dll", PreserveSig = true)]
	private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

	protected void DisableDwmCornerRounding()
	{
		try
		{
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			if (hwnd == IntPtr.Zero)
			{
				return;
			}
			int pref = 1; // DWMWCP_DONOTROUND
			int hr = DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
			Store.Trace("WINDOW dwm-corner cls=" + GetType().Name + " hr=" + hr);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	protected BitmapImage cachedBackdrop;

	protected string backdropKey = "";

	private string materialSig = "";

	private double lastGlassPercent = -1.0;

	private bool glassApplied;

	protected bool MotionEnabled = true;

	// 主动隐藏的通行证：游戏模式等主动 Hide() 前先置位；外部广播（显示桌面等）引发的
	// WM_SHOWWINDOW(hide) 没有通行证一律拦截，防止 Dock/组件被系统藏掉。
	internal bool ExternalHideAllowed;

	// 窗口正在关闭（Close 流程会先走 WM_SHOWWINDOW(hide)）；此状态下外部隐藏拦截放行，
	// 否则控制中心这类“关闭即销毁”的面板会关不掉。
	private bool windowClosing;

	internal void HideWithConsent()
	{
		ExternalHideAllowed = true;
		Hide();
	}

	protected double MotionLevel = 1.0;

	// 材质规范 v1：烘焙模糊定义域 28–36（底图烘焙时一次性模糊，运行时不挂 BlurEffect）。
	protected double BlurRadius = 32.0;

	protected double EdgeStrength = 1.0;

	protected MaterialOptions CurrentMaterial = new MaterialOptions();

	protected int AccentIndex;

	// 背景填充是否掺入强调色（12% 混色）：Dock / 大面板 / 组件背景均不掺色（统一模式下三处外观一致），
	// 强调色只用于文字、图标与大面板内界面元素
	protected virtual int AccentForFill => AccentIndex;

	protected double MaterialBlur
	{
		get
		{
			// 材质规范 v1：任意路径的烘焙模糊半径收敛到定义域 28–36
			// （Apple 预设 BlurOverride 越界值、种类×窗口默认计算一律 clamp）。
			double raw;
			if (CurrentMaterial.BlurOverride > 0.0)
			{
				raw = CurrentMaterial.BlurOverride;
			}
			else if (CurrentMaterial.Kind == 2)
			{
				raw = BlurRadius * 1.3;
			}
			else if (CurrentMaterial.Kind == 1)
			{
				raw = BlurRadius * 0.25;
			}
			else
			{
				raw = BlurRadius;
			}
			return Math.Max(28.0, Math.Min(36.0, raw));
		}
	}

	// 表面实际是深色时（深色主题，或浅色主题下材质 tint 为深色调），文字必须切浅色，
	// 否则深色 tint 压底后深色文字不可读（A6：修复 浓郁深色 等深 tint 材质发灰发暗）。
	protected bool DarkSurface => GlassMaterials.DarkSurface(CurrentMaterial, LightTheme);

	// 高频访问的文字画刷：缓存 + Freeze（冻结后免每帧重新校验/克隆，动画期少走两次分配与
	// 冻结态画刷可直接上渲染通道；仅用于 Foreground/CaretBrush 等静态用途，绝不动画）。
	private System.Windows.Media.Brush cachedTextBrush;
	private bool cachedTextDark;
	protected System.Windows.Media.Brush TextBrush
	{
		get
		{
			if (cachedTextBrush == null || cachedTextDark != DarkSurface)
			{
				cachedTextDark = DarkSurface;
				cachedTextBrush = new SolidColorBrush(cachedTextDark ? System.Windows.Media.Color.FromRgb(247, 247, 249) : System.Windows.Media.Color.FromRgb(25, 28, 34));
				cachedTextBrush.Freeze();
			}
			return cachedTextBrush;
		}
	}

	private System.Windows.Media.Brush cachedMutedBrush;
	private bool cachedMutedDark;
	protected System.Windows.Media.Brush MutedBrush
	{
		get
		{
			if (cachedMutedBrush == null || cachedMutedDark != DarkSurface)
			{
				cachedMutedDark = DarkSurface;
				cachedMutedBrush = new SolidColorBrush(cachedMutedDark ? System.Windows.Media.Color.FromRgb(184, 188, 198) : System.Windows.Media.Color.FromRgb(65, 69, 77));
				cachedMutedBrush.Freeze();
			}
			return cachedMutedBrush;
		}
	}

	protected void ConfigureGlass(DockOptions options, MaterialOptions material = null)
	{
		BlurRadius = options.BlurRadius;
		EdgeStrength = options.EdgeStrength;
		AccentIndex = options.Accent;
		CurrentMaterial = (material ?? options.Material ?? new MaterialOptions()).Copy();
		EnsureLiveBlur();
	}

	public void SetMaterial(MaterialOptions material)
	{
		if (glassApplied && MaterialSig(material) == materialSig)
		{
			try
			{
				Store.Trace("GLASS sm skip cls=" + GetType().Name + " pct=" + GlassPercent);
			}
			catch
			{
			}
			SetGlassOpacity(GlassPercent);
			return;
		}
		CurrentMaterial = material.Copy();
		try
		{
			Store.Trace("GLASS sm cls=" + GetType().Name + " light=" + LightTheme + " pct=" + GlassPercent + " tint=" + (material.Tint ?? "") + " sat=" + material.Saturation + " to=" + material.TintOpacity + " live=" + material.LiveBlur + " lastCap=" + (_lastCapture != null));
		}
		catch
		{
		}
		SetGlassOpacity(GlassPercent);
		RefreshBackdropStyle();
		// 模糊程度变化 → 已烘焙的底图需要按新半径重烘。有干净源图时走防抖重烘焙
		// （不隐藏窗口、旧底图保持显示直到新图就绪，不变量7）；无源图才触发一次隐藏式捕获。
		if (IsVisible)
		{
			if (_lastCapture != null)
			{
				ScheduleReBake();
			}
			else
			{
				ScheduleBackdropRefresh(LightTheme);
			}
		}
		EnsureLiveBlur();
	}

	// MaterialSig 与 SetGlassOpacity 的 materialSig 同源唯一：SetMaterial 用它跳过材质未变的重复重建/重烘焙。
	private string MaterialSig(MaterialOptions m)
	{
		return (LightTheme ? 1 : 0) + "|" + m.Kind + "|" + m.Gloss + "|" + m.Grain + "|" + m.Tint + "|" + AccentIndex + "|" + m.Shadow + "|" + GlassMaterials.ClampSaturation(m.Saturation) + "|" + m.TintAlpha + "|" + m.TintBlend + "|" + m.Specular + "|" + m.Hairline + "|" + m.BlurOverride + "|" + m.LiveBlur + "|" + m.TintOpacity;
	}
	protected override void OnClosed(EventArgs e)
	{
		// 窗口销毁即释放实时模糊循环（材质切换时 SetMaterial 也会停）
		liveBlurTimer?.Stop();
		liveBlurTimer = null;
		base.OnClosed(e);
	}

	protected static ControlTemplate GripTemplate(bool corner = false)
	{
		FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(corner ? typeof(TextBlock) : typeof(Border));
		if (corner)
		{
			frameworkElementFactory.SetValue(TextBlock.TextProperty, "◢");
			frameworkElementFactory.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(System.Windows.Media.Color.FromArgb(135, 180, 195, 215)));
			frameworkElementFactory.SetValue(TextBlock.FontSizeProperty, 18.0);
		}
		else
		{
			frameworkElementFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(3.0));
			frameworkElementFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 180, 195, 215)));
		}
		return new ControlTemplate(typeof(Thumb))
		{
			VisualTree = frameworkElementFactory
		};
	}

	public GlassWindow(double radius)
	{
		WindowStyle = WindowStyle.None;
		AllowsTransparency = true;
		Closing += (object s, CancelEventArgs e) => { windowClosing = true; };
		// 全局界面字体（苹方优先 → 内置 MiSans → 雅黑兜底）
		Polish.ApplyFont(this);
		// 透明窗口下 WPF 禁用 ClearType（退化灰度抗锯齿）：全窗口切到 Display 像素对齐
		// 文本模式 + 布局整数舍入，小字号文字不发虚、无像素锯齿感。
		TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
		UseLayoutRounding = true;
		Background = System.Windows.Media.Brushes.Transparent;
		ResizeMode = ResizeMode.NoResize;
		ShowInTaskbar = false;
		Topmost = true;
		Content = Root;
		Root.Margin = new Thickness(14.0);
		Surface.CornerRadius = new CornerRadius(radius);
		Surface.BorderThickness = new Thickness(1.0);
		surfaceShadow = BuildShadow(1.0);
		Surface.Effect = surfaceShadow;
if (UseShapeHost)
{
ShapeHost = new Grid();
Root.Children.Add(ShapeHost);
ShapeHost.Children.Add(Surface);
ShapeHost.Children.Add(ContentGrid);
}
else
{
Root.Children.Add(Surface);
Root.Children.Add(ContentGrid);
}
		SourceInitialized += (object s, EventArgs e) =>
		{
			// Win11 顶角圆角：透明玻璃窗全部自绘圆角，禁止 DWM 强制圆角裁切
			//（TopGap=0 吸附态顶角被 DWM 裁圆 = 顶角圆角透出壁纸的根因）。
			DisableDwmCornerRounding();
			if (this is DockWindow || this is WidgetWindow || this is BoardWindow || this is ControlCenterWindow)
			{
				DesktopWindowPolicy.Apply(this);
			}
			// 窗口生命周期诊断：记录首次句柄创建的相对时刻，用于对照黑屏发生前的操作时序。
			Store.Trace("WINDOW init cls=" + GetType().Name + " ms=" + (Environment.TickCount - Program.ProcessStartTick));
			try
			{
				if (!Native.SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, 0u))
				{
					Store.Log(new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowDisplayAffinity: allow desktop capture"));
				}
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
			// 屏蔽「显示桌面」的最小化广播：Dock 与组件保持可见（与系统任务栏同等待遇）。
			// 不校验 lParam：键盘触发（Win+D / Win+M）时 lParam=0，点击任务栏右侧
			// 「显示桌面」竖条触发时 lParam 为鼠标坐标——两种都要拦，且本窗口没有
			// 最小化按钮，任何外部 SC_MINIMIZE 都是广播而非用户主动操作。
			HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
			{
				if (msg == 274 && ((wp.ToInt64() & 0xFFF0) == 0xF020))
				{
					handled = true;
					return IntPtr.Zero;
				}
				// 拦截外部隐藏：显示桌面若以 ShowWindow(SW_HIDE) 方式收起工具窗口
				// （toolwindow 不参与最小化流程），会在 WM_SHOWWINDOW(wParam=0) 出现。
				// 只有带通行证的主动 Hide()（游戏模式等）放行，其余一律拦下。
				if (msg == 24 && wp == IntPtr.Zero)
				{
					if (ExternalHideAllowed)
					{
						ExternalHideAllowed = false;
					}
					else if (!windowClosing)
					{
						handled = true;
						return IntPtr.Zero;
					}
				}
				if (this is WidgetWindow widget && msg == 22 && wp != IntPtr.Zero)
				{
					widget.MarkSessionEnding();
				}
				// 壁纸切换（SPI_SETDESKWALLPAPER 广播，含 Wallpaper Engine 切换场景/壁纸）、
				// 显示器变化、DPI 变化 → 背景缓存失效并延迟重捕，避免 Dock 上残留旧壁纸底图。
				if (msg == 0x001A && wp.ToInt64() == 0x14)
				{
					Store.Trace("RENDER wallpaper change → backdrop refresh");
					ScheduleBackdropRefresh(LightTheme);
				}
				else if (msg == 0x007E)
				{
					Store.Trace("RENDER display change → backdrop refresh");
					ScheduleBackdropRefresh(LightTheme);
				}
				else if (msg == 0x02E0)
				{
					Store.Trace("RENDER dpi change → backdrop refresh");
					ScheduleBackdropRefresh(LightTheme);
				}
				return IntPtr.Zero;
			});
		};
		StateChanged += (object s, EventArgs e) =>
		{
			// 兜底：若显示桌面仍以其他途径最小化本窗口，立即还原（Dock/组件无最小化需求）。
			// 注意不能加 IsVisible 判断——WPF 中最小化状态的窗口 IsVisible 恒为 false，
			// 加了该条件这段兜底就是死代码（正是此前 Win+D 仍然失效的原因）。
			if (WindowState == WindowState.Minimized)
			{
				WindowState = WindowState.Normal;
			}
		};
	}

	protected Button Button(string label, RoutedEventHandler click, double width = 80.0)
	{
		Button b = new Button
		{
			Content = label,
			Width = width,
			Height = 36.0,
			Margin = new Thickness(4.0),
			Foreground = TextBrush,
			Cursor = Cursors.Hand
		};
		FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(typeof(Border));
		frameworkElementFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(12.0));
		frameworkElementFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(LightTheme ? 38 : 25), byte.MaxValue, byte.MaxValue, byte.MaxValue)));
		frameworkElementFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush(System.Windows.Media.Color.FromArgb(42, byte.MaxValue, byte.MaxValue, byte.MaxValue)));
		frameworkElementFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1.0));
		FrameworkElementFactory frameworkElementFactory2 = new FrameworkElementFactory(typeof(ContentPresenter));
		frameworkElementFactory2.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
		frameworkElementFactory2.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
		frameworkElementFactory.AppendChild(frameworkElementFactory2);
		b.Template = new ControlTemplate(typeof(Button))
		{
			VisualTree = frameworkElementFactory
		};
		b.MouseEnter += (object s, MouseEventArgs e) =>
		{
			if (MotionEnabled)
			{
				b.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.78, TimeSpan.FromMilliseconds(120.0)));
			}
			else
			{
				b.Opacity = 0.78;
			}
		};
		b.MouseLeave += (object s, MouseEventArgs e) =>
		{
			if (MotionEnabled)
			{
				b.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150.0)));
			}
			else
			{
				b.Opacity = 1.0;
			}
		};
		b.PreviewMouseLeftButtonDown += (object s, MouseButtonEventArgs e) =>
		{
			b.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.6, TimeSpan.FromMilliseconds(MotionEnabled ? 65 : 0)));
		};
		b.PreviewMouseLeftButtonUp += (object s, MouseButtonEventArgs e) =>
		{
			b.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(MotionEnabled ? 100 : 0)));
		};
		if (click != null)
		{
			b.Click += click;
		}
		return b;
	}

	public virtual void Backdrop(bool light)
	{
		LightTheme = light;
		// 零玻璃层直接返回：无框组件不捕获、不烘焙、不显示底图，任何刷新路径不许复活。
		if (GlassPercent == 0.0)
		{
			ReleaseBackdrop();
			SetGlassOpacity(0.0);
			return;
		}
		SetGlassOpacity(GlassPercent);
		Surface.BorderBrush = ((GlassPercent == 0.0) ? ((System.Windows.Media.Brush)System.Windows.Media.Brushes.Transparent) : ((System.Windows.Media.Brush)new LinearGradientBrush(System.Windows.Media.Color.FromArgb((byte)Math.Min(255.0, 145.0 * EdgeStrength), byte.MaxValue, byte.MaxValue, byte.MaxValue), System.Windows.Media.Color.FromArgb((byte)Math.Min(255.0, 35.0 * EdgeStrength), byte.MaxValue, byte.MaxValue, byte.MaxValue), 90.0)));

		if (WallpaperSource.DynamicWallpaperActive())
		{
			// Dynamic wallpaper active: skip re-capture/rebake (video layer races),
			// but restore material-aware fill and keep the existing baked backdrop
			// layer. Do not override Surface with a hardcoded color and do not
			// release the layer (that made glass go black after save / rebuild).
			Surface.Background = GlassMaterials.Fill(CurrentMaterial, LightTheme, GlassPercent, AccentForFill);
			try
			{
				Store.Trace("GLASS bd dyn cls=" + GetType().Name + " light=" + LightTheme + " pct=" + GlassPercent);
			}
			catch
			{
			}
			return;
		}
		if (IsVisible)
		{
			// 可见窗口只在几何、主题或模糊参数稳定后更新底图，保留旧图直到新图就绪。
			bool keyMatches = false;
			try
			{
				keyMatches = cachedBackdrop != null && backdropKey == BackdropKeyOf(out Native.RECT _);
			}
			catch (InvalidOperationException)
			{
				// 窗口句柄已失效（关闭竞态）：放弃本次刷新。
				return;
			}
			if (!keyMatches)
			{
				ScheduleBackdropRefresh(light, 240);
				return;
			}
			RefreshBackdropStyle();
			return;
		}
		if (Width < 40.0 || Height < 40.0 || GlassPercent == 0.0)
		{
			ReleaseBackdrop();
			return;
		}
		IntPtr hwnd;
		try
		{
			hwnd = new WindowInteropHelper(this).EnsureHandle();
		}
		catch (InvalidOperationException)
		{
			// 窗口已被 Close()：WPF 禁止为已关闭窗口重建句柄，直接放弃本次背景捕获。
			// （控制中心/小组件关闭后仍可能有刷新路径触发 Backdrop，属正常竞态。）
			return;
		}
		// 物理像素坐标捕获：不再用 TransformToDevice（主屏 DPI 矩阵在混合 DPI 多显示器下算错区域）。
		// 缓存键用物理矩形 + DPI + 主题 + 烘焙模糊半径，位置/DPI/壁纸/模糊度变化后自然失效重捕。
		string key = BackdropKeyOf(out Native.RECT rect);
		if (key == "" || rect.Right - rect.Left < 56 || rect.Bottom - rect.Top < 56)
		{
			return;
		}
		if (cachedBackdrop != null && backdropKey == key)
		{
			AddBackdrop(cachedBackdrop);
			return;
		}
		if (cachedBackdrop != null)
		{
			// 键不匹配（位置/DPI/壁纸变化）：先用旧图垫底，异步捕获完成后再换新图——
			// 消除重开窗口时"纯色 Fill 灰底 → 玻璃图"的过渡闪帧。
			AddBackdrop(cachedBackdrop);
		}
		// 首启（窗口尚未显示）的重捕+烘焙移出 UI 线程：PrintWindow/BoxBlur 都是毫秒级
		// 重活，同步执行会把开机启动的首个可见画面拖慢 300ms+。参数就地快照，
		// 烘焙完成后回 UI 线程挂底图（代际校验防止过期结果错贴）。
		int dpi = Native.DpiOf(hwnd);
		System.Windows.Thickness margin = Root.Margin;
		bool lightSnap = LightTheme;
		double blurSnap = MaterialBlur;
		double satSnap = GlassMaterials.ClampSaturation(CurrentMaterial.Saturation);
		bool liveSnap = CurrentMaterial.LiveBlur;
		int tintSnap = GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb();
		int kindSnap = CurrentMaterial.Kind;
		CaptureBackdropAsync(rect, dpi, margin, lightSnap, blurSnap, satSnap, liveSnap, tintSnap, kindSnap);
	}

	// 首启后台烘焙管线：worker 在线程池执行捕获+烘焙（不碰任何 UI 对象），
	// 完成后 Dispatcher 回 UI 线程换底图。与 LiveBlur 管线同款代际作废机制。
	private int backdropBakeGen;

	// 捕获结果缓存锁（干净源图 _lastCapture 的并发保护）。
	private readonly object _captureLock = new object();

	// 最后一次成功捕获的干净壁纸源图（不含自家窗口；调参/防抖重烘焙复用）。
	private Bitmap _lastCapture = null;

	// 调参/材质变化合并底图重烘焙的防抖定时器（停止操作后只烘一次，不变量7）。
	private System.Windows.Threading.DispatcherTimer rebakeTimer;

	private void CaptureBackdropAsync(Native.RECT rect, int dpi, System.Windows.Thickness margin, bool light, double blur, double saturation, bool live, int tintArgb, int kind)
	{
		int gen = ++backdropBakeGen;
		// 防自家边框鬼影：捕获瞬间隐藏本窗（WDA_EXCLUDEFROMCAPTURE 会让屏幕截图区域纯黑，
		// 被纯黑检测放弃，导致 Dock/岛/大面板全部无底图——不可用）。捕获后恢复原可见性。
		// 本路径只被首启/区域变化/壁纸广播等低频场景调用（实时帧走 TickLiveBlur 不隐藏），
		// 因此无条件隐藏：live 材质窗口区域变化时也必须排除自身，否则截屏自反馈。
		Task.Run(delegate
		{
			System.Windows.Media.Imaging.BitmapImage baked = null;
			System.Windows.Visibility prevVis = System.Windows.Visibility.Visible;
			// 动态壁纸（WPE 等）下候选 PrintWindow 恒黑、捕获走静态渲染参考，本窗不会
			// 被拍进底图（无需隐藏）；只有静态壁纸的整屏兜底路径才需要隐藏本窗。
			// 隐藏-截屏-恢复会造成可见闪烁，能免则免（不变量7）。
			bool hideForCapture = !WallpaperSource.DynamicWallpaperActive();
			try
			{
				if (hideForCapture)
				{
					Dispatcher.Invoke(new Action(delegate
					{
						prevVis = Visibility;
						Visibility = System.Windows.Visibility.Hidden;
					}), System.Windows.Threading.DispatcherPriority.Send);
				}
			}
			catch
			{
				// 窗口已关闭：不再隐藏，直接退出。
				return;
			}
			try
			{
				if (hideForCapture)
				{
					System.Threading.Thread.Sleep(90); // 等合成器把窗口撤出屏幕捕获
				}
				baked = BakeBackdropWorker(rect, dpi, margin, blur, saturation, live, tintArgb);
			}
			finally
			{
				if (hideForCapture)
				{
					try
					{
						Dispatcher.Invoke(new Action(delegate
						{
							Visibility = prevVis;
						}), System.Windows.Threading.DispatcherPriority.Send);
					}
					catch
					{
					}
				}
			}
			try
			{
				Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(delegate
				{
					if (gen != backdropBakeGen || baked == null)
					{
						return;
					}
					cachedBackdrop = baked;
					backdropKey = BackdropKeyOfRect(rect, dpi, light, blur, saturation, live, tintArgb, kind);
					PresentBaked(baked);
					RefreshBackdropStyle();
				}));
			}
			catch (InvalidOperationException)
			{
				// 窗口已关闭、Dispatcher 停机：放弃本次结果。
			}
		});
	}

	// 底图呈现入口：默认统一底图管线；灵动岛覆写以走 AddIslandBackdrop（不变量4/7）。
	protected virtual void PresentBaked(System.Windows.Media.Imaging.BitmapImage baked)
	{
		AddBackdrop(baked);
	}

	// 干净源图缓存：捕获成功后存一份不含自家窗口的壁纸源图（隐藏窗口前拿到），
	// 调参/材质变化重烘焙直接复用，全程不隐藏窗口、旧底图保持显示（不变量7）。
	protected void CacheCapture(Bitmap bitmap)
	{
		try
		{
			lock (_captureLock)
			{
				Bitmap old = _lastCapture;
				_lastCapture = (Bitmap)bitmap.Clone();
				if (old != null)
				{
					old.Dispose();
				}
			}
		}
		catch
		{
		}
	}

	// 调参/材质变化的防抖重烘焙：连续拖动只烘一次，停止操作后才执行。
	private void ScheduleReBake()
	{
		if (rebakeTimer == null)
		{
			rebakeTimer = new System.Windows.Threading.DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(240.0)
			};
			rebakeTimer.Tick += delegate
			{
				rebakeTimer.Stop();
				ReBakeFromCache();
			};
		}
		rebakeTimer.Stop();
		rebakeTimer.Start();
	}

	// 用缓存的干净源图按当前材质参数重烘焙（后台线程），完成回 UI 线程交叉淡化换图。
	private void ReBakeFromCache()
	{
		Bitmap src = null;
		lock (_captureLock)
		{
			if (_lastCapture != null)
			{
				src = (Bitmap)_lastCapture.Clone();
			}
		}
		if (src == null)
		{
			return;
		}
		double blur = MaterialBlur;
		double saturation = GlassMaterials.ClampSaturation(CurrentMaterial.Saturation);
		bool live = CurrentMaterial.LiveBlur;
		System.Drawing.Color tint = GlassMaterials.TintColor(CurrentMaterial, LightTheme);
		int gen = ++backdropBakeGen;
		Task.Run(delegate
		{
			try
			{
				System.Windows.Media.Imaging.BitmapImage baked;
				using (Bitmap bmp = src)
				{
					baked = live ? GlassMaterials.BakeLive(bmp, blur, blur / 4.0, saturation, tint) : GlassMaterials.Bake(bmp, blur, blur / 8.0, saturation, tint);
				}
				Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(delegate
				{
					if (gen != backdropBakeGen || baked == null)
					{
						return;
					}
					cachedBackdrop = baked;
					PresentBaked(baked);
				}));
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
		});
	}

	private System.Windows.Media.Imaging.BitmapImage BakeBackdropWorker(Native.RECT rect, int dpi, System.Windows.Thickness margin, double blur, double saturation, bool live, int tintArgb)	{
		try
		{
			int ml = (int)Math.Round(margin.Left * dpi / 96.0);
			int mt = (int)Math.Round(margin.Top * dpi / 96.0);
			int mr = (int)Math.Round(margin.Right * dpi / 96.0);
			int mb = (int)Math.Round(margin.Bottom * dpi / 96.0);
			int num = Math.Max(1, rect.Right - rect.Left - ml - mr);
			int num2 = Math.Max(1, rect.Bottom - rect.Top - mt - mb);
			Native.RECT src = new Native.RECT
			{
				Left = rect.Left + ml,
				Top = rect.Top + mt,
				Right = rect.Left + ml + num,
				Bottom = rect.Top + mt + num2
			};
			Bitmap bitmap = GlassCapture.Acquire(src, out bool fromFile, true);
			if (bitmap == null)
			{
				try
				{
					Store.Trace("RENDER bake-fail cls=" + GetType().Name + " src=" + src.Left + "," + src.Top + " " + (src.Right - src.Left) + "x" + (src.Bottom - src.Top) + " dyn=" + WallpaperSource.DynamicWallpaperActive() + " vid=" + VideoWallpaper.IsActive);
				}
				catch
				{
				}
				return null;
			}
			using (bitmap)
			{
				CacheCapture(bitmap);
				System.Drawing.Color tint = System.Drawing.Color.FromArgb(tintArgb);
				Store.Trace("RENDER bake cls=" + GetType().Name + " src=" + (src.Right - src.Left) + "x" + (src.Bottom - src.Top) + " blur=" + blur.ToString("0.#") + " sat=" + saturation.ToString("0.#") + " tint=" + tintArgb.ToString("X8") + " kind=" + CurrentMaterial.Kind + " live=" + live);
				return live ? GlassMaterials.BakeLive(bitmap, blur, blur / 4.0, saturation, tint) : GlassMaterials.Bake(bitmap, blur, blur / 8.0, saturation, tint);
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			return null;
		}
	}

	// 缓存键：物理矩形 + DPI + 主题 + 烘焙模糊半径 + 饱和度 + 实时/静态 + tint 基色 + 材质类型
	// （模糊度/饱和度/烘焙方式/染色/材质变化必须重烘底图）。
	protected static string BackdropKeyOfRect(Native.RECT rect, int dpi, bool light, double blur, double saturation, bool live = false, int tintArgb = 0, int kind = 0)
	{
		return rect.Left + "_" + rect.Top + "_" + rect.Right + "_" + rect.Bottom + "_" + dpi + "_" + (light ? 1 : 0) + "_" + (int)Math.Round(blur) + "_" + (int)Math.Round(saturation * 100.0) + "_" + (live ? 1 : 0) + "_" + tintArgb.ToString("X8") + "_" + kind;
	}

	private string BackdropKeyOf(out Native.RECT rect)
	{
		IntPtr hwnd = new WindowInteropHelper(this).Handle;
		if (!Native.GetWindowRect(hwnd, out rect))
		{
			rect = default(Native.RECT);
			return "";
		}
		return BackdropKeyOfRect(rect, Native.DpiOf(hwnd), LightTheme, MaterialBlur, GlassMaterials.ClampSaturation(CurrentMaterial.Saturation), CurrentMaterial.LiveBlur, GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb(), CurrentMaterial.Kind);
	}

	private void RemoveBackdropBorders()
	{
		(from b in Root.Children.OfType<Border>()
			where b.Tag as string == "backdrop"
			select b).ToList().ForEach((Border b) =>
		{
			Root.Children.Remove(b);
		});
	}

	// 从壁纸文件或专用壁纸层读取指定区域。失败时不替换缓存或当前画面。
	private bool CaptureRegion(Native.RECT rect, int dpi)
	{
		long captureStart = Environment.TickCount;
		try
		{
			// 捕获源区与显示裁剪统一按 Root.Margin 换算（灵动岛吸附模式 Margin=(14,0,14,14)），
			// 修复硬编码四周 14px 造成的底图整体错位/边缘无底图。
			int ml = (int)Math.Round(Root.Margin.Left * dpi / 96.0);
			int mt = (int)Math.Round(Root.Margin.Top * dpi / 96.0);
			int mr = (int)Math.Round(Root.Margin.Right * dpi / 96.0);
			int mb = (int)Math.Round(Root.Margin.Bottom * dpi / 96.0);
			int num = Math.Max(1, rect.Right - rect.Left - ml - mr);
			int num2 = Math.Max(1, rect.Bottom - rect.Top - mt - mb);
			Native.RECT src = new Native.RECT
			{
				Left = rect.Left + ml,
				Top = rect.Top + mt,
				Right = rect.Left + ml + num,
				Bottom = rect.Top + mt + num2
			};
			Bitmap bitmap = GlassCapture.Acquire(src, out bool fromFile, true);
			if (bitmap == null)
			{
				return false;
			}
			using (bitmap)
			{
				cachedBackdrop = (CurrentMaterial.LiveBlur ? GlassMaterials.BakeLive(bitmap, MaterialBlur, MaterialBlur / 4.0, GlassMaterials.ClampSaturation(CurrentMaterial.Saturation), GlassMaterials.TintColor(CurrentMaterial, LightTheme)) : GlassMaterials.Bake(bitmap, MaterialBlur, MaterialBlur / 8.0, GlassMaterials.ClampSaturation(CurrentMaterial.Saturation), GlassMaterials.TintColor(CurrentMaterial, LightTheme)));
				backdropKey = BackdropKeyOfRect(rect, dpi, LightTheme, MaterialBlur, GlassMaterials.ClampSaturation(CurrentMaterial.Saturation), CurrentMaterial.LiveBlur, GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb(), CurrentMaterial.Kind);
				// 不先移除旧层：AddBackdrop 优先原地替换现有 ImageBrush（去掉先删后加造成的闪帧），
				// 只有图层缺失时才新建。
				AddBackdrop(cachedBackdrop);
				if (RenderDiagnostics.Verbose)
				{
					Store.Trace("RENDER capture cls=" + GetType().Name + " rect=" + rect.Left + "," + rect.Top + " " + num + "x" + num2 + " ms=" + (Environment.TickCount - captureStart) + " rel=" + (Environment.TickCount - Program.ProcessStartTick));
				}
				return true;
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			return false;
		}
	}

	private System.Windows.Threading.DispatcherTimer backdropRefreshTimer;
	// 实时背景模糊循环（Apple 玻璃 LiveBlur）：~10fps 重捕背景并高质烘焙，
	// 小米玻璃柔光式动态效果。材质切走/窗口关闭即停，不残留占用。
	// 降本改造：重捕+烘焙全部移出 UI 线程（Task.Run），UI 线程只做换 ImageBrush；
	// 上一帧未完成时跳过本 tick（丢帧不排队）；大表面/软件渲染自动降级。
	private System.Windows.Threading.DispatcherTimer liveBlurTimer;

	private int liveFrames;

	private long liveTotalMs;

	// 后台烘焙在飞标记：true 时跳过 tick，杜绝后台任务堆积把低配机拖死。
	private bool liveBlurBusy;

	// 代际计数：材质切走/窗口关闭时自增，让在飞的旧结果作废（防过期底图错贴）。
	private int liveBlurGen;

	// 自动降级状态（诊断用）：大表面（≥3MP）或软件渲染时切静态式烘焙 + 5fps。
	private bool liveDegraded;

	// 实时模糊暂停钩子：形态过渡（展开/收起/尺寸自适应动画）期间子类可暂停高频重捕，
	// 避免把中间尺寸的窗口区域烘进底图再 Fill 拉伸（展开面板后面残留收起条画面的根源）。
	protected virtual bool PauseLiveBlur => false;

	// GlobalDragPaused: any widget drag pauses LiveBlur baking on ALL glass windows (no ghost bake during drag).
	internal static bool GlobalDragPaused;

	// Shape host hooks: IslandWindow v4 keeps every visual layer inside its own ShapeHost
	// (Canvas) and swaps one RoundedRect clip per frame; plain windows use false/null.
	protected virtual bool UseShapeHost => false;

	protected virtual System.Windows.Controls.Panel BackdropPanel => null;
	private void EnsureLiveBlur()
	{
		if (CurrentMaterial.LiveBlur)
		{
			if (liveBlurTimer == null)
			{
				liveBlurTimer = new System.Windows.Threading.DispatcherTimer
				{
					Interval = TimeSpan.FromMilliseconds(100.0)
				};
				liveBlurTimer.Tick += delegate
				{
					if (!IsVisible || GlassPercent == 0.0 || Width < 40.0 || Height < 40.0 || PauseLiveBlur || GlobalDragPaused || GameModeRules.Active)
					{
						return;
					}
					long tickStart = Environment.TickCount;
					// 直接重捕重烘（原来走 Backdrop→ScheduleBackdropRefresh 防抖路径，
					// 但 100ms tick 每次都重启 240ms 防抖计时器 → 重捕永远不触发，
					// 模糊滑杆 8-96px 全部无效。改为每帧直捕，约 10fps 真·实时）。
					// 降本：重捕+烘焙在后台线程完成，完成后回 UI 线程换图。
					TickLiveBlur();
					// 诊断：每 50 帧记录一次实时循环状态（帧数/平均耗时），
					// 用于排查"感觉没效果"时确认循环是否在跑。
					liveTotalMs += Environment.TickCount - tickStart;
					liveFrames++;
					if (liveFrames % 50 == 0)
					{
						Store.Trace("LIVE " + GetType().Name + " frames=" + liveFrames + " avgMs=" + (liveTotalMs / liveFrames) + " vis=" + IsVisible + " pct=" + GlassPercent + " bg=" + (cachedBackdrop != null) + " dg=" + liveDegraded);
					}
				};
			}
			if (!liveBlurTimer.IsEnabled)
			{
				Store.Trace("LIVE start cls=" + GetType().Name);
			}
			liveBlurTimer.Start();
		}
		else
		{
			if (liveBlurTimer != null && liveBlurTimer.IsEnabled)
			{
				Store.Trace("LIVE stop cls=" + GetType().Name + " frames=" + liveFrames);
			}
			liveBlurTimer?.Stop();
			// 作废在飞的后台烘焙结果，防止材质已切走还贴回旧底图。
			liveBlurGen++;
			liveBlurBusy = false;
		}
	}

	// 每 tick 触发一次：参数在 UI 线程就地快照（句柄/矩形/DPI/Margin 都是 UI 对象，
	// 不允许带进后台线程），重捕+烘焙丢到线程池，完成后回到 UI 线程换底图。
	private void TickLiveBlur()
	{
		if (GlassPercent == 0.0 || CurrentMaterial == null || !CurrentMaterial.LiveBlur)
		{
			liveBlurBusy = false;
			return;
		}
		if (liveBlurBusy)
		{
			return;
		}
		IntPtr hwnd;
		try
		{
			hwnd = new WindowInteropHelper(this).Handle;
		}
		catch (InvalidOperationException)
		{
			return;
		}
		if (!Native.GetWindowRect(hwnd, out Native.RECT rect) || rect.Right - rect.Left < 56 || rect.Bottom - rect.Top < 56)
		{
			return;
		}
		int dpi = Native.DpiOf(hwnd);
		System.Windows.Thickness margin = Root.Margin;
		bool light = LightTheme;
		double blur = MaterialBlur;
		double saturation = GlassMaterials.ClampSaturation(CurrentMaterial.Saturation);
		int tintArgb = GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb();
		long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
		// 自动降级：超大表面（≥3MP，如 4K 屏的大面板/跨屏 Dock）或软件渲染 →
		// 静态式烘焙（Bake 1/8 单模糊、无折射三件套）+ 5fps，CPU 开销降一个数量级。
		bool degraded = area >= 3000000L || SlowRender;
		if (degraded != liveDegraded)
		{
			liveDegraded = degraded;
			Store.Trace("LIVE tier cls=" + GetType().Name + " degraded=" + degraded + " area=" + area);
		}
		liveBlurTimer.Interval = TimeSpan.FromMilliseconds(degraded ? 200.0 : 100.0);
		liveBlurBusy = true;
		int gen = ++liveBlurGen;
		Task.Run(delegate
		{
			System.Windows.Media.Imaging.BitmapImage baked = LiveBlurBake(rect, dpi, margin, blur, saturation, tintArgb, degraded);
			try
			{
				Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(delegate
				{
					liveBlurBusy = false;
					if (gen != liveBlurGen || baked == null || !CurrentMaterial.LiveBlur || !IsVisible || PauseLiveBlur || GlobalDragPaused)
					{
						return;
					}
					cachedBackdrop = baked;
					backdropKey = BackdropKeyOfRect(rect, dpi, light, blur, saturation, live: true, tintArgb, CurrentMaterial.Kind);
					// 统一走 PresentBaked 虚入口：灵动岛覆写后 LiveBlur 帧与其他管线帧
					// 共用同一贴图裁决（材质签名/尺寸守卫/交叉淡化），一图到底。
					PresentBaked(baked);
				}));
			}
			catch (InvalidOperationException)
			{
				// 窗口已关闭、Dispatcher 停机：放弃本帧结果。
				liveBlurBusy = false;
			}
		});
	}

	// 后台烘焙（线程池执行，不碰任何 UI 对象）：捕获 + 烘焙 → 冻结的 BitmapImage。
	private System.Windows.Media.Imaging.BitmapImage LiveBlurBake(Native.RECT rect, int dpi, System.Windows.Thickness margin, double blur, double saturation, int tintArgb, bool degraded)
	{
		long bakeStart = Environment.TickCount;
		try
		{
			// 与 CaptureRegion 同源的 Root.Margin 换算（灵动岛吸附模式 Margin=(14,0,14,14)）。
			int ml = (int)Math.Round(margin.Left * dpi / 96.0);
			int mt = (int)Math.Round(margin.Top * dpi / 96.0);
			int mr = (int)Math.Round(margin.Right * dpi / 96.0);
			int mb = (int)Math.Round(margin.Bottom * dpi / 96.0);
			int num = Math.Max(1, rect.Right - rect.Left - ml - mr);
			int num2 = Math.Max(1, rect.Bottom - rect.Top - mt - mb);
			Native.RECT src = new Native.RECT
			{
				Left = rect.Left + ml,
				Top = rect.Top + mt,
				Right = rect.Left + ml + num,
				Bottom = rect.Top + mt + num2
			};
			// allowScreenBlt=false：实时帧禁止整屏兜底（本窗未隐藏，截屏会拍进自家玻璃
			// 逐帧叠加→颜色漂移增亮）。黑帧时本帧放弃、保留旧底图（冻结），
			// 区域/材质变化时由 ScheduleBackdropRefresh→CaptureBackdropAsync 隐藏本窗重截。
			Bitmap bitmap = GlassCapture.Acquire(src, out bool fromFile, false);
			if (bitmap == null)
			{
				return null;
			}
			using (bitmap)
			{
				System.Drawing.Color tint = System.Drawing.Color.FromArgb(tintArgb);
				System.Windows.Media.Imaging.BitmapImage baked = degraded ? GlassMaterials.Bake(bitmap, blur, blur / 8.0, saturation, tint) : GlassMaterials.BakeLive(bitmap, blur, blur / 4.0, saturation, tint);
				if (RenderDiagnostics.Verbose || (liveFrames > 0 && liveFrames % 100 == 0))
				{
					Store.Trace("LIVE bake cls=" + GetType().Name + " src=" + num + "x" + num2 + " blur=" + blur.ToString("0.#") + " sat=" + saturation.ToString("0.#") + " tint=" + tintArgb.ToString("X8") + " dg=" + degraded + " img=" + (baked != null ? baked.PixelWidth + "x" + baked.PixelHeight : "null") + " ms=" + (Environment.TickCount - bakeStart));
				}
				return baked;
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			return null;
		}
	}

	// 壁纸/显示器/DPI 变化后的重捕调度：合并连续广播，保持现有底图直到新图就绪。
	public void ScheduleBackdropRefresh(bool light, int delayMs = 1200)
	{
		if (GlassPercent == 0.0)
		{
			// 零玻璃层：无底图需求，直接丢弃刷新请求（无框组件被壁纸广播排队刷新的复活路径）。
			return;
		}
		if (backdropRefreshTimer == null)
		{
			backdropRefreshTimer = new System.Windows.Threading.DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs))
			};
			backdropRefreshTimer.Tick += delegate
			{
				backdropRefreshTimer.Stop();
				RecaptureBackdrop(LightTheme);
			};
		}
		backdropRefreshTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
		backdropRefreshTimer.Stop();
		backdropRefreshTimer.Start();
	}

	// 系统壁纸变更/桌面就绪后的重烘入口（DesktopReady 调用）：沿用窗口当前主题。
	internal void RefreshBackdropFromSystem()
	{
		ScheduleBackdropRefresh(LightTheme, 240);
	}

	// 可见状态下只尝试干净壁纸源。动态壁纸或 API 不可用时保留旧底图，绝不移窗或截取屏幕。
	public virtual void RecaptureBackdrop(bool light)
	{
		if (Width < 40.0 || Height < 40.0 || GlassPercent == 0.0)
		{
			cachedBackdrop = null;
			backdropKey = "";
			ReleaseBackdrop();
			return;
		}
		if (!IsVisible)
		{
			Backdrop(light);
			return;
		}
		try
		{
			IntPtr hwnd = new WindowInteropHelper(this).Handle;
			if (!Native.GetWindowRect(hwnd, out Native.RECT rect) || rect.Right - rect.Left < 56 || rect.Bottom - rect.Top < 56)
			{
				return;
			}
			// 后台烘焙：PrintWindow + BoxBlur 是 UI 线程重活（大面板一次数百毫秒）。
			// 同步执行会让窗口显示后正在拖动/移动鼠标的操作明显卡顿——
			// 控制中心打开 240ms 后恰逢本次防抖刷新，用户拖动窗口/移动鼠标会感到冻结。
			int dpi = Native.DpiOf(hwnd);
			CaptureBackdropAsync(rect, dpi, Root.Margin, LightTheme, MaterialBlur, GlassMaterials.ClampSaturation(CurrentMaterial.Saturation), CurrentMaterial.LiveBlur, GlassMaterials.TintColor(CurrentMaterial, LightTheme).ToArgb(), CurrentMaterial.Kind);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}



	// Solid tint backdrop for dynamic wallpaper: light rgba(255,255,255,0.35) /
	// dark rgba(20,22,26,0.5). Alpha is pre-compensated for the backdrop layer
	// opacity (light 0.8 / dark 0.66) so the effective blend matches the spec.
	private System.Windows.Media.Imaging.BitmapImage TintBackdrop()
	{
		byte r = (byte)(LightTheme ? 255 : 20);
		byte g = (byte)(LightTheme ? 255 : 22);
		byte b = (byte)(LightTheme ? 255 : 26);
		byte a = (byte)(LightTheme ? 112 : 193);
		byte[] px = new byte[] { b, g, r, a };
		System.Windows.Media.Imaging.BitmapSource src = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96.0, 96.0, System.Windows.Media.PixelFormats.Bgra32, null, px, 4);
		System.Windows.Media.Imaging.PngBitmapEncoder enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
		enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
		System.IO.MemoryStream ms = new System.IO.MemoryStream();
		enc.Save(ms);
		ms.Position = 0;
		System.Windows.Media.Imaging.BitmapImage bi = new System.Windows.Media.Imaging.BitmapImage();
		bi.BeginInit();
		bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
		bi.StreamSource = ms;
		bi.EndInit();
		bi.Freeze();
		return bi;
	}	private void AddBackdrop(BitmapImage bitmapImage)
	{
		if (GlassPercent == 0.0)
		{
			// 后台烘焙结果回来时玻璃已关（如组件切无框）：不贴图。
			return;
		}
		Border element = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "backdrop" && b.Child is Border);
		if (element != null && element.Child is Border existing)
		{
			Geometry existingClip = BackdropClip();
			double targetOpacity = (CurrentMaterial.LiveBlur ? 1.0 : (LightTheme ? 0.8 : 0.66));
			ImageBrush nb = new ImageBrush(bitmapImage) { Stretch = Stretch.Fill };
			if (CurrentMaterial.LiveBlur)
			{
				// live 高频帧（10fps）直接换图：交叉淡化会把每 100ms 的新帧叠成拖影，
				// 且动画永远追不上帧率。交叉淡化只用于低频硬切换（展开/收起/区域变化）。
				existing.Background = nb;
				existing.CornerRadius = Surface.CornerRadius;
				existing.Opacity = targetOpacity;
				existing.Clip = existingClip;
				element.Clip = existingClip;
				BindLayerToSurface(existing);
				BindLayerToSurface(element);
				element.Opacity = (GlassPercent == 0.0 ? 0.0 : GlassPercent / 100.0);
				foreach (Border duplicate in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop" && b != element).ToList())
				{
					Root.Children.Remove(duplicate);
				}
				return;
			}
			// 交叉淡化：新底图以 overlay 淡入（300ms），完成后替换主层并移除 overlay——
			// 禁止硬切贴层（展开/收起/区域变化时"先旧后新"闪层的根源）。
			Border ov = new Border
			{
				CornerRadius = Surface.CornerRadius,
				Background = nb,
				Opacity = 0.0,
				Clip = existingClip,
				IsHitTestVisible = false,
				Tag = "backdrop-fade"
			};
			foreach (Border stale in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop-fade").ToList())
			{
				Root.Children.Remove(stale);
			}
			int wrapperIdx = Root.Children.IndexOf(element);
			Root.Children.Insert(wrapperIdx < 0 ? 0 : wrapperIdx + 1, ov);
			BindLayerToSurface(ov);
			System.Windows.Media.Animation.DoubleAnimation fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(300.0))
			{
				EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
			};
			fadeIn.Completed += delegate
			{
				try
				{
					if (!Root.Children.Contains(element))
					{
						return;
					}
					existing.Background = nb;
					existing.Opacity = targetOpacity;
					Root.Children.Remove(ov);
				}
				catch
				{
				}
			};
			ov.BeginAnimation(OpacityProperty, fadeIn);
			existing.CornerRadius = Surface.CornerRadius;
			existing.Opacity = targetOpacity;
			existing.Clip = existingClip;
			element.Clip = existingClip;
			BindLayerToSurface(existing);
			BindLayerToSurface(element);
			element.Opacity = (GlassPercent == 0.0 ? 0.0 : (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0));
			foreach (Border duplicate in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop" && b != element).ToList())
			{
				Root.Children.Remove(duplicate);
			}
			return;
		}
		RemoveBackdropBorders();
		Border border = new Border
		{
			Tag = "backdrop",
			CornerRadius = Surface.CornerRadius,
			Background = new ImageBrush(bitmapImage)
			{
				Stretch = Stretch.Fill
			},
			Opacity = 0.0
		};
		// 模糊已烘进底图（见 CaptureRegion），运行时不再挂 BlurEffect。
		border.Clip = BackdropClip();
		Border wrapper = new Border
		{
			Tag = "backdrop",
			Clip = border.Clip,
			Child = border,
			Opacity = (GlassPercent == 0.0 ? 0.0 : (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0))
		};
		BindLayerToSurface(border);
		BindLayerToSurface(wrapper);
		Root.Children.Insert(0, wrapper);
		// 首贴淡入（纯填充→底图的硬切同样会闪层）。
		border.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, (CurrentMaterial.LiveBlur ? 1.0 : (LightTheme ? 0.8 : 0.66)), TimeSpan.FromMilliseconds(300.0))
		{
			EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
		});
	}

	// 底图/材质层统一的显示裁剪区：与捕获源区同源（Root.Margin 内容区），
	// 四角独立圆角（灵动岛吸附模式上下圆角不同）。
	protected Geometry BackdropClip()
	{
		try
		{
			// 三层同几何：以 Surface 实际矩形为唯一来源（不再按窗口 Width/Height/Margin 推算），
			// backdrop/material 的尺寸与裁切永远与 Surface 严丝合缝。
			double w = (!double.IsNaN(Surface.ActualWidth) && Surface.ActualWidth > 0.0)
				? Surface.ActualWidth
				: Math.Max(1.0, Width - Root.Margin.Left - Root.Margin.Right);
			double h = (!double.IsNaN(Surface.ActualHeight) && Surface.ActualHeight > 0.0)
				? Surface.ActualHeight
				: Math.Max(1.0, Height - Root.Margin.Top - Root.Margin.Bottom);
			if (double.IsNaN(w) || double.IsInfinity(w) || double.IsNaN(h) || double.IsInfinity(h) || w <= 0.0 || h <= 0.0)
			{
				return null;
			}
			CornerRadius c = Surface.CornerRadius;
			return IslandChrome.RoundedRect(w, h, c.TopLeft, c.TopRight, c.BottomRight, c.BottomLeft);
		}
		catch
		{
			return null;
		}
	}

	protected void RefreshBackdropStyle()
	{
		Geometry clip = BackdropClip();
		foreach (Border item in from b in Root.Children.OfType<Border>()
			where b.Tag as string == "backdrop"
			select b)
		{
			// 兜底：确保任意路径创建的底图层都锁定到 Surface 矩形（绑定幂等）。
			BindLayerToSurface(item);
			item.Clip = clip;
			if (item.Child is Border border)
			{
				BindLayerToSurface(border);
				border.Clip = clip;
				border.CornerRadius = Surface.CornerRadius;
				// LiveBlur（Apple 玻璃）底图不透明：烘焙图本身已是完整玻璃外观（模糊+染色），
				// 半透明会让壁纸细节直透——"壁纸原图贴满面板、底图没糊"的观感根源。
				border.Opacity = (CurrentMaterial.LiveBlur ? 1.0 : (LightTheme ? 0.8 : 0.66));
			}
		}
		// 材质层（gloss/grain）同步裁剪：Border 的 CornerRadius 不会裁剪其背景内容，
		// 圆角外的直角纹理残影也是"污点"来源之一。
		Border mat = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "material");
		if (mat != null)
		{
			BindLayerToSurface(mat);
			mat.Clip = BackdropClip();
		}
	}

	protected void ReleaseBackdrop()
	{
		(from b in Root.Children.OfType<Border>()
			where b.Tag as string == "backdrop"
			select b).ToList().ForEach((Border b) =>
		{
			Root.Children.Remove(b);
		});
	}

	public void SetGlassOpacity(double percent)
	{
		GlassPercent = LayoutRules.GlassOpacity(percent);
		string sig = MaterialSig(CurrentMaterial);
		bool materialChanged = !glassApplied || sig != materialSig;
		// 零玻璃层：Surface/backdrop/material 三层全隐（无框组件如律动的最终防线——
		// 任何刷新路径都不能让它们复活）。放在短路判断之前，每次调用都强制同步。
		System.Windows.Visibility glassVis = (GlassPercent == 0.0 ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible);
		Surface.Visibility = glassVis;
		foreach (Border b0 in Root.Children.OfType<Border>().Where((Border b) => b.Tag as string == "backdrop").ToList())
		{
			b0.Visibility = glassVis;
		}
		Border mat0 = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "material");
		if (mat0 != null)
		{
			mat0.Visibility = glassVis;
		}
		if (!materialChanged && Math.Abs(GlassPercent - lastGlassPercent) < 0.001)
		{
			return;
		}
		lastGlassPercent = GlassPercent;
		if (materialChanged)
		{
			materialSig = sig;
			glassApplied = true;
		}
		if (surfaceShadow == null)
		{
			surfaceShadow = BuildShadow(1.0);
		}
		Surface.Background = GlassMaterials.Fill(CurrentMaterial, LightTheme, GlassPercent, AccentForFill);
		Surface.BorderBrush = ((GlassPercent == 0.0) ? System.Windows.Media.Brushes.Transparent : Polish.Line(LightTheme));
		Surface.Effect = ((GlassPercent == 0.0 || !CurrentMaterial.Shadow || SlowRender) ? null : surfaceShadow);
		foreach (Border item in from b in Root.Children.OfType<Border>()
			where b.Tag as string == "backdrop"
			select b)
		{
			item.Opacity = (GlassPercent == 0.0 ? 0.0 : (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0));
		}
		Border border = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "material");
		if (border == null)
		{
			border = new Border
			{
				Tag = "material",
				IsHitTestVisible = false
			};
			BindLayerToSurface(border);
			Root.Children.Insert(Math.Min(1, Root.Children.Count), border);
		}
		border.Visibility = glassVis;
		border.CornerRadius = Surface.CornerRadius;
		// 材质层裁剪：圆角外的直角 gloss/grain 纹理残影是"污点"来源之一
		border.Clip = BackdropClip();
		// 材质层（高光/发丝/柔光）与底图同随窗口透明度缩放：透明度 100% 时玻璃全隐，
		// 否则会出现"透明窗口上浮着白色高光边"的脏点。
		border.Opacity = (GlassPercent == 0.0 ? 0.0 : (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0));
		if (!materialChanged && border.Child != null)
		{
			return;
		}
		Grid grid = (Grid)(border.Child = new Grid());
		// 材质规范 v1：Gloss 高光定义域 0.06–0.12（越界值 clamp 到上限）。
		if (CurrentMaterial.Gloss > 0.0)
		{
			double gloss = Math.Min(0.12, CurrentMaterial.Gloss);
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Background = new LinearGradientBrush(System.Windows.Media.Color.FromArgb((byte)Math.Round(gloss * 90.0), byte.MaxValue, byte.MaxValue, byte.MaxValue), Colors.Transparent, 90.0)
			});
		}
		// 材质规范 v1：Grain 噪点 0——材质层不再叠噪点纹理（GlassMaterials.Grain 保留供数据兼容，
		// 渲染管线禁用：任何刷新路径都不得让噪点复活）。
		// Apple 玻璃镜面高光：顶部 3px 三层高光带（强光→柔光渐隐）+ 底部 1px 弱反光，
		// 模拟玻璃厚度与边缘聚光（Apple 双方向 CASDFHighlightLayer 思路）
		if (CurrentMaterial.Specular)
		{
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Height = 3.0,
				VerticalAlignment = VerticalAlignment.Top,
				Background = new LinearGradientBrush(new GradientStopCollection
				{
				new GradientStop(System.Windows.Media.Color.FromArgb((byte)(CurrentMaterial.LiveBlur ? 56 : 40), byte.MaxValue, byte.MaxValue, byte.MaxValue), 0.0),
				new GradientStop(System.Windows.Media.Color.FromArgb((byte)(CurrentMaterial.LiveBlur ? 26 : 20), byte.MaxValue, byte.MaxValue, byte.MaxValue), 0.55),
				new GradientStop(System.Windows.Media.Color.FromArgb((byte)(CurrentMaterial.LiveBlur ? 10 : 8), byte.MaxValue, byte.MaxValue, byte.MaxValue), 1.0)
				}, 90.0)
			});
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Height = 1.0,
				VerticalAlignment = VerticalAlignment.Bottom,
				Background = new LinearGradientBrush(Colors.Transparent, System.Windows.Media.Color.FromArgb((byte)(CurrentMaterial.LiveBlur ? 22 : 15), byte.MaxValue, byte.MaxValue, byte.MaxValue), 90.0)
			});
		}
		// 材质规范 v1：发丝边 1px 只描一圈——Surface.BorderBrush（Polish.Line）就是唯一发丝边；
		// 材质层不再叠第二圈内描边（旧 Hairline 分支删除，防止双描边）。
		// Apple 玻璃柔光层：70° 右上定向柔光（模拟液体玻璃的定向光源），
		// 四段渐变 22/16/10/4 从右上到左下渐隐。
		if (CurrentMaterial.LiveBlur)
		{
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Background = new LinearGradientBrush(new GradientStopCollection
				{
					new GradientStop(System.Windows.Media.Color.FromArgb(22, byte.MaxValue, byte.MaxValue, byte.MaxValue), 0.0),
					new GradientStop(System.Windows.Media.Color.FromArgb(16, byte.MaxValue, byte.MaxValue, byte.MaxValue), 0.35),
					new GradientStop(System.Windows.Media.Color.FromArgb(10, byte.MaxValue, byte.MaxValue, byte.MaxValue), 0.62),
					new GradientStop(System.Windows.Media.Color.FromArgb(4, byte.MaxValue, byte.MaxValue, byte.MaxValue), 1.0)
				}, 70.0)
			});
			// 玻璃厚度内阴影（Apple contour）：底部 1px 暗线 + 左右 1px 弱暗线，
			// 让玻璃边缘有"厚度收口"，而不是一片平色。深色主题暗线用纯黑，浅色用深灰。
			System.Windows.Media.Color innerShadow = System.Windows.Media.Color.FromArgb((byte)(LightTheme ? 28 : 34), (byte)(LightTheme ? 20 : 0), (byte)(LightTheme ? 24 : 0), (byte)(LightTheme ? 30 : 0));
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Height = 1.0,
				VerticalAlignment = VerticalAlignment.Bottom,
				Background = new SolidColorBrush(innerShadow)
			});
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Width = 1.0,
				HorizontalAlignment = HorizontalAlignment.Left,
				Background = new LinearGradientBrush(System.Windows.Media.Color.FromArgb((byte)Math.Max(0, (int)innerShadow.A - 22), innerShadow.R, innerShadow.G, innerShadow.B), Colors.Transparent, 0.0)
			});
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Width = 1.0,
				HorizontalAlignment = HorizontalAlignment.Right,
				Background = new LinearGradientBrush(Colors.Transparent, System.Windows.Media.Color.FromArgb((byte)Math.Max(0, (int)innerShadow.A - 22), innerShadow.R, innerShadow.G, innerShadow.B), 0.0)
			});
		}
	}

	// 子窗口动画期间临时摘掉软渲染阴影（DropShadowEffect 每帧 CPU 模糊整窗代价极高，是划动
	// 掉帧的最大来源），收敛后恢复；条件与 SetGlassOpacity 中 Surface.Effect 的判定保持一致。
	protected void ApplySurfaceShadow(bool on)
	{
		Surface.Effect = ((on && GlassPercent > 0.0 && CurrentMaterial.Shadow && !SlowRender) ? surfaceShadow : null);
	}

	// 统一圆角下发：大面板/组件/Dock 共用 Dock.Radius。改圆角必须同步 Surface、底图层
	// 与材质层的裁剪，否则圆角外会残留直角玻璃/纹理残影（A2）。
	public void SetSurfaceRadius(double radius)
	{
		Surface.CornerRadius = new CornerRadius(radius);
		// 材质层圆角与 Surface 同帧同步（RefreshBackdropStyle 已同步底图/材质层裁切）。
		Border mat = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "material");
		if (mat != null)
		{
			mat.CornerRadius = Surface.CornerRadius;
		}
		RefreshBackdropStyle();
		TraceLayerRects("radius");
	}

	// 三层逐像素对齐：backdrop/material 层与 Surface 共用同一矩形（尺寸、Margin/左上偏移
	// 全部跟随 Surface），裁切几何也基于同一尺寸——禁止只对尺寸不对位置造成错位露边。
	// 布局系统会自动跟随 Surface 尺寸变化，杜绝"窗口尺寸变了但 Clip 几何过期"的方框残留。
	protected void BindLayerToSurface(FrameworkElement el)
	{
		// 不绑定 Width/Height 到 Surface.ActualWidth/ActualHeight：Actual* 在 Surface 完成
		// Arrange 之后才更新，绑定的图层永远慢一个布局节拍——动画途中（收起/展开/宽度自适应）
		// 会让底图/材质层比玻璃层少 1~N px，落位后也可能残留 1px 短边（LAYERS 日志可见
		// surface 626 / backdrop 625）。改为同一槽位拉伸：Surface 与各图层都是 Root 的同级
		// 子元素、共用同一 Margin，同一次 Arrange 得到逐像素相同的矩形（不变量1）。
		el.ClearValue(WidthProperty);
		el.ClearValue(HeightProperty);
		el.SetBinding(MarginProperty, new System.Windows.Data.Binding("Margin")
		{
			Source = Surface,
			Mode = System.Windows.Data.BindingMode.OneWay
		});
		// Surface 的缩放/平移走 RenderTransform（岛收起动画、宽度自适应）：三层必须同步，
		// 否则 material/backdrop 停原位、玻璃层已偏移（收起态右半截玻璃短一截的根因）。
		el.SetBinding(RenderTransformProperty, new System.Windows.Data.Binding("RenderTransform")
		{
			Source = Surface,
			Mode = System.Windows.Data.BindingMode.OneWay
		});
		el.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
		el.VerticalAlignment = System.Windows.VerticalAlignment.Stretch;
	}

	// 三层实际矩形与裁切 bounds 诊断：圆角拖动/展开收起后各打一次，用于对齐验收。
	protected void TraceLayerRects(string tag)
	{
		try
		{
			System.Windows.Point sp = Surface.TranslatePoint(new System.Windows.Point(0.0, 0.0), Root);
			string line = "LAYERS " + tag + " " + GetType().Name
				+ " surface=" + sp.X.ToString("0.#") + "," + sp.Y.ToString("0.#") + " " + Surface.ActualWidth.ToString("0.#") + "x" + Surface.ActualHeight.ToString("0.#");
			foreach (Border b in Root.Children.OfType<Border>().Where((Border bb) => bb.Tag as string == "backdrop" || bb.Tag as string == "material"))
			{
				System.Windows.Point p = b.TranslatePoint(new System.Windows.Point(0.0, 0.0), Root);
				line += " " + b.Tag + "=" + p.X.ToString("0.#") + "," + p.Y.ToString("0.#") + " " + b.ActualWidth.ToString("0.#") + "x" + b.ActualHeight.ToString("0.#");
			}
			Geometry g = BackdropClip();
			if (g != null)
			{
				line += " clip=" + g.Bounds.X.ToString("0.#") + "," + g.Bounds.Y.ToString("0.#") + " " + g.Bounds.Width.ToString("0.#") + "x" + g.Bounds.Height.ToString("0.#");
			}
			// 四角圆角直出：TopGap=0 吸附验收要求 tl/tr=0，日志即可核对四层同几何。
			if (Surface is Border srfB)
			{
				line += " radii=" + srfB.CornerRadius.TopLeft.ToString("0.#") + "," + srfB.CornerRadius.TopRight.ToString("0.#") + "," + srfB.CornerRadius.BottomRight.ToString("0.#") + "," + srfB.CornerRadius.BottomLeft.ToString("0.#");
			}
			Store.Trace(line);
		}
		catch
		{
		}
	}

	protected virtual void AnimateOpen()
	{
		BeginAnimation(UIElement.OpacityProperty, null);
		Root.RenderTransform = Transform.Identity;
		if (!MotionEnabled)
		{
			Opacity = 1.0;
			return;
		}
		double level = Math.Max(0.15, MotionLevel);
		// 统一入场：从左上方朝右下方滑入归位 + 淡入，单一方向、同时长同缓动，
		// 与面板内容/切页动画同语言，避免多方向叠加造成的"闪"与不一致感
		TranslateTransform translateTransform = new TranslateTransform(-30.0 * level, -20.0 * level);
		Root.RenderTransform = translateTransform;
		TimeSpan duration = TimeSpan.FromMilliseconds(240.0);
		CubicEase easing = new CubicEase
		{
			EasingMode = EasingMode.EaseOut
		};
		// 动画起始值同步落位：先置 0 再挂动画，避免 Show 首帧以 Opacity=1 完整显示造成"闪一下"
		Opacity = 0.0;
		BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, duration)
		{
			EasingFunction = easing
		});
		DoubleAnimation slideXAnimation = new DoubleAnimation(0.0, duration)
		{
			EasingFunction = easing
		};
		DoubleAnimation slideYAnimation = new DoubleAnimation(0.0, duration)
		{
			EasingFunction = easing
		};
		translateTransform.BeginAnimation(TranslateTransform.XProperty, slideXAnimation);
		translateTransform.BeginAnimation(TranslateTransform.YProperty, slideYAnimation);
	}
}
