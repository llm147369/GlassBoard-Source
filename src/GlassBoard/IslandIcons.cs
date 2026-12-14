using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace GlassBoard;

// 灵动岛专用图标：全部在 24x24 视窗内自绘（Viewbox 缩放），不依赖 IconPacks。
// 现成 IconPacks 里没有电池/鼠标/键盘等图标，且这些图标需要在紧凑尺寸下
// 按电量百分比动态填充，自绘更可控。
public static class IslandIcons
{
	public static FrameworkElement PathIcon(string data, Brush brush, double size, bool fill = true, double strokeWidth = 1.6)
	{
		Path p = new Path
		{
			Data = Geometry.Parse(data),
			Stretch = Stretch.Uniform
		};
		if (fill)
		{
			p.Fill = brush;
		}
		else
		{
			p.Fill = null;
			p.Stroke = brush;
			p.StrokeThickness = strokeWidth;
			p.StrokeStartLineCap = PenLineCap.Round;
			p.StrokeEndLineCap = PenLineCap.Round;
			p.StrokeLineJoin = PenLineJoin.Round;
		}
		return new Viewbox { Width = size, Height = size, Child = p };
	}

	// level: null=不绘制（无数据）；0..1 填充比例；charging 画绿色闪电。
	// 重画版：外壳圆角饱满居中、闪电收进电池内部，不再横跨整个画布。
	public static FrameworkElement Battery(double? level, bool charging, Brush brush, Brush trackBrush, double size)
	{
		Canvas c = new Canvas { Width = 24, Height = 24 };
		Brush boltBrush = charging ? trackBrush : brush;
		// 外壳（圆角矩形，居中饱满）
		Path shell = new Path
		{
			Data = Geometry.Parse("M4 7.5 H15 A2.5 2.5 0 0 1 17.5 10 V14 A2.5 2.5 0 0 1 15 16.5 H4 A2.5 2.5 0 0 1 1.5 14 V10 A2.5 2.5 0 0 1 4 7.5 Z"),
			Fill = null,
			Stroke = brush,
			StrokeThickness = 1.5,
			StrokeStartLineCap = PenLineCap.Round,
			StrokeEndLineCap = PenLineCap.Round,
			StrokeLineJoin = PenLineJoin.Round
		};
		c.Children.Add(shell);
		// 正极触点（圆角小块）
		Path tip = new Path
		{
			Data = Geometry.Parse("M18.8 10 H20.9 A1.4 1.4 0 0 1 22.3 11.4 V12.6 A1.4 1.4 0 0 1 20.9 14 H18.8 Z"),
			Fill = brush,
			Stroke = brush,
			StrokeLineJoin = PenLineJoin.Round
		};
		c.Children.Add(tip);
		if (level.HasValue)
		{
			double lv = Math.Max(0.05, Math.Min(1.0, level.Value));
			double w = 10.6 * lv; // 内部可用宽度 13.6-3 留边
			System.Windows.Shapes.Rectangle fill = new System.Windows.Shapes.Rectangle
			{
				Width = Math.Max(1.6, w),
				Height = charging ? 4.2 : 4.6,
				RadiusX = 1.2,
				RadiusY = 1.2,
				Fill = brush
			};
			Canvas.SetLeft(fill, 3.4);
			Canvas.SetTop(fill, charging ? 9.9 : 9.7);
			c.Children.Add(fill);
		}
		else
		{
			// 无数据：问号
			Path q = new Path
			{
				Data = Geometry.Parse("M9 8.5 A3.2 3.2 0 1 1 12.4 13.2 V15"),
				Stroke = brush,
				StrokeThickness = 1.6,
				Fill = null,
				StrokeStartLineCap = PenLineCap.Round,
				StrokeEndLineCap = PenLineCap.Round
			};
			c.Children.Add(q);
			Ellipse dot = new Ellipse { Width = 1.7, Height = 1.7, Fill = brush };
			Canvas.SetLeft(dot, 11.15);
			Canvas.SetTop(dot, 17.4);
			c.Children.Add(dot);
		}
		if (charging)
		{
			// 闪电收进电池内部：上端 8.2 下端 15.8，与外壳圆角同呼吸
			Path bolt = new Path
			{
				Data = Geometry.Parse("M10.6 8.2 L7.2 13.1 H9.6 L8.9 15.8 L12.4 10.8 H10 Z"),
				Fill = boltBrush,
				Stroke = boltBrush,
				StrokeLineJoin = PenLineJoin.Round,
				Stretch = Stretch.Uniform
			};
			c.Children.Add(bolt);
		}
		return new Viewbox { Width = size, Height = size, Child = c };
	}

	public static FrameworkElement Chevron(Brush brush, double size)
	{
		return PathIcon("M6.5 9 L12 14.5 L17.5 9", brush, size, fill: false, strokeWidth: 1.8);
	}

	public static FrameworkElement Bell(Brush brush, double size)
	{
		return PathIcon("M12 3 A5.5 5.5 0 0 0 6.5 8.5 V14 L4.5 16 V16.8 H19.5 V16 L17.5 14 V8.5 A5.5 5.5 0 0 0 12 3 Z M10 19.2 A2.1 2.1 0 0 0 14 19.2", brush, size, fill: false, strokeWidth: 1.5);
	}

	public static FrameworkElement Clipboard(Brush brush, double size)
	{
		return PathIcon("M8.5 4 H7 A2 2 0 0 0 5 6 V20 A2 2 0 0 0 7 22 H17 A2 2 0 0 0 19 20 V6 A2 2 0 0 0 17 4 H15.5 M9 4 H15 M9 4.5 V3.2 A1 1 0 0 1 10 2.4 H14 A1 1 0 0 1 15 3.2 V4.5 M9 12 H15 M9 16 H13", brush, size, fill: false, strokeWidth: 1.5);
	}

	public static FrameworkElement Paperclip(Brush brush, double size)
	{
		return PathIcon("M16.5 6 V17.5 C16.5 19.71 14.71 21.5 12.5 21.5 C10.29 21.5 8.5 19.71 8.5 17.5 V5 C8.5 3.62 9.62 2.5 11 2.5 C12.38 2.5 13.5 3.62 13.5 5 V15.5 C13.5 16.05 13.05 16.5 12.5 16.5 C11.95 16.5 11.5 16.05 11.5 15.5 V6 H10 V15.5 C10 16.88 11.12 18 12.5 18 C13.88 18 15 16.88 15 15.5 V5 C15 2.79 13.21 1 11 1 C8.79 1 7 2.79 7 5 V17.5 C7 20.54 9.46 23 12.5 23 C15.54 23 18 20.54 18 17.5 V6 H16.5 Z", brush, size);
	}

	public static FrameworkElement Play(Brush brush, double size)
	{
		return PathIcon("M8 5.14v13.72c0 .8.87 1.3 1.56.87l11-6.86c.62-.39.62-1.35 0-1.74l-11-6.86C8.87 3.84 8 4.34 8 5.14z", brush, size);
	}

	public static FrameworkElement Pause(Brush brush, double size)
	{
		return PathIcon("M6 5h4v14H6zM14 5h4v14h-4z", brush, size);
	}

	public static FrameworkElement Previous(Brush brush, double size)
	{
		return PathIcon("M6 6h2v12H6zM9.5 12l8.5 6V6z", brush, size);
	}

	public static FrameworkElement Next(Brush brush, double size)
	{
		return PathIcon("M6 18l8.5-6L6 6zM16 6h2v12h-2z", brush, size);
	}

	public static FrameworkElement Close(Brush brush, double size)
	{
		return PathIcon("M6.5 6.5 L17.5 17.5 M17.5 6.5 L6.5 17.5", brush, size, fill: false, strokeWidth: 1.6);
	}

	public static FrameworkElement Music(Brush brush, double size)
	{
		return PathIcon("M9.5 18.5 A2.5 2.5 0 1 1 7 16 V7.5 L18 5.5 V15.5 A2.5 2.5 0 1 1 15.5 13 V8.5 L9.5 10 V18.5 Z", brush, size, fill: false, strokeWidth: 1.5);
	}

	public static FrameworkElement Speaker(Brush brush, double size)
	{
		// 两条声波弧的终点曾写成相对偏移(0,6.4)/(0,10.4)而未换算成绝对坐标，
		// 导致圆弧横穿整个图标、显示成一团乱线（灵动岛上的“脏白点/音量图标不显示”根因）。
		return PathIcon("M4 9.5 V14.5 H7.5 L12.5 19 V5 L7.5 9.5 Z M15.5 8.8 A3.8 3.8 0 0 1 15.5 15.2 M17.5 6.8 A6.5 6.5 0 0 1 17.5 17.2", brush, size, fill: false, strokeWidth: 1.5);
	}

	public static FrameworkElement Gear(Brush brush, double size)
	{
		return PathIcon("M12 8.5 A3.5 3.5 0 1 0 12 15.5 A3.5 3.5 0 1 0 12 8.5 M12 3.2 L13.1 5.4 L15.7 5.6 L16.2 8 L18.2 9.3 L17.5 11.7 L19 13.6 L17.1 15.2 L17.4 17.6 L15 18.4 L13.6 20.5 L11.2 20.3 L9.8 22.2 H7.4 L6 20.3 L3.6 20.5 L2.2 18.4 L-0.2 17.6 L0.1 15.2 L-1.8 13.6 L-0.3 11.7 L-1 9.3 L1 8 L1.5 5.6 L4.1 5.4 L5.2 3.2 Z", brush, size, fill: false, strokeWidth: 1.4);
	}

	public static FrameworkElement Monitor(Brush brush, double size)
	{
		return PathIcon("M4 4.5 H20 V15 H4 Z M9 19.5 H15 M12 15 V19.5", brush, size, fill: false, strokeWidth: 1.5);
	}

	// —— 展开页签图标：Lucide 官方图标集（https://lucide.dev，ISC 协议，可自由商用）。
	// 24x24 视窗、2px 圆头描边，与灵动岛其余自绘线条图标同一风格。
	// music-2 / bell / clipboard / sliders-horizontal 的原始路径数据（已转 WPF 几何语法）。

	public static FrameworkElement TabMusic(Brush brush, double size)
	{
		return PathIcon("M8 14 A4 4 0 1 0 8 22 A4 4 0 1 0 8 14 M12 18 V2 L19 6", brush, size, fill: false, strokeWidth: 2.0);
	}

	public static FrameworkElement TabBell(Brush brush, double size)
	{
		return PathIcon("M10.268 21 A2 2 0 0 0 13.732 21 M3.262 15.326 A1 1 0 0 0 4 17 H16 A1 1 0 0 0 16.74 15.326 C19.41 13.956 18 12.499 18 8 A6 6 0 0 0 6 8 C6 12.499 4.589 13.956 3.262 15.326", brush, size, fill: false, strokeWidth: 2.0);
	}

	public static FrameworkElement TabClipboard(Brush brush, double size)
	{
		return PathIcon("M9 2 H15 A1 1 0 0 1 16 3 V5 A1 1 0 0 1 15 6 H9 A1 1 0 0 1 8 5 V3 A1 1 0 0 1 9 2 M16 4 H18 A2 2 0 0 1 20 6 V20 A2 2 0 0 1 18 22 H6 A2 2 0 0 1 4 20 V6 A2 2 0 0 1 6 4 H8", brush, size, fill: false, strokeWidth: 2.0);
	}

	public static FrameworkElement TabControl(Brush brush, double size)
	{
		return PathIcon("M10 5 H3 M12 19 H3 M14 3 V7 M16 17 V21 M21 12 H12 M21 19 H16 M21 5 H14 M8 10 V14 M8 12 H3", brush, size, fill: false, strokeWidth: 2.0);
	}

	public static FrameworkElement TabNote(Brush brush, double size)
	{
		return PathIcon("M15.5 3 H5 A2 2 0 0 0 3 5 V19 A2 2 0 0 0 5 21 H19 A2 2 0 0 0 21 19 V8.5 L15.5 3 Z M15 3 V9 H21", brush, size, fill: false, strokeWidth: 2.0);
	}

	// 无封面时的占位：圆角渐变块 + 音符
	public static FrameworkElement MusicPlaceholder(Brush foreground, Brush background, double size, double radius)
	{
		Grid g = new Grid { Width = size, Height = size };
		g.Children.Add(new Border
		{
			CornerRadius = new CornerRadius(radius),
			Background = background,
			Child = Music(foreground, size * 0.55)
		});
		return g;
	}
}
