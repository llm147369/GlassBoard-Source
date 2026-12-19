using System;
using System.Threading.Tasks;

namespace GlassBoard;

public sealed class WeatherEngine
{
	private readonly Controller C;

	private bool busy;

	private bool closed;

	private int serial;

	private int failures;

	private string city = "";

	private bool autoCityMode;

	private DateTime next = DateTime.MinValue;

	public WeatherSnapshot Snapshot;

	public string Message = "设置城市后获取天气";

	public event Action Changed;

	public WeatherEngine(Controller c)
	{
		C = c;
	}

	public void Update(bool force = false)
	{
		if (!closed && (C.Prefs.Widgets.Weather || (C.Prefs.Island != null && C.Prefs.Island.Enabled)))
		{
			string text = C.Prefs.Widgets.City;
			// 城市留空 = 自动定位：按设备当前网络 IP 定位，无需手动设置
			bool auto = string.IsNullOrWhiteSpace(text);
			if (text != city || auto != autoCityMode)
			{
				city = text;
				autoCityMode = auto;
				Snapshot = null;
				failures = 0;
				next = DateTime.MinValue;
				serial++;
			}
			if (!busy && (force || DateTime.UtcNow >= next))
			{
				Fetch();
			}
		}
	}

	private async void Fetch()
	{
		if (busy || closed || Program.Exiting || GameModeRules.Active)
		{
			return; // 游戏模式全静默：零网络请求
		}

		if (!autoCityMode && string.IsNullOrWhiteSpace(city))
		{
			Message = "在组件设置中填写天气城市";
			next = DateTime.UtcNow.AddMinutes(30.0);
			Notify();
			return;
		}
		int version = serial;
		string requested = city;
		busy = true;
		Message = "正在查询天气…";
		Notify();
		try
		{
			WeatherSnapshot weatherSnapshot;
			if (autoCityMode)
			{
				GeoPlace geoPlace = await Task.Run(() => WeatherClient.AutoLocate());
				if (closed || version != serial)
				{
					return;
				}
				weatherSnapshot = await Task.Run(() => WeatherClient.FetchAt(geoPlace));
			}
			else
			{
				weatherSnapshot = await Task.Run(() => WeatherClient.Fetch(requested));
			}
			if (!closed && version == serial && !(requested != city))
			{
				Snapshot = weatherSnapshot;
				failures = 0;
				// 组件与灵动岛直接从 Snapshot 取数据展示；状态文案不显示“自动定位/数据源/更新时间”
				Message = "";
				Store.Trace("WEATHER ok provider=" + weatherSnapshot.Provider + " auto=" + autoCityMode + " place=" + weatherSnapshot.Place.Name);
			}
		}
		catch (Exception ex)
		{
			if (!closed && version == serial)
			{
				failures++;
				Message = ((Snapshot == null) ? "" : "显示上次数据 · ") + WeatherClient.Failure(ex) + " · 稍后自动重试，也可点击刷新";
				if (WeatherClient.IsRateLimited(ex))
				{
					// 服务端限流（HTTP 429）是正常配额现象，只记会话日志，不污染 error.log
					Store.Trace("WEATHER rate-limited: " + ex.Message);
				}
				else
				{
					Store.Log(ex);
				}
			}
		}
		finally
		{
			busy = false;
			next = DateTime.UtcNow.AddSeconds((failures == 0) ? 1800.0 : Math.Min(300.0, 30.0 * Math.Pow(2.0, Math.Min(4, failures - 1))));
			if (!closed)
			{
				Notify();
				if (requested != city)
				{
					Fetch();
				}
			}
		}
	}

	private void Notify()
	{
		if (!closed && Changed != null)
		{
			Changed();
		}
	}

	public void Stop()
	{
		closed = true;
		serial++;
		Changed = null;
	}
}
