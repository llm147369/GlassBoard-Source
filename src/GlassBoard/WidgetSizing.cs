using System;
using System.Collections.Generic;

namespace GlassBoard;

public static class WidgetSizing
{
	public static double? Dimension(double? value, double min, double max)
	{
		if (!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
		{
			return null;
		}
		return Math.Max(min, Math.Min(max, value.Value));
	}

	public static double MinimumHeight(double natural, double available)
	{
		return Math.Min(available, Math.Max(140.0, natural * 0.5 + 28.0));
	}

	// 各 kind 的建议默认宽度（组件没有 DIY 宽度时使用）。
	// 日历偏方、监控偏矮宽，其余维持历史默认 450（按屏幕 0.32 收缩）。
	public static double SuggestedWidth(string kind, double defaultWidth)
	{
		switch (kind)
		{
		case "calendar":
			return Math.Max(defaultWidth, 360.0);
		case "monitor":
			return Math.Max(defaultWidth, 560.0);
		}
		return defaultWidth;
	}

	// 组件背景四档预设（单一数据源）：GlassPercent 依次 72 / 92 / 45 / 0。
	// 0-2 档材质 Kind 跟随 Prefs.Widgets.Material（全局材质那套），预设只定浓度；3 = 无框（GlassPercent 0）。
	public static double PresetGlass(int preset)
	{
		switch (preset)
		{
			case 1:
				return 92.0;
			case 2:
				return 45.0;
			case 3:
				return 0.0;
			default:
				return 72.0;
		}
	}
}
