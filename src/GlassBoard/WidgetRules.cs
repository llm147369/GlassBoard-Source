using System;
using System.Collections.Generic;
using System.Linq;

namespace GlassBoard;

public static class WidgetRules
{
	public static readonly string[] Kinds = new string[8] { "clock", "weather", "music", "visualizer", "battery", "calendar", "monitor", "todo" };

	public static readonly string[] Names = new string[8] { "时钟", "天气", "音乐", "音乐律动", "设备电量", "日历", "系统监控", "待办" };

	public static bool Enabled(WidgetOptions o, string kind)
	{
		return kind switch
		{
			"music" => o.Music, 
			"weather" => o.Weather, 
			"clock" => o.Clock, 
			"visualizer" => o.Visualizer, 
			"battery" => o.Battery, 
			"calendar" => o.Calendar, 
			"monitor" => o.Monitor, 
			"todo" => o.Todo, 
			_ => false, 
		};
	}

	public static void Enable(WidgetOptions o, string kind, bool value)
	{
		switch (kind)
		{
		case "clock":
			o.Clock = value;
			break;
		case "weather":
			o.Weather = value;
			break;
		case "music":
			o.Music = value;
			break;
		case "notes":
			o.Notes = value;
			break;
		case "visualizer":
			o.Visualizer = value;
			break;
		case "battery":
			o.Battery = value;
			break;
		case "calendar":
			o.Calendar = value;
			break;
		case "monitor":
			o.Monitor = value;
			break;
		case "todo":
			o.Todo = value;
			break;
		}
	}

	public static Dictionary<int, List<string>> Layout(WidgetOptions o)
	{
		// 鍏ㄥ垎绂诲悗甯冨眬鍒嗙粍宸查��褰癸細淇濈暀绌哄疄鐜颁粎渚涚紪璇戞湡杩囨浮锛堣皟鐢ㄧ偣宸茬Щ闄わ級銆?
		return new Dictionary<int, List<string>>();
	}

	public static void Recover(WidgetOptions o)
	{
		string[] kinds = Kinds;
		foreach (string kind in kinds)
		{
			Enable(o, kind, value: true);
		}
		o.Normalize();
	}

	public static int NextTrack(int current, int count, int repeat, bool shuffle, int random, bool ended)
	{
		if (count <= 0)
		{
			return -1;
		}
		if (ended && repeat == 2)
		{
			return Math.Max(0, Math.Min(count - 1, current));
		}
		if (shuffle && count > 1)
		{
			int num = Math.Abs(random % (count - 1));
			if (num < current)
			{
				return num;
			}
			return num + 1;
		}
		int num2 = current + 1;
		if (num2 >= count)
		{
			if (!ended || repeat != 0)
			{
				return 0;
			}
			return -1;
		}
		return num2;
	}

	public static string Duration(double seconds)
	{
		seconds = ((double.IsNaN(seconds) || double.IsInfinity(seconds)) ? 0.0 : Math.Max(0.0, seconds));
		TimeSpan timeSpan = TimeSpan.FromSeconds(Math.Min(seconds, 359999.0));
		if (!(timeSpan.TotalHours >= 1.0))
		{
			return (int)timeSpan.TotalMinutes + ":" + timeSpan.Seconds.ToString("00");
		}
		return (int)timeSpan.TotalHours + ":" + timeSpan.Minutes.ToString("00") + ":" + timeSpan.Seconds.ToString("00");
	}
	// Compat shim for the retired layout grouping (full-separation model keeps no
	// per-kind panel id, so panel membership is derived from position proximity).
	public static int Panel(WidgetOptions o, string kind)
	{
		WidgetKindPosition kp = (o == null) ? null : o.KindPos(kind);
		double kx = ((kp == null || !kp.Left.HasValue) ? double.NaN : kp.Left.Value);
		double ky = ((kp == null || !kp.Top.HasValue) ? double.NaN : kp.Top.Value);
		int best = 0;
		double bestDistance = double.MaxValue;
		if (o != null && o.Panels != null)
		{
			for (int i = 0; i < o.Panels.Count; i++)
			{
				WidgetPanelPosition panel = o.Panels[i];
				if (panel == null || !panel.Left.HasValue || !panel.Top.HasValue)
				{
					continue;
				}
				double dx = ((double.IsNaN(kx)) ? 0.0 : kx - panel.Left.Value);
				double dy = ((double.IsNaN(ky)) ? 0.0 : ky - panel.Top.Value);
				double distance = dx * dx + dy * dy;
				if (distance < bestDistance)
				{
					bestDistance = distance;
					best = panel.Id;
				}
			}
		}
		return best;
	}

	public static void Assign(WidgetOptions o, string kind, int panel)
	{
		if (o == null)
		{
			return;
		}
		WidgetPanelPosition target = o.Position(panel);
		WidgetKindPosition kp = o.KindPos(kind);
		if (target == null || kp == null)
		{
			return;
		}
		if (target.Left.HasValue)
		{
			kp.Left = target.Left.Value;
		}
		if (target.Top.HasValue)
		{
			kp.Top = target.Top.Value;
		}
		if (target.Width.HasValue)
		{
			kp.Width = target.Width.Value;
		}
		if (target.Height.HasValue)
		{
			kp.Height = target.Height.Value;
		}
	}}
