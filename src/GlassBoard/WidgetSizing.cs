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
			return Math.Max(defaultWidth, 440.0);
		case "monitor":
			return Math.Max(defaultWidth, 560.0);
		}
		return defaultWidth;
	}

	public static double Background(WidgetOptions options, WidgetKindPosition pos)
	{
		return LayoutRules.Clamp(pos.OpacityPercent ?? options.OpacityPercent, 0.0, 100.0, 72.0);
	}

	// 统一外观开启时：全局透明度优先，忽略组件独立值（组件右键菜单单独调过透明度时，
	// 组件值会盖掉统一值，导致「统一透明度」只有 Dock 变化）。非破坏性：组件独立值保留，
	// 关闭统一后各组件恢复自己的透明度。
	public static double Background(Preferences prefs, WidgetOptions options, WidgetKindPosition pos)
	{
		if (prefs.GlobalStyle.Unify)
		{
			return LayoutRules.Clamp(options.OpacityPercent, 0.0, 100.0, 72.0);
		}
		return Background(options, pos);
	}
}
