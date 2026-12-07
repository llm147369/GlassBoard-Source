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

	// 透明度解析优先级：per-kind 覆盖值（右键菜单单独设过）> 统一外观值（Unify 开时取
	// GlobalStyle.OpacityPercent，组件侧保留 Max(10, ·) 下限，与 ApplyGlobalStyle 灌入口径一致）
	// > 组件全局值（Widgets.OpacityPercent）。组件独立值保留：关闭统一后各组件恢复自己的透明度；
	// 调用方若想"全部归统一"需显式清空各 KindPos 的覆盖值。
	public static double Background(Preferences prefs, WidgetOptions options, WidgetKindPosition pos)
	{
		if (pos.OpacityPercent.HasValue)
		{
			return LayoutRules.Clamp(pos.OpacityPercent.Value, 0.0, 100.0, 72.0);
		}
		double basePercent = prefs.GlobalStyle.Unify ? Math.Max(10.0, prefs.GlobalStyle.OpacityPercent) : options.OpacityPercent;
		return LayoutRules.Clamp(basePercent, 0.0, 100.0, 72.0);
	}
}
