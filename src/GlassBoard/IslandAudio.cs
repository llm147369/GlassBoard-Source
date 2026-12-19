using System;
using NAudio.Wave;
using NAudio.Dsp;

namespace GlassBoard;

// 音乐跳动条数据源：WASAPI 回环（loopback）采集系统扬声器实际输出——覆盖所有音乐软件，
// 不依赖任何播放器插件。FFT 拆成 24 个对数间隔频段（低音分辨率高、高音平滑），带峰值
// 自适应归一与快攻慢衰包络；事件在采集线程触发，UI 侧自行切线程。不同跳动条样式
// （柱状/峰值帽/弹簧/频谱曲线）都由同一份频谱数据驱动，节奏一致、形态各异。
// 依赖 NAudio 2.2.1（MIT，net462 目标兼容 net48），仅此一个用途，不引入其他依赖。
public static class IslandAudio
{
	// 24 档能量 0..1（低→高），采集线程触发；数组为快照拷贝，可安全跨线程持有。
	public const int BandCount = 24;

	// 24 个频段的起始 bin 边界（对数等分 + 严格递增），类型初始化时一次算好。
	// 旧公式 (int)(24*Log(i/2)/Log(127.5)) 在低频 bin 稀疏处会跳频段：
	// bin2→band0、bin3→band2，band1 永远无 bin 落入 → 柱状条第 2/3 根柱子恒死。
	private static readonly int[] bandStart = BuildBandStart();

	private static int[] BuildBandStart()
	{
		int[] start = new int[BandCount + 1];
		for (int b = 0; b <= BandCount; b++)
		{
			int v = (int)Math.Ceiling(2.0 * Math.Pow(128.0, b / (double)BandCount));
			if (b > 0 && v <= start[b - 1])
			{
				v = start[b - 1] + 1;
			}
			start[b] = Math.Min(v, 256);
		}
		return start;
	}

	public static event Action<double[]> AudioLevels;
	// 律动门控：仅音乐播放中为 true（系统提示音/视频等不跳动）。由 MusicEngine 每次轮询更新。
	public static volatile bool MusicGate;
	private static readonly double[] silence = new double[BandCount];

	private static WasapiLoopbackCapture capture;
	private static readonly object gate = new object();
	private static bool running;

	// 包络（快攻慢衰，避免条跳动闪烁）与峰值自适应
	private static readonly double[] env = new double[BandCount];
	private static readonly double[] peak = new double[BandCount];
	private static readonly double[] sums = new double[BandCount];
	private static readonly int[] counts = new int[BandCount];

	private const int fftLength = 1024;
	// 延迟分配：类型初始化不触碰 NAudio 类型——发布包缺 NAudio.Core.dll 时律动静默
	// 降级（Start 内 try/catch 兜底），而不是整个灵动岛随类型初始化一起崩。
	private static Complex[] fftBuf;
	private static readonly float[] samples = new float[fftLength];

	static IslandAudio()
	{
		for (int i = 0; i < BandCount; i++)
		{
			peak[i] = 1e-3;
		}
	}

	private static void EnsureFft()
	{
		if (fftBuf == null)
		{
			fftBuf = new Complex[fftLength];
		}
	}

	public static bool IsRunning
	{
		get { lock (gate) { return running; } }
	}

	// 引用计数：灵动岛与桌面律动组件共用同一份采集。计数归零才真正停止，
	// 避免任一方退出时把另一方的数据源停掉。
	private static int users;
	private static int restartAttempts;
	private static DateTime lastDataUtc = DateTime.UtcNow;
	private static System.Threading.Timer stallWatch;
	private static bool stallBusy;
	private static bool starting;
	private static int startGen;
	private static volatile bool gameModePaused;

	// 采集静默看门狗：WASAPI 共享流偶发静默停发（无 RecordingStopped 事件），
	// 每 2s 检查一次，数据断流 >2.5s 且仍有使用者时强制重建采集。
	private static void OnStallCheck(object state)
	{
		if (Program.Exiting)
		{
			return; // 关机/注销：不再重启 WASAPI（COM 已被拆）
		}
		if (gameModePaused)
		{
			return; // 游戏模式全静默：不重建采集
		}
		bool needRestart = false;
		lock (gate)
		{
			needRestart = running && users > 0 && !stallBusy && (DateTime.UtcNow - lastDataUtc).TotalSeconds > 2.5;
			if (needRestart)
			{
				stallBusy = true;
			}
		}
		if (!needRestart)
		{
			return;
		}
		try
		{
			WasapiLoopbackCapture old;
			lock (gate)
			{
				old = capture;
				capture = null;
				running = false; // Start() 以 running 防重入：看门狗重建前必须先复位
			}
			try
			{
				old?.StopRecording();
			}
			catch
			{
			}
			try
			{
				old?.Dispose();
			}
			catch
			{
			}
			Store.Trace("AUDIO stall restart");
			Start();
		}
		finally
		{
			lock (gate)
			{
				stallBusy = false;
			}
		}
	}

	// 设备意外停采（默认格式切换/设备重枚举）后的自愈重启：延迟 600ms 再拉，最多连试
	// 10 次（约 6 秒）；期间 OnData 正常到达即清零计数。避免与设备的重枚举风暴对撞。
	private static void ScheduleRestart()
	{
		System.Threading.ThreadPool.QueueUserWorkItem(delegate
		{
			System.Threading.Thread.Sleep(600);
			lock (gate)
			{
				// users>0 且未在启动中才重试：running 与否不拦（启动失败/超时后
				// running=false 正是需要重试的场景；成功采集期间 restartAttempts 恒 0）。
				if (users <= 0 || starting || restartAttempts >= 10)
				{
					return;
				}
				restartAttempts++;
			}
			Start();
		});
	}

	// 游戏模式全静默：停 WASAPI 采集（含看门狗重建路径），退出后按使用者引用恢复。
	public static void GameModePause()
	{
		if (gameModePaused)
		{
			return;
		}
		gameModePaused = true;
		Stop();
	}

		public static void GameModeResume()
	{
		if (!gameModePaused)
		{
			return;
		}
		gameModePaused = false;
		lock (gate)
		{
			if (users > 0)
			{
				Store.Trace("AUDIO game mode resume restart");
				Start();
				// 静默失败兜底：3 秒后若采集仍未建立（running=false），强制重试一次，
				// 防止恢复路径悄悄失败导致律动/灵动岛永久无数据。
				System.Threading.ThreadPool.QueueUserWorkItem(delegate
				{
					System.Threading.Thread.Sleep(3000);
					if (gameModePaused)
					{
						return;
					}
					lock (gate)
					{
						if (users > 0 && !running && !starting)
						{
							Store.Trace("AUDIO resume verify failed, force restart");
							ScheduleRestart();
						}
					}
				});
			}
		}
	}

public static void Acquire()
	{
		lock (gate)
		{
			users++;
		}
		Start();
	}

	public static void Release()
	{
		bool stop = false;
		lock (gate)
		{
			if (users > 0)
			{
				users--;
			}
			stop = (users == 0);
		}
		if (stop)
		{
			Stop();
		}
	}

	public static void Start()
	{
		int myGen;
		lock (gate)
		{
			if (running || starting || gameModePaused)
			{
				return;
			}
			starting = true;
			myGen = ++startGen;
		}
		// NAudio 的 MMDeviceEnumerator 创建/启动全部放到专用 STA 线程：某些进程状态下
		// MTA/界面线程上的 COM 激活会返回 __ComObject 导致 InvalidCast（本机实测干净
		// STA 环境成功）。调用线程绝不等待：开启律动时设置界面不再卡死（旧版同步等待
		// 最长 8 秒，COM 激活慢的机器上直接假死，用户以为"打不开"）。
		// 失败/超时后交给 ScheduleRestart 自动重试（最多 10 次约 6 秒内），
		// 音频设备慢热（开机后、蓝牙音箱、虚拟机）时采集最终能接上。
		System.Threading.ManualResetEvent done = new System.Threading.ManualResetEvent(false);
		Exception failure = null;
		System.Threading.Thread th = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
		{
			try
			{
				WasapiLoopbackCapture cap = new WasapiLoopbackCapture();
				cap.DataAvailable += OnData;
				cap.RecordingStopped += (object s, StoppedEventArgs e) => OnRecordingStopped(cap, e);
				cap.StartRecording();
				lock (gate)
				{
					bool keep = myGen == startGen && users > 0;
					if (keep)
					{
						capture = cap;
						running = true;
						starting = false;
						Store.Trace("AUDIO loopback started");
						lastDataUtc = DateTime.UtcNow;
					}
					else
					{
						// 已被 Stop 取代或无人使用：回收晚到实例，不留僵尸采集。
						try
						{
							cap.StopRecording();
						}
						catch
						{
						}
						try
						{
							cap.Dispose();
						}
						catch
						{
						}
					}
				}
			}
			catch (Exception ex)
			{
				failure = ex;
			}
			finally
			{
				lock (gate)
				{
					if (myGen == startGen && !running)
					{
						starting = false;
					}
				}
				done.Set();
			}
		}));
		th.IsBackground = true;
		th.SetApartmentState(System.Threading.ApartmentState.STA);
		th.Start();
		// 独立看护线程限时 8 秒：COM 激活永久卡死时放行后续重试（starting 复位），
		// 晚到的成功实例由 myGen != startGen 或 users==0 自动回收。
		System.Threading.ThreadPool.QueueUserWorkItem(delegate
		{
			if (done.WaitOne(8000))
			{
				return;
			}
			lock (gate)
			{
				if (myGen == startGen && !running)
				{
					starting = false;
					Store.Trace("AUDIO loopback start timeout (STA thread stuck), will retry");
					ScheduleRestart();
				}
			}
		});
		if (stallWatch == null)
		{
			stallWatch = new System.Threading.Timer(OnStallCheck, null, 2000, 2000);
		}
		// 失败在 STA 线程里记录后由 finally 复位 starting；这里只登记诊断。
		// 立即失败（无音频设备等）也要走重试，否则一次失败永远静止（看门狗依赖 running）。
		System.Threading.ThreadPool.QueueUserWorkItem(delegate
		{
			done.WaitOne();
			if (failure != null)
			{
				string asm = "";
				foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
				{
					if (a.FullName.StartsWith("NAudio"))
					{
						asm += (asm.Length == 0 ? "" : "|") + a.FullName + "@" + (a.IsDynamic ? "mem" : a.Location);
					}
				}
				Store.Trace("AUDIO loopback start failed: " + failure.GetType().Name + " " + failure.Message + " ap=" + System.Threading.Thread.CurrentThread.GetApartmentState() + " naudio=" + asm);
				lock (gate)
				{
					if (users > 0)
					{
						ScheduleRestart();
					}
				}
			}
		});
	}

	private static void OnRecordingStopped(WasapiLoopbackCapture cap, StoppedEventArgs e)
	{
		bool restart = false;
		lock (gate)
		{
			if (ReferenceEquals(capture, cap))
			{
				capture = null;
				running = false; // 复位后 Start() 才允许重建（running 是防重入标志）
			}
			restart = users > 0;
		}
		Store.Trace("AUDIO stopped ex=" + (e.Exception != null ? e.Exception.GetType().Name : "null") + " restart=" + restart);
		if (restart)
		{
			ScheduleRestart();
		}
		else
		{
			restartAttempts = 0;
		}
	}

	public static void Stop()
	{
		WasapiLoopbackCapture cap;
		lock (gate)
		{
			running = false;
			starting = false; // 允许 Stop 后立即重新 Acquire→Start（在途 STA 线程作废）
			startGen++;
			cap = capture;
			capture = null;
		}
		try
		{
			cap?.StopRecording();
		}
		catch
		{
		}
		try
		{
			cap?.Dispose();
		}
		catch
		{
		}
		for (int i = 0; i < env.Length; i++)
		{
			env[i] = 0.0;
			peak[i] = 1e-3;
		}
	}

	private static void OnData(object sender, WaveInEventArgs e)
	{
		try
		{
			if (gameModePaused)
			{
				return;
			}
			WasapiLoopbackCapture cap = capture;
			if (cap == null)
			{
				return;
			}
			restartAttempts = 0;
			lastDataUtc = DateTime.UtcNow;
			int channels = cap.WaveFormat != null && cap.WaveFormat.Channels > 0 ? cap.WaveFormat.Channels : 2;
			int floatCount = e.BytesRecorded / 4;
			if (floatCount < fftLength)
			{
				return;
			}
			EnsureFft();
			// 数据为 IEEE float32 交错声道，取最新 1024 帧（左右声道平均）。
			int n = fftLength;
			for (int i = 0; i < n; i++)
			{
				int sampleIndex = (floatCount - n + i) * 4;
				float left = BitConverter.ToSingle(e.Buffer, sampleIndex);
				float right = channels > 1 ? BitConverter.ToSingle(e.Buffer, sampleIndex + 4) : left;
				samples[i] = (left + right) * 0.5f;
			}
			// 汉宁窗
			for (int i = 0; i < n; i++)
			{
				double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1)));
				fftBuf[i].X = (float)(samples[i] * w);
				fftBuf[i].Y = 0f;
			}
			FastFourierTransform.FFT(true, 10, fftBuf);

			// 24 个对数间隔频段：bin 落入 [bandStart[b], bandStart[b+1])，边界表保证每个频段
			// 至少覆盖 1 个 bin（低音分辨细、高音平滑）。
			Array.Clear(sums, 0, BandCount);
			Array.Clear(counts, 0, BandCount);
			int half = n / 2;
			int hi = Math.Min(bandStart[BandCount], half);
			for (int i = bandStart[0]; i < hi; i++)
			{
				double mag = Math.Sqrt(fftBuf[i].X * fftBuf[i].X + fftBuf[i].Y * fftBuf[i].Y);
				int b = 0;
				while (b < BandCount - 1 && i >= bandStart[b + 1])
				{
					b++;
				}
				sums[b] += mag;
				counts[b]++;
			}

			// 峰值自适应归一（快跟随、快回缩）：先更新各频段峰值，再用“共享峰值”混合
			// 归一（shared 占 35% + 各带峰值占 65%）——各频段独立摆动更明显，跳动感更强，
			// 同时 shared 项兜底防止个别频段被静音段落钉死。
			double shared = 1e-3;
			double[] raw = new double[BandCount];
			for (int b = 0; b < BandCount; b++)
			{
				double avg = counts[b] > 0 ? sums[b] / counts[b] : 0.0;
				peak[b] = Math.Max(avg * 0.9, Math.Max(avg, peak[b] * 0.988));
				shared = Math.Max(shared, peak[b]);
				raw[b] = avg;
			}
			for (int b = 0; b < BandCount; b++)
			{
				double level = Math.Min(1.0, raw[b] / Math.Max(1e-3, 0.35 * shared + 0.65 * peak[b]));
				// 快攻快衰包络：鼓点出现即起跳、落下更快，跟随节奏的频率明显提高。
				double attack = 0.95, decay = 0.74;
				env[b] = Math.Max(level * attack, env[b] * decay);
			}

			AudioLevels?.Invoke(MusicGate ? (double[])env.Clone() : silence);
		}
		catch
		{
			// 采集/FFT 单帧失败直接丢弃，不影响下一帧。
		}
	}
}
