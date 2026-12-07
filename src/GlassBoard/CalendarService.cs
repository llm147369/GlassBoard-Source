using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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
				// 返回最近已知值，绝不在 UI 线程 EnsureSta 阻塞等待；探测只在后台查询线程做。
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

		// 回调登记制：查询在飞时新回调进待发列表（完成后全部触发）；新月份请求进待办月份（完成后自动续查）。
		private static readonly List<Action> pendingCallbacks = new List<Action>();
		private static DateTime pendingMonth = DateTime.MinValue;

		// 缓存是否已有数据（UI 用于占位高度判断：未加载按 4 行日程预留）
		public static bool Loaded
		{
			get
			{
				return cacheEntries != null;
			}
		}

		// 整月查询（后台线程，结果回调到 UI 线程）。查询失败/未授权 → authorized=false。
		public static void LoadMonthAsync(DateTime month, Action onDone)
		{
			lock (pendingCallbacks)
			{
				if (cacheMonth == month && cacheEntries != null)
				{
					// 数据已就绪：直接回调（哪怕别的月份还在飞，本月的缓存不受影响）
					if (onDone != null)
					{
						onDone();
					}
					return;
				}
				if (cacheLoading)
				{
					// 在飞：新回调登记进待发列表；新月份登记为待办月份，完成当前查询后自动续查
					if (onDone != null)
					{
						pendingCallbacks.Add(onDone);
					}
					if (month != cacheMonth && month != pendingMonth)
					{
						pendingMonth = month;
					}
					return;
				}
			}
			RunQuery(month, onDone);
		}

		private static void RunQuery(DateTime month, Action firstDone)
		{
			cacheLoading = true;
			Task.Run(delegate
			{
				List<CalEntry> list = QueryMonth(month);
				Application.Current.Dispatcher.BeginInvoke(new Action(delegate
				{
					cacheMonth = month;
					cacheEntries = list;
					lastLoadUtc = DateTime.UtcNow;
					cacheLoading = false;
					List<Action> flush;
					lock (pendingCallbacks)
					{
						flush = new List<Action>(pendingCallbacks);
						pendingCallbacks.Clear();
					}
					if (firstDone != null)
					{
						flush.Insert(0, firstDone);
					}
					foreach (Action cb in flush)
					{
						try
						{
							cb();
						}
						catch (Exception ex)
						{
							Store.Trace("CAL cb error " + ex.Message);
						}
					}
					// 待办月份自动续查（数据到达必达，不丢请求）
					DateTime nextMonth;
					lock (pendingCallbacks)
					{
						nextMonth = pendingMonth;
						pendingMonth = DateTime.MinValue;
					}
					if (nextMonth != DateTime.MinValue && (cacheMonth != nextMonth || cacheEntries == null))
					{
						RunQuery(nextMonth, null);
					}
					// 后台预取相邻 ±1 个月（结果丢弃，仅热身系统缓存/提前探测授权）
					DateTime doneMonth = month;
					Task.Run(delegate
					{
						try
						{
							QueryMonth(doneMonth.AddMonths(-1));
							QueryMonth(doneMonth.AddMonths(1));
						}
						catch
						{
						}
					});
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

		// ---- 农历小字（桌面组件日历格 + 灵动岛日历页共用）----
		// 优先级：农历节日 > 二十四节气 > 初一显示月名（闰月前缀"闰"）> 日名。
		// 农历换算用 System.Globalization.ChineseLunisolarCalendar（闰月按 GetLeapMonth 正确换算，禁止手算）。

		private static readonly string[] lunarMonths = new string[]
		{
			"正月",
			"二月",
			"三月",
			"四月",
			"五月",
			"六月",
			"七月",
			"八月",
			"九月",
			"十月",
			"冬月",
			"腊月"
		};

		private static readonly string[] lunarDays = new string[]
		{
			"初一",
			"初二",
			"初三",
			"初四",
			"初五",
			"初六",
			"初七",
			"初八",
			"初九",
			"初十",
			"十一",
			"十二",
			"十三",
			"十四",
			"十五",
			"十六",
			"十七",
			"十八",
			"十九",
			"二十",
			"廿一",
			"廿二",
			"廿三",
			"廿四",
			"廿五",
			"廿六",
			"廿七",
			"廿八",
			"廿九",
			"三十"
		};

		private static readonly string[] lunarFestivals = new string[]
		{
			"春节",
			"元宵",
			"端午",
			"七夕",
			"中秋",
			"重阳",
			"腊八"
		};

		private static readonly int[] lunarFestivalMonths = new int[]
		{
			1,
			1,
			5,
			7,
			8,
			9,
			12
		};

		private static readonly int[] lunarFestivalDays = new int[]
		{
			1,
			15,
			5,
			7,
			15,
			9,
			8
		};

		private static readonly string[] termNames = new string[]
		{
			"小寒",
			"大寒",
			"立春",
			"雨水",
			"惊蛰",
			"春分",
			"清明",
			"谷雨",
			"立夏",
			"小满",
			"芒种",
			"夏至",
			"小暑",
			"大暑",
			"立秋",
			"处暑",
			"白露",
			"秋分",
			"寒露",
			"霜降",
			"立冬",
			"小雪",
			"大雪",
			"冬至"
		};

		// 通用公式 [Y*D+C]-L 的世纪系数（Y=世纪内年，D=0.2422，L=世纪内闰年数）：
		// 20 世纪（1900-2000）与 21 世纪（2001-2100）各 24 个，1900-2100 覆盖。
		private static readonly double[] termC20 = new double[]
		{
			6.11, 20.84, 4.6295, 19.4599, 6.3826, 21.4155, 5.59, 20.888,
			6.318, 21.86, 6.5, 22.2, 7.928, 23.65, 8.35, 23.95,
			8.44, 23.822, 9.098, 24.218, 8.218, 23.08, 7.9, 22.6
		};

		private static readonly double[] termC21 = new double[]
		{
			5.4055, 20.12, 3.87, 18.73, 5.63, 20.646, 4.81, 20.1,
			5.52, 21.04, 5.678, 21.37, 7.108, 22.83, 7.5, 23.13,
			7.646, 23.042, 8.318, 23.438, 7.438, 22.36, 7.18, 21.94
		};

		private static readonly ChineseLunisolarCalendar lunarCal = new ChineseLunisolarCalendar();

		// 某公历日期的农历小字；范围外（<1901）返回 null。
		public static string LunarText(DateTime day)
		{
			try
			{
				if (day.Year < 1901 || day.Year > 2100)
				{
					return null;
				}
				// 农历年可能与公历年错位（1 月仍属旧农历年）：闰月与天数都按农历年查
				int lunarYear = lunarCal.GetYear(day);
				int leapMonth = lunarCal.GetLeapMonth(lunarYear);
				int month = lunarCal.GetMonth(day);
				int d = lunarCal.GetDayOfMonth(day);
				bool isLeap = (leapMonth > 0 && month == leapMonth);
				// 闰月年：闰月之后的月份号 +1（GetMonth 返回月序），归一化回真实月序
				int realMonth = month;
				if (leapMonth > 0 && month > leapMonth)
				{
					realMonth = month - 1;
				}
				string term = TermOf(day);
				if (term != null)
				{
					return term;
				}
				// 除夕 = 春节前一天（闰月年月序会偏移到 13，GetDaysInMonth 查不准，直接反推）
				DateTime chunjie = lunarCal.ToDateTime(lunarYear + 1, 1, 1, 0, 0, 0, 0);
				if (day.Date == chunjie.Date.AddDays(-1.0))
				{
					return "除夕";
				}
				for (int f = 0; f < lunarFestivals.Length; f++)
				{
					if (!isLeap && realMonth == lunarFestivalMonths[f] && d == lunarFestivalDays[f])
					{
						return lunarFestivals[f];
					}
				}
				if (d == 1)
				{
					return (isLeap ? "闰" : "") + lunarMonths[realMonth - 1];
				}
				return lunarDays[d - 1];
			}
			catch
			{
				return null;
			}
		}

		// 二十四节气（1900-2100 通用公式，误差 <1 天，仅用于格内小字）。
		private static string TermOf(DateTime day)
		{
			try
			{
				int y = day.Year;
				if (y < 1900 || y > 2100)
				{
					return null;
				}
				bool c21 = (y >= 2001);
				double[] C = (c21 ? termC21 : termC20);
				int baseY = (c21 ? 2000 : 1900);
				int Y = y - baseY;
				int L = Y / 4;
				int m = day.Month;
				int d = day.Day;
				for (int k = 0; k < 2; k++)
				{
					int idx = (m - 1) * 2 + k;
					double dayVal = Y * 0.2422 + C[idx] - (double)L;
					int dayN = (int)Math.Floor(dayVal);
					if (dayN == d)
					{
						return termNames[idx];
					}
				}
				return null;
			}
			catch
			{
				return null;
			}
		}
	}
}
