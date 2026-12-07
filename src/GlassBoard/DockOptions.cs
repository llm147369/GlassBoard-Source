using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace GlassBoard;

[DataContract]
public class DockOptions
{
	[DataMember]
	public double IconSize = 44.0;

	[DataMember]
	public double Spacing = 6.0;

	[DataMember]
	public double Padding = 16.0;

	[DataMember]
	public double Radius = 28.0;

	[DataMember]
	public double OpacityPercent = 72.0;

	[DataMember]
	public double Zoom = 1.2;

	[DataMember]
	public double Offset;

	[DataMember]
	public double MotionLevel = 1.0;

	[DataMember]
	public int Alignment = 1;

	[DataMember]
	public int Accent;

	[DataMember]
	public int IconPack;

	[DataMember]
	public int MaxPinned = 9;

	[DataMember]
	public int ComputerStyle;

	[DataMember]
	public bool ShowComputer = false;

	// 回收站独立开关（此前与"此电脑"成对显示，现拆分；默认显示，支持拖文件到图标删除）
	[DataMember]
	public bool ShowRecycle = true;

	// 收纳整合总开关：开启后此电脑/设置/电源/网络入口从 Dock 收起（收进应用面板与控制中心），
	// 关闭后各独立开关照常生效
	[DataMember]
	public bool Consolidate = true;

	[DataMember]
	public bool ShowLabels;

	[DataMember]
	public bool ShowSeparator = true;

	[DataMember]
	public bool AlwaysOnTop;

	[DataMember]
	public bool MotionEnabled = true;

	[DataMember]
	public bool AutoHide;

	[DataMember]
	public bool ShowRunning = true;

	[DataMember]
	public bool SpringReveal = true;

	[DataMember]
	public bool ShowPower;

	[DataMember]
	public bool ShowNetwork;

	[DataMember]
	public bool ShowControlCenter = true;

	[DataMember]
	public bool ShowRunningList = true;

	[DataMember]
	public bool ShowSettings = false;

	// 桌面图标开关 + 游戏模式：不受收纳整合影响，可各自独立开启
	[DataMember]
	public bool ShowDesktopIcons = true;

	[DataMember]
	public bool ShowGameMode = true;

	[DataMember]
	public List<string> ItemOrder = new List<string>();

	[DataMember]
	public List<string> RunningOrder = new List<string>();

	[DataMember]
	public bool ShowShortcutOverlays;

	[DataMember]
	public bool SharperIcons;

	// 点击波纹：按下图标时从点击点扩散的圆形水波
	[DataMember]
	public bool IconRipple = true;

	// 图标倒影：图标下方渐隐的镜像投影（带文字标签时自动不显示）
	[DataMember]
	public bool Reflections = true;

	// 悬停特效：0=经典放大 1=放大+光晕 2=放大+上浮 3=放大+倾斜 4=光晕+上浮 5=全效
	[DataMember]
	public int HoverEffect;

	[DataMember]
	public MaterialOptions Material = new MaterialOptions();

	[DataMember]
	public double HideDelay = 900.0;

	[DataMember]
	public double EdgeRange = 12.0;

	[DataMember]
	public double BlurRadius = 18.0;

	[DataMember]
	public double EdgeStrength = 1.0;

	[OnDeserializing]
	private void Defaults(StreamingContext context)
	{
		IconSize = 44.0;
		Spacing = 6.0;
		Padding = 16.0;
		Radius = 28.0;
		OpacityPercent = 72.0;
		Zoom = 1.2;
		Offset = 0.0;
		MotionLevel = 1.0;
		Alignment = 1;
		Accent = 0;
		MaxPinned = 9;
		ComputerStyle = 0;
		ShowComputer = false;
		ShowRecycle = true;
		Consolidate = true;
		ShowLabels = false;
		ShowSeparator = true;
		AlwaysOnTop = false;
		MotionEnabled = true;
		ShowSettings = false;
		ShowDesktopIcons = true;
		ShowGameMode = true;
		ShowControlCenter = true;
		ShowRunningList = true;
		IconPack = 0;
		ItemOrder = new List<string>();
		RunningOrder = new List<string>();
		AutoHide = false;
		ShowRunning = true;
		SpringReveal = true;
		ShowShortcutOverlays = false;
		SharperIcons = false;
		IconRipple = true;
		Reflections = true;
		HoverEffect = 0;
		HideDelay = 900.0;
		EdgeRange = 12.0;
		BlurRadius = 18.0;
		EdgeStrength = 1.0;
	}

	public DockOptions Copy()
	{
		DockOptions dockOptions = (DockOptions)MemberwiseClone();
		dockOptions.ItemOrder = (ItemOrder ?? new List<string>()).ToList();
		dockOptions.RunningOrder = (RunningOrder ?? new List<string>()).ToList();
		dockOptions.Material = (Material ?? new MaterialOptions()).Copy();
		dockOptions.HoverEffect = HoverEffect;
		return dockOptions;
	}

	public void Normalize()
	{
		ItemOrder = (ItemOrder ?? new List<string>()).Where((string x) => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(30)
			.ToList();
		RunningOrder = (RunningOrder ?? new List<string>()).Where((string x) => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(200)
			.ToList();
		if (Material == null)
		{
			Material = new MaterialOptions();
		}
		Material.Normalize();
		IconSize = LayoutRules.Clamp(IconSize, 32.0, 64.0, 44.0);
		Spacing = LayoutRules.Clamp(Spacing, 0.0, 50.0, 6.0);
		Padding = LayoutRules.Clamp(Padding, 8.0, 28.0, 16.0);
		Radius = LayoutRules.Clamp(Radius, 0.0, 48.0, 28.0);
		OpacityPercent = LayoutRules.GlassOpacity(OpacityPercent);
		Zoom = LayoutRules.Clamp(Zoom, 1.0, 2.0, 1.2);
		Offset = LayoutRules.Clamp(Offset, -500.0, 500.0, 0.0);
		MotionLevel = LayoutRules.Clamp(MotionLevel, 0.5, 1.5, 1.0);
		HideDelay = LayoutRules.Clamp(HideDelay, 200.0, 3000.0, 900.0);
		EdgeRange = LayoutRules.Clamp(EdgeRange, 3.0, 48.0, 12.0);
		BlurRadius = LayoutRules.Clamp(BlurRadius, 0.0, 40.0, 18.0);
		EdgeStrength = LayoutRules.Clamp(EdgeStrength, 0.2, 2.0, 1.0);
		Alignment = Math.Max(0, Math.Min(2, Alignment));
		Accent = Math.Max(0, Math.Min(5, Accent));
		IconPack = Math.Max(0, Math.Min(IconPacks.Names.Length - 1, IconPack));
		MaxPinned = Math.Max(3, Math.Min(30, MaxPinned));
		ComputerStyle = Math.Max(0, Math.Min(1, ComputerStyle));
		HoverEffect = Math.Max(0, Math.Min(5, HoverEffect));
	}

	public int SystemCount()
	{
		int quick = (ShowDesktopIcons ? 1 : 0) + (ShowGameMode ? 1 : 0);
		if (Consolidate)
		{
			// 收纳开启：Dock 上只剩应用面板 + 控制中心 + 运行列表（快捷功能不受收纳影响）
			return 1 + (ShowControlCenter ? 1 : 0) + (ShowRunningList ? 1 : 0) + quick;
		}
		// 此电脑与回收站各自独立开关（DockWindow.Refresh 分别加按钮）
		return 1 + (ShowSettings ? 1 : 0) + (ShowComputer ? 1 : 0) + (ShowRecycle ? 1 : 0) + (ShowControlCenter ? 1 : 0) + (ShowPower ? 1 : 0) + (ShowNetwork ? 1 : 0) + (ShowRunningList ? 1 : 0) + quick;
	}

	public int VisiblePinned(double availableWidth, int count)
	{
		int num = SystemCount();
		double num2 = IconSize + 16.0 + Spacing;
		int val = Math.Max(0, (int)Math.Floor((availableWidth - 28.0 - Spacing - (double)(ShowSeparator ? 17 : 0)) / num2) - num);
		return Math.Min(count, Math.Min(MaxPinned, val));
	}

	public double HoverPadding()
	{
		// 每个按钮自带 Spacing/2 边距：两端合计 = Spacing，与图标间距完全一致
		return Spacing / 2.0;
	}

	public double WidthFor(int pinnedCount)
	{
		return 28.0 + Spacing + (double)(SystemCount() + pinnedCount) * (IconSize + 16.0 + Spacing) + (double)(ShowSeparator ? 17 : 0);
	}
}
