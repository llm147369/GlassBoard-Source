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

	// Èí¼şäÖÈ¾£¨RenderCapability.Tier < 2£©Ê±Õû´°ÒõÓ°/±³¾°Ä£ºı¼«¹ó£¬×Ô¶¯½µ¼¶±£Ö¤¶¯»­Á÷³©
	private static readonly bool SlowRender = (RenderCapability.Tier >> 16) < 2;

	// ÒõÓ°Ğ§¹ûÊµÀı¸´ÓÃ£ºÃ¿´Î´ò¿ªÃæ°å²»ÔÙÖØ½¨ Effect£¨ÖØ½¨»áÇ¿ÖÆÕû´°ÖØĞÂÕ¤¸ñ»¯£¬Ôì³ÉÊ×Ö¡¿¨¶Ù£©
	private DropShadowEffect surfaceShadow;

	// ²ÄÖÊ¹æ·¶ v1£ºÒõÓ°²ÎÊıÎ¨Ò»À´Ô´£¨GlassWindow Óë IslandChrome ¹²ÓÃ£¬½ûÖ¹¸÷Ğ´Ò»·İ£©¡£
	// ÉÏÏŞ BlurRadius¡Ü12 / ShadowDepth¡Ü4 / Opacity¡Ü0.32£¬·½ÏòÏòÏÂÎªÖ÷£»
	// ÔÚ Root 14px ±ß¾àÄÚË¥¼õµ½Áã£¨¦Ò¡Ö4 ¡ú 2¦Ò=8£¬Æ«ÒÆ 4£¬ÏòÏÂ×î´ó 12px£©£¬²»±»´°¿Ú±ßÔµ½Ø³ÉÖ±±ß¿ò¡£
	// strength Îª»¬¸ËÇ¿¶È 0¨C1£¨IslandChrome ´«Èë£©£¬GlassWindow ×ÔÉíºã 1¡£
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

	// Win11 DWM »á¸øËùÓĞ¶¥²ã´°¿ÚÇ¿ÖÆ¼Ó 8px Ô²½Ç£¨DWMWA_WINDOW_CORNER_PREFERENCE=33 Ä¬ÈÏ
	// DWMWCP_ROUND£©¡£²£Á§´°¿ÚÈ«²¿×Ô»æÔ²½Ç£¨Surface.CornerRadius + ËÄ²ã²ÃÇĞ£©£¬DWM Ô²½Ç»á
	// °Ñ TopGap=0 Îü¸½Ì¬µÄÖ±½Ç¶¥½ÇÖØĞÂ²Ã³ÉÔ²½ÇÈ±¿Ú£¨Í¸³ö±ÚÖ½£©¡ª¡ªÏÔÊ½ÇëÇó DONOTROUND¡£
	// Win10£¨ÎŞ´ËÊôĞÔ£©µ÷ÓÃÊ§°Ü£¬ºöÂÔ¼´¿É¡£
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

	// Ö÷¶¯Òş²ØµÄÍ¨ĞĞÖ¤£ºÓÎÏ·Ä£Ê½µÈÖ÷¶¯ Hide() Ç°ÏÈÖÃÎ»£»Íâ²¿¹ã²¥£¨ÏÔÊ¾×ÀÃæµÈ£©Òı·¢µÄ
	// WM_SHOWWINDOW(hide) Ã»ÓĞÍ¨ĞĞÖ¤Ò»ÂÉÀ¹½Ø£¬·ÀÖ¹ Dock/×é¼ş±»ÏµÍ³²Øµô¡£
	internal bool ExternalHideAllowed;

	// ´°¿ÚÕıÔÚ¹Ø±Õ£¨Close Á÷³Ì»áÏÈ×ß WM_SHOWWINDOW(hide)£©£»´Ë×´Ì¬ÏÂÍâ²¿Òş²ØÀ¹½Ø·ÅĞĞ£¬
	// ·ñÔò¿ØÖÆÖĞĞÄÕâÀà¡°¹Ø±Õ¼´Ïú»Ù¡±µÄÃæ°å»á¹Ø²»µô¡£
	private bool windowClosing;

	internal void HideWithConsent()
	{
		ExternalHideAllowed = true;
		Hide();
	}

	protected double MotionLevel = 1.0;

	// ²ÄÖÊ¹æ·¶ v1£ººæ±ºÄ£ºı¶¨ÒåÓò 28¨C36£¨µ×Í¼ºæ±ºÊ±Ò»´ÎĞÔÄ£ºı£¬ÔËĞĞÊ±²»¹Ò BlurEffect£©¡£
	protected double BlurRadius = 32.0;

	protected double EdgeStrength = 1.0;

	protected MaterialOptions CurrentMaterial = new MaterialOptions();

	protected int AccentIndex;

	// ±³¾°Ìî³äÊÇ·ñ²ôÈëÇ¿µ÷É«£¨12% »ìÉ«£©£ºDock / ´óÃæ°å / ×é¼ş±³¾°¾ù²»²ôÉ«£¨Í³Ò»Ä£Ê½ÏÂÈı´¦Íâ¹ÛÒ»ÖÂ£©£¬
	// Ç¿µ÷É«Ö»ÓÃÓÚÎÄ×Ö¡¢Í¼±êÓë´óÃæ°åÄÚ½çÃæÔªËØ
	protected virtual int AccentForFill => AccentIndex;

	protected double MaterialBlur
	{
		get
		{
			// ²ÄÖÊ¹æ·¶ v1£ºÈÎÒâÂ·¾¶µÄºæ±ºÄ£ºı°ë¾¶ÊÕÁ²µ½¶¨ÒåÓò 28¨C36
			// £¨Apple Ô¤Éè BlurOverride Ô½½çÖµ¡¢ÖÖÀà¡Á´°¿ÚÄ¬ÈÏ¼ÆËãÒ»ÂÉ clamp£©¡£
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

	// ±íÃæÊµ¼ÊÊÇÉîÉ«Ê±£¨ÉîÉ«Ö÷Ìâ£¬»òÇ³É«Ö÷ÌâÏÂ²ÄÖÊ tint ÎªÉîÉ«µ÷£©£¬ÎÄ×Ö±ØĞëÇĞÇ³É«£¬
	// ·ñÔòÉîÉ« tint Ñ¹µ×ºóÉîÉ«ÎÄ×Ö²»¿É¶Á£¨A6£ºĞŞ¸´ Å¨ÓôÉîÉ« µÈÉî tint ²ÄÖÊ·¢»Ò·¢°µ£©¡£
	protected bool DarkSurface => GlassMaterials.DarkSurface(CurrentMaterial, LightTheme);

	// ¸ßÆµ·ÃÎÊµÄÎÄ×Ö»­Ë¢£º»º´æ + Freeze£¨¶³½áºóÃâÃ¿Ö¡ÖØĞÂĞ£Ñé/¿ËÂ¡£¬¶¯»­ÆÚÉÙ×ßÁ½´Î·ÖÅäÓë
	// ¶³½áÌ¬»­Ë¢¿ÉÖ±½ÓÉÏäÖÈ¾Í¨µÀ£»½öÓÃÓÚ Foreground/CaretBrush µÈ¾²Ì¬ÓÃÍ¾£¬¾ø²»¶¯»­£©¡£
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
		CurrentMaterial = material.Copy();
		SetGlassOpacity(GlassPercent);
		RefreshBackdropStyle();
		// Ä£ºı³Ì¶È±ä»¯ ¡ú ÒÑºæ±ºµÄµ×Í¼ĞèÒª°´ĞÂ°ë¾¶ÖØºæ¡£ÓĞ¸É¾»Ô´Í¼Ê±×ß·À¶¶ÖØºæ±º
		// £¨²»Òş²Ø´°¿Ú¡¢¾Éµ×Í¼±£³ÖÏÔÊ¾Ö±µ½ĞÂÍ¼¾ÍĞ÷£¬²»±äÁ¿7£©£»ÎŞÔ´Í¼²Å´¥·¢Ò»´ÎÒş²ØÊ½²¶»ñ¡£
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

	protected override void OnClosed(EventArgs e)
	{
		// ´°¿ÚÏú»Ù¼´ÊÍ·ÅÊµÊ±Ä£ºıÑ­»·£¨²ÄÖÊÇĞ»»Ê± SetMaterial Ò²»áÍ££©
		liveBlurTimer?.Stop();
		liveBlurTimer = null;
		base.OnClosed(e);
	}

	protected static ControlTemplate GripTemplate(bool corner = false)
	{
		FrameworkElementFactory frameworkElementFactory = new FrameworkElementFactory(corner ? typeof(TextBlock) : typeof(Border));
		if (corner)
		{
			frameworkElementFactory.SetValue(TextBlock.TextProperty, "¨");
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
		// È«¾Ö½çÃæ×ÖÌå£¨Æ»·½ÓÅÏÈ ¡ú ÄÚÖÃ MiSans ¡ú ÑÅºÚ¶µµ×£©
		Polish.ApplyFont(this);
		// Í¸Ã÷´°¿ÚÏÂ WPF ½ûÓÃ ClearType£¨ÍË»¯»Ò¶È¿¹¾â³İ£©£ºÈ«´°¿ÚÇĞµ½ Display ÏñËØ¶ÔÆë
		// ÎÄ±¾Ä£Ê½ + ²¼¾ÖÕûÊıÉáÈë£¬Ğ¡×ÖºÅÎÄ×Ö²»·¢Ğé¡¢ÎŞÏñËØ¾â³İ¸Ğ¡£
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
			// Win11 ¶¥½ÇÔ²½Ç£ºÍ¸Ã÷²£Á§´°È«²¿×Ô»æÔ²½Ç£¬½ûÖ¹ DWM Ç¿ÖÆÔ²½Ç²ÃÇĞ
			//£¨TopGap=0 Îü¸½Ì¬¶¥½Ç±» DWM ²ÃÔ² = ¶¥½ÇÔ²½ÇÍ¸³ö±ÚÖ½µÄ¸ùÒò£©¡£
			DisableDwmCornerRounding();
			if (this is DockWindow || this is WidgetWindow || this is BoardWindow || this is ControlCenterWindow)
			{
				DesktopWindowPolicy.Apply(this);
			}
			// ´°¿ÚÉúÃüÖÜÆÚÕï¶Ï£º¼ÇÂ¼Ê×´Î¾ä±ú´´½¨µÄÏà¶ÔÊ±¿Ì£¬ÓÃÓÚ¶ÔÕÕºÚÆÁ·¢ÉúÇ°µÄ²Ù×÷Ê±Ğò¡£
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
			// ÆÁ±Î¡¸ÏÔÊ¾×ÀÃæ¡¹µÄ×îĞ¡»¯¹ã²¥£ºDock Óë×é¼ş±£³Ö¿É¼û£¨ÓëÏµÍ³ÈÎÎñÀ¸Í¬µÈ´ıÓö£©¡£
			// ²»Ğ£Ñé lParam£º¼üÅÌ´¥·¢£¨Win+D / Win+M£©Ê± lParam=0£¬µã»÷ÈÎÎñÀ¸ÓÒ²à
			// ¡¸ÏÔÊ¾×ÀÃæ¡¹ÊúÌõ´¥·¢Ê± lParam ÎªÊó±ê×ø±ê¡ª¡ªÁ½ÖÖ¶¼ÒªÀ¹£¬ÇÒ±¾´°¿ÚÃ»ÓĞ
			// ×îĞ¡»¯°´Å¥£¬ÈÎºÎÍâ²¿ SC_MINIMIZE ¶¼ÊÇ¹ã²¥¶ø·ÇÓÃ»§Ö÷¶¯²Ù×÷¡£
			HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
			{
				if (msg == 274 && ((wp.ToInt64() & 0xFFF0) == 0xF020))
				{
					handled = true;
					return IntPtr.Zero;
				}
				// À¹½ØÍâ²¿Òş²Ø£ºÏÔÊ¾×ÀÃæÈôÒÔ ShowWindow(SW_HIDE) ·½Ê½ÊÕÆğ¹¤¾ß´°¿Ú
				// £¨toolwindow ²»²ÎÓë×îĞ¡»¯Á÷³Ì£©£¬»áÔÚ WM_SHOWWINDOW(wParam=0) ³öÏÖ¡£
				// Ö»ÓĞ´øÍ¨ĞĞÖ¤µÄÖ÷¶¯ Hide()£¨ÓÎÏ·Ä£Ê½µÈ£©·ÅĞĞ£¬ÆäÓàÒ»ÂÉÀ¹ÏÂ¡£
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
				// ±ÚÖ½ÇĞ»»£¨SPI_SETDESKWALLPAPER ¹ã²¥£¬º¬ Wallpaper Engine ÇĞ»»³¡¾°/±ÚÖ½£©¡¢
				// ÏÔÊ¾Æ÷±ä»¯¡¢DPI ±ä»¯ ¡ú ±³¾°»º´æÊ§Ğ§²¢ÑÓ³ÙÖØ²¶£¬±ÜÃâ Dock ÉÏ²ĞÁô¾É±ÚÖ½µ×Í¼¡£
				if (msg == 0x001A && wp.ToInt64() == 0x14)
				{
					Store.Trace("RENDER wallpaper change ¡ú backdrop refresh");
					ScheduleBackdropRefresh(LightTheme);
				}
				else if (msg == 0x007E)
				{
					Store.Trace("RENDER display change ¡ú backdrop refresh");
					ScheduleBackdropRefresh(LightTheme);
				}
				else if (msg == 0x02E0)
				{
					Store.Trace("RENDER dpi change ¡ú backdrop refresh");
					ScheduleBackdropRefresh(LightTheme);
				}
				return IntPtr.Zero;
			});
		};
		StateChanged += (object s, EventArgs e) =>
		{
			// ¶µµ×£ºÈôÏÔÊ¾×ÀÃæÈÔÒÔÆäËûÍ¾¾¶×îĞ¡»¯±¾´°¿Ú£¬Á¢¼´»¹Ô­£¨Dock/×é¼şÎŞ×îĞ¡»¯ĞèÇó£©¡£
			// ×¢Òâ²»ÄÜ¼Ó IsVisible ÅĞ¶Ï¡ª¡ªWPF ÖĞ×îĞ¡»¯×´Ì¬µÄ´°¿Ú IsVisible ºãÎª false£¬
			// ¼ÓÁË¸ÃÌõ¼şÕâ¶Î¶µµ×¾ÍÊÇËÀ´úÂë£¨ÕıÊÇ´ËÇ° Win+D ÈÔÈ»Ê§Ğ§µÄÔ­Òò£©¡£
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
		// Áã²£Á§²ãÖ±½Ó·µ»Ø£ºÎŞ¿ò×é¼ş²»²¶»ñ¡¢²»ºæ±º¡¢²»ÏÔÊ¾µ×Í¼£¬ÈÎºÎË¢ĞÂÂ·¾¶²»Ğí¸´»î¡£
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
			// ç›´æ¥ç»™ Surface å¡«çº¯è‰²åŠé€æ˜ï¼Œä¸åˆ å±‚ã€ä¸æ·¡å…¥ã€ä¸é‡å»ºï¼Œæœç»ç«äº‰
			Surface.Background = new SolidColorBrush(
				LightTheme ? System.Windows.Media.Color.FromArgb(112, 255, 255, 255)
						   : System.Windows.Media.Color.FromArgb(193, 20, 22, 26));
			ReleaseBackdrop();   // åªæ¸…æ‰æ—§çš„æˆªå›¾èƒŒæ™¯å±‚ï¼Œä¿ç•™ Surface çº¯è‰²
			return;
		}
		if (IsVisible)
		{
			// ¿É¼û´°¿ÚÖ»ÔÚ¼¸ºÎ¡¢Ö÷Ìâ»òÄ£ºı²ÎÊıÎÈ¶¨ºó¸üĞÂµ×Í¼£¬±£Áô¾ÉÍ¼Ö±µ½ĞÂÍ¼¾ÍĞ÷¡£
			bool keyMatches = false;
			try
			{
				keyMatches = cachedBackdrop != null && backdropKey == BackdropKeyOf(out Native.RECT _);
			}
			catch (InvalidOperationException)
			{
				// ´°¿Ú¾ä±úÒÑÊ§Ğ§£¨¹Ø±Õ¾ºÌ¬£©£º·ÅÆú±¾´ÎË¢ĞÂ¡£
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
			// ´°¿ÚÒÑ±» Close()£ºWPF ½ûÖ¹ÎªÒÑ¹Ø±Õ´°¿ÚÖØ½¨¾ä±ú£¬Ö±½Ó·ÅÆú±¾´Î±³¾°²¶»ñ¡£
			// £¨¿ØÖÆÖĞĞÄ/Ğ¡×é¼ş¹Ø±ÕºóÈÔ¿ÉÄÜÓĞË¢ĞÂÂ·¾¶´¥·¢ Backdrop£¬ÊôÕı³£¾ºÌ¬¡££©
			return;
		}
		// ÎïÀíÏñËØ×ø±ê²¶»ñ£º²»ÔÙÓÃ TransformToDevice£¨Ö÷ÆÁ DPI ¾ØÕóÔÚ»ìºÏ DPI ¶àÏÔÊ¾Æ÷ÏÂËã´íÇøÓò£©¡£
		// »º´æ¼üÓÃÎïÀí¾ØĞÎ + DPI + Ö÷Ìâ + ºæ±ºÄ£ºı°ë¾¶£¬Î»ÖÃ/DPI/±ÚÖ½/Ä£ºı¶È±ä»¯ºó×ÔÈ»Ê§Ğ§ÖØ²¶¡£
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
			// ¼ü²»Æ¥Åä£¨Î»ÖÃ/DPI/±ÚÖ½±ä»¯£©£ºÏÈÓÃ¾ÉÍ¼µæµ×£¬Òì²½²¶»ñÍê³ÉºóÔÙ»»ĞÂÍ¼¡ª¡ª
			// Ïû³ıÖØ¿ª´°¿ÚÊ±"´¿É« Fill »Òµ× ¡ú ²£Á§Í¼"µÄ¹ı¶ÉÉÁÖ¡¡£
			AddBackdrop(cachedBackdrop);
		}
		// Ê×Æô£¨´°¿ÚÉĞÎ´ÏÔÊ¾£©µÄÖØ²¶+ºæ±ºÒÆ³ö UI Ïß³Ì£ºPrintWindow/BoxBlur ¶¼ÊÇºÁÃë¼¶
		// ÖØ»î£¬Í¬²½Ö´ĞĞ»á°Ñ¿ª»úÆô¶¯µÄÊ×¸ö¿É¼û»­ÃæÍÏÂı 300ms+¡£²ÎÊı¾ÍµØ¿ìÕÕ£¬
		// ºæ±ºÍê³Éºó»Ø UI Ïß³Ì¹Òµ×Í¼£¨´ú¼ÊĞ£Ñé·ÀÖ¹¹ıÆÚ½á¹û´íÌù£©¡£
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

	// Ê×ÆôºóÌ¨ºæ±º¹ÜÏß£ºworker ÔÚÏß³Ì³ØÖ´ĞĞ²¶»ñ+ºæ±º£¨²»ÅöÈÎºÎ UI ¶ÔÏó£©£¬
	// Íê³Éºó Dispatcher »Ø UI Ïß³Ì»»µ×Í¼¡£Óë LiveBlur ¹ÜÏßÍ¬¿î´ú¼Ê×÷·Ï»úÖÆ¡£
	private int backdropBakeGen;

	// ²¶»ñ½á¹û»º´æËø£¨¸É¾»Ô´Í¼ _lastCapture µÄ²¢·¢±£»¤£©¡£
	private readonly object _captureLock = new object();

	// ×îºóÒ»´Î³É¹¦²¶»ñµÄ¸É¾»±ÚÖ½Ô´Í¼£¨²»º¬×Ô¼Ò´°¿Ú£»µ÷²Î/·À¶¶ÖØºæ±º¸´ÓÃ£©¡£
	private Bitmap _lastCapture = null;

	// µ÷²Î/²ÄÖÊ±ä»¯ºÏ²¢µ×Í¼ÖØºæ±ºµÄ·À¶¶¶¨Ê±Æ÷£¨Í£Ö¹²Ù×÷ºóÖ»ºæÒ»´Î£¬²»±äÁ¿7£©¡£
	private System.Windows.Threading.DispatcherTimer rebakeTimer;

	private void CaptureBackdropAsync(Native.RECT rect, int dpi, System.Windows.Thickness margin, bool light, double blur, double saturation, bool live, int tintArgb, int kind)
	{
		int gen = ++backdropBakeGen;
		// ·À×Ô¼Ò±ß¿ò¹íÓ°£º²¶»ñË²¼äÒş²Ø±¾´°£¨WDA_EXCLUDEFROMCAPTURE »áÈÃÆÁÄ»½ØÍ¼ÇøÓò´¿ºÚ£¬
		// ±»´¿ºÚ¼ì²â·ÅÆú£¬µ¼ÖÂ Dock/µº/´óÃæ°åÈ«²¿ÎŞµ×Í¼¡ª¡ª²»¿ÉÓÃ£©¡£²¶»ñºó»Ö¸´Ô­¿É¼ûĞÔ¡£
		// ±¾Â·¾¶Ö»±»Ê×Æô/ÇøÓò±ä»¯/±ÚÖ½¹ã²¥µÈµÍÆµ³¡¾°µ÷ÓÃ£¨ÊµÊ±Ö¡×ß TickLiveBlur ²»Òş²Ø£©£¬
		// Òò´ËÎŞÌõ¼şÒş²Ø£ºlive ²ÄÖÊ´°¿ÚÇøÓò±ä»¯Ê±Ò²±ØĞëÅÅ³ı×ÔÉí£¬·ñÔò½ØÆÁ×Ô·´À¡¡£
		Task.Run(delegate
		{
			System.Windows.Media.Imaging.BitmapImage baked = null;
			System.Windows.Visibility prevVis = System.Windows.Visibility.Visible;
			// ¶¯Ì¬±ÚÖ½£¨WPE µÈ£©ÏÂºòÑ¡ PrintWindow ºãºÚ¡¢²¶»ñ×ß¾²Ì¬äÖÈ¾²Î¿¼£¬±¾´°²»»á
			// ±»ÅÄ½øµ×Í¼£¨ÎŞĞèÒş²Ø£©£»Ö»ÓĞ¾²Ì¬±ÚÖ½µÄÕûÆÁ¶µµ×Â·¾¶²ÅĞèÒªÒş²Ø±¾´°¡£
			// Òş²Ø-½ØÆÁ-»Ö¸´»áÔì³É¿É¼ûÉÁË¸£¬ÄÜÃâÔòÃâ£¨²»±äÁ¿7£©¡£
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
				// ´°¿ÚÒÑ¹Ø±Õ£º²»ÔÙÒş²Ø£¬Ö±½ÓÍË³ö¡£
				return;
			}
			try
			{
				if (hideForCapture)
				{
					System.Threading.Thread.Sleep(90); // µÈºÏ³ÉÆ÷°Ñ´°¿Ú³·³öÆÁÄ»²¶»ñ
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
				// ´°¿ÚÒÑ¹Ø±Õ¡¢Dispatcher Í£»ú£º·ÅÆú±¾´Î½á¹û¡£
			}
		});
	}

	// µ×Í¼³ÊÏÖÈë¿Ú£ºÄ¬ÈÏÍ³Ò»µ×Í¼¹ÜÏß£»Áé¶¯µº¸²Ğ´ÒÔ×ß AddIslandBackdrop£¨²»±äÁ¿4/7£©¡£
	protected virtual void PresentBaked(System.Windows.Media.Imaging.BitmapImage baked)
	{
		AddBackdrop(baked);
	}

	// ¸É¾»Ô´Í¼»º´æ£º²¶»ñ³É¹¦ºó´æÒ»·İ²»º¬×Ô¼Ò´°¿ÚµÄ±ÚÖ½Ô´Í¼£¨Òş²Ø´°¿ÚÇ°ÄÃµ½£©£¬
	// µ÷²Î/²ÄÖÊ±ä»¯ÖØºæ±ºÖ±½Ó¸´ÓÃ£¬È«³Ì²»Òş²Ø´°¿Ú¡¢¾Éµ×Í¼±£³ÖÏÔÊ¾£¨²»±äÁ¿7£©¡£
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

	// µ÷²Î/²ÄÖÊ±ä»¯µÄ·À¶¶ÖØºæ±º£ºÁ¬ĞøÍÏ¶¯Ö»ºæÒ»´Î£¬Í£Ö¹²Ù×÷ºó²ÅÖ´ĞĞ¡£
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

	// ÓÃ»º´æµÄ¸É¾»Ô´Í¼°´µ±Ç°²ÄÖÊ²ÎÊıÖØºæ±º£¨ºóÌ¨Ïß³Ì£©£¬Íê³É»Ø UI Ïß³Ì½»²æµ­»¯»»Í¼¡£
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

	// »º´æ¼ü£ºÎïÀí¾ØĞÎ + DPI + Ö÷Ìâ + ºæ±ºÄ£ºı°ë¾¶ + ±¥ºÍ¶È + ÊµÊ±/¾²Ì¬ + tint »ùÉ« + ²ÄÖÊÀàĞÍ
	// £¨Ä£ºı¶È/±¥ºÍ¶È/ºæ±º·½Ê½/È¾É«/²ÄÖÊ±ä»¯±ØĞëÖØºæµ×Í¼£©¡£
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

	// ´Ó±ÚÖ½ÎÄ¼ş»ò×¨ÓÃ±ÚÖ½²ã¶ÁÈ¡Ö¸¶¨ÇøÓò¡£Ê§°ÜÊ±²»Ìæ»»»º´æ»òµ±Ç°»­Ãæ¡£
	private bool CaptureRegion(Native.RECT rect, int dpi)
	{
		long captureStart = Environment.TickCount;
		try
		{
			// ²¶»ñÔ´ÇøÓëÏÔÊ¾²Ã¼ôÍ³Ò»°´ Root.Margin »»Ëã£¨Áé¶¯µºÎü¸½Ä£Ê½ Margin=(14,0,14,14)£©£¬
			// ĞŞ¸´Ó²±àÂëËÄÖÜ 14px Ôì³ÉµÄµ×Í¼ÕûÌå´íÎ»/±ßÔµÎŞµ×Í¼¡£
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
				// ²»ÏÈÒÆ³ı¾É²ã£ºAddBackdrop ÓÅÏÈÔ­µØÌæ»»ÏÖÓĞ ImageBrush£¨È¥µôÏÈÉ¾ºó¼ÓÔì³ÉµÄÉÁÖ¡£©£¬
				// Ö»ÓĞÍ¼²ãÈ±Ê§Ê±²ÅĞÂ½¨¡£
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
	// ÊµÊ±±³¾°Ä£ºıÑ­»·£¨Apple ²£Á§ LiveBlur£©£º~10fps ÖØ²¶±³¾°²¢¸ßÖÊºæ±º£¬
	// Ğ¡Ã×²£Á§Èá¹âÊ½¶¯Ì¬Ğ§¹û¡£²ÄÖÊÇĞ×ß/´°¿Ú¹Ø±Õ¼´Í££¬²»²ĞÁôÕ¼ÓÃ¡£
	// ½µ±¾¸ÄÔì£ºÖØ²¶+ºæ±ºÈ«²¿ÒÆ³ö UI Ïß³Ì£¨Task.Run£©£¬UI Ïß³ÌÖ»×ö»» ImageBrush£»
	// ÉÏÒ»Ö¡Î´Íê³ÉÊ±Ìø¹ı±¾ tick£¨¶ªÖ¡²»ÅÅ¶Ó£©£»´ó±íÃæ/Èí¼şäÖÈ¾×Ô¶¯½µ¼¶¡£
	private System.Windows.Threading.DispatcherTimer liveBlurTimer;

	private int liveFrames;

	private long liveTotalMs;

	// ºóÌ¨ºæ±ºÔÚ·É±ê¼Ç£ºtrue Ê±Ìø¹ı tick£¬¶Å¾øºóÌ¨ÈÎÎñ¶Ñ»ı°ÑµÍÅä»úÍÏËÀ¡£
	private bool liveBlurBusy;

	// ´ú¼Ê¼ÆÊı£º²ÄÖÊÇĞ×ß/´°¿Ú¹Ø±ÕÊ±×ÔÔö£¬ÈÃÔÚ·ÉµÄ¾É½á¹û×÷·Ï£¨·À¹ıÆÚµ×Í¼´íÌù£©¡£
	private int liveBlurGen;

	// ×Ô¶¯½µ¼¶×´Ì¬£¨Õï¶ÏÓÃ£©£º´ó±íÃæ£¨¡İ3MP£©»òÈí¼şäÖÈ¾Ê±ÇĞ¾²Ì¬Ê½ºæ±º + 5fps¡£
	private bool liveDegraded;

	// ÊµÊ±Ä£ºıÔİÍ£¹³×Ó£ºĞÎÌ¬¹ı¶É£¨Õ¹¿ª/ÊÕÆğ/³ß´ç×ÔÊÊÓ¦¶¯»­£©ÆÚ¼ä×ÓÀà¿ÉÔİÍ£¸ßÆµÖØ²¶£¬
	// ±ÜÃâ°ÑÖĞ¼ä³ß´çµÄ´°¿ÚÇøÓòºæ½øµ×Í¼ÔÙ Fill À­Éì£¨Õ¹¿ªÃæ°åºóÃæ²ĞÁôÊÕÆğÌõ»­ÃæµÄ¸ùÔ´£©¡£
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
					if (!IsVisible || GlassPercent == 0.0 || Width < 40.0 || Height < 40.0 || PauseLiveBlur || GlobalDragPaused)
					{
						return;
					}
					long tickStart = Environment.TickCount;
					// Ö±½ÓÖØ²¶ÖØºæ£¨Ô­À´×ß Backdrop¡úScheduleBackdropRefresh ·À¶¶Â·¾¶£¬
					// µ« 100ms tick Ã¿´Î¶¼ÖØÆô 240ms ·À¶¶¼ÆÊ±Æ÷ ¡ú ÖØ²¶ÓÀÔ¶²»´¥·¢£¬
					// Ä£ºı»¬¸Ë 8-96px È«²¿ÎŞĞ§¡£¸ÄÎªÃ¿Ö¡Ö±²¶£¬Ô¼ 10fps Õæ¡¤ÊµÊ±£©¡£
					// ½µ±¾£ºÖØ²¶+ºæ±ºÔÚºóÌ¨Ïß³ÌÍê³É£¬Íê³Éºó»Ø UI Ïß³Ì»»Í¼¡£
					TickLiveBlur();
					// Õï¶Ï£ºÃ¿ 50 Ö¡¼ÇÂ¼Ò»´ÎÊµÊ±Ñ­»·×´Ì¬£¨Ö¡Êı/Æ½¾ùºÄÊ±£©£¬
					// ÓÃÓÚÅÅ²é"¸Ğ¾õÃ»Ğ§¹û"Ê±È·ÈÏÑ­»·ÊÇ·ñÔÚÅÜ¡£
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
			// ×÷·ÏÔÚ·ÉµÄºóÌ¨ºæ±º½á¹û£¬·ÀÖ¹²ÄÖÊÒÑÇĞ×ß»¹Ìù»Ø¾Éµ×Í¼¡£
			liveBlurGen++;
			liveBlurBusy = false;
		}
	}

	// Ã¿ tick ´¥·¢Ò»´Î£º²ÎÊıÔÚ UI Ïß³Ì¾ÍµØ¿ìÕÕ£¨¾ä±ú/¾ØĞÎ/DPI/Margin ¶¼ÊÇ UI ¶ÔÏó£¬
	// ²»ÔÊĞí´ø½øºóÌ¨Ïß³Ì£©£¬ÖØ²¶+ºæ±º¶ªµ½Ïß³Ì³Ø£¬Íê³Éºó»Øµ½ UI Ïß³Ì»»µ×Í¼¡£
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
		// ×Ô¶¯½µ¼¶£º³¬´ó±íÃæ£¨¡İ3MP£¬Èç 4K ÆÁµÄ´óÃæ°å/¿çÆÁ Dock£©»òÈí¼şäÖÈ¾ ¡ú
		// ¾²Ì¬Ê½ºæ±º£¨Bake 1/8 µ¥Ä£ºı¡¢ÎŞÕÛÉäÈı¼şÌ×£©+ 5fps£¬CPU ¿ªÏú½µÒ»¸öÊıÁ¿¼¶¡£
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
					// Í³Ò»×ß PresentBaked ĞéÈë¿Ú£ºÁé¶¯µº¸²Ğ´ºó LiveBlur Ö¡ÓëÆäËû¹ÜÏßÖ¡
					// ¹²ÓÃÍ¬Ò»ÌùÍ¼²Ã¾ö£¨²ÄÖÊÇ©Ãû/³ß´çÊØÎÀ/½»²æµ­»¯£©£¬Ò»Í¼µ½µ×¡£
					PresentBaked(baked);
				}));
			}
			catch (InvalidOperationException)
			{
				// ´°¿ÚÒÑ¹Ø±Õ¡¢Dispatcher Í£»ú£º·ÅÆú±¾Ö¡½á¹û¡£
				liveBlurBusy = false;
			}
		});
	}

	// ºóÌ¨ºæ±º£¨Ïß³Ì³ØÖ´ĞĞ£¬²»ÅöÈÎºÎ UI ¶ÔÏó£©£º²¶»ñ + ºæ±º ¡ú ¶³½áµÄ BitmapImage¡£
	private System.Windows.Media.Imaging.BitmapImage LiveBlurBake(Native.RECT rect, int dpi, System.Windows.Thickness margin, double blur, double saturation, int tintArgb, bool degraded)
	{
		long bakeStart = Environment.TickCount;
		try
		{
			// Óë CaptureRegion Í¬Ô´µÄ Root.Margin »»Ëã£¨Áé¶¯µºÎü¸½Ä£Ê½ Margin=(14,0,14,14)£©¡£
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
			// allowScreenBlt=false£ºÊµÊ±Ö¡½ûÖ¹ÕûÆÁ¶µµ×£¨±¾´°Î´Òş²Ø£¬½ØÆÁ»áÅÄ½ø×Ô¼Ò²£Á§
			// ÖğÖ¡µş¼Ó¡úÑÕÉ«Æ¯ÒÆÔöÁÁ£©¡£ºÚÖ¡Ê±±¾Ö¡·ÅÆú¡¢±£Áô¾Éµ×Í¼£¨¶³½á£©£¬
			// ÇøÓò/²ÄÖÊ±ä»¯Ê±ÓÉ ScheduleBackdropRefresh¡úCaptureBackdropAsync Òş²Ø±¾´°ÖØ½Ø¡£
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

	// ±ÚÖ½/ÏÔÊ¾Æ÷/DPI ±ä»¯ºóµÄÖØ²¶µ÷¶È£ººÏ²¢Á¬Ğø¹ã²¥£¬±£³ÖÏÖÓĞµ×Í¼Ö±µ½ĞÂÍ¼¾ÍĞ÷¡£
	public void ScheduleBackdropRefresh(bool light, int delayMs = 1200)
	{
		if (GlassPercent == 0.0)
		{
			// Áã²£Á§²ã£ºÎŞµ×Í¼ĞèÇó£¬Ö±½Ó¶ªÆúË¢ĞÂÇëÇó£¨ÎŞ¿ò×é¼ş±»±ÚÖ½¹ã²¥ÅÅ¶ÓË¢ĞÂµÄ¸´»îÂ·¾¶£©¡£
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

	// ÏµÍ³±ÚÖ½±ä¸ü/×ÀÃæ¾ÍĞ÷ºóµÄÖØºæÈë¿Ú£¨DesktopReady µ÷ÓÃ£©£ºÑØÓÃ´°¿Úµ±Ç°Ö÷Ìâ¡£
	internal void RefreshBackdropFromSystem()
	{
		ScheduleBackdropRefresh(LightTheme, 240);
	}

	// ¿É¼û×´Ì¬ÏÂÖ»³¢ÊÔ¸É¾»±ÚÖ½Ô´¡£¶¯Ì¬±ÚÖ½»ò API ²»¿ÉÓÃÊ±±£Áô¾Éµ×Í¼£¬¾ø²»ÒÆ´°»ò½ØÈ¡ÆÁÄ»¡£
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
			// ºóÌ¨ºæ±º£ºPrintWindow + BoxBlur ÊÇ UI Ïß³ÌÖØ»î£¨´óÃæ°åÒ»´ÎÊı°ÙºÁÃë£©¡£
			// Í¬²½Ö´ĞĞ»áÈÃ´°¿ÚÏÔÊ¾ºóÕıÔÚÍÏ¶¯/ÒÆ¶¯Êó±êµÄ²Ù×÷Ã÷ÏÔ¿¨¶Ù¡ª¡ª
			// ¿ØÖÆÖĞĞÄ´ò¿ª 240ms ºóÇ¡·ê±¾´Î·À¶¶Ë¢ĞÂ£¬ÓÃ»§ÍÏ¶¯´°¿Ú/ÒÆ¶¯Êó±ê»á¸Ğµ½¶³½á¡£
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
			// ºóÌ¨ºæ±º½á¹û»ØÀ´Ê±²£Á§ÒÑ¹Ø£¨Èç×é¼şÇĞÎŞ¿ò£©£º²»ÌùÍ¼¡£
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
				// live ¸ßÆµÖ¡£¨10fps£©Ö±½Ó»»Í¼£º½»²æµ­»¯»á°ÑÃ¿ 100ms µÄĞÂÖ¡µş³ÉÍÏÓ°£¬
				// ÇÒ¶¯»­ÓÀÔ¶×·²»ÉÏÖ¡ÂÊ¡£½»²æµ­»¯Ö»ÓÃÓÚµÍÆµÓ²ÇĞ»»£¨Õ¹¿ª/ÊÕÆğ/ÇøÓò±ä»¯£©¡£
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
			// ½»²æµ­»¯£ºĞÂµ×Í¼ÒÔ overlay µ­Èë£¨300ms£©£¬Íê³ÉºóÌæ»»Ö÷²ã²¢ÒÆ³ı overlay¡ª¡ª
			// ½ûÖ¹Ó²ÇĞÌù²ã£¨Õ¹¿ª/ÊÕÆğ/ÇøÓò±ä»¯Ê±"ÏÈ¾ÉºóĞÂ"ÉÁ²ãµÄ¸ùÔ´£©¡£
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
		// Ä£ºıÒÑºæ½øµ×Í¼£¨¼û CaptureRegion£©£¬ÔËĞĞÊ±²»ÔÙ¹Ò BlurEffect¡£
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
		// Ê×Ìùµ­Èë£¨´¿Ìî³ä¡úµ×Í¼µÄÓ²ÇĞÍ¬Ñù»áÉÁ²ã£©¡£
		border.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, (CurrentMaterial.LiveBlur ? 1.0 : (LightTheme ? 0.8 : 0.66)), TimeSpan.FromMilliseconds(300.0))
		{
			EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
		});
	}

	// µ×Í¼/²ÄÖÊ²ãÍ³Ò»µÄÏÔÊ¾²Ã¼ôÇø£ºÓë²¶»ñÔ´ÇøÍ¬Ô´£¨Root.Margin ÄÚÈİÇø£©£¬
	// ËÄ½Ç¶ÀÁ¢Ô²½Ç£¨Áé¶¯µºÎü¸½Ä£Ê½ÉÏÏÂÔ²½Ç²»Í¬£©¡£
	protected Geometry BackdropClip()
	{
		try
		{
			// Èı²ãÍ¬¼¸ºÎ£ºÒÔ Surface Êµ¼Ê¾ØĞÎÎªÎ¨Ò»À´Ô´£¨²»ÔÙ°´´°¿Ú Width/Height/Margin ÍÆËã£©£¬
			// backdrop/material µÄ³ß´çÓë²ÃÇĞÓÀÔ¶Óë Surface ÑÏË¿ºÏ·ì¡£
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
			// ¶µµ×£ºÈ·±£ÈÎÒâÂ·¾¶´´½¨µÄµ×Í¼²ã¶¼Ëø¶¨µ½ Surface ¾ØĞÎ£¨°ó¶¨ÃİµÈ£©¡£
			BindLayerToSurface(item);
			item.Clip = clip;
			if (item.Child is Border border)
			{
				BindLayerToSurface(border);
				border.Clip = clip;
				border.CornerRadius = Surface.CornerRadius;
				// LiveBlur£¨Apple ²£Á§£©µ×Í¼²»Í¸Ã÷£ººæ±ºÍ¼±¾ÉíÒÑÊÇÍêÕû²£Á§Íâ¹Û£¨Ä£ºı+È¾É«£©£¬
				// °ëÍ¸Ã÷»áÈÃ±ÚÖ½Ï¸½ÚÖ±Í¸¡ª¡ª"±ÚÖ½Ô­Í¼ÌùÂúÃæ°å¡¢µ×Í¼Ã»ºı"µÄ¹Û¸Ğ¸ùÔ´¡£
				border.Opacity = (CurrentMaterial.LiveBlur ? 1.0 : (LightTheme ? 0.8 : 0.66));
			}
		}
		// ²ÄÖÊ²ã£¨gloss/grain£©Í¬²½²Ã¼ô£ºBorder µÄ CornerRadius ²»»á²Ã¼ôÆä±³¾°ÄÚÈİ£¬
		// Ô²½ÇÍâµÄÖ±½ÇÎÆÀí²ĞÓ°Ò²ÊÇ"ÎÛµã"À´Ô´Ö®Ò»¡£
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
		string sig = (LightTheme ? 1 : 0) + "|" + CurrentMaterial.Kind + "|" + CurrentMaterial.Gloss + "|" + CurrentMaterial.Grain + "|" + CurrentMaterial.Tint + "|" + AccentIndex + "|" + CurrentMaterial.Shadow + "|" + GlassMaterials.ClampSaturation(CurrentMaterial.Saturation) + "|" + CurrentMaterial.TintAlpha + "|" + CurrentMaterial.TintBlend + "|" + CurrentMaterial.Specular + "|" + CurrentMaterial.Hairline + "|" + CurrentMaterial.BlurOverride + "|" + CurrentMaterial.LiveBlur;
		bool materialChanged = !glassApplied || sig != materialSig;
		// Áã²£Á§²ã£ºSurface/backdrop/material Èı²ãÈ«Òş£¨ÎŞ¿ò×é¼şÈçÂÉ¶¯µÄ×îÖÕ·ÀÏß¡ª¡ª
		// ÈÎºÎË¢ĞÂÂ·¾¶¶¼²»ÄÜÈÃËüÃÇ¸´»î£©¡£·ÅÔÚ¶ÌÂ·ÅĞ¶ÏÖ®Ç°£¬Ã¿´Îµ÷ÓÃ¶¼Ç¿ÖÆÍ¬²½¡£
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
		// ²ÄÖÊ²ã²Ã¼ô£ºÔ²½ÇÍâµÄÖ±½Ç gloss/grain ÎÆÀí²ĞÓ°ÊÇ"ÎÛµã"À´Ô´Ö®Ò»
		border.Clip = BackdropClip();
		// ²ÄÖÊ²ã£¨¸ß¹â/·¢Ë¿/Èá¹â£©Óëµ×Í¼Í¬Ëæ´°¿ÚÍ¸Ã÷¶ÈËõ·Å£ºÍ¸Ã÷¶È 100% Ê±²£Á§È«Òş£¬
		// ·ñÔò»á³öÏÖ"Í¸Ã÷´°¿ÚÉÏ¸¡×Å°×É«¸ß¹â±ß"µÄÔàµã¡£
		border.Opacity = (GlassPercent == 0.0 ? 0.0 : (CurrentMaterial.LiveBlur ? 1.0 : GlassPercent / 100.0));
		if (!materialChanged && border.Child != null)
		{
			return;
		}
		Grid grid = (Grid)(border.Child = new Grid());
		// ²ÄÖÊ¹æ·¶ v1£ºGloss ¸ß¹â¶¨ÒåÓò 0.06¨C0.12£¨Ô½½çÖµ clamp µ½ÉÏÏŞ£©¡£
		if (CurrentMaterial.Gloss > 0.0)
		{
			double gloss = Math.Min(0.12, CurrentMaterial.Gloss);
			grid.Children.Add(new Border
			{
				CornerRadius = Surface.CornerRadius,
				Background = new LinearGradientBrush(System.Windows.Media.Color.FromArgb((byte)Math.Round(gloss * 90.0), byte.MaxValue, byte.MaxValue, byte.MaxValue), Colors.Transparent, 90.0)
			});
		}
		// ²ÄÖÊ¹æ·¶ v1£ºGrain Ôëµã 0¡ª¡ª²ÄÖÊ²ã²»ÔÙµşÔëµãÎÆÀí£¨GlassMaterials.Grain ±£Áô¹©Êı¾İ¼æÈİ£¬
		// äÖÈ¾¹ÜÏß½ûÓÃ£ºÈÎºÎË¢ĞÂÂ·¾¶¶¼²»µÃÈÃÔëµã¸´»î£©¡£
		// Apple ²£Á§¾µÃæ¸ß¹â£º¶¥²¿ 3px Èı²ã¸ß¹â´ø£¨Ç¿¹â¡úÈá¹â½¥Òş£©+ µ×²¿ 1px Èõ·´¹â£¬
		// Ä£Äâ²£Á§ºñ¶ÈÓë±ßÔµ¾Û¹â£¨Apple Ë«·½Ïò CASDFHighlightLayer Ë¼Â·£©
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
		// ²ÄÖÊ¹æ·¶ v1£º·¢Ë¿±ß 1px Ö»ÃèÒ»È¦¡ª¡ªSurface.BorderBrush£¨Polish.Line£©¾ÍÊÇÎ¨Ò»·¢Ë¿±ß£»
		// ²ÄÖÊ²ã²»ÔÙµşµÚ¶şÈ¦ÄÚÃè±ß£¨¾É Hairline ·ÖÖ§É¾³ı£¬·ÀÖ¹Ë«Ãè±ß£©¡£
		// Apple ²£Á§Èá¹â²ã£º70¡ã ÓÒÉÏ¶¨ÏòÈá¹â£¨Ä£ÄâÒºÌå²£Á§µÄ¶¨Ïò¹âÔ´£©£¬
		// ËÄ¶Î½¥±ä 22/16/10/4 ´ÓÓÒÉÏµ½×óÏÂ½¥Òş¡£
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
			// ²£Á§ºñ¶ÈÄÚÒõÓ°£¨Apple contour£©£ºµ×²¿ 1px °µÏß + ×óÓÒ 1px Èõ°µÏß£¬
			// ÈÃ²£Á§±ßÔµÓĞ"ºñ¶ÈÊÕ¿Ú"£¬¶ø²»ÊÇÒ»Æ¬Æ½É«¡£ÉîÉ«Ö÷Ìâ°µÏßÓÃ´¿ºÚ£¬Ç³É«ÓÃÉî»Ò¡£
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

	// ×Ó´°¿Ú¶¯»­ÆÚ¼äÁÙÊ±ÕªµôÈíäÖÈ¾ÒõÓ°£¨DropShadowEffect Ã¿Ö¡ CPU Ä£ºıÕû´°´ú¼Û¼«¸ß£¬ÊÇ»®¶¯
	// µôÖ¡µÄ×î´óÀ´Ô´£©£¬ÊÕÁ²ºó»Ö¸´£»Ìõ¼şÓë SetGlassOpacity ÖĞ Surface.Effect µÄÅĞ¶¨±£³ÖÒ»ÖÂ¡£
	protected void ApplySurfaceShadow(bool on)
	{
		Surface.Effect = ((on && GlassPercent > 0.0 && CurrentMaterial.Shadow && !SlowRender) ? surfaceShadow : null);
	}

	// Í³Ò»Ô²½ÇÏÂ·¢£º´óÃæ°å/×é¼ş/Dock ¹²ÓÃ Dock.Radius¡£¸ÄÔ²½Ç±ØĞëÍ¬²½ Surface¡¢µ×Í¼²ã
	// Óë²ÄÖÊ²ãµÄ²Ã¼ô£¬·ñÔòÔ²½ÇÍâ»á²ĞÁôÖ±½Ç²£Á§/ÎÆÀí²ĞÓ°£¨A2£©¡£
	public void SetSurfaceRadius(double radius)
	{
		Surface.CornerRadius = new CornerRadius(radius);
		// ²ÄÖÊ²ãÔ²½ÇÓë Surface Í¬Ö¡Í¬²½£¨RefreshBackdropStyle ÒÑÍ¬²½µ×Í¼/²ÄÖÊ²ã²ÃÇĞ£©¡£
		Border mat = Root.Children.OfType<Border>().FirstOrDefault((Border b) => b.Tag as string == "material");
		if (mat != null)
		{
			mat.CornerRadius = Surface.CornerRadius;
		}
		RefreshBackdropStyle();
		TraceLayerRects("radius");
	}

	// Èı²ãÖğÏñËØ¶ÔÆë£ºbackdrop/material ²ãÓë Surface ¹²ÓÃÍ¬Ò»¾ØĞÎ£¨³ß´ç¡¢Margin/×óÉÏÆ«ÒÆ
	// È«²¿¸úËæ Surface£©£¬²ÃÇĞ¼¸ºÎÒ²»ùÓÚÍ¬Ò»³ß´ç¡ª¡ª½ûÖ¹Ö»¶Ô³ß´ç²»¶ÔÎ»ÖÃÔì³É´íÎ»Â¶±ß¡£
	// ²¼¾ÖÏµÍ³»á×Ô¶¯¸úËæ Surface ³ß´ç±ä»¯£¬¶Å¾ø"´°¿Ú³ß´ç±äÁËµ« Clip ¼¸ºÎ¹ıÆÚ"µÄ·½¿ò²ĞÁô¡£
	protected void BindLayerToSurface(FrameworkElement el)
	{
		// ²»°ó¶¨ Width/Height µ½ Surface.ActualWidth/ActualHeight£ºActual* ÔÚ Surface Íê³É
		// Arrange Ö®ºó²Å¸üĞÂ£¬°ó¶¨µÄÍ¼²ãÓÀÔ¶ÂıÒ»¸ö²¼¾Ö½ÚÅÄ¡ª¡ª¶¯»­Í¾ÖĞ£¨ÊÕÆğ/Õ¹¿ª/¿í¶È×ÔÊÊÓ¦£©
		// »áÈÃµ×Í¼/²ÄÖÊ²ã±È²£Á§²ãÉÙ 1~N px£¬ÂäÎ»ºóÒ²¿ÉÄÜ²ĞÁô 1px ¶Ì±ß£¨LAYERS ÈÕÖ¾¿É¼û
		// surface 626 / backdrop 625£©¡£¸ÄÎªÍ¬Ò»²ÛÎ»À­Éì£ºSurface Óë¸÷Í¼²ã¶¼ÊÇ Root µÄÍ¬¼¶
		// ×ÓÔªËØ¡¢¹²ÓÃÍ¬Ò» Margin£¬Í¬Ò»´Î Arrange µÃµ½ÖğÏñËØÏàÍ¬µÄ¾ØĞÎ£¨²»±äÁ¿1£©¡£
		el.ClearValue(WidthProperty);
		el.ClearValue(HeightProperty);
		el.SetBinding(MarginProperty, new System.Windows.Data.Binding("Margin")
		{
			Source = Surface,
			Mode = System.Windows.Data.BindingMode.OneWay
		});
		// Surface µÄËõ·Å/Æ½ÒÆ×ß RenderTransform£¨µºÊÕÆğ¶¯»­¡¢¿í¶È×ÔÊÊÓ¦£©£ºÈı²ã±ØĞëÍ¬²½£¬
		// ·ñÔò material/backdrop Í£Ô­Î»¡¢²£Á§²ãÒÑÆ«ÒÆ£¨ÊÕÆğÌ¬ÓÒ°ë½Ø²£Á§¶ÌÒ»½ØµÄ¸ùÒò£©¡£
		el.SetBinding(RenderTransformProperty, new System.Windows.Data.Binding("RenderTransform")
		{
			Source = Surface,
			Mode = System.Windows.Data.BindingMode.OneWay
		});
		el.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
		el.VerticalAlignment = System.Windows.VerticalAlignment.Stretch;
	}

	// Èı²ãÊµ¼Ê¾ØĞÎÓë²ÃÇĞ bounds Õï¶Ï£ºÔ²½ÇÍÏ¶¯/Õ¹¿ªÊÕÆğºó¸÷´òÒ»´Î£¬ÓÃÓÚ¶ÔÆëÑéÊÕ¡£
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
			// ËÄ½ÇÔ²½ÇÖ±³ö£ºTopGap=0 Îü¸½ÑéÊÕÒªÇó tl/tr=0£¬ÈÕÖ¾¼´¿ÉºË¶ÔËÄ²ãÍ¬¼¸ºÎ¡£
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
		// Í³Ò»Èë³¡£º´Ó×óÉÏ·½³¯ÓÒÏÂ·½»¬Èë¹éÎ» + µ­Èë£¬µ¥Ò»·½Ïò¡¢Í¬Ê±³¤Í¬»º¶¯£¬
		// ÓëÃæ°åÄÚÈİ/ÇĞÒ³¶¯»­Í¬ÓïÑÔ£¬±ÜÃâ¶à·½Ïòµş¼ÓÔì³ÉµÄ"ÉÁ"Óë²»Ò»ÖÂ¸Ğ
		TranslateTransform translateTransform = new TranslateTransform(-30.0 * level, -20.0 * level);
		Root.RenderTransform = translateTransform;
		TimeSpan duration = TimeSpan.FromMilliseconds(240.0);
		CubicEase easing = new CubicEase
		{
			EasingMode = EasingMode.EaseOut
		};
		// ¶¯»­ÆğÊ¼ÖµÍ¬²½ÂäÎ»£ºÏÈÖÃ 0 ÔÙ¹Ò¶¯»­£¬±ÜÃâ Show Ê×Ö¡ÒÔ Opacity=1 ÍêÕûÏÔÊ¾Ôì³É"ÉÁÒ»ÏÂ"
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
