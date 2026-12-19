using System.Runtime.Serialization;

namespace GlassBoard;

[DataContract]
public class WidgetPanelPosition
{
	[DataMember(EmitDefaultValue = false)]
	public bool? HideControls;

	[DataMember]
	public int Id;

	[DataMember]
	public double? Left;

	[DataMember]
	public double? Top;

	[DataMember]
	public double? Width;

	[DataMember]
	public double? Height;

	[DataMember]
	public double? OpacityPercent;

	public void Normalize()
	{
		Width = WidgetSizing.Dimension(Width, 240.0, 1600.0);
		Height = WidgetSizing.Dimension(Height, 140.0, 1600.0);
		if (OpacityPercent.HasValue)
		{
			OpacityPercent = LayoutRules.Clamp(OpacityPercent.Value, 0.0, 100.0, 72.0);
		}
		if (Left.HasValue && (double.IsNaN(Left.Value) || double.IsInfinity(Left.Value)))
		{
			Left = null;
		}
		if (Top.HasValue && (double.IsNaN(Top.Value) || double.IsInfinity(Top.Value)))
		{
			Top = null;
		}
	}

	public WidgetPanelPosition Copy()
	{
		return (WidgetPanelPosition)MemberwiseClone();
	}
}

// 全分离改造后的 per-kind 组件位置：每个组件种类一个独立窗口、独立位置/尺寸/透明度。
// 结构与 WidgetPanelPosition 同模式（旧面板位置类保留仅用于序列化兼容与首跑迁移）。
[DataContract]
public class WidgetKindPosition
{
	[DataMember(EmitDefaultValue = false)]
	public bool? HideControls;

	[DataMember]
	public string Kind = "";

	[DataMember]
	public double? Left;

	[DataMember]
	public double? Top;

	[DataMember]
	public double? Width;

	[DataMember]
	public double? Height;

	[DataMember]
	public double? OpacityPercent;

	// 背景四档预设：0 标准 / 1 浓郁 / 2 轻透 / 3 无框（默认 0）。
	[DataMember]
	public int BgPreset;

	public void Normalize()
	{
		Kind = (Kind ?? "").Trim();
		Width = WidgetSizing.Dimension(Width, (Kind == "calendar" ? 140.0 : 240.0), 1600.0);
		Height = WidgetSizing.Dimension(Height, 140.0, 1600.0);
		if (OpacityPercent.HasValue)
		{
			OpacityPercent = LayoutRules.Clamp(OpacityPercent.Value, 0.0, 100.0, 72.0);
		}
		BgPreset = (int)LayoutRules.Clamp(BgPreset, 0.0, 3.0, 0.0);
		if (Left.HasValue && (double.IsNaN(Left.Value) || double.IsInfinity(Left.Value)))
		{
			Left = null;
		}
		if (Top.HasValue && (double.IsNaN(Top.Value) || double.IsInfinity(Top.Value)))
		{
			Top = null;
		}
	}

	public WidgetKindPosition Copy()
	{
		return (WidgetKindPosition)MemberwiseClone();
	}
}
