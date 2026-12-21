using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace GlassBoard
{
	// 系统监控共用服务（灵动岛监控页 + 桌面组件 monitor 卡共用）：CPU / 内存 / 网络 / GPU 四行指标。
	// 采样方案（写死）：CPU=GetSystemTimes 两次采样差值；内存=GlobalMemoryStatusEx；
	// 网络=NetworkInterface 汇总非 Loopback/Tunnel 网卡差值（列表 10s 缓存）；
	// GPU=PerformanceCounter "GPU Engine" engtype_3D 求和（类别不存在整行隐藏）。
	// 纪律：1 秒一拍；消费者按需上报（引用计数），全部不需要才停表；异常全吞。
	public static class MonitorService
	{
		[StructLayout(LayoutKind.Sequential)]
		private struct FILETIME
		{
			public uint dwLowDateTime;
			public uint dwHighDateTime;
		}

		[DllImport("kernel32.dll")]
		private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

		[StructLayout(LayoutKind.Sequential)]
		private class MEMORYSTATUSEX
		{
			public uint dwLength;
			public uint dwMemoryLoad;
			public ulong ullTotalPhys;
			public ulong ullAvailPhys;
			public ulong ullTotalPageFile;
			public ulong ullAvailPageFile;
			public ulong ullTotalVirtual;
			public ulong ullAvailVirtual;
			public ulong ullAvailExtendedVirtual;
			public MEMORYSTATUSEX()
			{
				dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
			}
		}

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

		public static double CpuPercent { get; private set; }
		public static double MemPercent { get; private set; }
		public static double MemUsedGB { get; private set; }
		public static double MemTotalGB { get; private set; }
		public static double UpRate { get; private set; }
		public static double DownRate { get; private set; }
		public static bool GpuAvailable { get; private set; }
		public static double GpuPercent { get; private set; }
		public static bool Latest { get; private set; } // 是否已有一拍数据

		// 每拍采样完成后在 UI 线程回调（DispatcherTimer.Tick 触发，订阅方直接刷 UI）
		public static event Action Updated;

		private static System.Threading.Timer timer;
	private static int sampling;
		private static long lastIdle;
		private static long lastTotal;
		private static long lastRx;
		private static long lastTx;
		private static DateTime lastNetTime;
		private static DateTime lastNetEnum;
		private static NetworkInterface[] netCache;
		private static PerformanceCounterCategory gpuCat;
		private static PerformanceCounter[] gpuCounters;
		private static readonly Dictionary<string, bool> demand = new Dictionary<string, bool>();
		private static volatile bool active;
	public static bool Active { get { return active; } }
	private static DateTime monGameLogAt;

		private static long ToLong(FILETIME ft)
		{
			return ((long)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
		}

		// 消费者按 key 上报需求（岛 "island"、组件 "widget:<panelId>"）：
		// 任一消费者需要就采样，全部不需要才停表——与灵动岛共用同一节拍器。
		public static void SetActive(string key, bool on)
		{
			bool start;
			bool stop;
			bool prevActive = active;
			lock (demand)
			{
				demand[key] = on;
				active = demand.Values.Any((bool v) => v);
				start = (active && timer == null);
				stop = (!active && timer != null);
			}
			if (active != prevActive)
			{
				Store.Trace("MON active=" + active + " key=" + key + " on=" + on);
			}
			if (start)
			{
				// 后台定时器：dueTime=0 立刻出第一拍，采样在 ThreadPool 线程，UI 线程零占用
				timer = new System.Threading.Timer(delegate
				{
					OnTimer();
				}, null, 0, 1000);
			}
			else if (stop)
			{
				timer.Dispose();
				timer = null;
			}
		}

		// 窗口关闭：释放 GPU 计数器，允许再次重建。
		public static void Release()
		{
			try
			{
				if (timer != null)
				{
					timer.Dispose();
					timer = null;
				}
				if (gpuCounters != null)
				{
					foreach (PerformanceCounter c in gpuCounters)
					{
						c.Dispose();
					}
					gpuCounters = null;
				}
				gpuCat = null;
				active = false;
				Latest = false;
			}
			catch
			{
			}
		}

		private static void OnTimer()
		{
			if (!active || System.Threading.Interlocked.Exchange(ref sampling, 1) == 1)
			{
				return;
			}
			if (GameModeRules.Active)
			{
				if ((DateTime.UtcNow - monGameLogAt).TotalSeconds >= 30.0)
				{
					monGameLogAt = DateTime.UtcNow;
					Store.Trace("MON blocked by game mode");
				}
				return;
			}
			string error = null;
			try
			{
				SampleCpu();
				SampleMemory();
				SampleNetwork();
				SampleGpu();
				bool monFirst = !Latest;
				Latest = true;
				if (monFirst)
				{
					Store.Trace("MON first sample ok cpu=" + CpuPercent.ToString("0") + " mem=" + MemPercent.ToString("0") + " gpu=" + GpuPercent.ToString("0"));
				}
			}
			catch (Exception ex)
			{
				error = ex.Message;
			}
			finally
			{
				sampling = 0;
			}
			// Updated 派发回 UI 线程（订阅方直接刷控件）；异常日志也回 UI 线程写，避免跨线程碰日志文件
			try
			{
				System.Windows.Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
				{
					if (error != null)
					{
						Store.Trace("MON tick " + error);
						return;
					}
					Updated?.Invoke();
				}));
			}
			catch
			{
				// 退出竞态：dispatcher 已 shutdown 时 BeginInvoke 会抛异常，静默吞掉（进程本就在退出）
			}
		}

		private static void SampleCpu()
		{
			FILETIME idle, kernel, user;
			if (!GetSystemTimes(out idle, out kernel, out user))
			{
				return;
			}
			long i = ToLong(idle);
			long k = ToLong(kernel);
			long u = ToLong(user);
			long total = k + u;
			if (lastTotal > 0 && total > lastTotal)
			{
				long dIdle = i - lastIdle;
				long dTotal = total - lastTotal;
				if (dTotal > 0)
				{
					double v = (1.0 - (double)dIdle / (double)dTotal) * 100.0;
					CpuPercent = Math.Max(0.0, Math.Min(100.0, v));
				}
			}
			lastIdle = i;
			lastTotal = total;
		}

		private static void SampleMemory()
		{
			MEMORYSTATUSEX m = new MEMORYSTATUSEX();
			if (!GlobalMemoryStatusEx(m))
			{
				return;
			}
			MemPercent = m.dwMemoryLoad;
			MemUsedGB = (m.ullTotalPhys - m.ullAvailPhys) / 1024.0 / 1024.0 / 1024.0;
			MemTotalGB = m.ullTotalPhys / 1024.0 / 1024.0 / 1024.0;
		}

		private static void SampleNetwork()
		{
			DateTime now = DateTime.UtcNow;
			NetworkInterface[] list = GetNetInterfaces();
			long rx = 0, tx = 0;
			foreach (NetworkInterface ni in list)
			{
				try
				{
					System.Net.NetworkInformation.IPv4InterfaceStatistics st = ni.GetIPv4Statistics();
					rx += st.BytesReceived;
					tx += st.BytesSent;
				}
				catch
				{
				}
			}
			if (lastNetTime != default(DateTime))
			{
				double sec = (now - lastNetTime).TotalSeconds;
				if (sec > 0.1)
				{
					DownRate = Math.Max(0.0, (rx - lastRx) / sec);
					UpRate = Math.Max(0.0, (tx - lastTx) / sec);
				}
			}
			lastRx = rx;
			lastTx = tx;
			lastNetTime = now;
		}

		// 网卡列表缓存：每 10 秒才重新枚举一次（枚举本身要遍历注册表，低频化）。
		private static NetworkInterface[] GetNetInterfaces()
		{
			DateTime now = DateTime.UtcNow;
			if (netCache == null || (now - lastNetEnum).TotalSeconds >= 10.0)
			{
				try
				{
					netCache = NetworkInterface.GetAllNetworkInterfaces()
						.Where((NetworkInterface n) => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
						.ToArray();
				}
				catch
				{
					netCache = netCache ?? new NetworkInterface[0];
				}
				lastNetEnum = now;
			}
			return netCache;
		}

		private static void SampleGpu()
		{
			try
			{
				if (gpuCat == null)
				{
					if (!PerformanceCounterCategory.Exists("GPU Engine"))
					{
						GpuAvailable = false;
						return;
					}
					gpuCat = new PerformanceCounterCategory("GPU Engine");
					string[] names = gpuCat.GetInstanceNames();
					var list = names
						.Where((string n) => n.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) >= 0)
						.Select((string n) => new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true))
						.ToList();
					gpuCounters = list.ToArray();
					// NextValue 首拍恒为 0：预热一拍
					foreach (PerformanceCounter c in gpuCounters)
					{
						try
						{
							c.NextValue();
						}
						catch
						{
						}
					}
					GpuAvailable = gpuCounters.Length > 0;
					if (!GpuAvailable)
					{
						return;
					}
				}
				double sum = 0.0;
				foreach (PerformanceCounter c in gpuCounters)
				{
					try
					{
						sum += c.NextValue();
					}
					catch
					{
					}
				}
				GpuPercent = Math.Max(0.0, Math.Min(100.0, sum));
			}
			catch
			{
				GpuAvailable = false;
				if (gpuCounters != null)
				{
					foreach (PerformanceCounter c in gpuCounters)
					{
						try
						{
							c.Dispose();
						}
						catch
						{
						}
					}
					gpuCounters = null;
				}
				gpuCat = null;
			}
		}

		// 速率格式化：自动 KB/s / MB/s / GB/s
		public static string FormatRate(double bytesPerSec)
		{
			if (bytesPerSec >= 1024.0 * 1024.0 * 1024.0)
			{
				return (bytesPerSec / 1024.0 / 1024.0 / 1024.0).ToString("0.0") + " GB/s";
			}
			if (bytesPerSec >= 1024.0 * 1024.0)
			{
				return (bytesPerSec / 1024.0 / 1024.0).ToString("0.0") + " MB/s";
			}
			return Math.Round(bytesPerSec / 1024.0).ToString() + " KB/s";
		}
	}
}
