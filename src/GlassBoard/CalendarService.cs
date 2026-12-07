using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Windows.ApplicationModel.Appointments;

namespace GlassBoard
{
	// 日历共用服务（灵动岛日历页 + 桌面组件 calendar 卡共用）：WinRT AppointmentManager 只读系统日历。
	// 全部 WinRT 调用走专用 STA 线程（照 NotificationCenter 的 OnSta 模式）；
	// 整月范围一次查询并缓存，绝不逐日查询；权限/异常全部降级，不弹窗不崩溃。
	public static class CalendarService
	{
		public sealed class CalEntry
		{
			public DateTime Start;      // 本地时间
			public DateTime End;        // 本地时间
			public string Subject;
			public string Location;
			public string Body;
			public bool AllDay;
			public string Link
			{
				get
				{
					// 正文或地点里的第一个 http(s) 链接（会议链接）
					string text = (Body ?? "") + " " + (Location ?? "");
					Match m = Regex.Match(text, @"https?://[^\s<>""']+");
					return m.Success ? m.Value : null;
				}
			}
		}

		private static Thread staThread;
		private static Dispatcher staDispatcher;
		private static readonly object staGate = new object();
		private static readonly ManualResetEventSlim staReady = new ManualResetEventSlim(false);

		// 整月缓存：key = 该月 1 日，value = 覆盖该月全部日程
		private static DateTime cacheMonth = DateTime.MinValue;
		private static List<CalEntry> cacheEntries = null;
		private static bool cacheLoading;
		private static DateTime lastLoadUtc = DateTime.MinValue;

		// 授权状态：null=未探测，false=不可用（未授权/无账户/API 异常），true=可用
		private static bool? authorized;

		public static bool Authorized
		{
			get
			{
				EnsureSta();
				return authorized == true;
			}
		}

		// 当前缓存月（UI 用于判断今天所在月是否已查询）
		public static DateTime CacheMonth
		{
			get
			{
				return cacheMonth;
			}
		}

		private static void EnsureSta()
		{
			if (staDispatcher != null && !staDispatcher.HasShutdownStarted)
			{
				return;
			}
			lock (staGate)
			{
				if (staDispatcher != null && !staDispatcher.HasShutdownStarted)
				{
					return;
				}
				staThread = new Thread(new ThreadStart(delegate
				{
					staDispatcher = Dispatcher.CurrentDispatcher;
					staReady.Set();
					Dispatcher.Run();
				}));
				staThread.SetApartmentState(ApartmentState.STA);
				staThread.IsBackground = true;
				staThread.Name = "glassboard-calendar-sta";
				staThread.Start();
				staReady.Wait();
			}
		}

		private static T OnSta<T>(Func<T> fn)
		{
			EnsureSta();
			Dispatcher d = staDispatcher;
			if (d == null || d.HasShutdownStarted)
			{
				return default;
			}
			try
			{
				return (T)d.Invoke(fn);
			}
			catch (Exception ex)
			{
				Store.Trace("CAL sta error " + ex.Message);
				return default;
			}
		}

		// 兜底刷新（岛与桌面组件共用）：数据缺失 / 缓存不是当前月 / 距上次查询超 30 分钟 → 重查整月。
		// 查询在飞时直接返回，等完成回调统一刷新。
		public static void EnsureFresh(Action onDone)
		{
			DateTime month0 = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
			if (cacheEntries != null && cacheMonth == month0 && (DateTime.UtcNow - lastLoadUtc).TotalMinutes < 30.0)
			{
				onDone?.Invoke();
				return;
			}
			LoadMonthAsync(month0, onDone);
		}

		// 整月查询（后台线程，结果回调到 UI 线程）。查询失败/未授权 → authorized=false。
		public static void LoadMonthAsync(DateTime month, Action onDone)
		{
			if (cacheMonth == month && cacheEntries != null)
			{
				onDone?.Invoke();
				return;
			}
			if (cacheLoading)
			{
				return; // 已有同批查询在飞，等它完成后的回调会统一刷新
			}
			cacheLoading = true;
			Task.Run(delegate
			{
				List<CalEntry> list = QueryMonth(month);
				Application.Current.Dispatcher.BeginInvoke(new Action(delegate
				{
					cacheLoading = false;
					cacheMonth = month;
					cacheEntries = list;
					lastLoadUtc = DateTime.UtcNow;
					onDone?.Invoke();
				}));
			});
		}

		// 后台线程内的整月查询（调用方保证不在此路径碰 UI）
		private static List<CalEntry> QueryMonth(DateTime month)
		{
			List<CalEntry> result = new List<CalEntry>();
			try
			{
				DateTimeOffset start = new DateTimeOffset(month);
				DateTimeOffset end = new DateTimeOffset(month.AddMonths(1));
				// 19041 投影：枚举值是 AllCalendarsReadOnly（只读全部账户日历）
				AppointmentStore store = OnSta(() => AppointmentManager.RequestStoreAsync(AppointmentStoreAccessType.AllCalendarsReadOnly).AsTask().GetAwaiter().GetResult());
				if (store == null)
				{
					authorized = false;
					Store.Trace("CAL store null (no access)");
					return result;
				}
				IReadOnlyList<AppointmentCalendar> cals = OnSta(() => store.FindAppointmentCalendarsAsync(FindAppointmentCalendarsOptions.IncludeHidden).AsTask().GetAwaiter().GetResult());
				if (cals == null || cals.Count == 0)
				{
					authorized = false;
					Store.Trace("CAL no calendars");
					return result;
				}
				authorized = true;
				foreach (AppointmentCalendar cal in cals)
				{
					// 19041 投影只有 FindAppointmentsAsync(rangeStart, rangeLength)，一次拉整月
					IReadOnlyList<Appointment> appts = OnSta(() => cal.FindAppointmentsAsync(start, end - start).AsTask().GetAwaiter().GetResult());
					if (appts == null)
					{
						continue;
					}
					foreach (Appointment a in appts)
					{
						try
						{
							DateTime s = a.StartTime.ToLocalTime().DateTime;
							DateTime e = (a.AllDay ? a.StartTime : a.StartTime + a.Duration).ToLocalTime().DateTime;
							result.Add(new CalEntry
							{
								Start = s,
								End = e,
								Subject = a.Subject ?? "",
								Location = a.Location ?? "",
								Body = a.Details ?? "",
								AllDay = a.AllDay
							});
						}
						catch
						{
						}
					}
				}
				result.Sort((CalEntry x, CalEntry y) => x.Start.CompareTo(y.Start));
			}
			catch (Exception ex)
			{
				authorized = false;
				Store.Trace("CAL query failed " + ex.Message);
			}
			return result;
		}

		// 某月某日的日程（按时间排序）；数据未就绪时返回 null（UI 显示加载中）。
		public static List<CalEntry> ForDay(DateTime day)
		{
			if (cacheMonth == DateTime.MinValue || cacheEntries == null)
			{
				return null;
			}
			DateTime d0 = day.Date;
			List<CalEntry> hit = cacheEntries.Where((CalEntry e) => e.Start.Date <= d0 && e.End.Date >= d0).ToList();
			hit.Sort((CalEntry x, CalEntry y) => x.Start.CompareTo(y.Start));
			return hit;
		}

		// 月网格圆点：该月哪些日期有日程（按天判重）
		public static HashSet<DateTime> DaysWithEvents(DateTime month)
		{
			HashSet<DateTime> set = new HashSet<DateTime>();
			if (cacheMonth != month || cacheEntries == null)
			{
				return set;
			}
			DateTime m0 = month.Date;
			DateTime m1 = month.AddMonths(1).Date;
			foreach (CalEntry e in cacheEntries)
			{
				DateTime d = e.Start.Date >= m0 ? e.Start.Date : m0;
				DateTime last = e.End.Date < m1 ? e.End.Date : m1.AddDays(-1.0);
				for (; d <= last; d = d.AddDays(1.0))
				{
					set.Add(d);
					if (set.Count > 128)
					{
						return set;
					}
				}
			}
			return set;
		}

		// 收起态芯片：今天的下一个日程文案；无日程返回 null。
		// 文案样式：“15:00 产品评审 · 40分钟后”（不足 1 分钟显示“即将开始”）。
		public static string ChipText(DateTime now)
		{
			if (cacheEntries == null || cacheMonth == DateTime.MinValue)
			{
				return null;
			}
			CalEntry next = null;
			foreach (CalEntry e in cacheEntries)
			{
				if (e.End < now)
				{
					continue;
				}
				if (e.AllDay)
				{
					continue; // 全天日程不进收起芯片
				}
				if (next == null || e.Start < next.Start)
				{
					next = e;
				}
			}
			if (next == null)
			{
				return null;
			}
			int minutes = (int)Math.Ceiling((next.Start - now).TotalMinutes);
			string suffix = minutes <= 0 ? "即将开始" : minutes >= 60 ? (minutes / 60).ToString() + "小时" + (minutes % 60).ToString() + "分钟后" : minutes.ToString() + "分钟后";
			string subject = (next.Subject ?? "").Trim();
			if (subject.Length > 12)
			{
				subject = subject.Substring(0, 12) + "…";
			}
			return next.Start.ToString("HH:mm") + (subject.Length > 0 ? " " + subject : "") + " · " + suffix;
		}

		// 打开日程：有会议链接开链接，否则拉起 Windows 日历（失败静默）。
		public static void Open(CalEntry e)
		{
			try
			{
				string link = e?.Link;
				if (!string.IsNullOrEmpty(link))
				{
					Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
				}
				else
				{
					Process.Start(new ProcessStartInfo("ms-calendar:") { UseShellExecute = true });
				}
			}
			catch (Exception ex)
			{
				Store.Trace("CAL open failed " + ex.Message);
			}
		}

		// 权限提示行点击：拉起 Windows 日历
		public static void OpenSystemCalendar()
		{
			try
			{
				Process.Start(new ProcessStartInfo("ms-calendar:") { UseShellExecute = true });
			}
			catch (Exception ex)
			{
				Store.Trace("CAL open system failed " + ex.Message);
			}
		}
	}
}
